using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartClipboard.Core.Html;
using SmartClipboard.Core.Templates;
using SmartClipboard.Core.Variables;

namespace SmartClipboard.WinUI.ViewModels;

/// <summary>Which editing surface is currently visible.</summary>
public enum EditorSurface
{
    RichText,
    PlainText,
    HtmlSource,
}

/// <summary>Screen rectangle of a clicked chip, in WebView viewport pixels.</summary>
public readonly record struct ChipAnchor(string VariableName, double Left, double Top, double Width, double Height);

/// <summary>
/// All Template Editor logic: metadata, dirty tracking, dual-mode surface
/// switching, the WebView2 JSON bridge protocol, variable chip metadata,
/// save/copy workflows, and unsaved-changes state. Deliberately free of XAML
/// types — the window subscribes to its events and forwards WebView traffic.
/// </summary>
public sealed partial class TemplateEditorViewModel : ObservableObject
{
    private readonly ITemplateRepository _repository;
    private readonly HtmlSanitizationService _sanitizer;

    private TemplateRecord? _record;
    private string _richPlainText = "";
    private bool _isLoadingDocument;
    private bool _awaitingHtmlSourceSnapshot;
    private TaskCompletionSource<bool>? _saveSnapshotTcs;
    private string _baseTheme = "dark";

    /// <summary>JSON string to post into the WebView2 host.</summary>
    public event Action<string>? PostToWebViewRequested;

    /// <summary>Non-blocking warning text (large pasted images, etc.).</summary>
    public event Action<string>? WarningRaised;

    /// <summary>Raised after a successful save so the Picker can refresh summaries.</summary>
    public event Action<TemplateRecord>? Saved;

    /// <summary>Raised when the user cancels without saving and the window may close.</summary>
    public event Action? CloseRequested;

    /// <summary>Raised when a Variable Chip is clicked and the flyout should open.</summary>
    public event Action<ChipAnchor>? ChipFlyoutRequested;

    /// <summary>Raised when Insert Variable needs a name because nothing is selected.</summary>
    public event Action? VariableNamePromptRequested;

    /// <summary>Raised so the window splices <c>{{$Name}}</c> / <c>{{@macro}}</c> into the plain TextBox.</summary>
    public event Action<string>? InsertVariablePlainRequested;

    /// <summary>Requests a clipboard copy: non-null html = rich payload + text fallback.</summary>
    public event Action<string?, string>? ClipboardCopyRequested;

    public TemplateEditorViewModel(ITemplateRepository repository, HtmlSanitizationService sanitizer)
    {
        _repository = repository;
        _sanitizer = sanitizer;
    }

    [ObservableProperty]
    private string _title = "";

    [ObservableProperty]
    private List<string> _tags = new();

    [ObservableProperty]
    private PasteMode _pasteMode = PasteMode.RichTextHtml;

    [ObservableProperty]
    private bool _enableVariables = true;

    [ObservableProperty]
    private bool _previewLightMode;

    [ObservableProperty]
    private bool _isDirty;

    [ObservableProperty]
    private bool _isEditorReady;

    [ObservableProperty]
    private EditorSurface _surface = EditorSurface.RichText;

    /// <summary>Current rich HTML draft (kept in memory across Plain Text switches).</summary>
    [ObservableProperty]
    private string _htmlBody = "";

    /// <summary>Monospace editor content for Plain Text and Edit HTML Source surfaces.</summary>
    [ObservableProperty]
    private string _monospaceText = "";

    /// <summary>True while the Edit HTML Source surface is showing the raw markup.</summary>
    [ObservableProperty]
    private bool _isEditingHtmlSource;

    // ---- Toolbar state mirrored from WebView2 selectionStateChanged ----
    [ObservableProperty]
    private bool _activeBold;

    [ObservableProperty]
    private bool _activeItalic;

    [ObservableProperty]
    private bool _activeUnderline;

    [ObservableProperty]
    private bool _activeHighlight;

    [ObservableProperty]
    private bool _activeLink;

    [ObservableProperty]
    private string? _activeFontFamily;

    [ObservableProperty]
    private string? _activeFontSize;

    [ObservableProperty]
    private string _activeBlockType = "paragraph";

