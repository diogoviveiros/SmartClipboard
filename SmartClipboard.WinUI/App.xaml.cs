using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartClipboard.Core;
using SmartClipboard.Core.Html;
using SmartClipboard.Core.Storage;
using SmartClipboard.Core.Templates;
using SmartClipboard.Core.Variables;
using SmartClipboard.WinUI.Services;

namespace SmartClipboard.WinUI;

/// <summary>
/// Unpackaged, elevated application shell: single-instance guard, DI container,
/// system tray lifecycle, global hotkey registration, and startup conflict reporting.
/// Starts minimized to the tray with no taskbar window.
/// </summary>
public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    private SingleInstanceGuard? _instanceGuard;
    private TaskbarIcon? _trayIcon;
    private System.Drawing.Icon? _trayIconGraphic;
    private GlobalHotkeyService? _hotkeys;
    private FloatingToastService? _toasts;
    private AppSettings _settings = AppSettings.Default;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            var logPath = Path.Combine(Path.GetTempPath(), "smartclipboard-startup.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] UNHANDLED: {e.Message}{Environment.NewLine}{e.Exception}{Environment.NewLine}");
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var logPath = Path.Combine(Path.GetTempPath(), "smartclipboard-startup.log");
        void Log(string msg) => File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}");

        try
        {
            Log("OnLaunched start");
            // No window is created here: SmartClipboard lives in the system tray.
            _instanceGuard = new SingleInstanceGuard();
            if (!_instanceGuard.IsFirstInstance)
            {
                Log("Second instance, redirecting");
                _instanceGuard.RedirectLaunchToRunningInstance();
                Exit();
                return;
            }

            Services = ConfigureServices();
            Log("Initializing repository...");
            await Services.GetRequiredService<ITemplateRepository>().InitializeAsync();
            Log("Loading settings...");
            _settings = Services.GetRequiredService<SettingsStore>().Load();
            _hotkeys = Services.GetRequiredService<GlobalHotkeyService>();
            _toasts = Services.GetRequiredService<FloatingToastService>();
            _hotkeys.HotkeyPressed += OnHotkeyPressed;

            Log("Initializing tray icon...");
            InitializeTrayIcon();
            Log("Tray icon initialized");
            _instanceGuard.OnActivationFromSecondInstance(TogglePicker);
            Log("Registering hotkeys...");
            RegisterStartupHotkeys();
            Log("Pre-warming picker...");
            TemplatePickerWindow.PreWarm(Services);
            Log("Startup complete");
        }
        catch (Exception ex)
        {
            Log($"ERROR: {ex}");
        }
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<ITemplateRepository, SqliteTemplateRepository>();
        services.AddSingleton<HtmlSanitizationService>();
        services.AddSingleton<StartupTaskService>();
        services.AddSingleton<GlobalHotkeyService>();
        services.AddSingleton<FloatingToastService>();
        services.AddSingleton<CaretPositioningService>();
        services.AddSingleton<IWin32InputService, Win32InputService>();
        services.AddSingleton<IClipboardSnapshotService, ClipboardSnapshotService>();
        services.AddSingleton<IClipboardTextProvider, SnapshotClipboardTextProvider>();
        services.AddSingleton(sp => new SystemMacroResolver(
            clipboardText: sp.GetRequiredService<IClipboardTextProvider>()));
        services.AddSingleton<QuickCaptureService>();
        services.AddSingleton<IPasteExecutor, AutoPasteService>();
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Registers both configured hotkeys. Conflicts never crash the shell: every
    /// non-conflicting hotkey still registers and a floating toast offers an
    /// Open Settings action to rebind (global-hotkeys spec).
    /// </summary>
    private void RegisterStartupHotkeys()
    {
        var invokeResult = _hotkeys!.Register(HotkeyAction.InvokePicker, _settings.InvokePickerHotkey);
        var captureResult = _hotkeys.Register(HotkeyAction.QuickCapture, _settings.QuickCaptureHotkey);

        foreach (var (result, binding) in new[]
                 {
                     (invokeResult, _settings.InvokePickerHotkey),
                     (captureResult, _settings.QuickCaptureHotkey),
                 })
        {
            if (result.Status == HotkeyRegistrationStatus.Conflict)
            {
                _toasts!.Show(
                    "Hotkey conflict",
                    $"\"{binding}\" is already in use by another application. Open Settings to choose another shortcut.",
                    new ToastAction("Open Settings", OpenSettings));
            }
        }
    }

    private void OnHotkeyPressed(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.InvokePicker:
                TogglePicker();
                break;
            case HotkeyAction.QuickCapture:
                _ = RunQuickCaptureAsync();
                break;
        }
    }

    private async Task RunQuickCaptureAsync()
    {
        try
        {
            await Services.GetRequiredService<QuickCaptureService>().CaptureAsync();
        }
        catch (Exception ex)
        {
            try
            {
                var logPath = Path.Combine(Path.GetTempPath(), "smartclipboard-startup.log");
                File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] QUICK_CAPTURE ERROR: {ex}{Environment.NewLine}");
            }
            catch
            {
            }

            _toasts?.Show("Quick capture failed", ex.Message);
        }
    }

    private void InitializeTrayIcon()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "tray-icon.ico");
        _trayIconGraphic = new System.Drawing.Icon(iconPath);

        _trayIcon = new TaskbarIcon
        {
            Icon = _trayIconGraphic,
            ToolTipText = "SmartClipboard",
            LeftClickCommand = new RelayCommand(TogglePicker),
        };

        var menu = new MenuFlyout();

        var newTemplateItem = new MenuFlyoutItem { Text = "New Template" };
        newTemplateItem.Click += (_, _) => TemplateEditorWindow.OpenNew(Services);

        var settingsItem = new MenuFlyoutItem { Text = "Settings" };
        settingsItem.Click += (_, _) => OpenSettings();

        var exitItem = new MenuFlyoutItem { Text = "Exit" };
        exitItem.Click += (_, _) => ExitApplication();

        menu.Items.Add(newTemplateItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(exitItem);
        _trayIcon.ContextFlyout = menu;
        _trayIcon.ForceCreate();
    }

    private void TogglePicker()
    {
        // Tray left-click, second-instance activation, and Win + Alt + V all route here.
        TemplatePickerWindow.Toggle(Services);
    }

    private void OpenSettings() => SettingsWindow.OpenOrCreate(Services);

    /// <summary>Exit releases every OS resource: hotkeys, tray icon, toasts, windows.</summary>
    private void ExitApplication()
    {
        _hotkeys?.Dispose();
        _toasts?.CloseCurrent();
        TemplatePickerWindow.CloseIfOpen();
        SettingsWindow.CloseIfOpen();
        TemplateEditorWindow.CloseIfOpen();
        _trayIcon?.Dispose();
        _trayIconGraphic?.Dispose();
        _instanceGuard?.Dispose();
        Exit();
    }
}
