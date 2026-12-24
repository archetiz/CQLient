using CQLient.Core.Schema;

namespace CQLient.Core.Cql;

public enum CompletionKind { Keyword, Keyspace, Table, Column, Type, Function }
public sealed record CompletionItem(string Text, CompletionKind Kind, string Detail = "");
/// <param name="Start">Where the partly typed word begins; accepting an item replaces from here to the caret.</param>
public sealed record CompletionResult(int Start, IReadOnlyList<CompletionItem> Items);

public static class CqlCompletion
{
    public static readonly string[] Keywords =
    [
        "ADD", "ALLOW FILTERING", "ALTER", "AND", "ANN OF", "APPLY BATCH", "ASC", "BEGIN BATCH", "BY", "CLUSTERING ORDER BY", "CONTAINS", "CREATE", "CUSTOM",
        "DELETE", "DESC", "DESCRIBE", "DISTINCT", "DROP", "EXISTS", "FROM", "GROUP BY", "IF", "IN", "INDEX", "INSERT INTO",
        "JSON", "KEYSPACE", "LIKE", "LIMIT", "MATERIALIZED VIEW", "NOT", "NULL", "ON", "ORDER BY", "PER PARTITION LIMIT", "PRIMARY KEY",
        "RENAME", "SELECT", "SET", "STATIC", "TABLE", "TIMESTAMP", "TO", "TOKEN", "TRUNCATE", "TTL", "TYPE", "UPDATE", "USE", "USING", "VALUES", "WHERE", "WITH"
    ];
    private static readonly string[] Functions = ["count(*)", "now()", "uuid()", "token()", "ttl()", "writetime()", "toTimestamp()", "toDate()", "min()", "max()", "sum()", "avg()"];

    public static CompletionResult Suggest(string text, int caret, SchemaSnapshot schema, string? keyspace)
    {
        var before = CqlTokenizer.Tokenize(text[..caret]).ToArray();
        // Never pop up inside a string or an open comment.
        if (before.Length > 0 && before[^1] is var last && last.End == caret
            && (last.Kind is CqlTokenKind.String or CqlTokenKind.Comment)) return new(caret, []);

        var start = caret;
        while (start > 0 && CqlTokenizer.IsWordChar(text[start - 1])) start--;
        var prefix = text[start..caret];
        var context = before.Where(t => t.End <= start && t.Kind != CqlTokenKind.Comment).ToArray();

        IEnumerable<CompletionItem> items;
        if (context.Length >= 2 && context[^1].IsSymbol(text, '.'))
            items = Tables(schema.Keyspace(CqlName.Unquote(context[^2].Text(text))));
        else if (context.Length > 0 && ExpectsTable(text, context[^1]))
            items = Tables(schema.Keyspace(keyspace)).Concat(schema.Keyspaces.Select(k => new CompletionItem(CqlName.Quote(k.Name), CompletionKind.Keyspace)));
        else if (context.Length > 0 && context[^1].Is(text, "USE"))
            items = schema.Keyspaces.Select(k => new CompletionItem(CqlName.Quote(k.Name), CompletionKind.Keyspace));
        else
        {
            var statement = CqlScript.Split(text).FirstOrDefault(s => s.Start <= caret && caret <= s.End + 1);
            var table = statement is null ? null : FindTable(statement.Text, schema, keyspace);
            items = (table?.Columns ?? []).Select(c => new CompletionItem(CqlName.Quote(c.Name), CompletionKind.Column, c.Type.ToString()))
                .Concat(Keywords.Select(k => new CompletionItem(k, CompletionKind.Keyword)))
                .Concat(Functions.Select(f => new CompletionItem(f, CompletionKind.Function)))
                .Concat(schema.Keyspaces.Select(k => new CompletionItem(CqlName.Quote(k.Name), CompletionKind.Keyspace)))
                .Concat(CqlType.PrimitiveNames.Select(t => new CompletionItem(t, CompletionKind.Type)));
        }
        return new(start, items.Where(i => i.Text.TrimStart('"').StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).DistinctBy(i => i.Text).ToArray());
    }

    private static bool ExpectsTable(string text, CqlToken t) =>
        t.Is(text, "FROM") || t.Is(text, "INTO") || t.Is(text, "UPDATE") || t.Is(text, "TABLE") || t.Is(text, "TRUNCATE");

    private static IEnumerable<CompletionItem> Tables(KeyspaceInfo? keyspace) => keyspace is null ? [] :
        keyspace.Tables.Concat(keyspace.Views).Select(t => new CompletionItem(CqlName.Quote(t.Name), CompletionKind.Table, t.IsView ? "view" : "table"));

    /// <summary>The first table a statement names after FROM, INTO, UPDATE or TABLE, if it exists in the schema.</summary>
    public static TableInfo? FindTable(string statement, SchemaSnapshot schema, string? keyspace)
    {
        var tokens = CqlTokenizer.Tokenize(statement).Where(t => t.Kind != CqlTokenKind.Comment).ToArray();
        for (var i = 0; i + 1 < tokens.Length; i++)
        {
            if (!ExpectsTable(statement, tokens[i])) continue;
            var first = CqlName.Unquote(tokens[i + 1].Text(statement));
            return i + 3 < tokens.Length && tokens[i + 2].IsSymbol(statement, '.')
                ? schema.Table(first, CqlName.Unquote(tokens[i + 3].Text(statement)))
                : schema.Table(keyspace, first);
        }
        return null;
    }
}