    [ObservableProperty]
    private int _activeHeadingLevel;

    [ObservableProperty]
    private string _activeAlign = "left";

    [ObservableProperty]
    private bool _activeSelectionEmpty = true;

    [ObservableProperty]
    private bool _canUndo;

    [ObservableProperty]
    private bool _canRedo;

    /// <summary>Variable metadata keyed by name; shared across all linked chip occurrences.</summary>
    public List<VariableDefinition> Variables { get; } = new();

    public string? CurrentTemplateId => _record?.Id;

    /// <summary>True when there are unsaved edits (drives the close/switch guard).</summary>
    public bool HasUnsavedChanges => IsDirty;

    // ------------------------------------------------------------------
    // Document lifecycle
    // ------------------------------------------------------------------

    public void StartNewTemplate()
    {
        _record = null;
        Title = "";
        Tags = new List<string>();
        PasteMode = PasteMode.RichTextHtml;
        EnableVariables = true;
        PreviewLightMode = false;
        Variables.Clear();
        _richPlainText = "";
        HtmlBody = "<p></p>";
        MonospaceText = "";
        Surface = EditorSurface.RichText;
        IsEditingHtmlSource = false;
        IsDirty = false;
        PushDocumentToEditor();
    }

    public void LoadTemplate(TemplateRecord record)
    {
        _record = record;
        Title = record.Title;
        Tags = new List<string>(record.Tags);
        Variables.Clear();
        Variables.AddRange(record.Variables);
        HtmlBody = record.PasteMode == PasteMode.RichTextHtml
            && string.IsNullOrWhiteSpace(record.HtmlBody)
            && !string.IsNullOrWhiteSpace(record.PlainTextBody)
            ? PlainTextToRichHtml(record.PlainTextBody)
            : record.HtmlBody;
        _richPlainText = record.PlainTextBody;
        MonospaceText = record.PasteMode == PasteMode.PlainTextCode
            ? record.PlainTextBody
            : record.HtmlBody;
        Surface = record.PasteMode == PasteMode.PlainTextCode
            ? EditorSurface.PlainText
            : EditorSurface.RichText;
        IsEditingHtmlSource = false;
        // PasteMode assigned last so the change hook sees the right surface.
        PasteMode = record.PasteMode;
        EnableVariables = record.EnableVariables;
        IsDirty = false;
        PushDocumentToEditor();
    }

    /// <summary>Called when WebView2 reports <c>ready</c>.</summary>
    public void OnEditorReady()
    {
        IsEditorReady = true;
        ApplyTheme();
        PushDocumentToEditor();
    }

    private void PushDocumentToEditor()
    {
        if (!IsEditorReady || Surface != EditorSurface.RichText)
        {
            return;
        }

        HtmlBody = HtmlChipPromoter.Promote(HtmlBody, Variables);
        _isLoadingDocument = true;
        Post(new { type = "loadDocument", html = HtmlBody });
        _isLoadingDocument = false;
    }

    // ------------------------------------------------------------------
    // WebView2 → host messages
    // ------------------------------------------------------------------

    public void OnWebMessage(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.String && root.GetString() is { } innerJson)
        {
            using var innerDocument = JsonDocument.Parse(innerJson);
            HandleWebMessageRoot(innerDocument.RootElement);
            return;
        }

