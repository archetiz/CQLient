using CQLient.Core.Cql;
using CQLient.Core.Schema;

namespace CQLient.Core.Data;

/// <param name="Value">Text as typed; for IN, a comma-separated list of CQL literals.</param>
public sealed record Filter(ColumnInfo Column, string Operator, string Value)
{
    public static IReadOnlyList<string> Operators { get; } = ["=", "<", "<=", ">", ">=", "IN", "CONTAINS", "CONTAINS KEY", "LIKE"];

    public string ToCql()
    {
        var literal = Operator switch
        {
            "IN" => CqlScript.IsSingleBracketed($"({Value})") ? $"({Value})" : throw new FormatException("Expected comma-separated CQL literals."),
            "CONTAINS" or "CONTAINS KEY" when Column.Type.IsCollection =>
                CqlValue.ParseInput(Value, Operator == "CONTAINS" ? Column.Type.Args[^1] : Column.Type.Args[0]),
            "CONTAINS" or "CONTAINS KEY" => throw new FormatException($"{Operator} works only on collections."),
            _ => CqlValue.ParseInput(Value, Column.Type)
        };
        return $"{CqlName.Quote(Column.Name)} {Operator} {literal}";
    }
}

public static class SelectBuilder
{
    public static string Select(TableInfo table, IReadOnlyList<Filter> filters, bool allowFiltering = false) =>
        $"SELECT * FROM {table.QualifiedName}{Where(filters, allowFiltering)}";

    private static string Where(IReadOnlyList<Filter> filters, bool allowFiltering) =>
        (filters.Count == 0 ? "" : " WHERE " + string.Join(" AND ", filters.Select(f => f.ToCql()))) + (allowFiltering ? " ALLOW FILTERING" : "");

    /// <summary>Whether the server would have to scan and discard rows to answer these filters.</summary>
    public static bool NeedsFiltering(TableInfo table, IReadOnlyList<Filter> filters)
    {
        if (filters.Count == 0) return false;
        bool Exact(ColumnInfo c) => filters.Any(f => f.Column.Name == c.Name && f.Operator is ("=" or "IN"));
        bool Indexed(Filter f) => table.Indexes.Any(i => f.Operator switch
        {
            "=" => CqlName.Unquote(i.Target) == f.Column.Name || i.Target == f.Column.Name,
            "CONTAINS" => i.Target.Replace("\"", "") == $"values({f.Column.Name})",
            "CONTAINS KEY" => i.Target.Replace("\"", "") == $"keys({f.Column.Name})",
            _ => false
        });

        var fullPartition = table.PartitionKey.All(Exact);
        var others = filters.Where(f => f.Column.Kind != ColumnKind.PartitionKey).ToArray();
        if (!fullPartition) return !(filters.Count == 1 && Indexed(filters[0]));
        if (others.Any(f => !f.Column.IsKey)) return !(others.Length == 1 && Indexed(others[0]));

        // Clustering columns are usable only as a prefix, and nothing may follow a range.
        var open = true;
        foreach (var column in table.ClusteringKey)
        {
            var used = others.Any(f => f.Column.Name == column.Name);
            if (used && !open) return true;
            if (!Exact(column)) open = false;
        }
        return false;
    }
}
