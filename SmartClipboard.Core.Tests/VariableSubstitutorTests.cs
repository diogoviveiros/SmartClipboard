using System.Globalization;
using SmartClipboard.Core.Templates;
using SmartClipboard.Core.Variables;

namespace SmartClipboard.Core.Tests;

public sealed class VariableSubstitutorTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 20, 14, 34, 5, TimeSpan.Zero);
    private static readonly CultureInfo EnUs = CultureInfo.GetCultureInfo("en-US");

    private static SystemMacroResolver Resolver(IClipboardTextProvider? clipboard = null) =>
        new(new FixedTimeProvider(FixedNow), EnUs, clipboard);

    [Fact]
    public void SpecialCharactersAndLineBreaks_DoNotBreakHtml()
    {
        var template = new TemplateRecord
        {
            HtmlBody = "<p>Hi {{$Department}}!</p>",
            PlainTextBody = "Hi {{$Department}}!",
        };
        var inputs = new Dictionary<string, string?> { ["Department"] = "R&D <Team>\nLine 2" };

        var result = VariableSubstitutor.Resolve(template, inputs, Resolver());

        Assert.Equal("<p>Hi R&amp;D &lt;Team&gt;<br>Line 2!</p>", result.ResolvedHtml);
        Assert.Equal("Hi R&D <Team>\nLine 2!", result.ResolvedPlainText);
    }

    [Fact]
    public void Quotes_AreEscapedInHtmlOnly()
    {
        var template = new TemplateRecord
        {
            HtmlBody = "<p>{{$Note}}</p>",
            PlainTextBody = "{{$Note}}",
        };
        var inputs = new Dictionary<string, string?> { ["Note"] = "say \"hi\" & 'bye'" };

        var result = VariableSubstitutor.Resolve(template, inputs, Resolver());

        Assert.Equal("<p>say &quot;hi&quot; &amp; &#39;bye&#39;</p>", result.ResolvedHtml);
        Assert.Equal("say \"hi\" & 'bye'", result.ResolvedPlainText);
    }

    [Fact]
    public void CustomDateFormatAndClipboardMacro_ResolveTogether()
    {
        var template = new TemplateRecord
        {
            PlainTextBody = "[{{@date:yyyy-MM-dd}}] {{@clipboard}}",
        };

        var result = VariableSubstitutor.Resolve(
            template, new Dictionary<string, string?>(), Resolver(new FixedClipboardTextProvider("ERR-404")));

        Assert.Equal("[2026-12-20] ERR-404", result.ResolvedPlainText);
    }

    [Fact]
    public void VariableChipWrappers_AreUnwrappedInHtml()
    {
        var template = new TemplateRecord
        {
            HtmlBody = "<p>Hi <span data-sc-var=\"Customer Name\">{{$Customer Name}}</span>, thanks!</p>",
        };
        var inputs = new Dictionary<string, string?> { ["Customer Name"] = "Ada" };

        var result = VariableSubstitutor.Resolve(template, inputs, Resolver());

        Assert.Equal("<p>Hi Ada, thanks!</p>", result.ResolvedHtml);
    }

    [Fact]
    public void MacroChipWrappers_AreUnwrappedInHtml()
    {
        var template = new TemplateRecord
        {
            HtmlBody = """<p><span data-sc-macro="date" data-sc-format="yyyy-MM-dd">{{@date:yyyy-MM-dd}}</span></p>""",
        };

        var result = VariableSubstitutor.Resolve(template, new Dictionary<string, string?>(), Resolver());

        Assert.Equal("<p>2026-12-20</p>", result.ResolvedHtml);
    }

    [Fact]
    public void ClipboardContent_IsHtmlEscapedInRichText()
    {
        var template = new TemplateRecord
        {
            HtmlBody = "<pre>{{@clipboard}}</pre>",
        };

        var result = VariableSubstitutor.Resolve(
            template, new Dictionary<string, string?>(), Resolver(new FixedClipboardTextProvider("a<b & c")));

        Assert.Equal("<pre>a&lt;b &amp; c</pre>", result.ResolvedHtml);
    }

    [Fact]
    public void HtmlAndPlainText_StayConsistent()
    {
        var template = new TemplateRecord
        {
            HtmlBody = "<p>{{$Name}} at {{@date:yyyy-MM-dd}}: {{@clipboard}}</p>",
            PlainTextBody = "{{$Name}} at {{@date:yyyy-MM-dd}}: {{@clipboard}}",
        };
        var inputs = new Dictionary<string, string?> { ["Name"] = "Ada" };
        var clipboard = new FixedClipboardTextProvider("ERR-404");

        var result = VariableSubstitutor.Resolve(template, inputs, Resolver(clipboard));

        Assert.Equal("<p>Ada at 2026-12-20: ERR-404</p>", result.ResolvedHtml);
        Assert.Equal("Ada at 2026-12-20: ERR-404", result.ResolvedPlainText);
        Assert.Equal(1, clipboard.Calls);
    }

    [Fact]
    public void EscapedToken_IsOutputAsLiteralWithoutBackslash()
    {
        var template = new TemplateRecord
        {
            HtmlBody = "<p>\\{{$NotAVariable}}</p>",
            PlainTextBody = @"\{{$NotAVariable}}",
        };

        var result = VariableSubstitutor.Resolve(template, new Dictionary<string, string?>(), Resolver());

        Assert.Equal("<p>{{$NotAVariable}}</p>", result.ResolvedHtml);
        Assert.Equal("{{$NotAVariable}}", result.ResolvedPlainText);
    }

    [Fact]
    public void BlankOptionalVariable_ResolvesToEmptyString()
    {
        var template = new TemplateRecord
        {
            PlainTextBody = "Note: [{{$CC Note}}]",
        };
        var inputs = new Dictionary<string, string?> { ["CC Note"] = "" };

        var result = VariableSubstitutor.Resolve(template, inputs, Resolver());

        Assert.Equal("Note: []", result.ResolvedPlainText);
    }

    [Fact]
    public void MissingInput_FallsBackToStoredDefault()
    {
        var template = new TemplateRecord
        {
            PlainTextBody = "Hi {{$Name}}",
            Variables = { new VariableDefinition { Name = "Name", DefaultValue = "there" } },
        };

        var result = VariableSubstitutor.Resolve(template, new Dictionary<string, string?>(), Resolver());

        Assert.Equal("Hi there", result.ResolvedPlainText);
    }

    [Fact]
    public void DisabledTemplate_IsReturnedVerbatim()
    {
        var template = new TemplateRecord
        {
            EnableVariables = false,
            HtmlBody = "<p>Hi {{$Customer}} on {{@date}}</p>",
            PlainTextBody = "Hi {{$Customer}} on {{@date}}",
        };

        var result = VariableSubstitutor.Resolve(template, new Dictionary<string, string?>(), Resolver());

        Assert.Equal(template.HtmlBody, result.ResolvedHtml);
        Assert.Equal(template.PlainTextBody, result.ResolvedPlainText);
    }

    [Fact]
    public void InputLookup_IsCaseInsensitive()
    {
        var template = new TemplateRecord
        {
            PlainTextBody = "Hi {{$Name}}",
        };
        var inputs = new Dictionary<string, string?> { ["NAME"] = "Ada" };

        var result = VariableSubstitutor.Resolve(template, inputs, Resolver());

        Assert.Equal("Hi Ada", result.ResolvedPlainText);
    }

    [Fact]
    public void MultipleClipboardPlaceholders_ReplaceEachOccurrenceIndependently()
    {
        var template = new TemplateRecord
        {
            HtmlBody = "<p>First: <span data-sc-macro=\"clipboard\">{{@clipboard}}</span>, Second: <span data-sc-macro=\"clipboard\">{{@clipboard}}</span></p>",
            PlainTextBody = "First: {{@clipboard}}, Second: {{@clipboard}}",
        };
        var inputs = new Dictionary<string, string?>
        {
            [VariableSubstitutor.ClipboardInputKey(0)] = "Alpha <1>",
            [VariableSubstitutor.ClipboardInputKey(1)] = "Beta & 2",
        };

        Assert.Equal(2, VariableSubstitutor.CountClipboardPlaceholders(template));
        var result = VariableSubstitutor.Resolve(template, inputs, Resolver(new FixedClipboardTextProvider("Original")));

        Assert.Equal("<p>First: Alpha &lt;1&gt;, Second: Beta &amp; 2</p>", result.ResolvedHtml);
        Assert.Equal("First: Alpha <1>, Second: Beta & 2", result.ResolvedPlainText);
    }

    [Fact]
    public void LivePreviewSegments_ReflectClipboardOverrides()
    {
        var template = new TemplateRecord
        {
            PlainTextBody = "A={{@clipboard}}, B={{@clipboard}}",
        };
        var inputs = new Dictionary<string, string?>
        {
            [VariableSubstitutor.ClipboardInputKey(0)] = "One",
            [VariableSubstitutor.ClipboardInputKey(1)] = "Two",
        };

        var segments = VariableSubstitutor.BuildLivePreviewSegments(template, inputs, Resolver());

        Assert.Equal("A=One, B=Two", string.Concat(segments.Select(s => s.Text)));
    }

    [Fact]
    public void NamedClipboardPlaceholders_ResolveIndependently()
    {
        var template = new TemplateRecord
        {
            HtmlBody = "<p><span data-sc-macro=\"clipboard\" data-sc-format=\"Customer\">{{@clipboard:Customer}}</span>: <span data-sc-macro=\"clipboard\">{{@clipboard}}</span></p>",
            PlainTextBody = "{{@clipboard:Customer}}: {{@clipboard}}",
        };
        var inputs = new Dictionary<string, string?>
        {
            [VariableSubstitutor.ClipboardInputKey(0)] = "Contoso",
            [VariableSubstitutor.ClipboardInputKey(1)] = "Ticket #42",
        };

        Assert.Equal(2, VariableSubstitutor.CountClipboardPlaceholders(template));
        var result = VariableSubstitutor.Resolve(template, inputs, Resolver());

        Assert.Equal("<p>Contoso: Ticket #42</p>", result.ResolvedHtml);
        Assert.Equal("Contoso: Ticket #42", result.ResolvedPlainText);
    }
}

