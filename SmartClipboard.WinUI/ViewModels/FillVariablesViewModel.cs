using CommunityToolkit.Mvvm.ComponentModel;
using SmartClipboard.Core.Templates;
using SmartClipboard.Core.Variables;

namespace SmartClipboard.WinUI.ViewModels;

/// <summary>One Fill Variables input: definition metadata plus live value and validation state.</summary>
public sealed partial class VariableFieldViewModel : ObservableObject
{
    public VariableFieldViewModel(VariableDefinition definition) => Definition = definition;

    public VariableDefinition Definition { get; }

    public string Name => Definition.Name;

    public string Label => string.IsNullOrWhiteSpace(Definition.Label) ? Definition.Name : Definition.Label;

    public bool IsDropdown => Definition.FieldType == VariableFieldType.Dropdown;

    public bool IsMultiLine => Definition.FieldType == VariableFieldType.MultiLine;

    public IReadOnlyList<string> Choices => Definition.Choices;

    public string DefaultValue => Definition.DefaultValue;

    public bool IsRequired => Definition.IsRequired;

    /// <summary>Inline validation message shown under the field while <see cref="HasError"/>.</summary>
    public string ErrorText => $"{Label} is required.";

    [ObservableProperty]
    private string text = "";

    [ObservableProperty]
    private int selectedChoiceIndex = -1;

    [ObservableProperty]
    private bool hasError;

    /// <summary>Current value regardless of control type (dropdowns read the selected choice).</summary>
    public string CurrentValue => IsDropdown
        ? SelectedChoiceIndex >= 0 && SelectedChoiceIndex < Choices.Count
            ? Choices[SelectedChoiceIndex]
            : ""
        : Text;
}

/// <summary>
/// Fill Variables View logic: typed controls per variable (single-line, multi-line,
/// dropdown pre-filled with defaults), required-field validation, substitution
/// through the variable engine, and the plain-text live preview segments.
/// </summary>
public sealed class FillVariablesViewModel
{
    private readonly SystemMacroResolver _macroResolver;

    public FillVariablesViewModel(TemplateRecord record, bool forcePlainText, SystemMacroResolver? macroResolver = null)
    {
        _macroResolver = macroResolver ?? new SystemMacroResolver();
        Record = record;
        ForcePlainText = forcePlainText;
        Fields = BuildFields(record);
    }

    private static List<VariableFieldViewModel> BuildFields(TemplateRecord record)
    {
        var fields = new List<VariableFieldViewModel>();
        if (!record.EnableVariables)
        {
            return fields;
        }

        var extracted = VariableParser.ExtractVariables(record);
        var definitions = extracted.Variables.ToDictionary(v => v.Name, v => v, StringComparer.OrdinalIgnoreCase);
        var clipboardCount = VariableSubstitutor.CountClipboardPlaceholders(record);

        var seenVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Walk the primary body so fields appear in the user's reading order.
        var primaryTokens = !string.IsNullOrWhiteSpace(record.HtmlBody)
            ? VariableSubstitutor.ScanHtmlBody(record.HtmlBody)
            : VariableScanner.Scan(record.PlainTextBody);

        var primaryClipboardTokens = primaryTokens
            .OfType<MacroToken>()
            .Where(m => m.Macro == "clipboard")
            .ToList();
        var unnamedTotal = primaryClipboardTokens.Count(m => string.IsNullOrWhiteSpace(m.Format))
            + Math.Max(0, clipboardCount - primaryClipboardTokens.Count);

        var clipboardIndex = 0;
        var unnamedIndex = 0;

        foreach (var token in primaryTokens)
        {
            switch (token)
            {
                case VariableToken variable when seenVariables.Add(variable.Name)
                    && definitions.TryGetValue(variable.Name, out var def):
                    fields.Add(CreateField(def));
                    break;

                case MacroToken macro when macro.Macro == "clipboard":
                    var customTitle = string.IsNullOrWhiteSpace(macro.Format) ? null : macro.Format.Trim();
                    var label = customTitle
                        ?? (unnamedTotal <= 1 ? "Clipboard" : $"Clipboard {++unnamedIndex}");
                    fields.Add(CreateClipboardField(clipboardIndex++, label));
                    break;
            }
        }

        // Append any variables or clipboard slots that only appeared in the secondary body.
        foreach (var def in extracted.Variables)
        {
            if (seenVariables.Add(def.Name))
            {
                fields.Add(CreateField(def));
            }
        }

        while (clipboardIndex < clipboardCount)
        {
            var label = unnamedTotal <= 1 ? "Clipboard" : $"Clipboard {++unnamedIndex}";
            fields.Add(CreateClipboardField(clipboardIndex++, label));
        }

        return fields;
    }

    private static VariableFieldViewModel CreateField(VariableDefinition definition) =>
        new(definition)
        {
            Text = definition.DefaultValue,
            SelectedChoiceIndex = IndexOfDefault(definition),
        };

    private static VariableFieldViewModel CreateClipboardField(int index, string label)
    {
        var definition = new VariableDefinition
        {
            Name = VariableSubstitutor.ClipboardInputKey(index),
            Label = label,
            DefaultValue = string.Empty,
            FieldType = VariableFieldType.SingleLine,
            IsRequired = false,
        };
        return new VariableFieldViewModel(definition)
        {
            Text = string.Empty,
            SelectedChoiceIndex = -1,
        };
    }

    public TemplateRecord Record { get; }

    /// <summary>Shift + Enter initiated the flow: paste strictly as plain text.</summary>
    public bool ForcePlainText { get; }

    public string Title => Record.Title;

    public IReadOnlyList<VariableFieldViewModel> Fields { get; }

    /// <summary>Marks blank Required fields and returns whether submission may proceed.</summary>
    public bool Validate()
    {
        var valid = true;
        foreach (var field in Fields)
        {
            field.HasError = field.IsRequired && string.IsNullOrWhiteSpace(field.CurrentValue);
            valid &= !field.HasError;
        }

        return valid;
    }

    public void ClearError(VariableFieldViewModel field) => field.HasError = false;

    public Dictionary<string, string?> BuildInputs() =>
        Fields.ToDictionary(f => f.Name, f => (string?)f.CurrentValue, StringComparer.OrdinalIgnoreCase);

    public SubstitutionResult Resolve() =>
        VariableSubstitutor.Resolve(Record, BuildInputs(), _macroResolver);

    public IReadOnlyList<PreviewSegment> BuildLivePreviewSegments() =>
        VariableSubstitutor.BuildLivePreviewSegments(Record, BuildInputs(), _macroResolver);

    private static int IndexOfDefault(VariableDefinition definition)
    {
        if (definition.FieldType != VariableFieldType.Dropdown)
        {
            return -1;
        }

        var index = definition.Choices.FindIndex(
            choice => string.Equals(choice, definition.DefaultValue, StringComparison.Ordinal));
        return index;
    }
}
