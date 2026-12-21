using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;
using SmartClipboard.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;

namespace SmartClipboard.WinUI.Services;

/// <summary>
/// One captured clipboard state: the common formats SmartClipboard restores after
/// a paste or selection capture. <see cref="Html"/> holds the full CF_HTML string;
/// <see cref="ImageBytes"/> is raw PNG or, failing that, raw CF_DIB bytes.
/// </summary>
public sealed record ClipboardSnapshot(
    string? Text,
    string? Html,
    string? Rtf,
    byte[]? ImageBytes,
    bool ImageIsPng,
    IReadOnlyList<string>? FileDrop);

/// <summary>
/// Non-destructive clipboard preservation: snapshot the user's clipboard before
/// SmartClipboard overwrites it, then restore it after a configurable delay so
/// slow Electron/Office paste consumers finish reading the template first.
/// </summary>
public interface IClipboardSnapshotService
{
    /// <summary>Current value of the <c>ClipboardPreservationEnabled</c> setting.</summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Reads the common formats (text, HTML, RTF, image, file drop) via Win32 with
    /// <c>OpenClipboard</c> retry. Returns <c>null</c> when the clipboard is empty,
    /// unreadable, or exceeds the ~10 MB total cap (oversized payloads are skipped).
    /// </summary>
    ClipboardSnapshot? Capture();

    /// <summary>
    /// Restores <paramref name="snapshot"/> after the configured delay (default
    /// 450 ms). Rapid successive calls (pinned-Picker multi-paste) cancel the pending
    /// timer but keep the <b>original</b> pre-session snapshot until the final paste.
    /// </summary>
    void ScheduleRestore(ClipboardSnapshot? snapshot, int? delayMs = null);

    /// <summary>Restores immediately (used by Quick-Capture, which has no paste consumer waiting).</summary>
    void RestoreNow(ClipboardSnapshot? snapshot);

    /// <summary>Cancels a pending delayed restore without performing it.</summary>
    void CancelPendingRestore();
}

/// <summary>
/// Win32-read / WinRT-write implementation. Reading goes through
/// <c>OpenClipboard</c> with a short retry loop (targets like Outlook hold the
/// clipboard lock briefly) and skips private OLE formats entirely; writing goes
/// through <c>DataPackage</c> with <c>IsAllowedInHistory = false</c> so restored
/// payloads never spam the <c>Win + V</c> history.
/// </summary>
public sealed class ClipboardSnapshotService : IClipboardSnapshotService
{
    /// <summary>Total payload cap; snapshots above it are skipped so huge bitmaps never spike memory.</summary>
    public const int MaxSnapshotBytes = 10 * 1024 * 1024;

    private const int OpenClipboardAttempts = 5;
    private const int OpenClipboardBackoffMs = 20;

    private static readonly uint HtmlFormat = NativeMethods.RegisterClipboardFormat("HTML Format");
    private static readonly uint RtfFormat = NativeMethods.RegisterClipboardFormat("Rich Text Format");
    private static readonly uint PngFormat = NativeMethods.RegisterClipboardFormat("PNG");

    private readonly SettingsStore _settings;
    private readonly DispatcherQueue? _dispatcher;

    private CancellationTokenSource? _pendingRestore;
    private ClipboardSnapshot? _pendingSnapshot;

    public ClipboardSnapshotService(SettingsStore settings)
    {
        _settings = settings;
        // Constructed on the UI thread by DI; restores are marshalled back onto it.
        _dispatcher = DispatcherQueue.GetForCurrentThread();
    }

    public bool IsEnabled => _settings.Load().ClipboardPreservationEnabled;

    public ClipboardSnapshot? Capture()
    {
        for (var attempt = 1; attempt <= OpenClipboardAttempts; attempt++)
        {
            if (NativeMethods.OpenClipboard(nint.Zero))
            {
                try
                {
                    return ReadSnapshot();
                }
                finally
                {
                    NativeMethods.CloseClipboard();
                }
            }

            Thread.Sleep(OpenClipboardBackoffMs);
        }

        return null; // clipboard locked by another process: preservation is best effort
    }

