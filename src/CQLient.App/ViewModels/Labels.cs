using Avalonia.Data.Converters;
using CQLient.Core.Export;
using CQLient.Core.Schema;

namespace CQLient.App.ViewModels;

public static class Labels
{
    public static readonly FuncValueConverter<ExportFormat, string> Format = new(f => f switch
    {
        ExportFormat.Csv => "CSV", ExportFormat.Json => "JSON", _ => "CQL INSERT statements"
    });
    public static readonly FuncValueConverter<ColumnInfo?, string> Role = new(c => c?.Kind switch
    {
        ColumnKind.PartitionKey => "Partition key", ColumnKind.Clustering => c.Descending ? "Clustering key, descending" : "Clustering key, ascending",
        ColumnKind.Static => "Static", _ => ""
    });
    public static readonly FuncValueConverter<ColumnRole, string> DraftRole = new(r => r switch
    {
        ColumnRole.PartitionKey => "Partition key", ColumnRole.ClusteringAsc => "Clustering, asc", ColumnRole.ClusteringDesc => "Clustering, desc", _ => r.ToString()
    });
    public static readonly FuncValueConverter<TabletMode, string> Tablets = new(t => t == TabletMode.ServerDefault ? "Server default" : t.ToString());
    public static readonly FuncValueConverter<IndexType?, string> Index = new(t => t switch
    {
        IndexType.Sai => "Storage-attached (SAI)", IndexType.Vector => "Vector search", _ => "Standard secondary index"
    });
    public static readonly FuncValueConverter<ResourceKind, string> Resource = new(k => k switch
    {
        ResourceKind.AllKeyspaces => "All keyspaces", ResourceKind.AllFunctions => "All functions", ResourceKind.KeyspaceFunctions => "All functions in a keyspace",
        ResourceKind.AllRoles => "All roles", _ => k.ToString()
    });
    public static readonly FuncValueConverter<TimeSpan, string> Milliseconds = new(t => $"{t.TotalMilliseconds:N3} ms");
    public static readonly FuncValueConverter<DateTimeOffset, string> LocalTime = new(t => t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
}

public static class ChartLabels
{
    public static readonly FuncValueConverter<bool, string> XAxis = new(histogram => histogram ? "Values of" : "X axis");
}
