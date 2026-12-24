using System.Text.Json;
using CQLient.Core.Cql;

namespace CQLient.Core.Schema;

public enum ColumnKind { PartitionKey, Clustering, Static, Regular }

public sealed record ColumnInfo(string Name, CqlType Type, ColumnKind Kind, int Position = 0, bool Descending = false)
{
    public bool IsKey => Kind is ColumnKind.PartitionKey or ColumnKind.Clustering;
}

/// <summary>How a table or view is stored, as the server reports it: each map holds option names and values.</summary>
public sealed record TableOptions(IReadOnlyDictionary<string, string> Compaction, IReadOnlyDictionary<string, string> Compression,
    IReadOnlyDictionary<string, string> Caching, int? GcGraceSeconds = null, double? BloomFilterChance = null)
{
    private static readonly Dictionary<string, string> Nothing = [];
    public static readonly TableOptions Empty = new(Nothing, Nothing, Nothing);

    /// <summary>The strategy without its Java package.</summary>
    public string? CompactionClass => Short(Compaction.GetValueOrDefault("class"));
    /// <summary>The compressor without its Java package, or null when data is not compressed. ScyllaDB has a name of its own for this option.</summary>
    public string? CompressionClass => Compression.GetValueOrDefault("enabled") == "false" ? null
        : Short(Compression.GetValueOrDefault("sstable_compression") ?? Compression.GetValueOrDefault("class"));

    private static string? Short(string? name) => string.IsNullOrEmpty(name) ? null : name[(name.LastIndexOf('.') + 1)..];
}

public sealed record TableInfo(string Keyspace, string Name, IReadOnlyList<ColumnInfo> Columns)
{
    public string Comment { get; init; } = "";
    public int DefaultTtl { get; init; }
    public TableOptions Options { get; init; } = TableOptions.Empty;
    /// <summary>Set only for materialized views.</summary>
    public string? BaseTable { get; init; }
    public string WhereClause { get; init; } = "";
    public IReadOnlyList<IndexInfo> Indexes { get; init; } = [];

    public bool IsView => BaseTable is not null;
    public bool IsCounter => Columns.Any(c => c.Type.Name == "counter");
    public bool IsReadOnly => IsView || KeyspaceInfo.IsSystemName(Keyspace);
    public IEnumerable<ColumnInfo> PartitionKey => Columns.Where(c => c.Kind == ColumnKind.PartitionKey);
    public IEnumerable<ColumnInfo> ClusteringKey => Columns.Where(c => c.Kind == ColumnKind.Clustering);
    public IEnumerable<ColumnInfo> KeyColumns => Columns.Where(c => c.IsKey);
    public string QualifiedName => CqlName.Quote(Keyspace, Name);
    public ColumnInfo? Column(string name) => Columns.FirstOrDefault(c => c.Name == name);
}

