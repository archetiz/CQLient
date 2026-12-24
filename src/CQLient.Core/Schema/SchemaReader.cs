using CQLient.Core.Cql;
using CQLient.Core.Session;

namespace CQLient.Core.Schema;

/// <summary>Reads system_schema directly; the layout is shared by ScyllaDB and Cassandra 3.0+.</summary>
internal static class SchemaReader
{
    public static async Task<SchemaSnapshot> ReadAsync(ICqlSession session, CancellationToken ct)
    {
        Task<List<object?[]>> Read(string columns, string table) => ReadAll(session, $"SELECT {columns} FROM system_schema.{table}", ct);
        var keyspaces = Read("keyspace_name, replication, durable_writes", "keyspaces");
        var tables = Read("keyspace_name, table_name, comment, default_time_to_live, compaction, compression, caching, gc_grace_seconds, bloom_filter_fp_chance", "tables");
        var columns = Read("keyspace_name, table_name, column_name, type, kind, position, clustering_order", "columns");
        var views = Read("keyspace_name, view_name, base_table_name, where_clause, comment, default_time_to_live, compaction, compression, caching, gc_grace_seconds, bloom_filter_fp_chance", "views");
        var indexes = Read("keyspace_name, table_name, index_name, kind, options", "indexes");
        var types = Read("keyspace_name, type_name, field_names, field_types", "types");
        await Task.WhenAll(keyspaces, tables, columns, views, indexes, types).ConfigureAwait(false);

        var columnsOf = columns.Result.ToLookup(r => (S(r[0]), S(r[1])), r => new ColumnInfo(S(r[2]), CqlType.Parse(S(r[3])),
            S(r[4]) switch
            {
                "partition_key" => ColumnKind.PartitionKey,
                "clustering" => ColumnKind.Clustering,
                "static" => ColumnKind.Static,
                _ => ColumnKind.Regular
            },
            r[5] is int p ? p : 0, S(r[6]).Equals("desc", StringComparison.OrdinalIgnoreCase)));
        ColumnInfo[] Columns(string ks, string table) =>
            columnsOf[(ks, table)].OrderBy(c => c.Kind).ThenBy(c => c.Position).ThenBy(c => c.Name, StringComparer.Ordinal).ToArray();

        var indexesOf = indexes.Result.Select(r => new IndexInfo(S(r[0]), S(r[1]), S(r[2]), Map(r[4]).GetValueOrDefault("target", ""), S(r[3])) { Options = Map(r[4]) })
            .OrderBy(i => i.Name).ToLookup(i => (i.Keyspace, i.Table));

        var tablesOf = tables.Result.Select(r => new TableInfo(S(r[0]), S(r[1]), Columns(S(r[0]), S(r[1])))
        {
            Comment = S(r[2]), DefaultTtl = r[3] is int ttl ? ttl : 0, Options = Options(r, 4), Indexes = indexesOf[(S(r[0]), S(r[1]))].ToArray()
        }).OrderBy(t => t.Name).ToLookup(t => t.Keyspace);

        // ScyllaDB implements each global index as a view named <index>_index; showing those would be noise.
        var backing = indexes.Result.Select(r => (S(r[0]), S(r[2]) + "_index")).ToHashSet();
        var viewsOf = views.Result.Where(r => !backing.Contains((S(r[0]), S(r[1])))).Select(r => new TableInfo(S(r[0]), S(r[1]), Columns(S(r[0]), S(r[1])))
        {
            BaseTable = S(r[2]), WhereClause = S(r[3]), Comment = S(r[4]), DefaultTtl = r[5] is int ttl ? ttl : 0, Options = Options(r, 6)
        }).OrderBy(t => t.Name).ToLookup(t => t.Keyspace);

        var typesOf = types.Result.Select(r => new TypeInfo(S(r[0]), S(r[1]),
            Items(r[2]).Zip(Items(r[3]), (n, t) => (n, CqlType.Parse(t))).ToArray())).OrderBy(t => t.Name).ToLookup(t => t.Keyspace);

        return new SchemaSnapshot(keyspaces.Result.Select(r => new KeyspaceInfo(S(r[0]), Map(r[1]), r[2] is true)
        {
            Tables = tablesOf[S(r[0])].ToArray(), Views = viewsOf[S(r[0])].ToArray(), Types = typesOf[S(r[0])].ToArray()
        }).OrderBy(k => k.IsSystem).ThenBy(k => k.Name, StringComparer.Ordinal).ToArray());
    }

    private static async Task<List<object?[]>> ReadAll(ICqlSession session, string cql, CancellationToken ct)
    {
        var rows = new List<object?[]>();
        await foreach (var page in session.ExecutePagesAsync(new(cql) { PageSize = 2000 }, ct).ConfigureAwait(false)) rows.AddRange(page.Rows);
        return rows;
    }

    /// <param name="first">Where the storage columns begin.</param>
    private static TableOptions Options(object?[] row, int first) =>
        new(Map(row[first]), Map(row[first + 1]), Map(row[first + 2]), row[first + 3] as int?, row[first + 4] as double?);

    private static string S(object? value) => value as string ?? "";
    private static IEnumerable<string> Items(object? value) => value is CqlSequence s ? s.Items.Select(S) : [];
    private static Dictionary<string, string> Map(object? value) =>
        value is CqlMap m ? m.Entries.ToDictionary(e => S(e.Key), e => S(e.Value)) : [];
}
