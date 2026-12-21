using System.Runtime.InteropServices;
using System.Text;
using SmartClipboard.Core;
using SmartClipboard.Core.Variables;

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

    private CancellationTokenSource? _pendingRestore;
    private ClipboardSnapshot? _pendingSnapshot;

    public ClipboardSnapshotService(SettingsStore settings)
    {
        _settings = settings;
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
        Win32ClipboardWriter.WriteSnapshot(snapshot);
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

    // Win32 clipboard writes live in Win32ClipboardWriter so both foreground and
    // background restores succeed without WinRT's foreground-window restriction.
}

/// <summary>
/// Supplies live plain-text clipboard contents to <see cref="SystemMacroResolver"/>
/// so <c>{{@clipboard}}</c> expands to the user's current clipboard text.
/// </summary>
public sealed class SnapshotClipboardTextProvider(IClipboardSnapshotService snapshots) : IClipboardTextProvider
{
    public string GetPlainText() => snapshots.Capture()?.Text ?? string.Empty;
}

/// <summary>
/// Win32 <c>OpenClipboard</c> / <c>SetClipboardData</c> writer with retry and
/// Windows Clipboard History / Cloud exclusion markers. Unlike WinRT
/// <c>Clipboard.SetContentWithOptions</c>, this succeeds reliably even after the
/// Picker window has hidden or from a delayed background restore timer.
/// </summary>
internal static class Win32ClipboardWriter
{
    private const int OpenClipboardAttempts = 10;
    private const int OpenClipboardBackoffMs = 15;

    private static readonly uint HtmlFormat = NativeMethods.RegisterClipboardFormat("HTML Format");
    private static readonly uint RtfFormat = NativeMethods.RegisterClipboardFormat("Rich Text Format");
    private static readonly uint PngFormat = NativeMethods.RegisterClipboardFormat("PNG");
    private static readonly uint ExcludeMonitorFormat =
        NativeMethods.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint CanIncludeInHistoryFormat =
        NativeMethods.RegisterClipboardFormat("CanIncludeInClipboardHistory");
    private static readonly uint CanUploadToCloudFormat =
        NativeMethods.RegisterClipboardFormat("CanUploadToCloudClipboard");

    public static bool WriteTemplate(string? cfHtml, string plainText) =>
        TryWithClipboard(() =>
        {
            var wrote = false;
            if (!string.IsNullOrEmpty(cfHtml) && HtmlFormat != 0)
            {
                wrote |= SetBytes(HtmlFormat, Encoding.UTF8.GetBytes(cfHtml + "\0"));
            }

            wrote |= SetBytes(NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes((plainText ?? string.Empty) + "\0"));
            return wrote;
        });

    public static bool WriteSnapshot(ClipboardSnapshot snapshot) =>
        TryWithClipboard(() =>
        {
            var wrote = false;
            if (snapshot.Text is not null)
            {
                wrote |= SetBytes(NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes(snapshot.Text + "\0"));
            }

            if (snapshot.Html is not null && HtmlFormat != 0)
            {
                wrote |= SetBytes(HtmlFormat, Encoding.UTF8.GetBytes(snapshot.Html + "\0"));
            }

            if (snapshot.Rtf is not null && RtfFormat != 0)
            {
                wrote |= SetBytes(RtfFormat, Encoding.UTF8.GetBytes(snapshot.Rtf + "\0"));
            }

            if (snapshot.ImageBytes is { Length: > 0 })
            {
                var format = snapshot.ImageIsPng ? PngFormat : NativeMethods.CF_DIB;
                if (format != 0)
                {
                    wrote |= SetBytes(format, snapshot.ImageBytes);
                }
            }

            if (snapshot.FileDrop is { Count: > 0 })
            {
                wrote |= SetBytes(NativeMethods.CF_HDROP, BuildDropFiles(snapshot.FileDrop));
            }

            WriteHistoryExclusionMarkers();
            return wrote;
        });

    private static bool TryWithClipboard(Func<bool> write)
    {
        for (var attempt = 1; attempt <= OpenClipboardAttempts; attempt++)
        {
            if (NativeMethods.OpenClipboard(nint.Zero))
            {
                try
                {
                    if (!NativeMethods.EmptyClipboard())
                    {
                        return false;
                    }

                    return write();
                }
                finally
                {
                    NativeMethods.CloseClipboard();
                }
            }

            Thread.Sleep(OpenClipboardBackoffMs);
        }

        return false;
    }

    private static void WriteHistoryExclusionMarkers()
    {
        var zeroDword = new byte[4];
        if (ExcludeMonitorFormat != 0)
        {
            SetBytes(ExcludeMonitorFormat, zeroDword);
        }

        if (CanIncludeInHistoryFormat != 0)
        {
            SetBytes(CanIncludeInHistoryFormat, zeroDword);
        }

        if (CanUploadToCloudFormat != 0)
        {
            SetBytes(CanUploadToCloudFormat, zeroDword);
        }
    }

    private static bool SetBytes(uint format, byte[] bytes)
    {
        var hMem = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, (UIntPtr)bytes.Length);
        if (hMem == nint.Zero)
        {
            return false;
        }

        var ptr = NativeMethods.GlobalLock(hMem);
        if (ptr == nint.Zero)
        {
            NativeMethods.GlobalFree(hMem);
            return false;
        }

        try
        {
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
        }
        finally
        {
            NativeMethods.GlobalUnlock(hMem);
        }

        if (NativeMethods.SetClipboardData(format, hMem) == nint.Zero)
        {
            NativeMethods.GlobalFree(hMem);
            return false;
        }

        // Windows owns hMem once SetClipboardData succeeds.
        return true;
    }

    private static byte[] BuildDropFiles(IReadOnlyList<string> paths)
    {
        // DROPFILES header (20 bytes): pFiles=20, pt=(0,0), fNC=0, fWide=1.
        var pathBytes = Encoding.Unicode.GetBytes(string.Join("\0", paths) + "\0\0");
        var buffer = new byte[20 + pathBytes.Length];
        BitConverter.GetBytes(20).CopyTo(buffer, 0);
        BitConverter.GetBytes(1).CopyTo(buffer, 16);
        pathBytes.CopyTo(buffer, 20);
        return buffer;
    }
}
