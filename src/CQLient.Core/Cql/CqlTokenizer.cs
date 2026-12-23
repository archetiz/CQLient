namespace CQLient.Core.Cql;

public enum CqlTokenKind { Word, QuotedIdentifier, String, Symbol, Comment }

/// <param name="IsTerminated">False when a string, quoted name or block comment runs to the end of the text.</param>
public readonly record struct CqlToken(CqlTokenKind Kind, int Start, int Length, bool IsTerminated = true)
{
    public int End => Start + Length;
    public string Text(string source) => source.Substring(Start, Length);
    public bool Is(string source, string word) =>
        Kind == CqlTokenKind.Word && source.AsSpan(Start, Length).Equals(word, StringComparison.OrdinalIgnoreCase);
    public bool IsSymbol(string source, char symbol) => Kind == CqlTokenKind.Symbol && source[Start] == symbol;
}

/// <summary>Minimal CQL lexer: enough to find statement boundaries, names and brackets without being fooled by quotes or comments.</summary>
public static class CqlTokenizer
{
    /// <summary>Role statements can contain passwords, which must not end up in a plain file without the user asking for it.</summary>
    public static bool MentionsPassword(string text) => Tokenize(text).Any(t => t.Is(text, "PASSWORD"));

    public static IEnumerable<CqlToken> Tokenize(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (char.IsWhiteSpace(c)) { i++; continue; }

            var start = i;
            if (c is '\'' or '"')
            {
                var closed = false;
                for (i++; i < text.Length; i++)
                {
                    if (text[i] != c) continue;
                    if (i + 1 < text.Length && text[i + 1] == c) { i++; continue; }
                    i++; closed = true; break;
                }
                yield return new(c == '"' ? CqlTokenKind.QuotedIdentifier : CqlTokenKind.String, start, i - start, closed);
            }
            else if (c == '$' && next == '$')
            {
                var end = text.IndexOf("$$", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
                yield return new(CqlTokenKind.String, start, i - start, end >= 0);
            }
            else if ((c == '-' && next == '-') || (c == '/' && next == '/'))
            {
                var end = text.IndexOf('\n', i);
                i = end < 0 ? text.Length : end;
                yield return new(CqlTokenKind.Comment, start, i - start);
            }
            else if (c == '/' && next == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
                yield return new(CqlTokenKind.Comment, start, i - start, end >= 0);
            }
            else if (IsWordChar(c))
            {
                while (i < text.Length && IsWordChar(text[i])) i++;
                yield return new(CqlTokenKind.Word, start, i - start);
            }
            else
            {
                i++;
                yield return new(CqlTokenKind.Symbol, start, 1);
            }
        }
    }

    public static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
