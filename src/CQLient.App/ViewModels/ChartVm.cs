using CommunityToolkit.Mvvm.ComponentModel;
using CQLient.Core.Charts;
using CQLient.Core.Session;

namespace CQLient.App.ViewModels;

public sealed partial class ChartColumn(string name, int index, Action changed) : ObservableObject
{
    public string Name { get; } = name;
    public int Index { get; } = index;
    [ObservableProperty] private bool _isSelected;
    partial void OnIsSelectedChanged(bool value) => changed();
    public override string ToString() => Name;
}

/// <summary>Charts the rows already loaded into a grid.</summary>
public sealed partial class ChartVm : ObservableObject
{
    private IReadOnlyList<ResultColumn> _columns = [];
    private IReadOnlyList<object?[]> _rows = [];
    private bool _loading;

    public IReadOnlyList<ChartKind> Kinds { get; } = Enum.GetValues<ChartKind>();
    public IReadOnlyList<Aggregation> Aggregations { get; } = Enum.GetValues<Aggregation>();
    [ObservableProperty] private IReadOnlyList<ChartColumn> _xColumns = [];
    [ObservableProperty] private IReadOnlyList<ChartColumn> _yColumns = [];
    [ObservableProperty] private ChartColumn? _x;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBar), nameof(IsHistogram))] private ChartKind _kind;
    [ObservableProperty] private Aggregation _aggregation;
    [ObservableProperty] private decimal? _bins = 20;
    [ObservableProperty] private ChartData? _data;
    [ObservableProperty] private string? _problem = "Run a query or load rows first.";
    [ObservableProperty] private string _note = "";

    public bool IsBar => Kind == ChartKind.Bar;
    public bool IsHistogram => Kind == ChartKind.Histogram;

    public void Load(IReadOnlyList<ResultColumn> columns, IReadOnlyList<object?[]> rows)
    {
        var sameShape = columns.SequenceEqual(_columns);
        (_columns, _rows) = (columns, rows);
        if (!sameShape)
        {
            _loading = true;
            XColumns = columns.Select((c, i) => new ChartColumn(c.Name, i, Update)).ToArray();
            YColumns = columns.Select((c, i) => (c, i)).Where(x => ChartBuilder.IsPlottable(x.c.Type)).Select(x => new ChartColumn(x.c.Name, x.i, Update)).ToArray();
            // Start with a label or date against the first measure that is not itself the X axis.
            X = XColumns.FirstOrDefault(c => !columns[c.Index].Type.IsNumeric && !columns[c.Index].Type.IsStructured) ?? XColumns.FirstOrDefault();
            if (YColumns.LastOrDefault(c => c.Index != X?.Index) is { } y) y.IsSelected = true;
            else Aggregation = Aggregation.Count;
            _loading = false;
        }
        Update();
    }

    partial void OnXChanged(ChartColumn? value) => Update();
    partial void OnKindChanged(ChartKind value) => Update();
    partial void OnAggregationChanged(Aggregation value) => Update();
    partial void OnBinsChanged(decimal? value) => Update();

    private void Update()
    {
        if (_loading) return;
        try
        {
            Data = ChartBuilder.Build(_columns, _rows, new(Kind, X?.Index ?? -1, YColumns.Where(y => y.IsSelected).Select(y => y.Index).ToArray(), Aggregation, (int)(Bins ?? 20)));
            Problem = null;
            Note = string.Join(" ", Data.Notes.Prepend($"Based on the {_rows.Count:N0} loaded rows only."));
        }
        catch (FormatException e) { (Data, Problem, Note) = (null, e.Message, ""); }
    }
}
