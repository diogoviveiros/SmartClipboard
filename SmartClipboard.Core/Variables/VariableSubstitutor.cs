using System.Text;
using System.Text.RegularExpressions;
using SmartClipboard.Core.Templates;

namespace SmartClipboard.Core.Variables;

/// <summary>
/// The two synchronized clipboard flavors produced by one substitution pass.
/// Both are rendered from the same macro snapshot so the HTML and plain-text
/// clipboard formats never disagree.
/// </summary>
public sealed class SubstitutionResult
{
    /// <summary>Rich Text body with escaped values, <c>&lt;br&gt;</c> line breaks, and no editor chip wrappers.</summary>
    public string ResolvedHtml { get; init; } = "";

    /// <summary>Plain Text body with raw (unescaped) values.</summary>
    public string ResolvedPlainText { get; init; } = "";
}

/// <summary>Which kind of text a live-preview segment covers.</summary>
public enum PreviewSegmentKind
{
    /// <summary>Template text shown as-is.</summary>
    Static,

    /// <summary>A substituted variable or macro value, highlighted by the picker.</summary>
    Substituted,
}

/// <summary>One ordered run of the plain-text live preview.</summary>
public sealed record PreviewSegment(PreviewSegmentKind Kind, string Text);

/// <summary>
/// Resolves Template Variables and System Macros into final Rich Text HTML and
/// Plain Text outputs. Values are HTML-escaped (<c>&amp; &lt; &gt; " '</c>) with
/// <c>\r?\n</c> converted to <c>&lt;br&gt;</c> in the HTML flavor, TipTap editor
/// chip wrappers are unwrapped, and all macro values come from a single snapshot.
/// </summary>
public static partial class VariableSubstitutor
{
    // TipTap serializes variable/macro chips as inline spans; the final paste
    // HTML must carry clean inline text instead of leftover chip markup.
    [GeneratedRegex(@"<span\b[^>]*\bdata-sc-(?:var|macro)\b[^>]*>(.*?)</span>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ChipWrapperPattern();

    /// <summary>Input-dictionary key for the 0-based <paramref name="occurrenceIndex"/>th <c>{{@clipboard}}</c> placeholder.</summary>
    public static string ClipboardInputKey(int occurrenceIndex) => $"@clipboard#{occurrenceIndex}";

    /// <summary>
    /// Counts how many <c>{{@clipboard}}</c> placeholders appear in <paramref name="template"/>
    /// (taking the max across Rich Text and Plain Text bodies so both stay aligned).
    /// Returns 0 when <see cref="TemplateRecord.EnableVariables"/> is false.
    /// </summary>
    public static int CountClipboardPlaceholders(TemplateRecord template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (!template.EnableVariables)
        {
            return 0;
        }

        var htmlCount = VariableScanner.Scan(UnwrapChips(template.HtmlBody))
            .OfType<MacroToken>()
            .Count(m => m.Macro == "clipboard");
        var plainCount = VariableScanner.Scan(template.PlainTextBody)
            .OfType<MacroToken>()
            .Count(m => m.Macro == "clipboard");
        return Math.Max(htmlCount, plainCount);
    }

    /// <summary>
    /// Scans <paramref name="html"/> after stripping TipTap chip wrapper spans so
    /// callers can inspect tokens in appearance order.
    /// </summary>
    public static IReadOnlyList<TemplateToken> ScanHtmlBody(string html) =>
        VariableScanner.Scan(UnwrapChips(html ?? string.Empty));

    /// <summary>
    /// Resolves both template bodies. When Enable Variables is off, the bodies are
    /// returned verbatim with no parsing at all.
    /// </summary>
    public static SubstitutionResult Resolve(
        TemplateRecord template,
        IReadOnlyDictionary<string, string?> userInputs,
        SystemMacroResolver macroResolver)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(userInputs);
        ArgumentNullException.ThrowIfNull(macroResolver);

        if (!template.EnableVariables)
        {
            return new SubstitutionResult
            {
                ResolvedHtml = template.HtmlBody,
                ResolvedPlainText = template.PlainTextBody,
            };
        }

        var inputs = ToCaseInsensitive(userInputs);
        var definitions = VariableValueHelper.BuildDefinitionIndex(template);
        var htmlTokens = VariableScanner.Scan(UnwrapChips(template.HtmlBody));
        var plainTokens = VariableScanner.Scan(template.PlainTextBody);
        var snapshot = macroResolver.CreateSnapshot(CollectMacros(htmlTokens, plainTokens));

        return new SubstitutionResult
        {
            ResolvedHtml = RenderHtml(htmlTokens, inputs, definitions, snapshot),
            ResolvedPlainText = RenderPlainText(plainTokens, inputs, definitions, snapshot),
        };
    }

    /// <summary>
    /// Builds the ordered static/substituted runs for the native Fill Variables
    /// View live preview from the plain-text body, without any HTML rendering.
    /// </summary>
    public static IReadOnlyList<PreviewSegment> BuildLivePreviewSegments(
        TemplateRecord template,
        IReadOnlyDictionary<string, string?> userInputs,
        SystemMacroResolver macroResolver)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(userInputs);
        ArgumentNullException.ThrowIfNull(macroResolver);

        if (!template.EnableVariables)
        {
            return [new PreviewSegment(PreviewSegmentKind.Static, template.PlainTextBody)];
        }

        var inputs = ToCaseInsensitive(userInputs);
        var definitions = VariableValueHelper.BuildDefinitionIndex(template);
        var tokens = VariableScanner.Scan(template.PlainTextBody);
        var snapshot = macroResolver.CreateSnapshot(CollectMacros(tokens));

        var segments = new List<PreviewSegment>(tokens.Count);
        var clipboardIndex = 0;
        foreach (var token in tokens)
        {
            switch (token)
            {
                case VariableToken variable:
                    segments.Add(new PreviewSegment(
                        PreviewSegmentKind.Substituted,
                        VariableValueHelper.ResolveValue(variable, inputs, definitions)));
                    break;

                case MacroToken macro:
                    segments.Add(new PreviewSegment(
                        PreviewSegmentKind.Substituted,
                        ResolveMacroValue(macro, ref clipboardIndex, inputs, snapshot)));
                    break;

                default:
                    segments.Add(new PreviewSegment(PreviewSegmentKind.Static, token.Text));
                    break;
            }
        }

        return segments;
    }

