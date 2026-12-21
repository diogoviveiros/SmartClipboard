using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;
using SmartClipboard.Core.Html;
using SmartClipboard.Core.Templates;
using SmartClipboard.WinUI.Services;
using SmartClipboard.WinUI.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.System;
using WinUIEx;

namespace SmartClipboard.WinUI;

/// <summary>
/// Single reusable Mica Template Editor (ADR-0002): custom title bar, metadata
/// bar, native CommandBar driving the offline TipTap WebView2 canvas, Plain
/// Text / Code and Edit HTML Source surfaces, and the Save/Copy/Cancel footer.
/// Closing or switching templates while dirty prompts Save / Discard / Cancel.
/// </summary>
public sealed partial class TemplateEditorWindow : WindowEx
{
    private static TemplateEditorWindow? _current;

    private readonly TemplateEditorViewModel _viewModel;
    private readonly EditorWebViewBridge _bridge;
    private readonly ObservableCollection<string> _tags = new();
    private bool _suppressUiSync;
    private bool _closeConfirmed;
    private bool _editorBootStarted;
    private string _chipOriginalName = "";

    /// <summary>Raised after any save so the Template Picker can refresh summaries.</summary>
    public static event Action<TemplateRecord>? TemplatesChanged;

    /// <summary>Notifies open Pickers that a template was created or updated outside the editor.</summary>
    public static void NotifyTemplatesChanged(TemplateRecord record) => TemplatesChanged?.Invoke(record);

    /// <summary>Opens the editor for a brand-new template (tray "New Template").</summary>
    public static void OpenNew(IServiceProvider services)
    {
        if (_current is not null)
        {
            _current.Activate();
            return;
        }

        _current = new TemplateEditorWindow(services);
        _current.Closed += (_, _) => _current = null;
        _current.Activate();
    }

    /// <summary>
    /// Opens the editor for an existing template. If a dirty editor is already
    /// open it comes to the foreground and prompts Save / Discard / Cancel
    /// before loading the other template.
    /// </summary>
    public static async Task EditTemplateAsync(IServiceProvider services, string templateId)
    {
        var repository = services.GetRequiredService<ITemplateRepository>();
        var record = await repository.GetByIdAsync(templateId);
        if (record is null)
        {
            return;
        }

        if (_current is not null)
        {
            _current.Activate();
            if (_current._viewModel.HasUnsavedChanges)
            {
                var choice = await _current.ShowUnsavedDialogAsync();
                if (choice == ContentDialogResult.Primary)
                {
                    await _current._viewModel.SaveAsync();
                }
                else if (choice != ContentDialogResult.Secondary)
                {
                    return; // Cancel keeps Template A loaded and dirty.
                }
            }

            _current.LoadRecord(record);
            return;
        }

        _current = new TemplateEditorWindow(services, record);
        _current.Closed += (_, _) => _current = null;
        _current.Activate();
    }

    public static void CloseIfOpen() => _current?.Close();

    public TemplateEditorWindow(IServiceProvider services, TemplateRecord? record = null)
    {
        var sw = Stopwatch.StartNew();
        InitializeComponent();
        var xamlMs = sw.ElapsedMilliseconds;

        var repository = services.GetRequiredService<ITemplateRepository>();
        var sanitizer = services.GetRequiredService<HtmlSanitizationService>();
        _viewModel = new TemplateEditorViewModel(repository, sanitizer);
        _bridge = new EditorWebViewBridge(EditorWebView);

        Title = "Template Editor";
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.Resize(new SizeInt32(1100, 780));

        PopulateFontLists();
        WireMetadataBar();
        WireToolbar();
        WireFooter();
        WireViewModel();

        RootGrid.ActualThemeChanged += (_, _) => ReportTheme();
        AppWindow.Closing += OnAppWindowClosing;
        ReportTheme();

        if (record is not null)
        {
            LoadRecord(record);
        }
        else
        {
            _suppressUiSync = true;
            _viewModel.StartNewTemplate();
            SyncAllFromViewModel();
            _suppressUiSync = false;
        }

        // Defer WebView2 initialization until after the window is activated and
        // its first frame has painted so clicking "+ New Template" feels instant.
        RootGrid.Loaded += (_, _) =>
        {
            if (_editorBootStarted)
            {
                return;
            }

            _editorBootStarted = true;
            LogTiming($"Editor Loaded at +{sw.ElapsedMilliseconds}ms");
            DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => _ = InitializeEditorAsync(sw));
        };

