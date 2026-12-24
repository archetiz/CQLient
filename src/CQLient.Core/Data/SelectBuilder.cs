using CQLient.Core.Cql;
using CQLient.Core.Schema;

namespace CQLient.Core.Data;

/// <param name="Value">Text as typed; for IN, a comma-separated list of CQL literals.</param>
public sealed record Filter(ColumnInfo Column, string Operator, string Value)
{
    /// <summary>Not a condition: orders the rows by how near a vector column is to the given vector.</summary>
    public const string Nearest = "ANN OF";
    private static readonly string[] Usual = ["=", "<", "<=", ">", ">=", "IN", "CONTAINS", "CONTAINS KEY", "LIKE"];
    private static readonly string[] ForVectors = [Nearest, "="];
    public static IReadOnlyList<string> OperatorsFor(CqlType type) => type is { Name: "vector", IsUdt: false } ? ForVectors : Usual;
    public bool IsNearest => Operator == Nearest;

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
    /// <summary>The server requires a limit for a nearest-neighbour search, and accepts no more than <see cref="MaxNearest"/>.</summary>
    public const int DefaultNearest = 10, MaxNearest = 1000;

    public static string Select(TableInfo table, IReadOnlyList<Filter> filters, bool allowFiltering = false) =>
        $"SELECT * FROM {table.QualifiedName}{Where(filters, allowFiltering)}";

    private static string Where(IReadOnlyList<Filter> filters, bool allowFiltering) =>
        (filters.All(f => f.IsNearest) ? "" : " WHERE " + string.Join(" AND ", filters.Where(f => !f.IsNearest).Select(f => f.ToCql())))
        + string.Concat(filters.Where(f => f.IsNearest).Select(f => " ORDER BY " + f.ToCql())) + (allowFiltering ? " ALLOW FILTERING" : "");

    /// <summary>Why the server cannot search for nearest neighbours this way, or null when it can or is not asked to.</summary>
    public static string? NearestBlocker(TableInfo table, IReadOnlyList<Filter> filters)
    {
        if (filters.Where(f => f.IsNearest).ToArray() is not [var nearest, .. var more]) return null;
        if (more.Length > 0) return "Only one ANN OF filter can be used at a time.";
        // Cassandra does not accept ALLOW FILTERING here.
        if (table.Indexes.Any(i => i.Type == IndexType.Sai && Targets(i, nearest.Column.Name)))
            return NeedsFiltering(table, filters) ? "ANN OF can be combined only with filters on the primary key or on columns that have an SAI index." : null;

        var indexes = VectorIndexes(table, nearest);
        if (indexes.Length == 0) return $"ANN OF needs a vector index on {nearest.Column.Name}. Create one with “New index…” first.";
        if (indexes.Any(i => CanSearch(i, filters))) return null;
        return indexes.All(i => !HasPartition(i, filters))
            ? $"The vector index on {nearest.Column.Name} searches within one partition, so add a filter with = for {string.Join(" and ", indexes[0].Partition)}."
            : "ANN OF can be combined only with filters on primary key columns or on columns that the vector index includes.";
    }

    /// <summary>
    /// Whether a search accepted by <see cref="NearestBlocker"/> has to say ALLOW FILTERING. ScyllaDB wants it for every filter but
    /// those that select the index's partition. The index does the filtering, so unlike elsewhere this does not scan the table.
    /// </summary>
    public static bool NearestAllowsFiltering(TableInfo table, IReadOnlyList<Filter> filters) =>
        filters.FirstOrDefault(f => f.IsNearest) is { } nearest && VectorIndexes(table, nearest).Where(i => CanSearch(i, filters)).ToArray() is { Length: > 0 } usable
        && usable.All(i => filters.Any(f => !f.IsNearest && !i.Partition.Contains(f.Column.Name)));

    private static VectorTarget[] VectorIndexes(TableInfo table, Filter nearest) =>
        table.Indexes.Where(i => i.Type == IndexType.Vector).Select(i => VectorTarget.Parse(i.Target)).Where(t => t.Column == nearest.Column.Name).ToArray();

    private static bool HasPartition(VectorTarget index, IReadOnlyList<Filter> filters) =>
        index.Partition.All(p => filters.Any(f => f.Column.Name == p && f.Operator == "="));

    private static bool CanSearch(VectorTarget index, IReadOnlyList<Filter> filters) =>
        HasPartition(index, filters) && filters.All(f => f.IsNearest || f.Column.IsKey || index.Included.Contains(f.Column.Name));

    private static bool Targets(IndexInfo index, string target) => index.Target.Replace("\"", "") == target;

    /// <summary>Whether a storage-attached index answers this filter. Unlike other indexes, several of them work together.</summary>
    private static bool IsAnsweredBySai(TableInfo table, Filter f) => table.Indexes.Any(i => i.Type == IndexType.Sai && f.Column.Type.Name != "vector" && f.Operator switch
    {
        "=" => Targets(i, f.Column.Name) || Targets(i, $"full({f.Column.Name})"),
        "<" or "<=" or ">" or ">=" => Targets(i, f.Column.Name) && (f.Column.Type.IsNumeric || f.Column.Type.Name is "timestamp" or "date" or "time" or "inet"),
        "CONTAINS" => Targets(i, $"values({f.Column.Name})"),
        "CONTAINS KEY" => Targets(i, $"keys({f.Column.Name})"),
        _ => false
    });

    /// <summary>Whether the server would have to scan and discard rows to answer these filters.</summary>
    public static bool NeedsFiltering(TableInfo table, IReadOnlyList<Filter> filters)
    {
        filters = filters.Where(f => !f.IsNearest).ToArray();
        if (filters.All(f => IsAnsweredBySai(table, f))) return false;
        bool Exact(ColumnInfo c) => filters.Any(f => f.Column.Name == c.Name && f.Operator is ("=" or "IN"));
        bool Indexed(Filter f) => f.Column.Type.Name != "vector" && table.Indexes.Any(i => f.Operator switch
        {
            "=" => CqlName.Unquote(i.Target) == f.Column.Name || i.Target == f.Column.Name,
            "CONTAINS" => i.Target.Replace("\"", "") == $"values({f.Column.Name})",
            "CONTAINS KEY" => i.Target.Replace("\"", "") == $"keys({f.Column.Name})",
            _ => false
        });

        var fullPartition = table.PartitionKey.All(Exact);
        var others = filters.Where(f => f.Column.Kind != ColumnKind.PartitionKey).ToArray();
        if (!fullPartition) return !(filters.Count == 1 && Indexed(filters[0]));
        if (others.Length == 1 && !others[0].Column.IsKey && Indexed(others[0])) return false;
        others = others.Where(f => !IsAnsweredBySai(table, f)).ToArray();
        if (others.Any(f => !f.Column.IsKey)) return true;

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
