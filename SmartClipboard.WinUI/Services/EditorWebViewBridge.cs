using System.IO;
using Microsoft.Web.WebView2.Core;
using Windows.System;

namespace SmartClipboard.WinUI.Services;

/// <summary>
/// Hardened WebView2 host for the bundled offline TipTap editor (ADR-0002).
/// Because the process runs elevated, the web content is treated as
/// untrusted: host objects are disabled, CORS is denied on the virtual host
/// mapping, and every navigation outside <c>editor.smartclipboard.local</c>
/// is cancelled (external links open via the shell only on explicit click).
/// </summary>
public sealed class EditorWebViewBridge
{
    public const string VirtualHost = "editor.smartclipboard.local";

    private readonly Microsoft.UI.Xaml.Controls.WebView2 _webView;

    /// <summary>Raised on the UI thread with each raw JSON message from the editor bundle.</summary>
    public event Action<string>? WebMessageReceived;

    /// <summary>Raised if the local editor page fails to load.</summary>
    public event Action<string>? NavigationFailed;

    public EditorWebViewBridge(Microsoft.UI.Xaml.Controls.WebView2 webView) => _webView = webView;

    /// <summary>Folder the EditorWeb build outputs into, next to the unpackaged exe.</summary>
    public static string AssetsFolder =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "Editor");

    public static string UserDataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SmartClipboard",
        "WebView2");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(UserDataFolder);

        // The CsWinRT projection has no CreationProperties and its environment
        // factory is parameterless, so the user data folder is pinned through
        // the documented WEBVIEW2_USER_DATA_FOLDER variable before the first
        // environment is created.
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", UserDataFolder);
        await _webView.EnsureCoreWebView2Async();

        var core = _webView.CoreWebView2;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;

        core.SetVirtualHostNameToFolderMapping(
            VirtualHost,
            AssetsFolder,
            CoreWebView2HostResourceAccessKind.DenyCors);

        core.NavigationStarting += OnNavigationStarting;
        core.NavigationCompleted += OnNavigationCompleted;
        core.NewWindowRequested += OnNewWindowRequested;
        // WebView2 raises every event on the thread that created the control.
        core.WebMessageReceived += (_, args) =>
        {
            var json = args.WebMessageAsJson;
            // The JS bundle calls window.chrome.webview.postMessage(JSON.stringify(...)),
            // so WebMessageAsJson arrives as a JSON-encoded string literal; unwrap it.
            if (json.Length >= 2 && json[0] == '"')
            {
                try
                {
                    json = args.TryGetWebMessageAsString();
                }
                catch (ArgumentException)
                {
                }
            }

            WebMessageReceived?.Invoke(json);
        };

        core.Navigate($"https://{VirtualHost}/index.html");
    }

    /// <summary>Host → WebView2 JSON protocol: loadDocument, execCommand, requestSnapshot, setTheme.</summary>
    public void Post(string json)
    {
        if (_webView.CoreWebView2 is { } core)
        {
            core.PostWebMessageAsJson(json);
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        // The bundle is fully offline: anything not served from the virtual
        // host (including redirects and target=_blank top-level navigations)
        // is cancelled outright.
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Host, VirtualHost, StringComparison.OrdinalIgnoreCase))
        {
            args.Cancel = true;
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!args.IsSuccess)
        {
            NavigationFailed?.Invoke($"WebView2 navigation failed ({args.WebErrorStatus}).");
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        // Ctrl+Click on a hyperlink: open externally through the shell, never
        // inside the editor webview.
        args.Handled = true;
        if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" or "mailto")
        {
            _ = Launcher.LaunchUriAsync(uri);
        }
    }
}
