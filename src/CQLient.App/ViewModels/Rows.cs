using System.Numerics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CQLient.Core.Cql;
using CQLient.Core.Data;
using CQLient.Core.Schema;
using CQLient.Core.Session;

namespace CQLient.App.ViewModels;

public sealed record GridColumn(string Name, CqlType Type, ColumnKind Kind)
{
    public string KindLabel => Kind switch { ColumnKind.PartitionKey => "PK", ColumnKind.Clustering => "CK", ColumnKind.Static => "static", _ => "" };
    public bool IsKey => Kind is ColumnKind.PartitionKey or ColumnKind.Clustering;
}

public enum RowState { Unchanged, Modified, Added, Deleted }

public sealed partial class CellVm(GridColumn column, object? value, RowVm row) : ObservableObject
{
    private const int PreviewLength = 300;
    private string _text = CqlValue.ToDisplay(value, column.Type);
    private bool _isNull = value is null;

    public GridColumn Column { get; } = column;
    public object? Value { get; } = value;
    public bool IsModified { get; private set; }
    /// <summary>Why the current text cannot be stored in this column.</summary>
    [ObservableProperty] private string? _problem;

    public bool IsNull => _isNull;
    public string Display => _isNull ? "null" : _text.Length > PreviewLength || _text.AsSpan().ContainsAny('\r', '\n')
        ? _text[..Math.Min(_text.Length, PreviewLength)].ReplaceLineEndings(" ↵ ") + (_text.Length > PreviewLength ? "…" : "") : _text;

    public string Text
    {
        get => _text;
        set
        {
            value ??= "";
            // Leaving an untouched null cell must not turn it into an empty string.
            if (value == _text) return;
            Set(value, false);
        }
    }

    /// <summary>Offered on the key cells of new rows only; null otherwise.</summary>
    public string? GenerateTip => row.IsNew && Column.IsKey ? ValueGenerator.Describe(Column.Type) : null;
    public bool CanGenerate => GenerateTip is not null;
    [RelayCommand] private void Generate() => Text = ValueGenerator.Generate(Column.Type);

    public void SetNull() => Set("", true);
    public void Revert() => Set(CqlValue.ToDisplay(Value, Column.Type), Value is null);

    private void Set(string text, bool isNull)
    {
        (_text, _isNull) = (text, isNull);
        IsModified = isNull ? Value is not null : Value is null || text != CqlValue.ToDisplay(Value, Column.Type);
        try { ToLiteral(); Problem = null; }
        catch (FormatException e) { Problem = e.Message; }
        OnPropertyChanged(string.Empty);
        row.CellChanged();
    }

    /// <summary>The CQL literal for the current text, or null for a null cell.</summary>
    public string? ToLiteral() => _isNull ? null : CqlValue.ParseInput(_text, Column.Type);

    /// <summary>For counters: how much to add so the shown value becomes the typed one.</summary>
    public string? CounterDelta() => ToLiteral() is { } literal
        ? (BigInteger.Parse(literal) - (Value is long old ? old : 0)).ToString() : null;
}

public sealed class RowVm : ObservableObject
{
    private readonly Action? _changed;
    private bool _isDeleted;

    public RowVm(IReadOnlyList<GridColumn> columns, IReadOnlyList<object?> values, Action? changed = null, bool isNew = false)
    {
        (Values, IsNew, _changed) = (values, isNew, changed);
        Cells = columns.Select((c, i) => new CellVm(c, values[i], this)).ToArray();
    }

    public IReadOnlyList<object?> Values { get; }
    public IReadOnlyList<CellVm> Cells { get; }
    public bool IsNew { get; }
    public bool IsDeleted { get => _isDeleted; set { if (SetProperty(ref _isDeleted, value)) CellChanged(); } }
    public RowState State => IsDeleted ? RowState.Deleted : IsNew ? RowState.Added : Cells.Any(c => c.IsModified) ? RowState.Modified : RowState.Unchanged;

    internal void CellChanged() { OnPropertyChanged(nameof(State)); _changed?.Invoke(); }

    public void Revert()
    {
        foreach (var cell in Cells) if (cell.IsModified) cell.Revert();
        IsDeleted = false;
    }

    /// <exception cref="FormatException">A cell holds text its column cannot store.</exception>
    public IReadOnlyList<string> ToStatements(TableInfo table, bool conditional, int? ttl = null)
    {
        return State switch
        {
            RowState.Added => [MutationBuilder.Insert(table, Literals(_ => true), conditional, ttl)],
            RowState.Deleted => [MutationBuilder.Delete(table, Literals(c => c.Column.IsKey), conditional)],
            RowState.Modified => MutationBuilder.Update(table, Literals(c => c.Column.IsKey), Literals(c => c.IsModified), conditional, ttl),
            _ => []
        };
    }

    private Dictionary<string, string?> Literals(Func<CellVm, bool> which) => Cells.Where(which).ToDictionary(c => c.Column.Name, c =>
    {
        try { return c.Column.Type.Name == "counter" && !c.Column.IsKey ? c.CounterDelta() : c.ToLiteral(); }
        catch (FormatException e) { throw new FormatException($"{c.Column.Name}: {e.Message}"); }
    });

    /// <summary>Whether only static columns were edited, which belong to the partition rather than to this row.</summary>
    public bool ChangesOnlyStatic => State == RowState.Modified && Cells.Where(c => c.IsModified).All(c => c.Column.Kind == ColumnKind.Static);

    /// <summary>What <see cref="ToStatements"/> writes, as far as other rows in a batch are concerned.</summary>
    public BatchRow ToBatchRow() => new(Literals(c => c.Column.IsKey), Literals(c => c.Column.Kind == ColumnKind.Static && State switch
    {
        RowState.Added => !c.IsNull, // inserts leave nulls out
        RowState.Modified => c.IsModified,
        _ => false
    }));
}

/// <summary>Implemented by view models that show a grid, so the grid can report what the user is pointing at.</summary>
public interface IGridHost
{
    Shortcuts Shortcuts { get; }
    IReadOnlyList<RowVm> SelectedRows { get; set; }
    CellVm? CurrentCell { get; set; }
    IDialogs Dialogs { get; }
}

public static class GridHostActions
{
    public static Task ViewValueAsync(this IGridHost host) => host.CurrentCell is not { } cell ? Task.CompletedTask
        : host.Dialogs.ShowAsync(new ValueVm($"{cell.Column.Name}  ({cell.Column.Type})", cell.IsModified ? cell.Text : CqlValue.ToDetail(cell.Value), host.Dialogs));

    public static Task CopyCellAsync(this IGridHost host) =>
        host.CurrentCell is { } cell ? host.Dialogs.CopyAsync(cell.Text) : Task.CompletedTask;

    /// <summary>Tab-separated, which spreadsheets paste into columns.</summary>
    public static Task CopyRowsAsync(this IGridHost host) => host.SelectedRows.Count == 0 ? Task.CompletedTask
        : host.Dialogs.CopyAsync(string.Join("\n", host.SelectedRows.Select(r => string.Join("\t", r.Cells.Select(c => c.Text.ReplaceLineEndings(" ").Replace('\t', ' '))))));
}
