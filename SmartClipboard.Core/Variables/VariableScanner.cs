namespace SmartClipboard.Core.Variables;

/// <summary>
/// Hand-written single-pass O(n) tokenizer for the collision-resistant variable
/// syntax: <c>{{$Name}}</c> Template Variables, <c>{{@date}}</c>, <c>{{@time}</c>
/// (with optional <c>:format</c>), <c>{{@clipboard}}</c> System Macros, and
/// <c>\{{$</c> / <c>\{{@</c> escapes. Bare <c>{{...}}</c> (Mustache/Jinja) and
/// <c>${{...}}</c> (GitHub Actions) sequences stay literal, and unknown
/// <c>{{@name}}</c> macros are left as literal text for forward compatibility.
/// </summary>
public static class VariableScanner
{
    /// <summary>Maximum number of characters allowed inside a <c>{{$...}}</c> name.</summary>
    public const int MaxVariableNameLength = 100;

    /// <summary>
    /// Scans <paramref name="text"/> left to right and returns the ordered token
    /// stream. Adjacent literal characters are merged into one <see cref="LiteralToken"/>.
    /// </summary>
    public static IReadOnlyList<TemplateToken> Scan(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var tokens = new List<TemplateToken>();
        var literalStart = 0;

        void FlushLiteral(int end)
        {
            if (end > literalStart)
            {
                tokens.Add(new LiteralToken(literalStart, end - literalStart, text[literalStart..end]));
            }
        }

        var i = 0;
        while (i < text.Length)
        {
            // Escapes: \{{$ and \{{@ emit the following three characters as literal text.
            if (text[i] == '\\' && i + 3 < text.Length && text[i + 1] == '{' && text[i + 2] == '{'
                && (text[i + 3] == '$' || text[i + 3] == '@'))
            {
                FlushLiteral(i);
                tokens.Add(new LiteralToken(i, 4, text.Substring(i + 1, 3)));
                i += 4;
                literalStart = i;
                continue;
            }

            if (text[i] == '{' && i + 2 < text.Length && text[i + 1] == '{')
            {
                if (text[i + 2] == '$' && TryMatchVariable(text, i, out var variable))
                {
                    FlushLiteral(i);
                    tokens.Add(variable);
                    i += variable.Length;
                    literalStart = i;
                    continue;
                }

                if (text[i + 2] == '@' && TryMatchMacro(text, i, out var macro))
                {
                    FlushLiteral(i);
                    tokens.Add(macro);
                    i += macro.Length;
                    literalStart = i;
                    continue;
                }
            }

            i++;
        }

        FlushLiteral(text.Length);
        return tokens;
    }

    private static bool TryMatchVariable(string text, int start, out VariableToken token)
    {
        var j = start + 3;
        while (j < text.Length)
        {
            var c = text[j];
            if (c == '}' && j + 1 < text.Length && text[j + 1] == '}')
            {
                var raw = text[(start + 3)..j];
                var name = raw.Trim();
                if (name.Length > 0 && raw.Length <= MaxVariableNameLength)
                {
                    token = new VariableToken(start, j + 2 - start, text[start..(j + 2)], name);
                    return true;
                }

                token = null!;
                return false;
            }

            // Braces and newlines can never appear inside a variable name.
            if (c is '{' or '}' or '\n' or '\r' || j - (start + 3) >= MaxVariableNameLength)
            {
                token = null!;
                return false;
            }

            j++;
        }

        token = null!;
        return false;
    }

    private static bool TryMatchMacro(string text, int start, out MacroToken token)
    {
        token = null!;

        var j = start + 3;
        while (j < text.Length)
        {
            var c = text[j];
            if (c == '}' && j + 1 < text.Length && text[j + 1] == '}')
            {
                var raw = text[(start + 3)..j];
                var separator = raw.IndexOf(':');
                var name = (separator < 0 ? raw : raw[..separator]).Trim();
                var format = separator < 0 ? null : raw[(separator + 1)..].Trim();
                if (format is not null && format.Length == 0)
                {
                    format = null;
                }

                // Only the three known macros become tokens; typos like {{@dte}}
                // stay literal so future macros and stray text never crash.
                // Clipboard macros accept an optional custom prompt title via {{@clipboard:Title}}.
                var known = name.Equals("date", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("time", StringComparison.OrdinalIgnoreCase)
                    || (name.Equals("clipboard", StringComparison.OrdinalIgnoreCase)
                        && (format is null || format.Length <= MaxVariableNameLength));
                if (!known)
                {
                    return false;
                }

                token = new MacroToken(start, j + 2 - start, text[start..(j + 2)], name.ToLowerInvariant(), format);
                return true;
            }

            if (c is '{' or '}' or '\n' or '\r')
            {
                return false;
            }

            j++;
        }

        return false;
    }
}
