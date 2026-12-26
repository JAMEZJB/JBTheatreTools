using System.Text;

namespace JBTheatreTools.Tests;

/// <summary>C# source as the wiring tests read it: comments taken out and every space and line break outside string and
/// character literals dropped, so a call that is only commented out is gone, and a reformat (other spacing, other line
/// breaks) reads the same. Literals are kept as written, and what is inside one is never taken for code: a search never
/// matches inside a literal, and a brace inside one never opens or closes a block.</summary>
internal sealed class CSharpSource
{
    /// <summary>The squashed code.</summary>
    public string Code { get; }
    /// <summary>For each character of <see cref="Code"/>: true inside a literal (between its quotes).</summary>
    private readonly bool[] _literal;

    private CSharpSource(string code, bool[] literal) { Code = code; _literal = literal; }

    public static CSharpSource Read(string path) => Parse(File.ReadAllText(path));

    /// <summary>The main window's source, whichever of its files a piece of it is in (MainForm.cs and MainForm.*.cs).</summary>
    public static CSharpSource Window(string folder) => Joined(folder, "MainForm*.cs");
    /// <summary>The pages' source (SettingsPages.cs and SettingsPages.*.cs).</summary>
    public static CSharpSource Pages(string folder) => Joined(folder, "SettingsPages*.cs");
    private static CSharpSource Joined(string folder, string files) =>
        Parse(string.Join("\n", Directory.GetFiles(folder, files).OrderBy(f => f, StringComparer.Ordinal).Select(File.ReadAllText)));

    public static CSharpSource Parse(string text)
    {
        var code = new StringBuilder(text.Length);
        var literal = new List<bool>(text.Length);
        void Emit(char c, bool inLiteral) { code.Append(c); literal.Add(inLiteral); }
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '/' && At(text, i + 1) == '/') { while (i < text.Length && text[i] != '\n') i++; continue; }
            if (c == '/' && At(text, i + 1) == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) throw new FormatException("a comment never ends");
                i = end + 2;
                continue;
            }
            if (char.IsWhiteSpace(c)) { i++; continue; }
            int stop = LiteralEnd(text, i, out int open, out int close);
            if (stop > i)
            {
                // Its opening delimiter and closing quote(s) are code; what is between them is literal.
                for (int k = i; k < stop; k++) Emit(text[k], k >= i + open && k < stop - close);
                i = stop;
                continue;
            }
            Emit(c, false);
            i++;
        }
        return new CSharpSource(code.ToString(), literal.ToArray());
    }

    private static char At(string s, int i) => i < s.Length ? s[i] : '\0';

    /// <summary>When a string or character literal starts at <paramref name="i"/>: the index just past it, with the
    /// lengths of its opening delimiter and closing quote(s). Otherwise <paramref name="i"/>.</summary>
    private static int LiteralEnd(string s, int i, out int open, out int close)
    {
        open = close = 0;
        int p = i;
        bool interpolated = false, verbatim = false;
        int dollars = 0;
        while (p < s.Length && (s[p] == '$' || s[p] == '@'))
        {
            if (s[p] == '$') { interpolated = true; dollars++; } else verbatim = true;
            p++;
        }
        if (p < s.Length && s[p] == '\'' && p == i)
        {
            // 'x', '\n', '\'', '{'
            int q = p + 1;
            if (At(s, q) == '\\') q += 2; else q += 1;
            while (q < s.Length && s[q] != '\'') q++;
            open = 1; close = 1;
            return q + 1;
        }
        if (p >= s.Length || s[p] != '"' || p - i > 3) return i;
        int quotes = 0;
        while (p + quotes < s.Length && s[p + quotes] == '"') quotes++;
        if (quotes >= 3 && !verbatim)
        {
            // Raw string: ends at the same run of quotes. Holes in an interpolated raw string are kept as literal too.
            var fence = new string('"', quotes);
            int end = s.IndexOf(fence, p + quotes, StringComparison.Ordinal);
            if (end < 0) throw new FormatException("a raw string never ends");
            open = p - i + quotes; close = quotes;
            return end + quotes;
        }
        open = p - i + 1; close = 1;
        int j = p + 1;
        while (j < s.Length)
        {
            char c = s[j];
            if (!verbatim && c == '\\') { j += 2; continue; }
            if (c == '"')
            {
                if (verbatim && At(s, j + 1) == '"') { j += 2; continue; }
                return j + 1;
            }
            if (interpolated && c == '{')
            {
                if (At(s, j + 1) == '{' && dollars == 1) { j += 2; continue; }
                // A hole: code up to its closing brace, which may hold literals of its own.
                int depth = 0;
                while (j < s.Length)
                {
                    int inner = LiteralEnd(s, j, out _, out _);
                    if (inner > j) { j = inner; continue; }
                    if (s[j] == '{') depth++;
                    else if (s[j] == '}' && --depth == 0) { j++; break; }
                    j++;
                }
                continue;
            }
            j++;
        }
        throw new FormatException("a string never ends");
    }

    /// <summary>Every place <paramref name="fragment"/> (squashed the same way) starts in the code, never inside a literal.</summary>
    public IEnumerable<int> All(string fragment)
    {
        var what = Parse(fragment).Code;
        for (int i = Code.IndexOf(what, StringComparison.Ordinal); i >= 0; i = Code.IndexOf(what, i + 1, StringComparison.Ordinal))
            if (!_literal[i]) yield return i;
    }

    public int IndexOf(string fragment) => All(fragment).DefaultIfEmpty(-1).First();

    public bool Contains(string fragment) => IndexOf(fragment) >= 0;

    /// <summary>The code from <paramref name="at"/> on.</summary>
    public CSharpSource From(int at) => new(Code[at..], _literal[at..]);

    /// <summary>The block that starts at the first '{' of code at or after <paramref name="from"/>, braces counted
    /// (never one inside a literal).</summary>
    public CSharpSource Block(int from)
    {
        int open = -1;
        for (int i = from; i < Code.Length; i++) if (Code[i] == '{' && !_literal[i]) { open = i; break; }
        if (open < 0) throw new InvalidOperationException("no block");
        int depth = 0;
        for (int i = open; i < Code.Length; i++)
        {
            if (_literal[i]) continue;
            if (Code[i] == '{') depth++;
            else if (Code[i] == '}' && --depth == 0) return new(Code[open..(i + 1)], _literal[open..(i + 1)]);
        }
        throw new InvalidOperationException("unbalanced braces");
    }

    /// <summary>The body of the one member whose declaration starts with <paramref name="signature"/>; null when there is
    /// none, and an error when there are two.</summary>
    public CSharpSource? Member(string signature)
    {
        var at = All(signature).ToList();
        if (at.Count > 1) throw new InvalidOperationException($"{signature} is declared {at.Count} times");
        return at.Count == 0 ? null : Block(at[0]);
    }

    public override string ToString() => Code;
}
