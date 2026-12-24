using CQLient.Core.Cql;
using CQLient.Core.Schema;

namespace CQLient.Core.Session;

public sealed record ResultColumn(string Name, CqlType Type, string? Keyspace = null, string? Table = null);

public sealed record ResultPage(IReadOnlyList<ResultColumn> Columns, IReadOnlyList<object?[]> Rows)
{
    public byte[]? NextPage { get; init; }
    public TimeSpan Elapsed { get; init; }
    public string Coordinator { get; init; } = "";
    public Guid? TraceId { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Result of a conditional (IF …) write; null when the statement was unconditional.</summary>
    public bool? Applied => Columns.Count > 0 && Columns[0].Name == "[applied]" && Rows.Count > 0 ? Rows[0][0] as bool? : null;
}

public sealed record QueryRequest(string Cql)
{
    public string? Keyspace { get; init; }
    public int PageSize { get; init; } = 500;
    public byte[]? Page { get; init; }
    public string? Consistency { get; init; }
    public bool Tracing { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
}

public sealed record TraceEvent(TimeSpan Elapsed, string Activity, string Source, string Thread);
public sealed record TraceInfo(Guid Id, string Coordinator, TimeSpan? Duration, IReadOnlyList<TraceEvent> Events);

public sealed record ServerInfo(string Product, string Version, string ClusterName, IReadOnlyList<string> Datacenters)
{
    public bool IsScylla => Product == "ScyllaDB";
    private int Major => int.TryParse(Version.Split('.')[0], out var n) ? n : 0;

    /// <summary>Whether the server can hide column values from some roles.</summary>
    public bool HasMasking => !IsScylla && Major >= 5;

    /// <summary>The kinds of index this server can create on a column of this type, the usual one first.</summary>
    public IReadOnlyList<IndexType> IndexTypesFor(CqlType type)
    {
        if (type.Name == "vector" && !type.IsUdt) return IsScylla ? (Major >= 2025 ? [IndexType.Vector] : []) : Major >= 5 ? [IndexType.Sai] : [];
        if (type.Name is "counter" or "duration") return [];
        return !IsScylla && Major >= 5 && SaiCanHold(type) ? [IndexType.Standard, IndexType.Sai] : [IndexType.Standard];
    }

    private static bool SaiCanHold(CqlType type) => !type.IsUdt && type.Name is not ("blob" or "tuple" or "counter" or "duration") && type.Args.All(SaiCanHold);

    public IReadOnlyList<string> CompactionStrategies => IsScylla
        ? ["IncrementalCompactionStrategy", "SizeTieredCompactionStrategy", "LeveledCompactionStrategy", "TimeWindowCompactionStrategy"]
        : [.. Major >= 5 ? ["UnifiedCompactionStrategy"] : Array.Empty<string>(), "SizeTieredCompactionStrategy", "LeveledCompactionStrategy", "TimeWindowCompactionStrategy"];
    public IReadOnlyList<string> Compressors => IsScylla
        ? ["LZ4WithDictsCompressor", "ZstdWithDictsCompressor", "LZ4Compressor", "ZstdCompressor", "SnappyCompressor", "DeflateCompressor"]
        : ["LZ4Compressor", .. Major >= 4 ? ["ZstdCompressor"] : Array.Empty<string>(), "SnappyCompressor", "DeflateCompressor"];
    public override string ToString() => $"{Product} {Version}";
}
