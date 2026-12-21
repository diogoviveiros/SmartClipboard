using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SmartClipboard.Core;
using SmartClipboard.Core.Templates;
using SmartClipboard.Core.Variables;
using SmartClipboard.WinUI.Services;
using Windows.Graphics;
using WinUIEx;

namespace SmartClipboard.WinUI;

/// <summary>Services + window handle passed to every page inside the Picker frame.</summary>
public sealed record PickerPageContext(IServiceProvider Services, TemplatePickerWindow Window);

/// <summary>Navigation payload for the Fill Variables View.</summary>
public sealed record FillVariablesNavArg(TemplateRecord Record, bool ForcePlainText);

/// <summary>
/// Pre-warmed, reusable frameless Acrylic Template Picker (ADR-0002): created once
/// at startup, then shown/hidden per hotkey invoke so warm show-to-focus stays well
/// under 150 ms. Positions near the caret (or cursor) of the invoking app, clamps
/// to its monitor, and — while unpinned — dismisses on Escape, outside click, or
/// paste. While pinned it stays open and remembers its dragged position.
/// </summary>
public sealed partial class TemplatePickerWindow : WindowEx
{
    private const int LogicalWidth = 380;
    private const int LogicalHeight = 560;

    private static TemplatePickerWindow? _current;

    private readonly IServiceProvider _services;
    private readonly CaretPositioningService _caret;
    private readonly AppSettings _settings;

    private bool _isVisible;
    private bool _isFlyoutPinned;
    private PointInt32? _lastPinnedPosition;
    private bool _dragging;
    private NativeMethods.POINT _dragCursorOffset;

    /// <summary>Foreground app captured at invoke time; the paste target.</summary>
    public nint TargetHwnd { get; private set; }

    /// <summary>Raised on every show so the list page refreshes and focuses search.</summary>
    public event Action? ListShown;

    public bool IsFlyoutPinned
    {
        get => _isFlyoutPinned;
        set
        {
            _isFlyoutPinned = value;
            if (!value)
            {
                // Dragged position memory lasts only while pinned.
                _lastPinnedPosition = null;
            }
        }
    }

    public IServiceProvider Services => _services;

    /// <summary>Creates the window hidden at startup so the first invoke is warm.</summary>
    public static void PreWarm(IServiceProvider services)
    {
        if (_current is not null)
        {
            return;
        }

        _current = new TemplatePickerWindow(services);
        _current.AppWindow.Move(new PointInt32(-32000, -32000));
        _current.Activate(); // boot the XAML pipeline off-screen
        _current.AppWindow.Hide();
    }

    /// <summary>Hotkey/tray entry point: hides a visible Picker, otherwise invokes it.</summary>
    public static void Toggle(IServiceProvider services)
    {
        PreWarm(services);
        var window = _current!;
        if (window._isVisible)
        {
            window.HidePicker();
        }
        else
        {
            window.Invoke();
        }
    }

    public static void CloseIfOpen()
    {
        _current?.Close();
        _current = null;
    }

    private TemplatePickerWindow(IServiceProvider services)
    {
        InitializeComponent();
        _services = services;
        _caret = services.GetRequiredService<CaretPositioningService>();
        _settings = services.GetRequiredService<SettingsStore>().Load();

        Title = "Template Picker";
        SystemBackdrop = new DesktopAcrylicBackdrop();
        IsTitleBarVisible = false;
        IsResizable = false;
        IsMinimizable = false;
        IsMaximizable = false;
        IsAlwaysOnTop = true;
        IsShownInSwitchers = false;

        Closed += (_, _) =>
        {
            if (ReferenceEquals(_current, this))
            {
                _current = null;
            }
        };
        Activated += OnActivated;
        Root.PreviewKeyDown += OnRootPreviewKeyDown;

        PickerFrame.Navigate(typeof(PickerListPage), new PickerPageContext(services, this));
    }

    /// <summary>Caret-anchored show: capture target app, position, show, focus search.</summary>
    public void Invoke()
    {
        var scale = DpiScale();
        var size = new SizeInt32((int)(LogicalWidth * scale), (int)(LogicalHeight * scale));
        var placement = _caret.Place(
            _settings.PickerAnchorMode,
            size,
            _isFlyoutPinned ? _lastPinnedPosition : null);
        var selfHwnd = this.GetWindowHandle();
        if (placement.TargetHwnd != nint.Zero && placement.TargetHwnd != selfHwnd)
        {
            TargetHwnd = placement.TargetHwnd;
        }

        AppWindow.Resize(size);
        AppWindow.Move(placement.Position);
        AppWindow.Show();
        Activate();
        _isVisible = true;

        ListShown?.Invoke();
        DispatcherQueue.TryEnqueue(FocusSearch);
    }

