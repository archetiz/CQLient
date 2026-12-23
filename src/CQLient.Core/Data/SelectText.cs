using CQLient.Core.Cql;
using CQLient.Core.Schema;
using CQLient.Core.Session;

namespace CQLient.Core.Data;

/// <summary>What can safely be done with the result of a SELECT the user wrote.</summary>
public static class SelectText
{
    private static CqlToken[] Tokens(string select) => CqlTokenizer.Tokenize(select).Where(t => t.Kind != CqlTokenKind.Comment).ToArray();

    /// <summary>An alias can make one column pose as another, so such results must not be written back.</summary>
    public static bool HasAliases(string select) => Tokens(select).TakeWhile(t => !t.Is(select, "FROM")).Any(t => t.Is(select, "AS"));

    /// <summary>Why rows of this result cannot be edited, or null when they can.</summary>
    /// <param name="source">The table the statement names, as found in the schema.</param>
    public static string? EditBlocker(string select, IReadOnlyList<ResultColumn> columns, TableInfo table, TableInfo? source)
    {
        if (table.IsView) return "Materialized views are read-only.";
        if (table.IsReadOnly) return "System tables are read-only.";
        if (source is null || source.Keyspace != table.Keyspace || source.Name != table.Name) return $"Read-only: this query does not read {table.Name}.";
        if (HasAliases(select) || columns.Any(c => c.Table != table.Name || table.Column(c.Name) is null) || columns.DistinctBy(c => c.Name).Count() != columns.Count)
            return "Read-only: the result has calculated or renamed columns.";
        var missing = table.KeyColumns.Where(k => columns.All(c => c.Name != k.Name)).Select(k => k.Name).ToArray();
        return missing.Length > 0 ? $"Read-only: select {string.Join(", ", missing)} too, to identify each row." : null;
    }

    /// <summary>
    /// A statement returning as many rows as <paramref name="select"/> but, where possible, only one key column. Counting
    /// its pages always works, whereas COUNT(*) on a large table exceeds the server's own time limit.
    /// </summary>
    public static string ForCounting(string select, TableInfo? source)
    {
        var tokens = Tokens(select);
        var from = Array.FindIndex(tokens, t => t.Is(select, "FROM"));
        // DISTINCT, grouping and functions change how many rows come back, so those run as written.
        if (source is null || from < 0 || tokens.Any(t => t.Is(select, "GROUP")) || tokens[..from].Any(t => t.Is(select, "DISTINCT") || t.IsSymbol(select, '('))) return select;
        return $"SELECT {CqlName.Quote(source.PartitionKey.First().Name)} {select[tokens[from].Start..]}";
    }

    /// <summary>Whether the server may read many rows for each one it returns.</summary>
    public static bool IsFiltering(string select) => Tokens(select).Any(t => t.Is(select, "FILTERING"));

    /// <summary>Index of the LIMIT keyword, ignoring PER PARTITION LIMIT; -1 when there is none.</summary>
    private static int LimitIndex(string select, CqlToken[] tokens) =>
        Array.FindIndex(tokens, t => t.Is(select, "LIMIT") && Array.IndexOf(tokens, t) is > 0 and var i && !tokens[i - 1].Is(select, "PARTITION"));

    /// <summary>The statement's own LIMIT; null when it has none, or one that is not a plain number.</summary>
    public static int? Limit(string select)
    {
        var tokens = Tokens(select);
        var i = LimitIndex(select, tokens);
        return i >= 0 && i + 1 < tokens.Length && int.TryParse(tokens[i + 1].Text(select), out var n) ? n : null;
    }

    public static bool HasLimit(string select) => LimitIndex(select, Tokens(select)) >= 0;

    /// <summary>Sets, replaces or (with null) removes the LIMIT, leaving the rest of the text as it is.</summary>
    public static string WithLimit(string select, int? limit)
    {
        var tokens = Tokens(select);
        var i = LimitIndex(select, tokens);
        if (i >= 0 && i + 1 < tokens.Length)
            return limit is { } n ? select[..tokens[i + 1].Start] + n + select[tokens[i + 1].End..]
                : select[..tokens[i - 1].End] + select[tokens[i + 1].End..];
        if (limit is null) return select;
        // These clauses must stay behind LIMIT.
        var tail = Array.FindIndex(tokens, t => t.Is(select, "ALLOW") || t.Is(select, "USING")
            || (t.Is(select, "BYPASS") && Array.IndexOf(tokens, t) + 1 is var next && next < tokens.Length && tokens[next].Is(select, "CACHE")));
        var at = tail > 0 ? tokens[tail - 1].End : tokens[^1].End;
        return select[..at] + " LIMIT " + limit + select[at..];
    }
}
