using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CQLient.Core.Schema;
using CQLient.Core.Session;

namespace CQLient.App.ViewModels;

/// <summary>One setting of a compaction strategy; empty, or <see cref="StorageVm.Default"/> among choices, leaves it to the server.</summary>
/// <param name="Choices">The values allowed, or null when it is typed.</param>
public sealed partial class StorageSetting(string key, string label, string value, IReadOnlyList<string>? choices, Action changed) : ObservableObject
{
    public string Key { get; } = key;
    public string Label { get; } = label;
    public IReadOnlyList<string>? Choices { get; } = choices;
    public bool IsTyped => Choices is null;
    [ObservableProperty] private string? _value = value;
    partial void OnValueChanged(string? value) => changed();
}

/// <summary>The part of a table or view form that decides how its data is stored. Settings it does not show are kept.</summary>
public sealed partial class StorageVm : ObservableObject
{
    public const string Default = "(server default)";
    public const string None = "None";
    private const string ChunkKey = "chunk_length_in_kb";

    private readonly TableOptions _current;
    private readonly bool _isNew, _isScylla, _isView;
    private readonly Action _changed;

    /// <param name="current">Null for a table that is yet to be created.</param>
    public StorageVm(TableOptions? current, ServerInfo server, bool isView, Action changed)
    {
        (_current, _isNew, _isScylla, _isView, _changed) = (current ?? TableOptions.Empty, current is null, server.IsScylla, isView, changed);
        _compaction = _current.CompactionClass ?? Default;
        _compression = _current.CompressionClass ?? (current is null ? Default : None);
        Compactions = Choices(_compaction, server.CompactionStrategies);
        Compressions = Choices(_compression, [None, .. server.Compressors]);
        _settings = SettingsOf(_compaction);
        _chunk = _current.Compression.GetValueOrDefault(ChunkKey, "");
        _cachedKeys = _current.Caching.GetValueOrDefault("keys", Default);
        CachedKeyChoices = Choices(_cachedKeys, ["ALL", "NONE"]);
        _cachedRows = _current.Caching.GetValueOrDefault("rows_per_partition", "");
        _gcGrace = _current.GcGraceSeconds?.ToString(CultureInfo.InvariantCulture) ?? "";
        _bloomFilter = _current.BloomFilterChance?.ToString(CultureInfo.InvariantCulture) ?? "";
    }

