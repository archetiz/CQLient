namespace CQLient.Core.Cql;

public static class CqlName
{
    // Reserved in Cassandra and/or ScyllaDB: these must be quoted when used as names.
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "add", "allow", "alter", "and", "apply", "asc", "authorize", "batch", "begin", "by", "columnfamily", "create",
        "default", "delete", "desc", "describe", "drop", "entries", "execute", "from", "full", "grant", "if", "in",
        "index", "infinity", "insert", "into", "is", "keyspace", "limit", "materialized", "mbean", "mbeans", "modify",
        "nan", "norecursive", "not", "null", "of", "on", "or", "order", "primary", "rename", "replace", "revoke",
        "schema", "scylla_clustering_bound", "scylla_counter_shard_list", "scylla_timeuuid_list_index", "select", "set",
        "table", "to", "token", "truncate", "unlogged", "unset", "update", "use", "using", "view", "where", "with"
    };

    /// <summary>Quotes a name only when CQL would otherwise change or reject it.</summary>
    public static string Quote(string name)
    {
        var plain = name.Length > 0 && name[0] is >= 'a' and <= 'z'
            && name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_')
            && !Reserved.Contains(name);
        return plain ? name : '"' + name.Replace("\"", "\"\"") + '"';
    }

    public static string Quote(string keyspace, string name) => Quote(keyspace) + "." + Quote(name);

    /// <summary>The stored form of a name as typed in CQL: unquoted names fold to lower case.</summary>
    public static string Unquote(string typed) =>
        typed.Length >= 2 && typed[0] == '"' && typed[^1] == '"'
            ? typed[1..^1].Replace("\"\"", "\"")
            : typed.ToLowerInvariant();

    public static string QuoteText(string text) => "'" + text.Replace("'", "''") + "'";
}
