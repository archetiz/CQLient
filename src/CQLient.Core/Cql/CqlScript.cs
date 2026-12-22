namespace CQLient.Core.Cql;

public sealed record CqlStatement(string Text, int Start)
{
    private readonly string[] _words = CqlTokenizer.Tokenize(Text)
        .Where(t => t.Kind != CqlTokenKind.Comment).Take(8).Select(t => t.Text(Text)).ToArray();

    public int End => Start + Text.Length;
    public string Verb => _words.Length > 0 ? _words[0].ToUpperInvariant() : "";
    public bool IsSelect => Verb == "SELECT";
    public bool ChangesSchema => Verb is "CREATE" or "ALTER" or "DROP";
    /// <summary>Removes a whole object or all of a table's data.</summary>
    public bool IsDestructive => Verb is "DROP" or "TRUNCATE" ||
        (Verb == "ALTER" && CqlTokenizer.Tokenize(Text).Any(t => t.Is(Text, "DROP")));

    /// <summary>Target of a USE statement, or null for any other statement.</summary>
    public string? UseKeyspace => Verb == "USE" && _words.Length > 1 ? CqlName.Unquote(_words[1]) : null;

    public bool IsCqlshCommand => Verb is "CONSISTENCY" or "SERIAL" or "TRACING" or "SOURCE" or "COPY" or "CAPTURE"
        or "EXPAND" or "PAGING" or "LOGIN" or "SHOW" or "EXIT" or "QUIT" or "HELP" or "CLEAR" or "CLS";
}

public static class CqlScript
{
    /// <summary>Splits on semicolons, keeping BEGIN … APPLY BATCH together and dropping fragments that are only comments.</summary>
    public static IReadOnlyList<CqlStatement> Split(string text)
    {
        var result = new List<CqlStatement>();
        int start = -1, end = 0;
        bool inBatch = false, sawApply = false;

        void Flush()
        {
            if (start >= 0) result.Add(new CqlStatement(text[start..end], start));
            start = -1;
            inBatch = sawApply = false;
        }

        foreach (var token in CqlTokenizer.Tokenize(text))
        {
            if (token.Kind == CqlTokenKind.Comment) continue;
            if (token.IsSymbol(text, ';'))
            {
                if (!inBatch) Flush();
                continue;
            }
            if (start < 0)
            {
                start = token.Start;
                inBatch = token.Is(text, "BEGIN");
            }
            else if (inBatch)
            {
                if (sawApply && token.Is(text, "BATCH")) inBatch = false;
                sawApply = token.Is(text, "APPLY");
            }
            end = token.End;
        }
        Flush();
        return result;
    }

    /// <summary>The statement under the caret; between statements, the one just before it.</summary>
    public static CqlStatement? At(string text, int caret)
    {
        var all = Split(text);
        return all.LastOrDefault(s => s.Start <= caret) ?? all.FirstOrDefault();
    }

    /// <summary>True when the text is one bracketed literal, e.g. {1, 2}, whose first bracket closes at the very end.</summary>
    public static bool IsSingleBracketed(string text)
    {
        var closers = new Stack<char>();
        var closedAt = -1;
        foreach (var token in CqlTokenizer.Tokenize(text))
        {
            if (closedAt >= 0 || !token.IsTerminated || token.Kind == CqlTokenKind.Comment) return false;
            if (token.Kind != CqlTokenKind.Symbol)
            {
                if (closers.Count == 0) return false;
                continue;
            }
            var c = text[token.Start];
            if (c == ';') return false;
            if (c is '(' or '[' or '{') closers.Push(c switch { '(' => ')', '[' => ']', _ => '}' });
            else if (c is ')' or ']' or '}')
            {
                if (closers.Count == 0 || closers.Pop() != c) return false;
                if (closers.Count == 0) closedAt = token.End;
            }
            else if (closers.Count == 0) return false;
        }
        return closedAt >= 0;
    }
}