    public IReadOnlyList<string> Compactions { get; }
    public IReadOnlyList<string> Compressions { get; }
    public IReadOnlyList<string> CachedKeyChoices { get; }
    [ObservableProperty] private string? _compaction;
    [ObservableProperty] private IReadOnlyList<StorageSetting> _settings;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasChunk))] private string? _compression;
    [ObservableProperty] private string? _chunk;
    [ObservableProperty] private string? _cachedKeys;
    [ObservableProperty] private string? _cachedRows;
    [ObservableProperty] private string? _gcGrace;
    [ObservableProperty] private string? _bloomFilter;
    public bool HasChunk => Compression is not (null or Default or None);

    partial void OnCompactionChanged(string? value) => Settings = SettingsOf(value);
    partial void OnCompressionChanged(string? value) => Chunk = value == _current.CompressionClass ? _current.Compression.GetValueOrDefault(ChunkKey, "") : "";
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e) { base.OnPropertyChanged(e); _changed(); }

    /// <summary>The current value is always offered, even when this form does not know it.</summary>
    private static string[] Choices(string current, IEnumerable<string> known) => known.Contains(current) ? [.. known] : [current, .. known];

    private StorageSetting[] SettingsOf(string? strategy)
    {
        (string Key, string Label, string[]? Choices)[] shown = strategy switch
        {
            "SizeTieredCompactionStrategy" => [("min_threshold", "Fewest files to merge", null), ("max_threshold", "Most files to merge", null)],
            "LeveledCompactionStrategy" => [("sstable_size_in_mb", "File size (MB)", null)],
            "TimeWindowCompactionStrategy" => [("compaction_window_size", "Window size", null), ("compaction_window_unit", "Window unit", ["MINUTES", "HOURS", "DAYS"])],
            "UnifiedCompactionStrategy" => [("scaling_parameters", "Scaling (e.g. T4, L10)", null), ("target_sstable_size", "Target file size (e.g. 1GiB)", null)],
            "IncrementalCompactionStrategy" => [("sstable_size_in_mb", "File size (MB)", null), ("space_amplification_goal", "Space amplification goal", null)],
            _ => []
        };
        return shown.Select(s =>
        {
            var value = strategy == _current.CompactionClass ? _current.Compaction.GetValueOrDefault(s.Key, "") : "";
            if (s.Choices is null) return new StorageSetting(s.Key, s.Label, value, null, _changed);
            value = value.Length > 0 ? value : Default;
            return new StorageSetting(s.Key, s.Label, value, Choices(value, [Default, .. s.Choices]), _changed);
        }).ToArray();
    }

    /// <exception cref="FormatException">A value cannot be used.</exception>
    public TableOptions Build()
    {
        var compaction = Compaction is null or Default ? _current.Compaction : Edit(_current.Compaction, Compaction == _current.CompactionClass, "class", Compaction,
            Settings.Select(s => (s.Key, s.Key is "min_threshold" or "max_threshold" or "sstable_size_in_mb" or "compaction_window_size" ? Whole(s.Value, s.Label, 1) : s.Value == Default ? "" : Trim(s.Value))));

        var compression = Compression switch
        {
            null or Default => _current.Compression,
            None when _current.CompressionClass is null && !_isNew => _current.Compression,
            None => _isScylla ? new Dictionary<string, string> { ["sstable_compression"] = "" } : new Dictionary<string, string> { ["enabled"] = "false" },
            _ => Edit(_current.Compression, Compression == _current.CompressionClass, _isScylla ? "sstable_compression" : "class", Compression, [(ChunkKey, Whole(Chunk, "Chunk size", 1))])
        };

        var rows = Trim(CachedRows).ToUpperInvariant();
        if (rows is not ("" or "ALL" or "NONE")) rows = Whole(rows, "Cached rows per partition", 1, "ALL, NONE or a whole number");
        var caching = Edit(_current.Caching, true, "keys", CachedKeys is null or Default ? "" : CachedKeys, [("rows_per_partition", rows)]);

        var bloom = _current.BloomFilterChance;
        if (Trim(BloomFilter) is { Length: > 0 } typed)
            bloom = double.TryParse(typed, NumberStyles.Float, CultureInfo.InvariantCulture, out var chance) && chance is > 0 and <= 1 ? chance
                : throw new FormatException("Bloom filter chance must be a number above 0 and up to 1, such as 0.01.");
        // Writes to a view that could not be delivered are kept only this long, so the server refuses 0.
        var grace = Whole(GcGrace, "Grace period", _isView ? 1 : 0);
        return new(compaction, compression, caching, grace.Length > 0 ? int.Parse(grace, CultureInfo.InvariantCulture) : _current.GcGraceSeconds, bloom);
    }

    /// <summary>Starts from the current settings if they still apply; empty values are left out.</summary>
    private static Dictionary<string, string> Edit(IReadOnlyDictionary<string, string> current, bool keep, string nameKey, string name, IEnumerable<(string Key, string Value)> settings)
    {
        var result = keep ? new Dictionary<string, string>(current) : [];
        // What is kept may spell the class in full, which is no change.
        foreach (var (key, value) in !keep || nameKey == "keys" ? settings.Prepend((nameKey, name)) : settings)
            if (value.Length > 0) result[key] = value; else result.Remove(key);
        return result;
    }

    private static string Trim(string? text) => text?.Trim() ?? "";

    private static string Whole(string? text, string what, int least, string? expected = null)
    {
        var typed = Trim(text);
        if (typed.Length == 0) return "";
        return int.TryParse(typed, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= least ? n.ToString(CultureInfo.InvariantCulture)
            : throw new FormatException($"{what} must be {expected ?? "a whole number"}{(least > 0 ? $", at least {least}" : "")}.");
    }
}