    public void ScheduleRestore(ClipboardSnapshot? snapshot, int? delayMs = null)
    {
        CancelTimer();
        if (snapshot is null)
        {
            return;
        }

        // Rapid multi-paste (pinned Picker): keep the original pre-session snapshot
        // and only reset the timer, so the burst restores once after the final paste.
        _pendingSnapshot ??= snapshot;
        var pending = _pendingSnapshot;
        var delay = delayMs ?? _settings.Load().ClipboardRestoreDelayMs;

        var cts = new CancellationTokenSource();
        _pendingRestore = cts;
        _ = Task.Delay(delay, cts.Token).ContinueWith(
            t =>
            {
                if (t.IsCanceled)
                {
                    return;
                }

                _pendingSnapshot = null;
                RestoreNow(pending);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public void RestoreNow(ClipboardSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        CancelPendingRestore();

        if (_dispatcher is not null)
        {
            _dispatcher.TryEnqueue(() => _ = WriteSnapshotAsync(snapshot));
        }
        else
        {
            _ = WriteSnapshotAsync(snapshot);
        }
    }

    public void CancelPendingRestore()
    {
        CancelTimer();
        _pendingSnapshot = null;
    }

    private void CancelTimer()
    {
        var cts = _pendingRestore;
        _pendingRestore = null;
        if (cts is null)
        {
            return;
        }

        cts.Cancel();
        cts.Dispose();
    }

    // ------------------------------------------------------------------
    // Win32 snapshot reading
    // ------------------------------------------------------------------

    private static ClipboardSnapshot? ReadSnapshot()
    {
        var total = 0;
        var text = ReadUnicodeText(NativeMethods.CF_UNICODETEXT, ref total);
        // Win32 CF_HTML is UTF-8 and CF_RTF is 7-bit ASCII/single-byte, not UTF-16.
        var html = HtmlFormat != 0 ? ReadUtf8Text(HtmlFormat, ref total) : null;
        var rtf = RtfFormat != 0 ? ReadUtf8Text(RtfFormat, ref total) : null;
        var (image, isPng) = ReadImage(ref total);
        var fileDrop = ReadFileDrop(ref total);

        if (total > MaxSnapshotBytes)
        {
            return null; // oversized clipboard payload: skip preservation entirely
        }

        if (text is null && html is null && rtf is null && image is null && fileDrop is null)
        {
            return null;
        }

        return new ClipboardSnapshot(text, html, rtf, image, isPng, fileDrop);
    }

    private static string? ReadUnicodeText(uint format, ref int total)
    {
        var handle = NativeMethods.GetClipboardData(format);
        if (handle == nint.Zero)
        {
            return null;
        }

        total += (int)(nuint)NativeMethods.GlobalSize(handle);
        var pointer = NativeMethods.GlobalLock(handle);
        try
        {
            return pointer == nint.Zero ? null : Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    private static string? ReadUtf8Text(uint format, ref int total)
    {
        var bytes = ReadBytes(format, ref total);
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        var length = Array.IndexOf(bytes, (byte)0);
        if (length < 0)
        {
            length = bytes.Length;
        }

        return length == 0 ? null : Encoding.UTF8.GetString(bytes, 0, length);
    }

    private static (byte[]? Bytes, bool IsPng) ReadImage(ref int total)
    {
        var png = PngFormat != 0 ? ReadBytes(PngFormat, ref total) : null;
        if (png is not null)
        {
            return (png, true);
        }

        return (ReadBytes(NativeMethods.CF_DIB, ref total), false);
    }

    private static byte[]? ReadBytes(uint format, ref int total)
    {
        var handle = NativeMethods.GetClipboardData(format);
        if (handle == nint.Zero)
        {
            return null;
        }

        var size = (int)(nuint)NativeMethods.GlobalSize(handle);
        total += size;
        var pointer = NativeMethods.GlobalLock(handle);
        try
        {
            if (pointer == nint.Zero || size <= 0)
            {
                return null;
            }

            var bytes = new byte[size];
            Marshal.Copy(pointer, bytes, 0, size);
            return bytes;
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    private static IReadOnlyList<string>? ReadFileDrop(ref int total)
    {
        var handle = NativeMethods.GetClipboardData(NativeMethods.CF_HDROP);
        if (handle == nint.Zero)
        {
            return null;
        }

        total += (int)(nuint)NativeMethods.GlobalSize(handle);
        var pointer = NativeMethods.GlobalLock(handle);
        try
        {
            if (pointer == nint.Zero)
            {
                return null;
            }

            // DROPFILES: DWORD pFiles (offset to list), POINT pt, BOOL fNC, BOOL fWide.
            var listOffset = Marshal.ReadInt32(pointer, 0);
            var wide = Marshal.ReadInt32(pointer, 16) != 0;
            var cursor = pointer + listOffset;
            var paths = new List<string>();

            while (true)
            {
                var path = wide ? Marshal.PtrToStringUni(cursor) : Marshal.PtrToStringAnsi(cursor);
                if (string.IsNullOrEmpty(path))
                {
                    break; // double-null terminator
                }

                paths.Add(path);
                cursor += (path.Length + 1) * (wide ? 2 : 1);
            }

            return paths.Count > 0 ? paths : null;
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    // ------------------------------------------------------------------
    // WinRT restore
    // ------------------------------------------------------------------

    private static async Task WriteSnapshotAsync(ClipboardSnapshot snapshot)
    {
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            if (snapshot.Text is not null)
            {
                package.SetText(snapshot.Text);
            }

            if (snapshot.Html is not null)
            {
                package.SetHtmlFormat(snapshot.Html);
            }

            if (snapshot.Rtf is not null)
            {
                package.SetData("Rich Text Format", snapshot.Rtf);
            }

            if (snapshot.ImageBytes is not null && TryCreateBitmapReference(snapshot.ImageBytes, snapshot.ImageIsPng, out var bitmap))
            {
                package.SetBitmap(bitmap!);
            }

            if (snapshot.FileDrop is { Count: > 0 })
            {
                var items = await ResolveStorageItemsAsync(snapshot.FileDrop).ConfigureAwait(false);
                if (items.Count > 0)
                {
                    package.SetStorageItems(items);
                }
            }

            Clipboard.SetContentWithOptions(
                package,
                new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
            Clipboard.Flush();
        }
        catch
        {
            // Restoration is best effort: a locked or poisoned clipboard must never crash the shell.
        }
    }

    /// <summary>Resolves snapshot file paths to storage items, silently skipping vanished ones.</summary>
    private static async Task<List<IStorageItem>> ResolveStorageItemsAsync(IReadOnlyList<string> paths)
    {
        var items = new List<IStorageItem>();
        foreach (var path in paths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    items.Add(await StorageFolder.GetFolderFromPathAsync(path));
                }
                else if (File.Exists(path))
                {
                    items.Add(await StorageFile.GetFileFromPathAsync(path));
                }
            }
            catch
            {
                // Vanished or inaccessible path: restore the remaining drops.
            }
        }

        return items;
    }

    private static bool TryCreateBitmapReference(byte[] imageBytes, bool isPng, out RandomAccessStreamReference? bitmap)
    {
        bitmap = null;
        var bytes = isPng ? imageBytes : DibToBmp(imageBytes);
        if (bytes is null)
        {
            return false;
        }

        var stream = new InMemoryRandomAccessStream();
        using (var writer = stream.AsStreamForWrite())
        {
            writer.Write(bytes, 0, bytes.Length);
            writer.Flush();
        }

        stream.Seek(0);
        bitmap = RandomAccessStreamReference.CreateFromStream(stream);
        return true;
    }

    /// <summary>
    /// Prepends the 14-byte BMP file header to raw CF_DIB bytes so the Windows
    /// imaging codecs can decode the screenshot as a bitmap.
    /// </summary>
    private static byte[]? DibToBmp(byte[] dib)
    {
        if (dib.Length < 40)
        {
            return null;
        }

        var headerSize = BitConverter.ToInt32(dib, 0); // biSize
        var bitCount = BitConverter.ToUInt16(dib, 14); // biBitCount
        var clrUsed = BitConverter.ToInt32(dib, 32);   // biClrUsed
        var paletteBytes = clrUsed > 0 ? clrUsed * 4 : bitCount <= 8 ? 1 << bitCount << 2 : 0;

        var header = new byte[14];
        header[0] = (byte)'B';
        header[1] = (byte)'M';
        BitConverter.GetBytes(14 + dib.Length).CopyTo(header, 2);          // bfSize
        BitConverter.GetBytes(14 + headerSize + paletteBytes).CopyTo(header, 10); // bfOffBits

        var bmp = new byte[header.Length + dib.Length];
        header.CopyTo(bmp, 0);
        dib.CopyTo(bmp, header.Length);
        return bmp;
    }
}