/// <summary>What a ScyllaDB vector index covers.</summary>
/// <param name="Included">Other columns stored in the index, by which a search can be filtered.</param>
/// <param name="Partition">When not empty, the index can only be searched within one value of these columns.</param>
public sealed record VectorTarget(string Column, IReadOnlyList<string> Included, IReadOnlyList<string> Partition)
{
    /// <summary>Reads a plain column name, or the JSON that the server stores when there is more to say.</summary>
    public static VectorTarget Parse(string target)
    {
        if (target.StartsWith('{'))
            try
            {
                using var json = JsonDocument.Parse(target);
                string[] Names(string key) => json.RootElement.TryGetProperty(key, out var list) ? list.EnumerateArray().Select(n => n.GetString() ?? "").ToArray() : [];
                return new(json.RootElement.TryGetProperty("tc", out var column) ? column.GetString() ?? "" : "", Names("fc"), Names("pk"));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        return new(target.Replace("\"", ""), [], []);
    }
}

/// <summary>Standard is the server's own secondary index; Sai is Cassandra's storage-attached index; Vector is ScyllaDB's vector search.</summary>
public enum IndexType { Standard, Sai, Vector }

public sealed record IndexInfo(string Keyspace, string Table, string Name, string Target, string Kind)
{
    /// <summary>As the server stores them, including the class of a custom index.</summary>
    public IReadOnlyDictionary<string, string> Options { get; init; } = new Dictionary<string, string>();
    public string ClassName => Options.GetValueOrDefault("class_name", "");
    public IndexType Type => ClassName.Equals("sai", StringComparison.OrdinalIgnoreCase) || ClassName.EndsWith("StorageAttachedIndex", StringComparison.OrdinalIgnoreCase) ? IndexType.Sai
        : ClassName.Equals("vector_index", StringComparison.OrdinalIgnoreCase) ? IndexType.Vector : IndexType.Standard;
}

public sealed record TypeInfo(string Keyspace, string Name, IReadOnlyList<(string Name, CqlType Type)> Fields);

/// <summary>A user-defined function. Several can share a name, so <see cref="Signature"/> tells them apart.</summary>
public sealed record FunctionInfo(string Keyspace, string Name, IReadOnlyList<(string Name, CqlType Type)> Arguments, CqlType ReturnType,
    string Language, string Body, bool CalledOnNull)
{
    public string Signature => SignatureOf(Name, Arguments.Select(a => a.Type));

    internal static string SignatureOf(string name, IEnumerable<CqlType> arguments) => $"{name}({string.Join(", ", arguments.Select(Plain))})";

    /// <summary>
    /// The type as it must be written in a function's definition. Tuples and user types are always frozen there: the server
    /// reports them so, but does not accept the word.
    /// </summary>
    internal static CqlType Plain(CqlType type) => type.IsFrozen && (type.IsUdt || type.Name == "tuple") ? type with { IsFrozen = false } : type;
}

/// <param name="InitialState">A CQL literal, or null to start from null.</param>
/// <param name="ReduceFunction">ScyllaDB only: merges the states computed by several nodes.</param>
public sealed record AggregateInfo(string Keyspace, string Name, IReadOnlyList<CqlType> Arguments, string StateFunction, CqlType StateType,
    string? FinalFunction, string? InitialState, CqlType ReturnType, string? ReduceFunction = null)
{
    public string Signature => FunctionInfo.SignatureOf(Name, Arguments);

    /// <summary>The signatures of the functions it calls, each with its role.</summary>
    public IEnumerable<(string Signature, string Role)> Calls()
    {
        yield return (FunctionInfo.SignatureOf(StateFunction, Arguments.Prepend(StateType)), "state function");
        if (ReduceFunction is not null) yield return (FunctionInfo.SignatureOf(ReduceFunction, [StateType, StateType]), "reduce function");
        if (FinalFunction is not null) yield return (FunctionInfo.SignatureOf(FinalFunction, [StateType]), "final function");
    }
}

public sealed record KeyspaceInfo(string Name, IReadOnlyDictionary<string, string> Replication, bool DurableWrites)
{
    private static readonly HashSet<string> SystemNames =
    [
        "system", "system_auth", "system_distributed", "system_distributed_everywhere", "system_replicated_keys",
        "system_schema", "system_traces", "system_views", "system_virtual_schema", "system_audit", "audit"
    ];

    public IReadOnlyList<TableInfo> Tables { get; init; } = [];
    public IReadOnlyList<TableInfo> Views { get; init; } = [];
    public IReadOnlyList<TypeInfo> Types { get; init; } = [];
    public IReadOnlyList<FunctionInfo> Functions { get; init; } = [];
    public IReadOnlyList<AggregateInfo> Aggregates { get; init; } = [];
    public IEnumerable<IndexInfo> Indexes => Tables.SelectMany(t => t.Indexes);
    public bool IsSystem => IsSystemName(Name);
    public static bool IsSystemName(string name) => SystemNames.Contains(name);
}

public sealed record SchemaSnapshot(IReadOnlyList<KeyspaceInfo> Keyspaces)
{
    public static readonly SchemaSnapshot Empty = new([]);
    public KeyspaceInfo? Keyspace(string? name) => Keyspaces.FirstOrDefault(k => k.Name == name);
    public TableInfo? Table(string? keyspace, string table) =>
        Keyspace(keyspace) is { } ks ? ks.Tables.Concat(ks.Views).FirstOrDefault(t => t.Name == table) : null;
    public TypeInfo? Type(string keyspace, string name) => Keyspace(keyspace)?.Types.FirstOrDefault(t => t.Name == name);
    public FunctionInfo? Function(string keyspace, string signature) => Keyspace(keyspace)?.Functions.FirstOrDefault(f => f.Signature == signature);
    public AggregateInfo? Aggregate(string keyspace, string signature) => Keyspace(keyspace)?.Aggregates.FirstOrDefault(a => a.Signature == signature);
    public IndexInfo? Index(string keyspace, string name) => Keyspace(keyspace)?.Indexes.FirstOrDefault(i => i.Name == name);
}
