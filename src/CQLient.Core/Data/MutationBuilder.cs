using CQLient.Core.Cql;
using CQLient.Core.Schema;

namespace CQLient.Core.Data;

/// <summary>Builds single-row writes. Values are ready-made CQL literals; a null entry means "set to null".</summary>
public static class MutationBuilder
{
    /// <summary>The longest TTL in CQL: 20 years. Depending on its settings, Cassandra also refuses one that ends after January 2038.</summary>
    public const int MaxTtl = 630_720_000;

    /// <param name="ttl">Seconds until the row expires; 0 for never, null for the table's default. Counters cannot expire.</param>
    public static string Insert(TableInfo table, IReadOnlyDictionary<string, string?> values, bool ifNotExists = false, int? ttl = null)
    {
        if (table.IsCounter) return Update(table, Only(table, values, key: true), Only(table, values, key: false)).Single();
        foreach (var key in table.PartitionKey) Require(values, key);
        // Without clustering values the row can still hold static columns, but only those.
        if (table.ClusteringKey.Any(k => values.GetValueOrDefault(k.Name) is null)
            && (table.ClusteringKey.Any(k => values.GetValueOrDefault(k.Name) is not null) || !values.Any(v => table.Column(v.Key)?.Kind == ColumnKind.Static)
                || values.Any(v => v.Value is not null && table.Column(v.Key)?.Kind == ColumnKind.Regular)))
            foreach (var key in table.ClusteringKey) Require(values, key);

        // Nulls are left out: writing them would only create tombstones.
        var set = table.Columns.Where(c => values.GetValueOrDefault(c.Name) is not null).ToArray();
        return $"INSERT INTO {table.QualifiedName} ({string.Join(", ", set.Select(c => CqlName.Quote(c.Name)))}) "
            + $"VALUES ({string.Join(", ", set.Select(c => values[c.Name]))}){(ifNotExists ? " IF NOT EXISTS" : "")}{Using(ttl)};";
    }

    /// <summary>
    /// One statement, or two when static and regular columns both change: an unconditional static write addresses the
    /// partition, not the row. For counters, each value is the amount to add.
    /// </summary>
    /// <param name="ttl">As for an insert, but only for the values changed here.</param>
    public static IReadOnlyList<string> Update(TableInfo table, IReadOnlyDictionary<string, string?> key,
        IReadOnlyDictionary<string, string?> changes, bool ifExists = false, int? ttl = null)
    {
        var columns = changes.Keys.Select(n => table.Column(n) ?? throw new FormatException($"Unknown column '{n}'.")).ToArray();
        if (columns.FirstOrDefault(c => c.IsKey) is { } k) throw new FormatException($"'{k.Name}' is part of the primary key and cannot be changed.");

        var result = new List<string>();
        foreach (var group in columns.GroupBy(c => c.Kind == ColumnKind.Static).OrderByDescending(g => g.Key))
        {
            var set = group.Select(c =>
            {
                var name = CqlName.Quote(c.Name);
                if (c.Type.Name != "counter") return $"{name} = {changes[c.Name] ?? "null"}";
                var delta = changes[c.Name] ?? throw new FormatException("A counter cannot be set to null.");
                return delta.StartsWith('-') ? $"{name} = {name} - {delta[1..]}" : $"{name} = {name} + {delta}";
            });
            var where = Where(group.Key ? table.PartitionKey : table.KeyColumns, key);
            result.Add($"UPDATE {table.QualifiedName}{(table.IsCounter ? "" : Using(ttl))} SET {string.Join(", ", set)} WHERE {where}{(ifExists && !table.IsCounter ? " IF EXISTS" : "")};");
        }
        return result;
    }

    public static string Delete(TableInfo table, IReadOnlyDictionary<string, string?> key, bool ifExists = false) =>
        $"DELETE FROM {table.QualifiedName} WHERE {Where(table.KeyColumns, key)}{(ifExists && !table.IsCounter ? " IF EXISTS" : "")};";

    private static string Using(int? ttl) => ttl is null ? "" : $" USING TTL {ttl}";

    private static string Where(IEnumerable<ColumnInfo> columns, IReadOnlyDictionary<string, string?> key) =>
        string.Join(" AND ", columns.Select(c => $"{CqlName.Quote(c.Name)} = {Require(key, c)}"));

    private static string Require(IReadOnlyDictionary<string, string?> values, ColumnInfo key) =>
        values.GetValueOrDefault(key.Name) ?? throw new FormatException($"Key column '{key.Name}' needs a value.");

    private static Dictionary<string, string?> Only(TableInfo table, IReadOnlyDictionary<string, string?> values, bool key) =>
        values.Where(v => v.Value is not null && table.Column(v.Key)?.IsKey == key).ToDictionary();
}