        HandleWebMessageRoot(root);
    }

    private void HandleWebMessageRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("type", out var typeProp) ||
            typeProp.GetString() is not { } type)
        {
            return;
        }

        switch (type)
        {
            case "ready":
                OnEditorReady();
                break;
            case "contentChanged":
                HandleContentChanged(root);
                break;
            case "selectionStateChanged":
                HandleSelectionStateChanged(root);
                break;
            case "chipClicked":
                HandleChipClicked(root);
                break;
            case "warning":
                WarningRaised?.Invoke(GetString(root, "message") ?? "Editor warning.");
                break;
            case "hotkey":
                HandleHotkey(GetString(root, "key"));
                break;
        }
    }

    private void HandleHotkey(string? key)
    {
        switch (key)
        {
            case "save":
                HotkeyRequested?.Invoke("save");
                break;
            case "insertVariable":
                HotkeyRequested?.Invoke("insertVariable");
                break;
            case "cancel":
                HotkeyRequested?.Invoke("cancel");
                break;
        }
    }

    /// <summary>Editor-side shortcut forwarded over the bridge: save, insertVariable, cancel.</summary>
    public event Action<string>? HotkeyRequested;

    private void HandleContentChanged(JsonElement root)
    {
        var html = GetString(root, "html") ?? "";
        var text = GetString(root, "text") ?? "";

        if (_awaitingHtmlSourceSnapshot)
        {
            // Snapshot captured for the Edit HTML Source surface: show the
            // sanitized markup in the monospace editor.
            _awaitingHtmlSourceSnapshot = false;
            MonospaceText = _sanitizer.Sanitize(html);
            IsEditingHtmlSource = true;
            Surface = EditorSurface.HtmlSource;
            return;
        }

        if (Surface != EditorSurface.RichText)
        {
            _saveSnapshotTcs?.TrySetResult(true);
            return;
        }

        HtmlBody = html;
        _richPlainText = text;
        if (!_isLoadingDocument)
        {
            IsDirty = true;
        }

        _saveSnapshotTcs?.TrySetResult(true);
    }

    private void HandleSelectionStateChanged(JsonElement root)
    {
        ActiveBold = GetBool(root, "bold");
        ActiveItalic = GetBool(root, "italic");
        ActiveUnderline = GetBool(root, "underline");
        ActiveHighlight = GetBool(root, "highlight");
        ActiveLink = GetBool(root, "link");
        ActiveFontFamily = GetString(root, "fontFamily");
        ActiveFontSize = NormalizeFontSizeForToolbar(GetString(root, "fontSize"));
        ActiveBlockType = GetString(root, "blockType") ?? "paragraph";
        ActiveHeadingLevel = root.TryGetProperty("headingLevel", out var hl) && hl.TryGetInt32(out var level)
            ? level
            : 0;
        ActiveAlign = GetString(root, "align") ?? "left";
        ActiveSelectionEmpty = !root.TryGetProperty("selectionEmpty", out var empty) || GetBool(root, "selectionEmpty");
        CanUndo = GetBool(root, "canUndo");
        CanRedo = GetBool(root, "canRedo");
    }

    private void HandleChipClicked(JsonElement root)
    {
        if (GetString(root, "kind") != "variable" || !root.TryGetProperty("rect", out var rect))
        {
            return;
        }

        var anchor = new ChipAnchor(
            GetString(root, "name") ?? "Variable",
            rect.GetProperty("left").GetDouble(),
            rect.GetProperty("top").GetDouble(),
            rect.GetProperty("width").GetDouble(),
            rect.GetProperty("height").GetDouble());
        ChipFlyoutRequested?.Invoke(anchor);
    }

    // ------------------------------------------------------------------
    // Host → WebView2 commands
    // ------------------------------------------------------------------

    public void SendCommand(string command, object? value = null) =>
        Post(new { type = "execCommand", command, value });

    public void Undo() => SendCommand("undo");

    public void Redo() => SendCommand("redo");

    public void SetBlockStyle(string style, int headingLevel = 1)
    {
        if (style == "heading")
        {
            SendCommand("setHeading", headingLevel);
        }
        else
        {
            SendCommand("setParagraph");
        }
    }

    public void SetFontFamily(string family) => SendCommand("setFontFamily", family);

    public void SetFontSize(string size) => SendCommand("setFontSize", size);

    public void SetTextColor(string hex) => SendCommand("setColor", hex);

    public void SetHighlightColor(string hex) => SendCommand("setHighlight", hex);

    public void InsertHyperlink(string href, string? text = null) =>
        SendCommand("insertLink", new { href, text });

    public void InsertImageBase64(string dataUri, string alt) =>
        SendCommand("insertImageBase64", new { src = dataUri, alt });

    public void InsertTable(int rows = 3, int cols = 3) =>
        SendCommand("insertTable", new { rows, cols });

    public void SetAlignment(string alignment) => SendCommand("align", new { alignment });

    public void Indent() => SendCommand("indent");

    public void Outdent() => SendCommand("outdent");

    public void ClearFormatting() => SendCommand("clearFormatting");

    // ------------------------------------------------------------------
    // Theme / Preview in Light Mode
    // ------------------------------------------------------------------

    /// <summary>Window reports its real theme; Preview Light Mode overrides the canvas only.</summary>
    public void SetBaseTheme(string theme)
    {
        _baseTheme = theme;
        ApplyTheme();
    }

    partial void OnPreviewLightModeChanged(bool value) => ApplyTheme();

    private void ApplyTheme()
    {
        if (!IsEditorReady)
        {
            return;
        }

        var theme = PreviewLightMode && _baseTheme == "dark" ? "light-preview" : _baseTheme;
        Post(new { type = "setTheme", theme });
    }

    // ------------------------------------------------------------------
    // Paste Mode / Edit HTML Source switching
    // ------------------------------------------------------------------

    partial void OnPasteModeChanged(PasteMode value)
    {
        switch (value)
        {
            case PasteMode.PlainTextCode:
                // Rich → Plain: the monospace box gets the plain-text
                // representation; HtmlBody stays in memory in case the user
                // toggles back accidentally before saving.
                if (Surface is EditorSurface.RichText or EditorSurface.HtmlSource)
                {
                    MonospaceText = _richPlainText;
                }

                Surface = EditorSurface.PlainText;
                break;
            case PasteMode.RichTextHtml:
                if (Surface == EditorSurface.PlainText)
                {
                    // If the user switched Rich → Plain → Rich without changing the text,
                    // keep the in-memory HtmlBody intact (preserves rich formatting & chips).
                    // Otherwise convert plain text into HTML while promoting {{@macro}} and
                    // {{$var}} tokens back into TipTap chip spans.
                    if (!string.Equals(MonospaceText, _richPlainText, StringComparison.Ordinal)
                        || string.IsNullOrEmpty(HtmlBody))
                    {
                        _richPlainText = MonospaceText;
                        HtmlBody = PlainTextToRichHtml(MonospaceText);
                    }
                }

                Surface = EditorSurface.RichText;
                PushDocumentToEditor();
                break;
        }

        MarkDirty();
    }

    /// <summary>Edit HTML Source overflow toggle.</summary>
    public void ToggleEditHtmlSource()
    {
        if (IsEditingHtmlSource)
        {
            // Apply edited markup: sanitize before it can touch TipTap again,
            // and promote any bare {{@macro}} / {{$var}} tokens into chip spans.
            HtmlBody = HtmlChipPromoter.Promote(_sanitizer.Sanitize(MonospaceText), Variables);
            IsEditingHtmlSource = false;
            Surface = EditorSurface.RichText;
            _isLoadingDocument = true;
            Post(new { type = "loadDocument", html = HtmlBody });
            _isLoadingDocument = false;
            MarkDirty();
        }
        else
        {
            // Request current HTML; the contentChanged handler sanitizes and shows it.
            _awaitingHtmlSourceSnapshot = true;
            Post(new { type = "requestSnapshot" });
        }
    }

    /// <summary>Called when the user edits the monospace surface (Plain or HTML Source).</summary>
    public void SetMonospaceTextFromUser(string text)
    {
        MonospaceText = text;
        MarkDirty();
    }

    // ------------------------------------------------------------------
    // Variables and macros
    // ------------------------------------------------------------------

    /// <summary>Ctrl+Shift+X: wrap selection (rich) or prompt for a name.</summary>
    public void RequestInsertVariable()
    {
        if (Surface == EditorSurface.PlainText)
        {
            // Plain mode: the window uses the TextBox selection or prompts.
            VariableNamePromptRequested?.Invoke();
            return;
        }

        if (!ActiveSelectionEmpty)
        {
            // Rich mode with a selection: the bundle names the chip after the
            // selected text (atomic chip wraps the selection).
            SendCommand("insertVariableChip", new { name = "" });
            MarkDirty();
            return;
        }

        VariableNamePromptRequested?.Invoke();
    }

    /// <summary>Insert a named variable (from the prompt) into either surface.</summary>
    public void InsertVariable(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            return;
        }

        if (Surface == EditorSurface.PlainText)
        {
            InsertVariablePlainRequested?.Invoke(name);
            return;
        }

        GetOrCreateVariable(name);
        SendCommand("insertVariableChip", new { name });
        MarkDirty();
    }

    public void InsertSystemMacro(string macro, string? format = null)
    {
        var cleanFormat = string.IsNullOrWhiteSpace(format) ? null : format.Trim();
        if (Surface == EditorSurface.PlainText)
        {
            var token = cleanFormat is null ? $"@{macro}" : $"@{macro}:{cleanFormat}";
            InsertVariablePlainRequested?.Invoke(token);
            return;
        }

        SendCommand("insertMacroChip", new { macro, format = cleanFormat });
        MarkDirty();
    }

    public VariableDefinition GetOrCreateVariable(string name)
    {
        var existing = Variables.FirstOrDefault(v => v.Name == name);
        if (existing is not null)
        {
            return existing;
        }

        var created = new VariableDefinition { Name = name };
        Variables.Add(created);
        return created;
    }

    /// <summary>
    /// Applies flyout edits to the variable and propagates them to every
    /// linked chip occurrence of the original name inside the editor.
    /// </summary>
    public void ApplyChipEdit(string originalName, VariableDefinition updated)
    {
        var stored = Variables.FirstOrDefault(v => v.Name == originalName);
        if (stored is null)
        {
            Variables.Add(updated);
        }
        else if (!ReferenceEquals(stored, updated))
        {
            stored.Name = updated.Name;
            stored.DefaultValue = updated.DefaultValue;
            stored.FieldType = updated.FieldType;
            stored.Choices = updated.Choices;
            stored.IsRequired = updated.IsRequired;
        }

        SendCommand("updateVariableChip", new
        {
            name = originalName,
            newName = updated.Name,
            defaultValue = updated.DefaultValue,
            fieldType = FieldTypeToWire(updated.FieldType),
            choices = updated.Choices,
            required = updated.IsRequired,
        });
        MarkDirty();
    }

    // ------------------------------------------------------------------
    // Save / Copy / Cancel
    // ------------------------------------------------------------------

    public async Task<TemplateRecord> SaveAsync()
    {
        // Flush any pending 150 ms debounced edits from TipTap before saving.
        if (Surface == EditorSurface.RichText && IsEditorReady)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _saveSnapshotTcs = tcs;
            Post(new { type = "requestSnapshot" });
            await Task.WhenAny(tcs.Task, Task.Delay(250));
            _saveSnapshotTcs = null;
        }

        var plainBody = PasteMode == PasteMode.PlainTextCode
            ? MonospaceText
            : _richPlainText;
        var htmlBody = PasteMode == PasteMode.PlainTextCode ? "" : HtmlBody;

        if (string.IsNullOrWhiteSpace(Title))
        {
            Title = GenerateTitle(plainBody);
        }

        if (PasteMode != PasteMode.PlainTextCode)
        {
            SyncVariablesFromHtml(htmlBody);
        }

        var record = _record ?? new TemplateRecord();
        record.Title = Title.Trim();
        record.Tags = Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        record.PasteMode = PasteMode;
        record.EnableVariables = EnableVariables;
        record.PlainTextBody = plainBody;
        record.PlainTextPreview = Truncate(
            plainBody.Replace("\r", " ").Replace("\n", " ").Trim(), 140);
        record.HtmlBody = htmlBody;
        record.Variables = Variables.Select(CloneVariable).ToList();
        record.UpdatedUtc = DateTimeOffset.UtcNow;
        if (_record is null)
        {
            record.CreatedUtc = record.UpdatedUtc;
        }

        await _repository.UpsertAsync(record);
        _record = record;
        IsDirty = false;
        Saved?.Invoke(record);
        return record;
    }

    /// <summary>Copy to Clipboard: draft only — never touches saved storage.</summary>
    public void CopyToClipboard()
    {
        if (PasteMode == PasteMode.PlainTextCode)
        {
            ClipboardCopyRequested?.Invoke(null, MonospaceText);
        }
        else
        {
            ClipboardCopyRequested?.Invoke(HtmlBody, _richPlainText);
        }
    }

    public void Cancel() => CloseRequested?.Invoke();

    public void MarkDirty() => IsDirty = true;

    /// <summary>
    /// Auto-generates a concise title from the first non-empty body line
    /// (~40 chars) when the Title field was left blank on save.
    /// </summary>
    public static string GenerateTitle(string body)
    {
        var line = body
            .Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0);

        if (string.IsNullOrEmpty(line))
        {
            return "Untitled template";
        }

        return line.Length > 40 ? Truncate(line, 40) : line;
    }

    /// <summary>
    /// Ensures every chip present in the HTML has a metadata entry (chips can
    /// also arrive via paste or HTML source edits without opening the flyout).
    /// </summary>
    private void SyncVariablesFromHtml(string html)
    {
        foreach (Match match in Regex.Matches(html, "data-sc-var=\"(?<name>[^\"]+)\""))
        {
            GetOrCreateVariable(match.Groups["name"].Value);
        }
    }

    private static VariableDefinition CloneVariable(VariableDefinition v) => new()
    {
        Name = v.Name,
        Label = v.Label,
        DefaultValue = v.DefaultValue,
        FieldType = v.FieldType,
        Choices = new List<string>(v.Choices),
        IsRequired = v.IsRequired,
    };

    private static string FieldTypeToWire(VariableFieldType type) => type switch
    {
        VariableFieldType.MultiLine => "multi",
        VariableFieldType.Dropdown => "dropdown",
        _ => "single",
    };

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max].TrimEnd() + "…";

    private string PlainTextToRichHtml(string text)
    {
        var sb = new StringBuilder("<p>");
        foreach (var token in VariableScanner.Scan(text ?? string.Empty))
        {
            switch (token)
            {
                case MacroToken macro:
                    sb.Append("<span data-sc-macro=\"")
                        .Append(WebUtility.HtmlEncode(macro.Macro))
                        .Append('"');
                    if (!string.IsNullOrEmpty(macro.Format))
                    {
                        sb.Append(" data-sc-format=\"")
                            .Append(WebUtility.HtmlEncode(macro.Format))
                            .Append('"');
                    }

                    sb.Append(" class=\"sc-chip sc-chip-macro\">")
                        .Append(WebUtility.HtmlEncode(macro.Text))
                        .Append("</span>");
                    break;

                case VariableToken variable:
                    sb.Append("<span data-sc-var=\"")
                        .Append(WebUtility.HtmlEncode(variable.Name))
                        .Append('"');
                    var stored = Variables.FirstOrDefault(
                        v => string.Equals(v.Name, variable.Name, StringComparison.OrdinalIgnoreCase));
                    if (stored is not null)
                    {
                        if (!string.IsNullOrEmpty(stored.DefaultValue))
                        {
                            sb.Append(" data-sc-default=\"")
                                .Append(WebUtility.HtmlEncode(stored.DefaultValue))
                                .Append('"');
                        }

                        sb.Append(" data-sc-type=\"")
                            .Append(FieldTypeToWire(stored.FieldType))
                            .Append('"');
                        if (stored.Choices.Count > 0)
                        {
                            sb.Append(" data-sc-choices=\"")
                                .Append(WebUtility.HtmlEncode(string.Join("|", stored.Choices)))
                                .Append('"');
                        }

                        if (stored.IsRequired)
                        {
                            sb.Append(" data-sc-required=\"true\"");
                        }
                    }

                    sb.Append(" class=\"sc-chip sc-chip-variable\">")
                        .Append(WebUtility.HtmlEncode(variable.Text))
                        .Append("</span>");
                    break;

                default:
                    sb.Append(HtmlEncodeLines(token.Text));
                    break;
            }
        }

        sb.Append("</p>");
        return sb.ToString();
    }

    private static string HtmlEncodeLines(string text) =>
        string.Join("<br />", text
            .Replace("\r", string.Empty)
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Split('\n'));

    private static string? NormalizeFontSizeForToolbar(string? fontSize)
    {
        if (string.IsNullOrEmpty(fontSize))
        {
            return null;
        }

        var match = Regex.Match(fontSize, @"(\d+(?:\.\d+)?)");
        return match.Success ? $"{(int)double.Parse(match.Value, System.Globalization.CultureInfo.InvariantCulture)}pt" : fontSize;
    }

    private void Post(object payload) =>
        PostToWebViewRequested?.Invoke(JsonSerializer.Serialize(payload));

    private static string? GetString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
        && value.GetBoolean();
}