    public void HidePicker()
    {
        if (!_isVisible)
        {
            return;
        }

        _isVisible = false;
        AppWindow.Hide();
    }

    public void FocusSearch() => (PickerFrame.Content as PickerListPage)?.FocusSearch();

    public void ShowFillVariables(TemplateRecord record, bool forcePlainText) =>
        PickerFrame.Navigate(
            typeof(FillVariablesPage),
            new PairNavArg(new PickerPageContext(_services, this), new FillVariablesNavArg(record, forcePlainText)));

    public void ShowList()
    {
        if (PickerFrame.CanGoBack)
        {
            PickerFrame.GoBack();
        }
    }

    /// <summary>
    /// Pastes a resolved template: unpinned Pickers dismiss first so focus returns
    /// cleanly to the target app; pinned Pickers stay open for rapid multi-pasting.
    /// </summary>
    public async void PasteResolvedAsync(TemplateRecord record, SubstitutionResult resolved, bool forcePlainText)
    {
        try
        {
            var targetHwnd = TargetHwnd;
            // Transfer foreground focus to the target while the Picker still holds
            // foreground permission, then hide the Picker (if unpinned) before pasting.
            if (targetHwnd != nint.Zero)
            {
                NativeMethods.SetForegroundWindow(targetHwnd);
            }

            if (!IsFlyoutPinned)
            {
                HidePicker();
                ShowList();
            }

            var executor = _services.GetRequiredService<IPasteExecutor>();
            await executor.PasteAsync(targetHwnd, record, resolved, forcePlainText);
        }
        catch (Exception ex)
        {
            try
            {
                var logPath = Path.Combine(Path.GetTempPath(), "smartclipboard-startup.log");
                File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] PASTE ERROR: {ex}{Environment.NewLine}");
            }
            catch
            {
            }
        }
    }

    /// <summary>Delete confirmation toast with a working Undo (floating-toasts spec).</summary>
    public void ShowDeleteUndoToast(string title, Action undo) =>
        _services.GetRequiredService<FloatingToastService>().Show(
            "Template deleted",
            $"\"{title}\" was deleted.",
            new ToastAction("Undo", undo));

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        // Unpinned dismiss on click-outside: losing activation means the user
        // clicked (or Alt-Tabbed) into another app.
        if (args.WindowActivationState == WindowActivationState.Deactivated
            && _isVisible
            && !_isFlyoutPinned)
        {
            HidePicker();
        }
    }

    private void OnRootPreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape)
        {
            return;
        }

        // Esc inside Fill Variables goes back to the list; Esc on the list hides.
        if (PickerFrame.CanGoBack)
        {
            PickerFrame.GoBack();
        }
        else if (!_isFlyoutPinned)
        {
            HidePicker();
        }

        e.Handled = true;
    }

    // ------------------------------------------------------------------
    // Drag pill
    // ------------------------------------------------------------------

    private void OnDragPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _dragging = true;
        NativeMethods.GetCursorPos(out var cursor);
        var position = AppWindow.Position;
        _dragCursorOffset = new NativeMethods.POINT
        {
            X = cursor.X - position.X,
            Y = cursor.Y - position.Y,
        };
        (sender as UIElement)?.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnDragMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_dragging || !NativeMethods.GetCursorPos(out var cursor))
        {
            return;
        }

        var next = new PointInt32(cursor.X - _dragCursorOffset.X, cursor.Y - _dragCursorOffset.Y);
        AppWindow.Move(next);
        if (_isFlyoutPinned)
        {
            _lastPinnedPosition = next;
        }

        e.Handled = true;
    }

    private void OnDragReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _dragging = false;
        (sender as UIElement)?.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private double DpiScale()
    {
        var dpi = NativeMethods.GetDpiForWindow(this.GetWindowHandle());
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }

    /// <summary>Two-object navigation payload (page context + fill arguments).</summary>
    internal sealed record PairNavArg(PickerPageContext Context, FillVariablesNavArg Fill);
}