        LogTiming($"Editor ctor done: InitializeComponent={xamlMs}ms, total={sw.ElapsedMilliseconds}ms");
    }

    private async Task InitializeEditorAsync(Stopwatch sw)
    {
        try
        {
            await _bridge.InitializeAsync();
            LogTiming($"Editor WebView2 initialized + navigated at +{sw.ElapsedMilliseconds}ms");
        }
        catch (Exception ex)
        {
            BootRing.IsActive = false;
            BootRing.Visibility = Visibility.Collapsed;
            LogTiming($"Editor WebView2 init FAILED at +{sw.ElapsedMilliseconds}ms: {ex}");
            ShowBanner($"The rich-text editor failed to start: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private static void LogTiming(string message)
    {
        try
        {
            var logPath = Path.Combine(Path.GetTempPath(), "smartclipboard-startup.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostic logging must never break the editor.
        }
    }

    // ------------------------------------------------------------------
    // ViewModel ↔ UI wiring
    // ------------------------------------------------------------------

    private void WireViewModel()
    {
        _viewModel.PostToWebViewRequested += json => _bridge.Post(json);
        _bridge.WebMessageReceived += json => _viewModel.OnWebMessage(json);
        _bridge.NavigationFailed += message =>
        {
            BootRing.IsActive = false;
            BootRing.Visibility = Visibility.Collapsed;
            LogTiming($"Editor navigation failed: {message}");
            ShowBanner($"The rich-text editor failed to load: {message}", InfoBarSeverity.Error);
        };
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        _viewModel.Saved += record =>
        {
            TemplatesChanged?.Invoke(record);
            Title = $"Template Editor — {record.Title}";
            ShowBanner($"Saved \"{record.Title}\".", InfoBarSeverity.Success);
        };
        _viewModel.WarningRaised += message => ShowBanner(message, InfoBarSeverity.Warning);
        _viewModel.CloseRequested += async () => await RequestCloseAsync();
        _viewModel.ChipFlyoutRequested += OpenChipFlyout;
        _viewModel.VariableNamePromptRequested += async () => await PromptVariableNameAsync();
        _viewModel.InsertVariablePlainRequested += InsertTokenIntoMonospace;
        _viewModel.ClipboardCopyRequested += CopyToWindowsClipboard;
        _viewModel.HotkeyRequested += async key =>
        {
            switch (key)
            {
                case "save":
                    await _viewModel.SaveAsync();
                    CloseWindow();
                    break;
                case "insertVariable":
                    _viewModel.RequestInsertVariable();
                    break;
                case "cancel":
                    await RequestCloseAsync();
                    break;
            }
        };
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(TemplateEditorViewModel.IsDirty):
                DirtyDot.Visibility = _viewModel.IsDirty ? Visibility.Visible : Visibility.Collapsed;
                break;
            case nameof(TemplateEditorViewModel.IsEditorReady):
                if (_viewModel.IsEditorReady)
                {
                    LogTiming("Editor ready received");
                }

                UpdateSurfaceVisibility();
                break;
            case nameof(TemplateEditorViewModel.Surface):
                UpdateSurfaceVisibility();
                break;
            case nameof(TemplateEditorViewModel.MonospaceText):
                _suppressUiSync = true;
                MonospaceBox.Text = _viewModel.MonospaceText;
                MonospaceBox.PlaceholderText = _viewModel.IsEditingHtmlSource
                    ? "Edit sanitized HTML source…"
                    : "Type plain text or code…";
                _suppressUiSync = false;
                break;
            case nameof(TemplateEditorViewModel.Title):
                _suppressUiSync = true;
                TitleBox.Text = _viewModel.Title;
                _suppressUiSync = false;
                break;
            case nameof(TemplateEditorViewModel.PasteMode):
                _suppressUiSync = true;
                PasteModeBox.SelectedIndex = _viewModel.PasteMode == PasteMode.PlainTextCode ? 1 : 0;
                _suppressUiSync = false;
                break;
            case nameof(TemplateEditorViewModel.EnableVariables):
                _suppressUiSync = true;
                EnableVariablesSwitch.IsOn = _viewModel.EnableVariables;
                _suppressUiSync = false;
                break;
            case nameof(TemplateEditorViewModel.ActiveBold):
                BoldButton.IsChecked = _viewModel.ActiveBold;
                break;
            case nameof(TemplateEditorViewModel.ActiveItalic):
                ItalicButton.IsChecked = _viewModel.ActiveItalic;
                break;
            case nameof(TemplateEditorViewModel.ActiveUnderline):
                UnderlineButton.IsChecked = _viewModel.ActiveUnderline;
                break;
            case nameof(TemplateEditorViewModel.ActiveHighlight):
                // HighlightButton is a flyout Button (not a ToggleButton): the
                // swatch border lights up when the selection is highlighted.
                HighlightSwatch.BorderThickness = new Thickness(_viewModel.ActiveHighlight ? 1 : 0);
                HighlightSwatch.BorderBrush = (SolidColorBrush)Application.Current.Resources[
                    "SystemControlForegroundBaseHighBrush"];
                break;
            case nameof(TemplateEditorViewModel.ActiveFontFamily):
                if (_viewModel.ActiveFontFamily is { } family)
                {
                    FontFamilyBox.Text = family;
                }

                break;
            case nameof(TemplateEditorViewModel.ActiveFontSize):
                if (_viewModel.ActiveFontSize is { } size)
                {
                    FontSizeBox.Text = size;
                }

                break;
            case nameof(TemplateEditorViewModel.ActiveBlockType):
            case nameof(TemplateEditorViewModel.ActiveHeadingLevel):
                _suppressUiSync = true;
                BlockStyleBox.SelectedIndex = _viewModel.ActiveBlockType == "heading"
                    ? Math.Clamp(_viewModel.ActiveHeadingLevel, 1, 3)
                    : 0;
                _suppressUiSync = false;
                break;
            case nameof(TemplateEditorViewModel.CanUndo):
                UndoButton.IsEnabled = _viewModel.CanUndo;
                break;
            case nameof(TemplateEditorViewModel.CanRedo):
                RedoButton.IsEnabled = _viewModel.CanRedo;
                break;
            case nameof(TemplateEditorViewModel.IsEditingHtmlSource):
                EditHtmlSourceButton.Label = _viewModel.IsEditingHtmlSource
                    ? "Back to visual editor"
                    : "Edit HTML Source";
                break;
        }
    }

    private void UpdateSurfaceVisibility()
    {
        var rich = _viewModel.Surface == EditorSurface.RichText;
        // Keep WebView2 Visible (hidden with Opacity=0 while booting) so WinUI 3
        // lays out and initializes the composition visual without stalling.
        EditorWebView.Visibility = rich ? Visibility.Visible : Visibility.Collapsed;
        EditorWebView.Opacity = rich && _viewModel.IsEditorReady ? 1 : 0;
        var booting = rich && !_viewModel.IsEditorReady;
        BootRing.IsActive = booting;
        BootRing.Visibility = booting ? Visibility.Visible : Visibility.Collapsed;
        MonospaceBox.Visibility = rich ? Visibility.Collapsed : Visibility.Visible;
        // Plain Text mode drops the rich formatting clutter entirely.
        FormatBar.Visibility = rich ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ReportTheme()
    {
        // WinUI's ElementTheme is Light/Dark only; high-contrast arrives through
        // the same Dark/Light ActualTheme plus the canvas CSS contrast media.
        var theme = RootGrid.ActualTheme == ElementTheme.Dark ? "dark" : "light";
        _viewModel.SetBaseTheme(theme);
    }

    // ------------------------------------------------------------------
    // Metadata bar
    // ------------------------------------------------------------------

    private void WireMetadataBar()
    {
        TitleBox.TextChanged += (_, _) =>
        {
            if (!_suppressUiSync)
            {
                _viewModel.Title = TitleBox.Text;
            }
        };

        TagsBox.ItemsSource = _tags;
        TagsBox.TokenItemAdding += (_, args) =>
        {
            var text = args.TokenText?.Trim() ?? "";
            if (text.Length == 0 || _tags.Contains(text, StringComparer.OrdinalIgnoreCase))
            {
                args.Cancel = true;
                return;
            }

            args.Item = text;
        };
        // Payload types differ per event, so both just re-read the token list.
        TagsBox.TokenItemAdded += (_, _) => SyncTagsFromBox();
        TagsBox.TokenItemRemoved += (_, _) => SyncTagsFromBox();

        PasteModeBox.SelectionChanged += (_, _) =>
        {
            if (!_suppressUiSync)
            {
                _viewModel.PasteMode = PasteModeBox.SelectedIndex == 1
                    ? PasteMode.PlainTextCode
                    : PasteMode.RichTextHtml;
            }
        };

        EnableVariablesSwitch.Toggled += (_, _) =>
        {
            if (!_suppressUiSync)
            {
                _viewModel.EnableVariables = EnableVariablesSwitch.IsOn;
                _viewModel.MarkDirty();
            }
        };

        PreviewLightSwitch.Toggled += (_, _) =>
        {
            if (!_suppressUiSync)
            {
                _viewModel.PreviewLightMode = PreviewLightSwitch.IsOn;
            }
        };

        MonospaceBox.TextChanged += (_, _) =>
        {
            if (!_suppressUiSync)
            {
                _viewModel.SetMonospaceTextFromUser(MonospaceBox.Text);
            }
        };
    }

    private void SyncTagsFromBox()
    {
        if (_suppressUiSync)
        {
            return;
        }

        _viewModel.Tags = _tags
            .Select(tag => tag.Trim())
            .Where(tag => tag.Length > 0)
            .ToList();
        _viewModel.MarkDirty();
    }

    private void LoadRecord(TemplateRecord record)
    {
        _suppressUiSync = true;
        _viewModel.LoadTemplate(record);
        SyncAllFromViewModel();
        _suppressUiSync = false;
        Title = $"Template Editor — {record.Title}";
    }

    private void SyncAllFromViewModel()
    {
        TitleBox.Text = _viewModel.Title;
        while (_tags.Count > 0)
        {
            _tags.RemoveAt(_tags.Count - 1);
        }

        foreach (var tag in _viewModel.Tags)
        {
            _tags.Add(tag);
        }

        PasteModeBox.SelectedIndex = _viewModel.PasteMode == PasteMode.PlainTextCode ? 1 : 0;
        EnableVariablesSwitch.IsOn = _viewModel.EnableVariables;
        PreviewLightSwitch.IsOn = _viewModel.PreviewLightMode;
        MonospaceBox.Text = _viewModel.MonospaceText;
        UpdateSurfaceVisibility();
    }

    // ------------------------------------------------------------------
    // Formatting toolbar
    // ------------------------------------------------------------------

    private void PopulateFontLists()
    {
        foreach (var family in new[]
                 {
                     "Segoe UI Variable Text", "Segoe UI", "Consolas", "Cascadia Code",
                     "Arial", "Calibri", "Georgia", "Times New Roman", "Courier New",
                 })
        {
            FontFamilyBox.Items.Add(family);
        }

        foreach (var size in new[]
                 {
                     "8pt", "9pt", "10pt", "11pt", "12pt", "14pt", "16pt",
                     "18pt", "20pt", "24pt", "28pt", "36pt", "48pt", "72pt",
                 })
        {
            FontSizeBox.Items.Add(size);
        }
    }

    private void WireToolbar()
    {
        BoldButton.Click += (_, _) => _viewModel.SendCommand("bold");
        ItalicButton.Click += (_, _) => _viewModel.SendCommand("italic");
        UnderlineButton.Click += (_, _) => _viewModel.SendCommand("underline");

        BlockStyleBox.SelectionChanged += (_, _) =>
        {
            if (_suppressUiSync)
            {
                return;
            }

            switch (BlockStyleBox.SelectedIndex)
            {
                case 0:
                    _viewModel.SetBlockStyle("paragraph");
                    break;
                case >= 1 and <= 3:
                    _viewModel.SetBlockStyle("heading", BlockStyleBox.SelectedIndex);
                    break;
            }
        };

        FontFamilyBox.SelectionChanged += (_, _) =>
        {
            if (FontFamilyBox.SelectedItem is string family)
            {
                _viewModel.SetFontFamily(family);
            }
        };
        FontFamilyBox.TextSubmitted += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(FontFamilyBox.Text))
            {
                _viewModel.SetFontFamily(FontFamilyBox.Text.Trim());
            }
        };

        FontSizeBox.SelectionChanged += (_, _) =>
        {
            if (FontSizeBox.SelectedItem is string size)
            {
                _viewModel.SetFontSize(size);
            }
        };
        FontSizeBox.TextSubmitted += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(FontSizeBox.Text))
            {
                _viewModel.SetFontSize(FontSizeBox.Text.Trim());
            }
        };

        // Lazily build both ColorPickers on first flyout open so opening the
        // editor window doesn't pay the heavy ColorPicker construction cost.
        TextColorFlyout.Opening += (_, _) =>
        {
            if (TextColorFlyout.Content is not null)
            {
                return;
            }

            var picker = new ColorPicker
            {
                IsAlphaEnabled = false,
                IsMoreButtonVisible = false,
            };
            picker.ColorChanged += (_, _) =>
            {
                var hex = ToHex(picker.Color);
                _viewModel.SetTextColor(hex);
                TextColorSwatch.Background = new SolidColorBrush(picker.Color);
            };

            var clearButton = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = "Remove color",
            };
            clearButton.Click += (_, _) =>
            {
                _viewModel.SendCommand("unsetColor");
                TextColorSwatch.Background = (SolidColorBrush)Application.Current.Resources[
                    "SystemControlForegroundBaseHighBrush"];
            };

            var panel = new StackPanel { Width = 260, Spacing = 8 };
            panel.Children.Add(picker);
            panel.Children.Add(clearButton);
            TextColorFlyout.Content = panel;
        };

        HighlightColorFlyout.Opening += (_, _) =>
        {
            if (HighlightColorFlyout.Content is not null)
            {
                return;
            }

            var picker = new ColorPicker
            {
                IsAlphaEnabled = false,
                IsMoreButtonVisible = false,
                Color = Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xF2, 0x2D),
            };
            picker.ColorChanged += (_, _) =>
            {
                var hex = ToHex(picker.Color);
                _viewModel.SetHighlightColor(hex);
                HighlightSwatch.Background = new SolidColorBrush(picker.Color);
            };

            var clearButton = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = "Remove highlight",
            };
            clearButton.Click += (_, _) => _viewModel.SendCommand("unsetHighlight");

            var panel = new StackPanel { Width = 260, Spacing = 8 };
            panel.Children.Add(picker);
            panel.Children.Add(clearButton);
            HighlightColorFlyout.Content = panel;
        };

        BulletListButton.Click += (_, _) => _viewModel.SendCommand("toggleBulletList");
        NumberedListButton.Click += (_, _) => _viewModel.SendCommand("toggleOrderedList");
        LinkButton.Click += async (_, _) => await ShowLinkDialogAsync();
        ImageButton.Click += async (_, _) => await PickImageAsync();

        InsertVariableItem.Click += (_, _) => _viewModel.RequestInsertVariable();
        MacroDateItem.Click += (_, _) => _viewModel.InsertSystemMacro("date");
        MacroTimeItem.Click += (_, _) => _viewModel.InsertSystemMacro("time");
        MacroClipboardItem.Click += async (_, _) => await PromptClipboardTitleAsync();

        AlignLeftButton.Click += (_, _) => _viewModel.SetAlignment("left");
        AlignCenterButton.Click += (_, _) => _viewModel.SetAlignment("center");
        AlignRightButton.Click += (_, _) => _viewModel.SetAlignment("right");
        AlignJustifyButton.Click += (_, _) => _viewModel.SetAlignment("justify");
        OutdentButton.Click += (_, _) => _viewModel.Outdent();
        IndentButton.Click += (_, _) => _viewModel.Indent();
        ClearFormattingButton.Click += (_, _) => _viewModel.ClearFormatting();
        TableButton.Click += (_, _) => _viewModel.InsertTable();
        UndoButton.Click += (_, _) => _viewModel.Undo();
        RedoButton.Click += (_, _) => _viewModel.Redo();
        EditHtmlSourceButton.Click += (_, _) => _viewModel.ToggleEditHtmlSource();

        ChipFieldTypeBox.SelectionChanged += (_, _) =>
            ChipChoicesBox.Visibility = ChipFieldTypeBox.SelectedIndex == 2
                ? Visibility.Visible
                : Visibility.Collapsed;
        ChipApplyButton.Click += (_, _) => ApplyChipEditFromFlyout();
        ChipFlyout.Closed += (_, _) => ApplyChipEditFromFlyout();
    }

    private void WireFooter()
    {
        SaveButton.Click += async (_, _) =>
        {
            await _viewModel.SaveAsync();
            CloseWindow();
        };
        CopyButton.Click += (_, _) => _viewModel.CopyToClipboard();
        CancelButton.Click += async (_, _) => await RequestCloseAsync();
    }

    // ------------------------------------------------------------------
    // Unsaved-changes guard
    // ------------------------------------------------------------------

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed || !_viewModel.HasUnsavedChanges)
        {
            return;
        }

        args.Cancel = true;
        await RequestCloseAsync();
    }

    private async Task RequestCloseAsync()
    {
        if (!_viewModel.HasUnsavedChanges)
        {
            CloseWindow();
            return;
        }

        var choice = await ShowUnsavedDialogAsync();
        switch (choice)
        {
            case ContentDialogResult.Primary:
                await _viewModel.SaveAsync();
                CloseWindow();
                break;
            case ContentDialogResult.Secondary:
                CloseWindow();
                break;
        }
    }

    private void CloseWindow()
    {
        _closeConfirmed = true;
        Close();
    }

    private Task<ContentDialogResult> ShowUnsavedDialogAsync() =>
        ShowDialogAsync(
            "Unsaved changes",
            "This template has unsaved changes. What would you like to do?",
            "Save",
            "Discard",
            "Cancel");

    // ------------------------------------------------------------------
    // Dialogs and pickers
    // ------------------------------------------------------------------

    private async Task PromptVariableNameAsync()
    {
        // Plain surface: highlighted text becomes the variable name directly.
        if (_viewModel.Surface == EditorSurface.PlainText && MonospaceBox.SelectionLength > 0)
        {
            _viewModel.InsertVariable(MonospaceBox.SelectedText);
            return;
        }

        var input = new TextBox
        {
            Header = "Variable name",
            PlaceholderText = "e.g. SR Number",
        };
        input.Loaded += (_, _) => input.Focus(FocusState.Programmatic);

        if (await ShowDialogAsync("Insert Variable", input, "Insert", null, "Cancel")
            == ContentDialogResult.Primary)
        {
            _viewModel.InsertVariable(input.Text);
            if (_viewModel.Surface == EditorSurface.RichText)
            {
                EditorWebView.Focus(FocusState.Programmatic);
            }
        }
    }

    private async Task PromptClipboardTitleAsync()
    {
        var input = new TextBox
        {
            Header = "Title (optional)",
            PlaceholderText = "e.g. Error Message (leave blank for Clipboard 1, 2, 3…)",
        };
        input.Loaded += (_, _) => input.Focus(FocusState.Programmatic);

        if (await ShowDialogAsync("Insert Clipboard Section", input, "Insert", null, "Cancel")
            == ContentDialogResult.Primary)
        {
            // Strip braces/newlines so the optional title stays valid inside {{@clipboard:...}}.
            var title = input.Text
                .Replace("{", string.Empty)
                .Replace("}", string.Empty)
                .Replace("\r", string.Empty)
                .Replace("\n", string.Empty)
                .Trim();
            if (title.Length > SmartClipboard.Core.Variables.VariableScanner.MaxVariableNameLength)
            {
                title = title[..SmartClipboard.Core.Variables.VariableScanner.MaxVariableNameLength].TrimEnd();
            }

            _viewModel.InsertSystemMacro("clipboard", title.Length > 0 ? title : null);
            if (_viewModel.Surface == EditorSurface.RichText)
            {
                EditorWebView.Focus(FocusState.Programmatic);
            }
        }
    }

    private async Task ShowLinkDialogAsync()
    {
        var urlBox = new TextBox
        {
            Header = "URL",
            PlaceholderText = "https://example.com",
            Text = "https://",
        };

        if (await ShowDialogAsync("Insert Hyperlink", urlBox, "Insert", null, "Cancel")
            != ContentDialogResult.Primary)
        {
            return;
        }

        if (Uri.TryCreate(urlBox.Text.Trim(), UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" or "mailto")
        {
            _viewModel.InsertHyperlink(uri.ToString());
        }
        else
        {
            ShowBanner("That link target is not a valid http/https/mailto URL.", InfoBarSeverity.Warning);
        }
    }

    private async Task PickImageAsync()
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            ViewMode = PickerViewMode.Thumbnail,
        };
        foreach (var extension in new[] { ".png", ".jpg", ".jpeg", ".gif", ".webp" })
        {
            picker.FileTypeFilter.Add(extension);
        }

        WinRT.Interop.InitializeWithWindow.Initialize(picker, this.GetWindowHandle());

        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(file.Path);
            var mime = file.FileType.ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                _ => "application/octet-stream",
            };
            var dataUri = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
            _viewModel.InsertImageBase64(dataUri, Path.GetFileName(file.Name));

            if (bytes.Length > 2 * 1024 * 1024)
            {
                ShowBanner(
                    $"\"{file.Name}\" is over 2 MB and will bloat this template's HTML.",
                    InfoBarSeverity.Warning);
            }
        }
        catch (IOException ex)
        {
            ShowBanner($"Could not read the image: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private async Task<ContentDialogResult> ShowDialogAsync(
        string title,
        object content,
        string? primary,
        string? secondary,
        string close)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = primary,
            SecondaryButtonText = secondary,
            CloseButtonText = close,
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };
        return await dialog.ShowAsync();
    }

    // ------------------------------------------------------------------
    // Variable Chip flyout
    // ------------------------------------------------------------------

    private void OpenChipFlyout(ChipAnchor anchor)
    {
        var variable = _viewModel.GetOrCreateVariable(anchor.VariableName);
        _chipOriginalName = variable.Name;

        _suppressUiSync = true;
        ChipFlyoutTitle.Text = $"{{{{${variable.Name}}}}}";
        ChipLabelBox.Text = variable.Name;
        ChipDefaultBox.Text = variable.DefaultValue;
        ChipFieldTypeBox.SelectedIndex = variable.FieldType switch
        {
            VariableFieldType.MultiLine => 1,
            VariableFieldType.Dropdown => 2,
            _ => 0,
        };
        ChipChoicesBox.Text = string.Join("\n", variable.Choices);
        ChipChoicesBox.Visibility = variable.FieldType == VariableFieldType.Dropdown
            ? Visibility.Visible
            : Visibility.Collapsed;
        ChipRequiredSwitch.IsOn = variable.IsRequired;
        _suppressUiSync = false;

        // FlyoutShowOptions.Position is relative to the target element, and the
        // chip rect arrives in WebView viewport pixels — same coordinate space.
        ChipFlyout.ShowAt(EditorWebView, new FlyoutShowOptions
        {
            Position = new Windows.Foundation.Point(anchor.Left, anchor.Top + anchor.Height + 4),
        });
    }

    private void ApplyChipEditFromFlyout()
    {
        var name = ChipLabelBox.Text.Trim();
        if (name.Length == 0)
        {
            name = _chipOriginalName;
        }

        var updated = new VariableDefinition
        {
            Name = name,
            DefaultValue = ChipDefaultBox.Text,
            FieldType = ChipFieldTypeBox.SelectedIndex switch
            {
                1 => VariableFieldType.MultiLine,
                2 => VariableFieldType.Dropdown,
                _ => VariableFieldType.SingleLine,
            },
            Choices = ChipChoicesBox.Text
                .Split('\n')
                .Select(choice => choice.Trim())
                .Where(choice => choice.Length > 0)
                .ToList(),
            IsRequired = ChipRequiredSwitch.IsOn,
        };

        _viewModel.ApplyChipEdit(_chipOriginalName, updated);
    }

    // ------------------------------------------------------------------
    // Plain-text insertion and clipboard
    // ------------------------------------------------------------------

    private void InsertTokenIntoMonospace(string token)
    {
        var text = MonospaceBox.Text ?? "";
        var start = MonospaceBox.SelectionStart;
        var length = MonospaceBox.SelectionLength;
        var inserted = token.StartsWith('@') ? $"{{{{{token}}}}}" : $"{{{{${token}}}}}";

        MonospaceBox.Text = text.Remove(start, length).Insert(start, inserted);
        MonospaceBox.Select(start + inserted.Length, 0);
    }

    private static void CopyToWindowsClipboard(string? html, string plain)
    {
        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        if (!string.IsNullOrEmpty(html))
        {
            package.SetHtmlFormat(HtmlFormatHelper.CreateHtmlFormat(html));
        }

        package.SetText(plain);
        Clipboard.SetContent(package);
    }

    // ------------------------------------------------------------------

    private void ShowBanner(string message, InfoBarSeverity severity)
    {
        EditorBanner.Message = message;
        EditorBanner.Severity = severity;
        EditorBanner.IsOpen = true;
    }

    private static string ToHex(Windows.UI.Color color) =>
        $"#{color.R:X2}{color.G:X2}{color.B:X2}";
}
