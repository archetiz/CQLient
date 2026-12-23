using System.Collections;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CQLient.App.ViewModels;

namespace CQLient.App.Views;

/// <summary>A data grid whose columns come from a query result, with optional in-place editing.</summary>
public sealed class ResultGrid : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<GridColumn>?> ColumnsProperty = AvaloniaProperty.Register<ResultGrid, IReadOnlyList<GridColumn>?>(nameof(Columns));
    public static readonly StyledProperty<IEnumerable?> RowsProperty = AvaloniaProperty.Register<ResultGrid, IEnumerable?>(nameof(Rows));
    public static readonly StyledProperty<bool> IsEditableProperty = AvaloniaProperty.Register<ResultGrid, bool>(nameof(IsEditable));

    public static readonly StyledProperty<int> RowOffsetProperty = AvaloniaProperty.Register<ResultGrid, int>(nameof(RowOffset));

    private readonly DataGrid _grid = new()
    {
        AutoGenerateColumns = false, CanUserReorderColumns = true, CanUserResizeColumns = true, CanUserSortColumns = true,
        GridLinesVisibility = DataGridGridLinesVisibility.All, SelectionMode = DataGridSelectionMode.Extended, HeadersVisibility = DataGridHeadersVisibility.All,
        RowHeight = 26, ClipboardCopyMode = DataGridClipboardCopyMode.None
    };
    private (string Text, bool IsNull) _beforeEdit;
    /// <summary>Whether the last right click was on a value, rather than beside the row's last one.</summary>
    private bool _menuOnValue;

    public IReadOnlyList<GridColumn>? Columns { get => GetValue(ColumnsProperty); set => SetValue(ColumnsProperty, value); }
    public IEnumerable? Rows { get => GetValue(RowsProperty); set => SetValue(RowsProperty, value); }
    public bool IsEditable { get => GetValue(IsEditableProperty); set => SetValue(IsEditableProperty, value); }
    /// <summary>Rows on earlier pages, so line numbers continue across pages.</summary>
    public int RowOffset { get => GetValue(RowOffsetProperty); set => SetValue(RowOffsetProperty, value); }
    private IGridHost? Host => DataContext as IGridHost;

    public ResultGrid()
    {
        Content = _grid;
        _grid.SelectionChanged += (_, _) => { if (Host is { } host) host.SelectedRows = _grid.SelectedItems.OfType<RowVm>().ToArray(); };
        _grid.CurrentCellChanged += (_, _) => UpdateCurrentCell();
        _grid.SelectionChanged += (_, _) => UpdateCurrentCell();
        _grid.LoadingRow += (_, e) =>
        {
            e.Row.Bind(BackgroundProperty, new Binding(nameof(RowVm.State)) { Converter = RowBrush.Instance });
            NumberLater();
        };
        _grid.AddHandler(DoubleTappedEvent, OnHeaderDoubleTapped, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        _grid.CellPointerPressed += (_, e) =>
        {
            if (!e.PointerPressedEventArgs.GetCurrentPoint(this).Properties.IsRightButtonPressed) return;
            if (!_grid.SelectedItems.Contains(e.Row.DataContext)) _grid.SelectedItem = e.Row.DataContext;
            // The empty space after the last column is a cell that belongs to no column.
            _menuOnValue = e.Column is not null;
            if (_menuOnValue) _grid.CurrentColumn = e.Column;
        };
        _grid.BeginningEdit += (_, e) =>
        {
            // Keys identify the row, so they are fixed once it exists.
            var cell = Cell(e.Row.DataContext, e.Column);
            e.Cancel = !IsEditable || cell is null || e.Row.DataContext is RowVm { IsDeleted: true } || (cell.Column.IsKey && e.Row.DataContext is RowVm { IsNew: false });
            if (!e.Cancel) _beforeEdit = (cell!.Text, cell.IsNull);
        };
        _grid.CellEditEnding += (_, e) =>
        {
            if (e.EditAction != DataGridEditAction.Cancel || Cell(e.Row.DataContext, e.Column) is not { } cell) return;
            if (_beforeEdit.IsNull) cell.SetNull(); else cell.Text = _beforeEdit.Text;
        };
        _grid.DoubleTapped += async (_, e) =>
        {
            if (!IsEditable && (e.Source as Visual)?.FindAncestorOfType<DataGridCell>(true) is not null && Host is { } host) await host.ViewValueAsync();
        };
        _grid.AddHandler(KeyDownEvent, OnGridKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _grid.ContextRequested += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<DataGridCell>(true) is null) return;
            BuildMenu().ShowAt(_grid, true);
            e.Handled = true;
        };
    }

    private static CellVm? Cell(object? row, DataGridColumn? column) => row is RowVm vm && column?.Tag is int i && i < vm.Cells.Count ? vm.Cells[i] : null;
    private void UpdateCurrentCell() { if (Host is { } host) host.CurrentCell = Cell(_grid.SelectedItem, _grid.CurrentColumn); }

    private async void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (Host is not { } host || e.Source is TextBox) return;
        var shortcuts = host.Shortcuts;
        if (shortcuts.Matches(ShortcutCommand.EditCell, e))
        {
            e.Handled = true;
            if (!IsEditable || _grid.SelectedItem is not { } row || _grid.CurrentColumn is not { } column) return;
            _grid.ScrollIntoView(row, column);
            _grid.BeginEdit();
        }
        else if (shortcuts.Matches(ShortcutCommand.Copy, e))
        {
            e.Handled = true;
            if (host.SelectedRows.Count > 1) await host.CopyRowsAsync(); else await host.CopyCellAsync();
        }
        else if (shortcuts.Matches(ShortcutCommand.DeleteRows, e) && IsEditable && host is TableTabVm table)
        {
            e.Handled = true;
            table.DeleteRowsCommand.Execute(null);
        }
        else if (e.Key == Key.F2) e.Handled = true; // the grid's own key, which the user gave up
    }

    private MenuFlyout BuildMenu()
    {
        var menu = new MenuFlyout();
        void Add(string label, Func<Task> action, bool danger = false)
        {
            var item = new MenuItem { Header = label };
            if (danger) item.Classes.Add("danger");
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
        if (Host is not { } host) return menu;
        if (_menuOnValue)
        {
            Add("View value", host.ViewValueAsync);
            Add("Copy value", host.CopyCellAsync);
        }
        Add("Copy selected rows", host.CopyRowsAsync);
        if (!IsEditable || host is not TableTabVm table) return menu;
        Task Run(System.Windows.Input.ICommand command) { command.Execute(null); return Task.CompletedTask; }
        menu.Items.Add(new Separator());
        if (_menuOnValue) Add("Set value to null", () => Run(table.SetNullCommand));
        Add("Duplicate rows", () => Run(table.DuplicateRowsCommand));
        Add("Undo changes to rows", () => Run(table.RevertRowsCommand));
        Add("Delete rows", () => Run(table.DeleteRowsCommand), danger: true);
        return menu;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ColumnsProperty) BuildColumns();
        else if (change.Property == RowsProperty) {
            _grid.ItemsSource = Rows;
            if (change.OldValue is INotifyCollectionChanged old) old.CollectionChanged -= OnRowsChanged;
            if (change.NewValue is INotifyCollectionChanged rows) rows.CollectionChanged += OnRowsChanged;
            NumberLater();
        }
        else if (change.Property == RowOffsetProperty) NumberLater();
        else if (change.Property == IsEditableProperty) _grid.IsReadOnly = !IsEditable;
    }

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e) => NumberLater();

    private bool _numbering;

    /// <summary>Renumbers the rows on screen once pending changes have settled; inserting or sorting moves many at a time.</summary>
    private void NumberLater()
    {
        if (_numbering) return;
        _numbering = true;
        Dispatcher.UIThread.Post(() =>
        {
            _numbering = false;
            _grid.RowHeaderWidth = 18 + 7 * Math.Max(2, (RowOffset + ((Rows as ICollection)?.Count ?? 0)).ToString().Length);
            foreach (var row in _grid.GetVisualDescendants().OfType<DataGridRow>())
            {
                if (row.Header is not TextBlock number)
                    row.Header = number = new TextBlock { FontSize = 11, Opacity = 0.9, Classes = { "muted" }, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
                number.Text = (RowOffset + row.Index + 1).ToString();
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Double-clicking a header edge, where the resize cursor shows, fits that column to its longest loaded value.</summary>
    private void OnHeaderDoubleTapped(object? sender, TappedEventArgs e)
    {
        const double edge = 5; // the grid's own resize zone
        if ((e.Source as Visual)?.FindAncestorOfType<DataGridColumnHeader>(true) is not { } header) return;
        var column = _grid.Columns.FirstOrDefault(c => ReferenceEquals(c.Header, header.Content));
        var x = e.GetPosition(header).X;
        if (column is not null && x <= edge) column = _grid.Columns.Where(c => c.DisplayIndex < column.DisplayIndex).MaxBy(c => c.DisplayIndex);
        else if (x < header.Bounds.Width - edge) return;
        if (column is null) return;
        e.Handled = true;
        FitColumn(column);
    }

    private void FitColumn(DataGridColumn column)
    {
        // Cells have a font size of their own, so measure with a real one.
        var cell = (Avalonia.Controls.Primitives.TemplatedControl?)_grid.GetVisualDescendants().OfType<DataGridCell>().FirstOrDefault() ?? _grid;
        double Measure(string text, bool bold) => new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(cell.FontFamily, FontStyle.Normal, bold ? FontWeight.Bold : FontWeight.Normal), cell.FontSize, null).Width;

        // Measuring every value would be slow; the widest is all but certainly among the longest.
        var cells = (Rows?.OfType<RowVm>() ?? []).Select(r => Cell(r, column)).OfType<CellVm>().OrderByDescending(c => c.Display.Length).Take(200);
        var widest = cells.Select(c => Measure(c.Display, c.IsModified) + (c.CanGenerate ? 26 : 0)).DefaultIfEmpty(0).Max() + 22;
        var title = column.Header is Control { DesiredSize.Width: var w } ? w + 44 : 0; // room for the sort arrow
        column.Width = new DataGridLength(Math.Ceiling(Math.Max(widest, title)));
    }

    private void BuildColumns()
    {
        _grid.Columns.Clear();
        var columns = Columns ?? [];
        for (var i = 0; i < columns.Count; i++)
        {
            var (column, path) = (columns[i], $"Cells[{i}]");
            _grid.Columns.Add(new DataGridTemplateColumn
            {
                Tag = i, Header = Header(column), MinWidth = 60, Width = new DataGridLength(InitialWidth(column)),
                CanUserSort = true, SortMemberPath = path, CustomSortComparer = new CellComparer(i),
                CellTemplate = new FuncDataTemplate<RowVm>((_, _) => View(path), true),
                CellEditingTemplate = new FuncDataTemplate<RowVm>((_, _) => Editor(path), true)
            });
        }
    }

    private TableTabVm? _table;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_table is not null) _table.EditRequested -= EditCell;
        _table = DataContext as TableTabVm;
        if (_table is not null) _table.EditRequested += EditCell;
    }

    private void EditCell(RowVm row, int column)
    {
        if (_grid.Columns.FirstOrDefault(c => c.Tag is int i && i == column) is not { } target) return;
        _grid.CommitEdit();
        _grid.SelectedItem = row;
        _grid.ScrollIntoView(row, target);
        // The row only exists as a control once the scroll has been laid out.
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_grid.SelectedItem, row)) return;
            _grid.Focus();
            _grid.CurrentColumn = target;
            _grid.BeginEdit();
        }, DispatcherPriority.Background);
    }

    /// <summary>Fills in a new key value. Not focusable, so using it does not end an edit in progress.</summary>
    private static Button GenerateButton(string path)
    {
        var icon = new PathIcon { Width = 13, Height = 13, Data = (Geometry)Application.Current!.FindResource("Icon.Generate")! };
        icon.Bind(ForegroundProperty, icon.GetResourceObservable("Accent"));
        var button = new Button { Classes = { "flat" }, Content = icon, Padding = new Thickness(5, 2), MinHeight = 0, Focusable = false, VerticalAlignment = VerticalAlignment.Center };
        button.Bind(IsVisibleProperty, new Binding(path + ".CanGenerate"));
        button.Bind(ToolTip.TipProperty, new Binding(path + ".GenerateTip"));
        button.Bind(Avalonia.Automation.AutomationProperties.NameProperty, new Binding(path + ".GenerateTip"));
        button.Bind(Button.CommandProperty, new Binding(path + ".GenerateCommand"));
        return button;
    }

    private static double InitialWidth(GridColumn c) => Math.Max(c.Name.Length * 9 + 50, c.Type.Name switch
    {
        "uuid" or "timeuuid" => 350, "timestamp" => 225, "text" or "blob" => 240, "boolean" or "tinyint" or "smallint" or "int" => 90, _ when c.Type.IsStructured => 260, _ => 130
    });

    private static StackPanel Header(GridColumn column)
    {
        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        top.Children.Add(new TextBlock { Text = column.Name, FontWeight = FontWeight.SemiBold });
        if (column.KindLabel.Length > 0)
        {
            var badge = new TextBlock { Text = column.KindLabel, FontSize = 10, VerticalAlignment = VerticalAlignment.Center };
            badge.Bind(TextBlock.ForegroundProperty, badge.GetResourceObservable("Accent"));
            top.Children.Add(badge);
        }
        var type = new TextBlock { Text = column.Type.ToString(), FontSize = 10.5, Classes = { "muted" } };
        return new StackPanel { Children = { top, type } };
    }

    private static Border View(string path)
    {
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        text.Bind(TextBlock.TextProperty, new Binding(path + ".Display"));
        text.Bind(OpacityProperty, new Binding(path + ".IsNull") { Converter = new Avalonia.Data.Converters.FuncValueConverter<bool, double>(n => n ? 0.65 : 1) });
        text.Bind(TextBlock.FontStyleProperty, new Binding(path + ".IsNull") { Converter = new Avalonia.Data.Converters.FuncValueConverter<bool, FontStyle>(n => n ? FontStyle.Italic : FontStyle.Normal) });
        var generate = GenerateButton(path);
        DockPanel.SetDock(generate, Dock.Right);
        var border = new Border { Child = new DockPanel { Children = { generate, text } }, Background = Brushes.Transparent };
        border.Bind(ToolTip.TipProperty, new Binding(path + ".Problem"));
        border.Bind(Border.BorderThicknessProperty, new Binding(path + ".Problem") { Converter = new Avalonia.Data.Converters.FuncValueConverter<string?, Thickness>(p => new Thickness(p is null ? 0 : 2)) });
        border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("Danger"));
        text.Bind(TextBlock.FontWeightProperty, new Binding(path + ".IsModified") { Converter = new Avalonia.Data.Converters.FuncValueConverter<bool, FontWeight>(m => m ? FontWeight.Bold : FontWeight.Normal) });
        return border;
    }

    private static TextBox Editor(string path)
    {
        var box = new TextBox { VerticalContentAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(1), MinHeight = 0, Padding = new Thickness(7, 2), InnerRightContent = GenerateButton(path) };
        box.Bind(TextBox.TextProperty, new Binding(path + ".Text") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        box.AttachedToVisualTree += (_, _) => { box.Focus(); box.SelectAll(); };
        return box;
    }

    /// <summary>Orders the loaded rows by value, with nulls first and mixed types by their text.</summary>
    private sealed class CellComparer(int index) : IComparer
    {
        public int Compare(object? x, object? y)
        {
            var (a, b) = ((x as RowVm)?.Values[index], (y as RowVm)?.Values[index]);
            if (a is null || b is null) return (a is null ? 0 : 1) - (b is null ? 0 : 1);
            if (a is string s && b is string t) return string.CompareOrdinal(s, t);
            return a.GetType() == b.GetType() && a is IComparable c ? c.CompareTo(b)
                : string.CompareOrdinal(Core.Cql.CqlValue.ToDisplay(a), Core.Cql.CqlValue.ToDisplay(b));
        }
    }

    private sealed class RowBrush : Avalonia.Data.Converters.IValueConverter
    {
        public static readonly RowBrush Instance = new();
        public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        {
            var key = value switch { RowState.Added => "AddedWash", RowState.Modified => "ModifiedWash", RowState.Deleted => "DeletedWash", _ => null };
            var app = Application.Current!;
            return key is not null && app.TryGetResource(key, app.ActualThemeVariant, out var brush) ? brush : Brushes.Transparent;
        }
        public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }
}
