using System.Runtime.InteropServices;

namespace SmartClipboard.WinUI.Services;

/// <summary>
/// Deterministic input automation: synthetic <c>Ctrl + C</c> / <c>Ctrl + V</c>
/// injection, clipboard change detection, and foreground focus restore. Replaces
/// the legacy <c>InputManager</c>'s blind <c>Thread.Sleep(500)</c> waits.
/// </summary>
public interface IWin32InputService
{
    /// <summary>Monotonic counter bumped by Windows whenever any process writes the clipboard.</summary>
    uint GetClipboardSequenceNumber();

    /// <summary>
    /// Polls <c>GetAsyncKeyState</c> until no Win/Alt/Ctrl/Shift key is physically
    /// held (up to <paramref name="timeoutMs"/>), then force-releases any that are
    /// still stuck so the target app never sees <c>Win + Alt + Ctrl + C</c> chords.
    /// </summary>
    Task WaitForModifiersReleasedAsync(int timeoutMs = 500, CancellationToken cancellationToken = default);

    /// <summary>Waits for modifier release, then injects <c>Ctrl + C</c>.</summary>
    Task SendCopyAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>SetForegroundWindow(target)</c> and polls <c>GetForegroundWindow</c> for
    /// up to <paramref name="settleTimeoutMs"/>; returns whether focus settled.
    /// </summary>
    Task<bool> RestoreFocusAsync(nint targetHwnd, int settleTimeoutMs = 100, CancellationToken cancellationToken = default);

    /// <summary>Restores focus to <paramref name="targetHwnd"/>, waits for modifier release, then injects <c>Ctrl + V</c>.</summary>
    Task SendPasteAsync(nint targetHwnd, CancellationToken cancellationToken = default);
}

/// <summary>
/// Win32 implementation using <c>SendInput</c> with virtual keys + scan codes.
/// Because SmartClipboard runs elevated (ADR-0001), injection also reaches
/// Administrator windows.
/// </summary>
public sealed class Win32InputService : IWin32InputService
{
    private static readonly int[] ModifierVirtualKeys =
    {
        NativeMethods.VK_LWIN,
        NativeMethods.VK_RWIN,
        NativeMethods.VK_MENU,
        NativeMethods.VK_CONTROL,
        NativeMethods.VK_SHIFT,
    };

    public uint GetClipboardSequenceNumber() => NativeMethods.GetClipboardSequenceNumber();

    public async Task WaitForModifiersReleasedAsync(int timeoutMs = 500, CancellationToken cancellationToken = default)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (ModifiersReleased())
            {
                return;
            }

            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }

        // Timed out with keys still reported down: inject key-ups so a stuck
        // physical (or logically latched) modifier never rides along with the chord.
        foreach (var vk in ModifierVirtualKeys)
        {
            if (IsDown(vk))
            {
                SendSingleKey(vk, up: true);
            }
        }
    }

    public async Task SendCopyAsync(CancellationToken cancellationToken = default)
    {
        await WaitForModifiersReleasedAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        SendCtrlChord(NativeMethods.VK_C);
    }

    public async Task SendPasteAsync(nint targetHwnd, CancellationToken cancellationToken = default)
    {
        await RestoreFocusAsync(targetHwnd, settleTimeoutMs: 200, cancellationToken: cancellationToken).ConfigureAwait(false);
        await WaitForModifiersReleasedAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        // Brief pause after foreground switches so Electron/Office/WinUI targets
        // finish routing focus back to their inner edit control before Ctrl + V.
        await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        SendCtrlChord(NativeMethods.VK_V);
    }

    public async Task<bool> RestoreFocusAsync(nint targetHwnd, int settleTimeoutMs = 100, CancellationToken cancellationToken = default)
    {
        if (targetHwnd == nint.Zero)
        {
            return false;
        }

        NativeMethods.SetForegroundWindow(targetHwnd);

        var deadline = Environment.TickCount64 + settleTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (NativeMethods.GetForegroundWindow() == targetHwnd)
            {
                return true;
            }

            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }

        return NativeMethods.GetForegroundWindow() == targetHwnd;
    }

    private static bool ModifiersReleased() => !ModifierVirtualKeys.Any(IsDown);

    private static bool IsDown(int vk) => (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>Ctrl down → key down → key up → Ctrl up as one atomic <c>SendInput</c> batch.</summary>
    private static void SendCtrlChord(int keyVk)
    {
        var inputs = new[]
        {
            CreateKeyInput(NativeMethods.VK_CONTROL, down: true),
            CreateKeyInput(keyVk, down: true),
            CreateKeyInput(keyVk, down: false),
            CreateKeyInput(NativeMethods.VK_CONTROL, down: false),
        };

        NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private static void SendSingleKey(int vk, bool up)
    {
        var inputs = new[] { CreateKeyInput(vk, down: !up) };
        NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private static NativeMethods.INPUT CreateKeyInput(int vk, bool down) => new()
    {
        type = NativeMethods.INPUT_KEYBOARD,
        U = new NativeMethods.INPUTUNION
        {
            ki = new NativeMethods.KEYBDINPUT
            {
                wVk = (ushort)vk,
                // Virtual key + explicit scan code: apps that read raw scan codes
                // (terminals, games, remote sessions) recognize the keystroke too.
                wScan = (ushort)NativeMethods.MapVirtualKey((uint)vk, NativeMethods.MAPVK_VK_TO_VSC),
                dwFlags = down ? 0u : NativeMethods.KEYEVENTF_KEYUP,
            },
        },
    };
}
