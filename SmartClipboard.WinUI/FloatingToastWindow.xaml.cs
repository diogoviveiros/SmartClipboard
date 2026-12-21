using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using SmartClipboard.WinUI.Services;
using WinUIEx;

namespace SmartClipboard.WinUI;

/// <summary>
/// Borderless Acrylic toast anchored to the bottom-right of the active monitor.
/// Applies <c>WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW</c> before the window
/// is shown so it renders above the work area without ever stealing keyboard focus
/// (works under elevation and Focus Assist, unlike AppNotificationManager toasts).
/// Auto-dismisses after ~4 s, pausing the countdown while the pointer hovers over it.
/// </summary>
public sealed partial class FloatingToastWindow : WindowEx
{
    private const int AutoDismissMs = 4000;
    private const double LogicalWidth = 360;
    private const double LogicalMargin = 16;

    private readonly DispatcherTimer _dismissTimer;
    private TimeSpan _remaining = TimeSpan.FromMilliseconds(AutoDismissMs);
    private DateTime _dismissResumedAt;

    public FloatingToastWindow(string title, string message, IReadOnlyList<ToastAction> actions)
    {
        InitializeComponent();

        Title = "SmartClipboard";
        TitleText.Text = title;
        MessageText.Text = message;
        MessageText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;

        SystemBackdrop = new DesktopAcrylicBackdrop();
        IsTitleBarVisible = false;
        IsMinimizable = false;
        IsMaximizable = false;
        IsResizable = false;
        IsShownInSwitchers = false;

        foreach (var action in actions)
        {
            var button = new Button
            {
                Content = action.Label,
                MinHeight = 32,
            };
            button.Click += (_, _) =>
            {
                action.Invoke();
                Close();
            };
            ActionPanel.Children.Add(button);
        }

        if (actions.Count > 0)
        {
            ActionPanel.Visibility = Visibility.Visible;
        }

        _dismissTimer = new DispatcherTimer();
        _dismissTimer.Tick += (_, _) => Close();

        // The HWND exists as soon as the Window is constructed, so the non-activating
        // styles must be applied here: applying them after Show() (e.g. in Activated)
        // lets WinUI briefly activate the window and steal focus from the user's app.
        ApplyExtendedStyles();
        SizeAndPositionOnActiveMonitor();

        StartOrResumeDismiss();
    }

    private void ApplyExtendedStyles()
    {
        var hwnd = this.GetWindowHandle();
        var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        // SetWindowLongPtr alone does not apply the WS_EX_TOPMOST z-order; the
        // frame change must go through SetWindowPos (without activating).
        NativeMethods.SetWindowPos(
            hwnd,
            NativeMethods.HWND_TOPMOST,
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
    }

    private void SizeAndPositionOnActiveMonitor()
    {
        // Anchor to the monitor holding the user's foreground app (never our own window,
        // since WS_EX_NOACTIVATE means we are never foreground).
        var foreground = NativeMethods.GetForegroundWindow();
        var monitor = NativeMethods.MonitorFromWindow(foreground, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return;
        }

        var dpi = NativeMethods.GetDpiForWindow(this.GetWindowHandle());
        var scale = dpi == 0 ? 1.0 : dpi / 96.0;
        var width = (int)(LogicalWidth * scale);
        var margin = (int)(LogicalMargin * scale);

        // WinUI windows do not auto-size to their content, so measure the toast at its
        // final width (wrapped text included) to get the real height before the first frame.
        Root.Measure(new Windows.Foundation.Size(LogicalWidth, double.PositiveInfinity));
        var height = Math.Max(1, (int)Math.Ceiling(Root.DesiredSize.Height * scale));
        AppWindow.Resize(new SizeInt32(width, height));

        var x = info.rcWork.Right - width - margin;
        var y = info.rcWork.Bottom - height - margin;
        AppWindow.Move(new PointInt32(x, y));
    }

    private void StartOrResumeDismiss()
    {
        _dismissTimer.Interval = _remaining;
        _dismissTimer.Start();
        _dismissResumedAt = DateTime.UtcNow;
    }

    private void PauseDismiss()
    {
        if (!_dismissTimer.IsEnabled)
        {
            return;
        }

        _dismissTimer.Stop();
        _remaining -= DateTime.UtcNow - _dismissResumedAt;
        if (_remaining < TimeSpan.Zero)
        {
            _remaining = TimeSpan.Zero;
        }
    }

    private void OnRootPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) =>
        PauseDismiss();

    private void OnRootPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) =>
        StartOrResumeDismiss();
}
