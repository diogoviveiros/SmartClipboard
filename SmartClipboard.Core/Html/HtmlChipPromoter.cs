using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using SmartClipboard.Core.Templates;
using SmartClipboard.Core.Variables;

namespace SmartClipboard.Core.Html;

/// <summary>
/// Promotes bare <c>{{@macro}}</c> (including <c>{{@clipboard:Title}}</c>) and
/// <c>{{$Variable}}</c> text tokens inside an HTML fragment into TipTap chip
/// <c>&lt;span data-sc-macro="..."&gt;</c> / <c>&lt;span data-sc-var="..."&gt;</c>
/// elements so they render as styled chips in the rich-text editor without
/// altering existing HTML formatting or double-wrapping existing chip spans.
/// </summary>
public static class HtmlChipPromoter
{
    private static readonly HtmlParser Parser = new();

    public static string Promote(string? html, IReadOnlyList<VariableDefinition>? variables = null)
    {
        if (string.IsNullOrEmpty(html) || !html.Contains("{{", StringComparison.Ordinal))
        {
            return html ?? string.Empty;
        }

        var document = Parser.ParseDocument($"<body>{html}</body>");
        var body = document.Body;
        if (body is null)
        {
            return html;
        }

        var definitions = variables?
            .GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var changed = PromoteElementChildren(document, body, definitions);
        return changed ? body.InnerHtml : html;
    }

    private static bool PromoteElementChildren(
        IDocument document,
        IElement parent,
        Dictionary<string, VariableDefinition>? definitions)
    {
        if (parent.HasAttribute("data-sc-macro")
            || parent.HasAttribute("data-sc-var")
            || parent.TagName.Equals("SCRIPT", StringComparison.OrdinalIgnoreCase)
            || parent.TagName.Equals("STYLE", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var changed = false;
        foreach (var child in parent.ChildNodes.ToArray())
        {
            switch (child)
            {
                case IElement element:
                    changed |= PromoteElementChildren(document, element, definitions);
                    break;

                case IText textNode when textNode.Data.Contains("{{", StringComparison.Ordinal):
                    changed |= ReplaceTextNodeIfNeeded(document, parent, textNode, definitions);
                    break;
            }
        }

        return changed;
    }

    private static bool ReplaceTextNodeIfNeeded(
        IDocument document,
        IElement parent,
        IText textNode,
        Dictionary<string, VariableDefinition>? definitions)
    {
        var raw = textNode.Data;
        var tokens = VariableScanner.Scan(raw);
        if (!tokens.Any(t => t is MacroToken or VariableToken))
        {
            return false;
        }

        foreach (var token in tokens)
        {
            switch (token)
            {
                case MacroToken macro:
                    var macroSpan = document.CreateElement("span");
                    macroSpan.SetAttribute("data-sc-macro", macro.Macro);
                    if (!string.IsNullOrEmpty(macro.Format))
                    {
                        macroSpan.SetAttribute("data-sc-format", macro.Format);
                    }

                    macroSpan.SetAttribute("class", "sc-chip sc-chip-macro");
                    macroSpan.TextContent = macro.Text;
                    parent.InsertBefore(macroSpan, textNode);
                    break;

                case VariableToken variable:
                    var varSpan = document.CreateElement("span");
                    varSpan.SetAttribute("data-sc-var", variable.Name);
                    if (definitions is not null && definitions.TryGetValue(variable.Name, out var def))
                    {
                        if (!string.IsNullOrEmpty(def.DefaultValue))
                        {
                            varSpan.SetAttribute("data-sc-default", def.DefaultValue);
                        }

                        varSpan.SetAttribute("data-sc-type", def.FieldType switch
                        {
                            VariableFieldType.MultiLine => "multi",
                            VariableFieldType.Dropdown => "dropdown",
                            _ => "single",
                        });
                        if (def.Choices.Count > 0)
                        {
                            varSpan.SetAttribute("data-sc-choices", string.Join("|", def.Choices));
                        }

                        if (def.IsRequired)
                        {
                            varSpan.SetAttribute("data-sc-required", "true");
                        }
                    }

                    varSpan.SetAttribute("class", "sc-chip sc-chip-variable");
                    varSpan.TextContent = variable.Text;
                    parent.InsertBefore(varSpan, textNode);
                    break;

                default:
                    // Preserve raw source text (including \{{ escapes) verbatim.
                    parent.InsertBefore(document.CreateTextNode(raw.Substring(token.Start, token.Length)), textNode);
                    break;
            }
        }

        parent.RemoveChild(textNode);
        return true;
    }
}
