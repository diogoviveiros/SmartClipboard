using SmartClipboard.Core.Variables;

namespace SmartClipboard.Core.Tests;

public sealed class VariableScannerTests
{
    [Fact]
    public void SpecExample_ExtractsVariablesAndMacroAndIgnoresCodeBraces()
    {
        var tokens = VariableScanner.Scan(
            "Hello {{$Customer Name}}, ticket {{$SR Number}} opened on {{@date:yyyy-MM-dd}} with ${{ github.sha }} and {{mustache}}");

        var variables = tokens.OfType<VariableToken>().Select(t => t.Name).ToList();
        var macros = tokens.OfType<MacroToken>().ToList();

        Assert.Equal(new[] { "Customer Name", "SR Number" }, variables);
        var macro = Assert.Single(macros);
        Assert.Equal("date", macro.Macro);
        Assert.Equal("yyyy-MM-dd", macro.Format);

        var literals = string.Concat(tokens.OfType<LiteralToken>().Select(t => t.Text));
        Assert.Contains("${{ github.sha }}", literals);
        Assert.Contains("{{mustache}}", literals);
    }

    [Theory]
    [InlineData("{{mustache}}")]
    [InlineData("{{ name }}")]
    [InlineData("${{ github.sha }}")]
    [InlineData("${{ needs.build.outputs.hash }}")]
    [InlineData("{\"key\": \"value\"}")]
    [InlineData("${variable}")]
    [InlineData("{{#if x}} {{/if}} {{#each items}}")]
    [InlineData("{% jinja %}")]
    public void CodeTemplateBraces_StayLiteral(string text)
    {
        var tokens = VariableScanner.Scan(text);

        Assert.All(tokens, token => Assert.IsType<LiteralToken>(token));
        Assert.Equal(text, string.Concat(tokens.Select(t => t.Text)));
    }

    [Theory]
    [InlineData("{{${{foo}}}}")]
    [InlineData("{{$a{{b}}")]
    [InlineData("{{$a}}}}{{$b}}")]
    public void NestedOrUnbalancedBraces_BehaveDeterministically(string text)
    {
        var tokens = VariableScanner.Scan(text);

        // No token may contain a brace inside its name, and the scan never throws.
        Assert.All(tokens.OfType<VariableToken>(), t => Assert.DoesNotContain("{", t.Name));
        Assert.Equal(text, string.Concat(tokens.Select(t => t.Text)));
    }

    [Fact]
    public void EscapedVariable_IsLiteralWithoutBackslash()
    {
        var tokens = VariableScanner.Scan(@"\{{$NotAVariable}}");

        Assert.All(tokens, token => Assert.IsType<LiteralToken>(token));
        Assert.Equal("{{$NotAVariable}}", string.Concat(tokens.Select(t => t.Text)));
    }

    [Fact]
    public void EscapedMacro_IsLiteralWithoutBackslash()
    {
        var tokens = VariableScanner.Scan(@"prefix \{{@date}} suffix");

        Assert.DoesNotContain(tokens.OfType<MacroToken>(), _ => true);
        Assert.Equal("prefix {{@date}} suffix", string.Concat(tokens.Select(t => t.Text)));
    }

    [Fact]
    public void EscapedToken_KeepsSourcePositionOfBackslashRun()
    {
        var tokens = VariableScanner.Scan(@"x\{{$y}}");

        Assert.Equal(1, tokens[1].Start);
        Assert.Equal(4, tokens[1].Length);
        Assert.Equal("{{$", tokens[1].Text);
    }

    [Theory]
    [InlineData("{{@date}}", "date", null)]
    [InlineData("{{@time}}", "time", null)]
    [InlineData("{{@clipboard}}", "clipboard", null)]
    [InlineData("{{@clipboard:Customer Name}}", "clipboard", "Customer Name")]
    [InlineData("{{@date:yyyy-MM-dd}}", "date", "yyyy-MM-dd")]
    [InlineData("{{@time:HH:mm}}", "time", "HH:mm")]
    [InlineData("{{@DATE}}", "date", null)]
    public void KnownMacros_AreTokenized(string text, string macro, string? format)
    {
        var token = Assert.IsType<MacroToken>(Assert.Single(VariableScanner.Scan(text)));

        Assert.Equal(macro, token.Macro);
        Assert.Equal(format, token.Format);
    }

    [Theory]
    [InlineData("{{@dte}}")]
    [InlineData("{{@weather}}")]
    [InlineData("{{@ }}")]
    public void UnknownMacros_StayLiteral(string text)
    {
        var tokens = VariableScanner.Scan(text);

        Assert.All(tokens, token => Assert.IsType<LiteralToken>(token));
    }

    [Theory]
    [InlineData("{{$}}")]
    [InlineData("{{$   }}")]
    [InlineData("{{$unterminated")]
    [InlineData("{{$multi\nline}}")]
    public void InvalidVariableTokens_StayLiteral(string text)
    {
        var tokens = VariableScanner.Scan(text);

        Assert.All(tokens, token => Assert.IsType<LiteralToken>(token));
    }

    [Fact]
    public void VariableName_IsTrimmedAndRawTextPreserved()
    {
        var token = Assert.IsType<VariableToken>(Assert.Single(VariableScanner.Scan("{{$ Customer Name }}")));

        Assert.Equal("Customer Name", token.Name);
        Assert.Equal("{{$ Customer Name }}", token.Text);
    }

    [Fact]
    public void VariableName_AtHundredChars_IsTokenized()
    {
        var name = new string('n', VariableScanner.MaxVariableNameLength);

        Assert.Single(VariableScanner.Scan("{{$" + name + "}}").OfType<VariableToken>());
    }

    [Fact]
    public void VariableName_OverHundredChars_IsLiteral()
    {
        var name = new string('n', VariableScanner.MaxVariableNameLength + 1);

        var tokens = VariableScanner.Scan("{{$" + name + "}}");

        Assert.DoesNotContain(tokens.OfType<VariableToken>(), _ => true);
    }

    [Fact]
    public void EmptyText_ProducesNoTokens()
    {
        Assert.Empty(VariableScanner.Scan(""));
    }
}