public sealed class LivePreviewSegmentTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 20, 14, 34, 5, TimeSpan.Zero);
    private static readonly CultureInfo EnUs = CultureInfo.GetCultureInfo("en-US");

    private static SystemMacroResolver Resolver() => new(new FixedTimeProvider(FixedNow), EnUs);

    [Fact]
    public void FilledVariable_ProducesSubstitutedSegment()
    {
        var template = new TemplateRecord
        {
            PlainTextBody = "Ticket {{$SR Number}} closed",
        };
        var inputs = new Dictionary<string, string?> { ["SR Number"] = "SR-9912" };

        var segments = VariableSubstitutor.BuildLivePreviewSegments(template, inputs, Resolver());

        Assert.Equal(
            new (PreviewSegmentKind, string)[]
            {
                (PreviewSegmentKind.Static, "Ticket "),
                (PreviewSegmentKind.Substituted, "SR-9912"),
                (PreviewSegmentKind.Static, " closed"),
            },
            segments.Select(s => (s.Kind, s.Text)));
    }

    [Fact]
    public void DefaultAndBlankTokens_ProduceDefaultAndEmptySubstitutedSegments()
    {
        var template = new TemplateRecord
        {
            PlainTextBody = "{{$Name}} / {{$CC Note}}",
            Variables = { new VariableDefinition { Name = "Name", DefaultValue = "Ada" } },
        };
        var inputs = new Dictionary<string, string?> { ["CC Note"] = "" };

        var segments = VariableSubstitutor.BuildLivePreviewSegments(template, inputs, Resolver());

        Assert.Equal(
            new (PreviewSegmentKind, string)[]
            {
                (PreviewSegmentKind.Substituted, "Ada"),
                (PreviewSegmentKind.Static, " / "),
                (PreviewSegmentKind.Substituted, ""),
            },
            segments.Select(s => (s.Kind, s.Text)));
    }

    [Fact]
    public void MacroTokens_ProduceResolvedSubstitutedSegments()
    {
        var template = new TemplateRecord
        {
            PlainTextBody = "Logged at {{@date}}",
        };

        var segments = VariableSubstitutor.BuildLivePreviewSegments(template, new Dictionary<string, string?>(), Resolver());

        Assert.Equal(
            new (PreviewSegmentKind, string)[]
            {
                (PreviewSegmentKind.Static, "Logged at "),
                (PreviewSegmentKind.Substituted, "12/20/2026"),
            },
            segments.Select(s => (s.Kind, s.Text)));
    }

    [Fact]
    public void DisabledTemplate_ProducesSingleStaticSegment()
    {
        var template = new TemplateRecord
        {
            EnableVariables = false,
            PlainTextBody = "Hi {{$Customer}} on {{@date}}",
        };

        var segments = VariableSubstitutor.BuildLivePreviewSegments(template, new Dictionary<string, string?>(), Resolver());

        var segment = Assert.Single(segments);
        Assert.Equal(PreviewSegmentKind.Static, segment.Kind);
        Assert.Equal(template.PlainTextBody, segment.Text);
    }

    [Fact]
    public void Segments_ConcatenateToFullPreviewText()
    {
        var template = new TemplateRecord
        {
            PlainTextBody = "Hi {{$Name}}, ticket {{$SR Number}}",
        };
        var inputs = new Dictionary<string, string?> { ["Name"] = "Ada", ["SR Number"] = "SR-9912" };

        var segments = VariableSubstitutor.BuildLivePreviewSegments(template, inputs, Resolver());

        Assert.Equal("Hi Ada, ticket SR-9912", string.Concat(segments.Select(s => s.Text)));
    }
}