    private static string RenderHtml(
        IReadOnlyList<TemplateToken> tokens,
        IReadOnlyDictionary<string, string?> inputs,
        Dictionary<string, VariableDefinition> definitions,
        MacroSnapshot snapshot)
    {
        var builder = new StringBuilder();
        var clipboardIndex = 0;
        foreach (var token in tokens)
        {
            switch (token)
            {
                case VariableToken variable:
                    builder.Append(HtmlEscapeHelper.EscapeForHtml(
                        VariableValueHelper.ResolveValue(variable, inputs, definitions)));
                    break;

                case MacroToken macro:
                    builder.Append(HtmlEscapeHelper.EscapeForHtml(
                        ResolveMacroValue(macro, ref clipboardIndex, inputs, snapshot)));
                    break;

                default:
                    builder.Append(token.Text);
                    break;
            }
        }

        return builder.ToString();
    }

    private static string RenderPlainText(
        IReadOnlyList<TemplateToken> tokens,
        IReadOnlyDictionary<string, string?> inputs,
        Dictionary<string, VariableDefinition> definitions,
        MacroSnapshot snapshot)
    {
        var builder = new StringBuilder();
        var clipboardIndex = 0;
        foreach (var token in tokens)
        {
            switch (token)
            {
                case VariableToken variable:
                    builder.Append(VariableValueHelper.ResolveValue(variable, inputs, definitions));
                    break;

                case MacroToken macro:
                    builder.Append(ResolveMacroValue(macro, ref clipboardIndex, inputs, snapshot));
                    break;

                default:
                    builder.Append(token.Text);
                    break;
            }
        }

        return builder.ToString();
    }

    private static string ResolveMacroValue(
        MacroToken macro,
        ref int clipboardIndex,
        IReadOnlyDictionary<string, string?> inputs,
        MacroSnapshot snapshot)
    {
        if (macro.Macro == "clipboard")
        {
            var indexedKey = ClipboardInputKey(clipboardIndex++);
            if (inputs.TryGetValue(indexedKey, out var indexedValue))
            {
                return indexedValue ?? "";
            }

            if (inputs.TryGetValue("@clipboard", out var sharedValue))
            {
                return sharedValue ?? "";
            }
        }

        return snapshot.Resolve(macro);
    }

    private static IEnumerable<MacroToken> CollectMacros(params IReadOnlyList<TemplateToken>[] tokenLists) =>
        tokenLists.SelectMany(tokens => tokens).OfType<MacroToken>();

    private static string UnwrapChips(string html) => ChipWrapperPattern().Replace(html, "$1");

    private static Dictionary<string, string?> ToCaseInsensitive(IReadOnlyDictionary<string, string?> userInputs) =>
        userInputs.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
}
