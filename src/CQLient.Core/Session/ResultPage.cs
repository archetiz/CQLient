using CQLient.Core.Cql;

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

    public IReadOnlyList<string> CompactionStrategies => IsScylla
        ? ["IncrementalCompactionStrategy", "SizeTieredCompactionStrategy", "LeveledCompactionStrategy", "TimeWindowCompactionStrategy"]
        : [.. Major >= 5 ? ["UnifiedCompactionStrategy"] : Array.Empty<string>(), "SizeTieredCompactionStrategy", "LeveledCompactionStrategy", "TimeWindowCompactionStrategy"];
    public IReadOnlyList<string> Compressors => IsScylla
        ? ["LZ4WithDictsCompressor", "ZstdWithDictsCompressor", "LZ4Compressor", "ZstdCompressor", "SnappyCompressor", "DeflateCompressor"]
        : ["LZ4Compressor", .. Major >= 4 ? ["ZstdCompressor"] : Array.Empty<string>(), "SnappyCompressor", "DeflateCompressor"];
    public override string ToString() => $"{Product} {Version}";
}
