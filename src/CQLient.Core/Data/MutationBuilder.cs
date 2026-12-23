using System.Globalization;
using CQLient.Core.Cql;
using CQLient.Core.Schema;

namespace CQLient.Core.Data;

/// <summary>What one row's change means for a batch.</summary>
/// <param name="Key">Literals of the row's key columns; null for the clustering columns of a row that has only static values.</param>
/// <param name="StaticValues">The static columns it writes, with their literals.</param>
public sealed record BatchRow(IReadOnlyDictionary<string, string?> Key, IReadOnlyDictionary<string, string?> StaticValues);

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
    /// partition, not the row. With <paramref name="ifExists"/> they stay together, so that the condition is about the row: on a
    /// static column alone it fails until the partition has a static value. For counters, each value is the amount to add.
    /// </summary>
    /// <param name="ttl">As for an insert, but only for the values changed here.</param>
    public static IReadOnlyList<string> Update(TableInfo table, IReadOnlyDictionary<string, string?> key,
        IReadOnlyDictionary<string, string?> changes, bool ifExists = false, int? ttl = null)
    {
        var columns = changes.Keys.Select(n => table.Column(n) ?? throw new FormatException($"Unknown column '{n}'.")).ToArray();
        if (columns.FirstOrDefault(c => c.IsKey) is { } k) throw new FormatException($"'{k.Name}' is part of the primary key and cannot be changed.");

        var result = new List<string>();
        var together = ifExists && !table.IsCounter && columns.Any(c => c.Kind != ColumnKind.Static);
        foreach (var group in columns.OrderByDescending(c => c.Kind == ColumnKind.Static).GroupBy(c => c.Kind == ColumnKind.Static && !together))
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

    /// <summary>One logged batch: once the server accepts it, every statement takes effect, even if a node fails meanwhile.</summary>
    public static string Batch(IEnumerable<string> statements) => $"BEGIN BATCH\n{string.Join("\n", statements)}\nAPPLY BATCH;";

    /// <summary>Why these changes cannot be one batch, or null when they can.</summary>
    /// <remarks>
    /// All statements of a batch get the same timestamp, so their order means nothing: a delete beats an insert of the same
    /// row, and of two different values for one column the larger wins. Such changes must be written one after the other.
    /// </remarks>
    public static string? BatchBlocker(TableInfo table, IReadOnlyList<BatchRow> rows, bool conditional)
    {
        if (table.IsCounter) return "Counter changes cannot be applied together.";
        (BatchRow Row, string Partition, string Whole)[] all = rows.Select(r => (r, Identity(table.PartitionKey, r.Key), Identity(table.ClusteringKey, r.Key))).ToArray();
        string Named(IEnumerable<ColumnInfo> columns, BatchRow row) => string.Join(", ", columns.Select(c => $"{c.Name} = {row.Key.GetValueOrDefault(c.Name) ?? "null"}"));

        if (all.GroupBy(r => (r.Partition, r.Whole)).FirstOrDefault(g => g.Count() > 1) is { } same)
            return $"Several changes are to the same row ({Named(table.KeyColumns, same.First().Row)}), and a batch has no order.";
        var partitions = all.GroupBy(r => r.Partition).ToArray();
        if (conditional && partitions.Length > 1)
            return "Checking that rows exist works in a batch only when all rows have the same partition key.";
        foreach (var partition in partitions)
            if (partition.SelectMany(r => r.Row.StaticValues).GroupBy(v => v.Key).FirstOrDefault(g => g.Select(v => v.Value).Distinct().Count() > 1) is { } clash)
                return $"Several changes set the static column {clash.Key} of the same partition ({Named(table.PartitionKey, partition.First().Row)}) to different values.";
        return null;
    }

    private static string Identity(IEnumerable<ColumnInfo> columns, IReadOnlyDictionary<string, string?> key) =>
        string.Join("\0", columns.Select(c => key.GetValueOrDefault(c.Name) is { } literal ? Canonical(literal, c.Type) : "null"));

    /// <summary>The same text for literals that mean the same value, e.g. 1.0 and 1; functions that make up a value never equal another.</summary>
    private static string Canonical(string literal, CqlType type)
    {
        if (type.IsStructured)
            return string.Join(' ', CqlTokenizer.Tokenize(literal).Where(t => t.Kind != CqlTokenKind.Comment).Select(t => t.Text(literal)));
        switch (type.Name)
        {
            case "uuid" or "timeuuid" when literal.EndsWith("()"): return Guid.NewGuid().ToString();
            case "blob": return literal.ToLowerInvariant();
            case "float" or "double" when double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out var d): return d.ToString("R", CultureInfo.InvariantCulture);
            case "decimal" when decimal.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out var m): return m.ToString("G29", CultureInfo.InvariantCulture);
            case "timestamp" when long.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ms)
                && ms >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds():
                return CqlValue.ToLiteral(DateTimeOffset.FromUnixTimeMilliseconds(ms), type);
            case "time":
                var time = literal.Trim('\'');
                if (time.IndexOf(':') == 1) time = "0" + time;
                return time.Contains('.') ? time.TrimEnd('0').TrimEnd('.') : time;
            default: return literal;
        }
    }

    private static string Using(int? ttl) => ttl is null ? "" : $" USING TTL {ttl}";

    private static string Where(IEnumerable<ColumnInfo> columns, IReadOnlyDictionary<string, string?> key) =>
        string.Join(" AND ", columns.Select(c => $"{CqlName.Quote(c.Name)} = {Require(key, c)}"));

    private static string Require(IReadOnlyDictionary<string, string?> values, ColumnInfo key) =>
        values.GetValueOrDefault(key.Name) ?? throw new FormatException($"Key column '{key.Name}' needs a value.");

    private static Dictionary<string, string?> Only(TableInfo table, IReadOnlyDictionary<string, string?> values, bool key) =>
        values.Where(v => v.Value is not null && table.Column(v.Key)?.IsKey == key).ToDictionary();
}
