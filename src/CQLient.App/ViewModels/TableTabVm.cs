using System.Collections.ObjectModel;
using System.Diagnostics;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CQLient.Core.Cql;
using CQLient.Core.Data;
using CQLient.Core.Schema;
using CQLient.Core.Session;
using CQLient.Core.Storage;

namespace CQLient.App.ViewModels;

public sealed partial class FilterVm(IReadOnlyList<ColumnInfo> columns) : ObservableObject
{
    public IReadOnlyList<ColumnInfo> Columns { get; } = columns;
    [ObservableProperty] private IReadOnlyList<string> _operators = Filter.OperatorsFor(columns[0].Type);
    [ObservableProperty] private ColumnInfo _column = columns[0];
    [ObservableProperty] private string _operator = Filter.OperatorsFor(columns[0].Type)[0];
    [ObservableProperty] private string _value = "";

    partial void OnColumnChanged(ColumnInfo value)
    {
        var operators = Filter.OperatorsFor(value.Type);
        if (ReferenceEquals(operators, Operators)) return;
        Operators = operators;
        Operator = operators[0];
    }
}

public sealed partial class TableTabVm : TabVm, IGridHost, ICqlEditorHost
{
    private readonly Stack<(byte[]? Page, int Offset)> _previous = new();
    private byte[]? _page, _next;
    /// <summary>The statement behind the grid; paging, export and counting use this, not text still being typed.</summary>
    private string _executed;
    /// <summary>The statement the filter bar last produced.</summary>
    private string _generated;
    private IReadOnlyList<ResultColumn> _resultColumns = [];

    public TableTabVm(MainVm main, ConnectionVm connection, TableInfo table) : base(main, connection)
    {
        _table = table;
        Title = table.Name;
        PageSize = main.Settings.PageSize;
        _pageSizeInput = PageSize;
        _columns = [];
        _isEditable = !table.IsReadOnly;
        _executed = _generated = SelectBuilder.Select(table, []);
        Document = new TextDocument(_executed + ";");
        connection.Changed += OnSchemaChanged;
    }

    public TableTabVm(MainVm main, ConnectionVm connection, TableInfo table, SavedTableTab saved) : this(main, connection, table)
    {
        // Opening the tab runs this, so never take anything but a SELECT from a file.
        if (CqlScript.Split(saved.Executed) is [{ IsSelect: true } select])
        {
            _executed = select.Text;
            _generated = saved.IsFilterQuery ? _executed : "";
        }
        foreach (var filter in saved.Filters)
            if (table.Column(filter.Column) is { } column && Filter.OperatorsFor(column.Type).Contains(filter.Operator))
                Filters.Add(new FilterVm(table.Columns) { Column = column, Operator = filter.Operator, Value = filter.Value });
        SyncLimit();
        Limit = saved.Limit; // may have been typed but not applied yet
        Document.Text = saved.Text;
        Document.UndoStack.ClearAll();
        Caret = Math.Clamp(saved.Caret, 0, Document.TextLength);
        (UseConditions, UseBatch) = (saved.UseConditions, saved.UseBatch);
    }

    public override SavedTab Capture() => new SavedTableTab(SavedConnection, Table.Keyspace, Table.Name, Document.Text, Caret, _executed,
        _executed == _generated, Filters.Select(f => new SavedFilter(f.Column.Name, f.Operator, f.Value)).ToArray(), Limit, UseConditions, UseBatch);

    public override string Icon => Table.IsView ? "View" : "Table";
    public override string? UnsavedWork => PendingCount > 0 ? $"{Title}: {PendingCount} unapplied row change{(PendingCount == 1 ? "" : "s")}" : null;
    public override void OnClosed() { _counting?.Cancel(); StopSearching(); Connection.Changed -= OnSchemaChanged; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanAlter), nameof(CanCreateView), nameof(CanEditOptions))] private TableInfo _table;
    [ObservableProperty] private IReadOnlyList<GridColumn> _columns;
    public ObservableCollection<RowVm> Rows { get; } = [];
    public ObservableCollection<FilterVm> Filters { get; } = [];
    public ChartVm Chart { get; } = new();
    /// <summary>The query's LIMIT; empty for none. Typing here changes nothing until the query is run.</summary>
    [ObservableProperty] private decimal? _limit;
    /// <summary>The box was changed since the last run, so it wins over a LIMIT in the text.</summary>
    private bool _limitEdited;
    /// <summary>The page size being typed; applied when the first page is next loaded.</summary>
    [ObservableProperty] private decimal? _pageSizeInput;
    public int PageSize { get; private set; }
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string? _count;
    [ObservableProperty] private string _ddl = "";
    [ObservableProperty] private bool _useConditions;
    [ObservableProperty] private bool _useBatch;
    public bool CanBatch => !Table.IsCounter;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPending)), NotifyCanExecuteChangedFor(nameof(ReviewCommand), nameof(DiscardCommand))] private int _pendingCount;
    public bool HasPending => PendingCount > 0;
    /// <summary>Seconds until the pending inserts and updates expire; 0 for never, empty for the table's default.</summary>
    [ObservableProperty] private decimal? _ttl;
    public static decimal MaxTtl => MutationBuilder.MaxTtl;
    public bool CanExpire => !Table.IsCounter;
    // It belongs to these changes: left in place, it would quietly make later ones expire too.
    partial void OnPendingCountChanged(int value) { if (value == 0) Ttl = null; }
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(NextCommand))] private bool _hasNext;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(PreviousCommand))] private bool _hasPrevious;

    public IReadOnlyList<RowVm> SelectedRows { get; set; } = [];
    public CellVm? CurrentCell { get; set; }
    public TextDocument Document { get; }
    public int Caret { get; set; }
    public string Selection { get; set; } = "";
    public string? Keyspace => Table.Keyspace;
    public event Action<int>? RevealRequested;
    /// <summary>Asks the grid to scroll to a row and start editing a column.</summary>
    public event Action<RowVm, int>? EditRequested;
    /// <summary>Whether the current result can be written back to the table.</summary>
    [ObservableProperty] private bool _isEditable;
    /// <summary>How many rows come before this page.</summary>
    [ObservableProperty] private int _rowOffset;
    [ObservableProperty] private string _editNote = "";
    public bool CanAlter => !Table.IsReadOnly;
    /// <summary>Unlike its columns, a view's options can be changed.</summary>
    public bool CanEditOptions => !KeyspaceInfo.IsSystemName(Table.Keyspace);
    public string OptionsLabel => Table.IsView ? "View options…" : "Table options…";
    public bool CanCreateView => CanAlter && !Table.IsCounter;

    private async void OnSchemaChanged()
    {
        if (!Connection.IsConnected) return;
        var current = Connection.Schema.Table(Table.Keyspace, Table.Name);
        if (current is null) { Error = "This table no longer exists."; return; }
        var sameColumns = current.Columns.SequenceEqual(Table.Columns);
        Table = current;
        if (sameColumns) return;
        if (HasPending) Error = "The table's columns changed. Apply or discard your changes, then refresh.";
        else await RefreshAsync();
    }

    /// <summary>Runs the selected text, or the statement at the cursor.</summary>
    [RelayCommand]
    public async Task RunAsync()
    {
        if (IsBusy) return;
        var statement = Selection.Trim().Length > 0 ? CqlScript.Split(Selection).FirstOrDefault() : CqlScript.At(Document.Text, Caret);
        if (statement is null) return;
        if (!statement.IsSelect) { Error = "Only SELECT statements run here, because the grid shows and edits their rows. Use a query tab for anything else."; return; }
        if (!await ConfirmDiscardAsync()) return;
        if (_limitEdited)
        {
            var text = SelectText.WithLimit(statement.Text, (int?)Limit);
            if (statement.Text == _generated) _generated = text;
            if (Selection.Trim().Length == 0)
            {
                Document.Replace(statement.Start, statement.Text.Length, text);
                Caret = statement.Start;
            }
            statement = statement with { Text = text };
        }
        // Filters that no longer describe what is shown would be misleading.
        if (statement.Text != _generated) { Filters.Clear(); _generated = ""; }
        _executed = statement.Text;
        SyncLimit();
        await FirstPageAsync();
        if (Error is not null && Selection.Length == 0) RevealRequested?.Invoke(statement.Start);
    }

    /// <summary>Shows the limit of the query that is about to run, which the user may have typed there.</summary>
    private void SyncLimit() => (Limit, _limitEdited) = (SelectText.Limit(_executed), false);

    partial void OnLimitChanged(decimal? value) => _limitEdited = true;

    /// <summary>Writes the filter bar into the query and runs it.</summary>
    [RelayCommand]
    public async Task ApplyFiltersAsync()
    {
        if (!await ConfirmDiscardAsync()) return;
        Filter[] filters;
        try
        {
            filters = Filters.Select(f => new Filter(f.Column, f.Operator, f.Value)).ToArray();
            var search = filters.Any(f => f.IsNearest);
            if (search && Limit > SelectBuilder.MaxNearest) throw new FormatException($"ANN OF finds at most {SelectBuilder.MaxNearest:N0} rows. Lower the limit.");
            if (SelectBuilder.NearestBlocker(Table, filters) is { } reason) throw new FormatException(reason);
            if (search) Limit ??= SelectBuilder.DefaultNearest;
            foreach (var (f, i) in filters.Select((f, i) => (f, i)))
                try { f.ToCql(); }
                catch (FormatException e) { throw new FormatException($"Filter {i + 1} ({f.Column.Name}): {e.Message}"); }
        }
        catch (FormatException e) { Error = e.Message; return; }

        var scans = !filters.Any(f => f.IsNearest) && SelectBuilder.NeedsFiltering(Table, filters);
        var allow = scans || SelectBuilder.NearestAllowsFiltering(Table, filters);
        if (scans && !await Dialogs.ShowAsync(new ConfirmVm("This filter scans the table",
            "These columns cannot be looked up through the primary key or an index, so the server has to read and discard rows. On a large table this can be slow and affect other users.",
            "Scan with ALLOW FILTERING") { Detail = SelectBuilder.Select(Table, filters, true), IsDanger = true })) return;
        _executed = _generated = SelectText.WithLimit(SelectBuilder.Select(Table, filters, allow), (int?)Limit);
        SyncLimit();
        Document.Text = _executed + ";"; // can be undone in the editor
        await FirstPageAsync();
    }

    [RelayCommand] private void AddFilter() => Filters.Add(new FilterVm(Table.Columns));
    [RelayCommand]
    private async Task RemoveFilterAsync(FilterVm filter)
    {
        Filters.Remove(filter);
        if (Filters.Count == 0 && _executed == _generated && SelectText.WithLimit(_executed, null) != SelectBuilder.Select(Table, [])) await ApplyFiltersAsync();
    }

    [RelayCommand]
    public async Task RefreshAsync() { if (await ConfirmDiscardAsync()) await FirstPageAsync(); }

    private Task FirstPageAsync()
    {
        _counting?.Cancel();
        ApplyPageSize();
        _previous.Clear();
        RowOffset = 0;
        Count = null;
        foreach (var gone in Filters.Where(f => Table.Column(f.Column.Name) is null).ToArray()) Filters.Remove(gone);
        return LoadAsync(null);
    }

    private QueryRequest Query => new(_executed) { PageSize = PageSize, Keyspace = Keyspace };

    private CancellationTokenSource? _searching;
    /// <summary>The rows the server returned for this page, without the user's edits.</summary>
    private readonly List<object?[]> _fetched = [];
    private string _summaryEnd = "";

    private Task LoadAsync(byte[]? page) => IsBusy ? Task.CompletedTask : Guard(async () =>
    {
        StopSearching();
        var result = await Session.ExecuteAsync(Query with { Page = page });
        var (rows, next, more) = (result.Rows.ToList(), result.NextPage, false);
        // A filtered scan can return short or even empty pages while matches remain, so give it a moment to fill this one.
        var clock = Stopwatch.StartNew();
        while (rows.Count < PageSize && next is { } from && !more && clock.Elapsed < TimeSpan.FromSeconds(1))
        {
            (var extra, next, more) = await ReadOnAsync(from, rows.Count, CancellationToken.None);
            rows.AddRange(extra);
        }
        (_page, _next, _resultColumns) = (page, next, result.Columns);
        Rows.Clear();
        var blocker = SelectText.EditBlocker(_executed, result.Columns, Table, CqlCompletion.FindTable(_executed, Connection.Schema, Keyspace));
        (IsEditable, EditNote) = (blocker is null, blocker ?? "");
        var columns = result.Columns.Select(c => new GridColumn(c.Name, blocker is null ? Table.Column(c.Name)!.Type with { Fields = c.Type.Fields } : c.Type,
            blocker is null || Table.IsReadOnly ? Table.Column(c.Name)?.Kind ?? ColumnKind.Regular : ColumnKind.Regular)).ToArray();
        if (!columns.SequenceEqual(Columns)) Columns = columns; // otherwise keep the user's column widths and order
        _fetched.Clear();
        _summaryEnd = $", {result.Elapsed.TotalMilliseconds + clock.Elapsed.TotalMilliseconds:N0} ms" + (result.Warnings.Count > 0 ? "  ⚠ " + string.Join(" ", result.Warnings) : "");
        Show(rows);
        (HasNext, HasPrevious) = (more, _previous.Count > 0);
        var searching = next is not null && !more;
        Summarize(searching ? SearchState.Running : SearchState.Done);
        UpdatePending();
        if (searching) _ = SearchAsync();
    });

    private void Show(IReadOnlyList<object?[]> rows)
    {
        _fetched.AddRange(rows);
        foreach (var row in rows) Rows.Add(new RowVm(Columns, row, UpdatePending));
        Chart.Load(_resultColumns, _fetched.ToArray());
    }

    /// <summary>Reads what follows a page that holds <paramref name="count"/> rows.</summary>
    /// <returns>Rows that still fit on the page and where to read on; or, when they do not fit, where they start and that there are more.</returns>
    private async Task<(IReadOnlyList<object?[]> Rows, byte[]? Next, bool More)> ReadOnAsync(byte[] next, int count, CancellationToken ct)
    {
        // ScyllaDB counts the rows it reads, not those that match, so a small page would make a filtered scan crawl.
        var size = SelectText.IsFiltering(_executed) ? PageSize : Math.Max(1, PageSize - count);
        var result = await Session.ExecuteAsync(Query with { Page = next, PageSize = size }, ct);
        return count + result.Rows.Count > PageSize ? ([], next, true) : (result.Rows, result.NextPage, false);
    }

    /// <summary>
    /// A server's paging state only says that it has not looked everywhere yet. So this looks on, adding matches while the
    /// page has room, until there is certainly another row for the next page or nothing left to read.
    /// </summary>
    private async Task SearchAsync()
    {
        using var searching = _searching = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        var more = false;
        try
        {
            // Limited, so that a forgotten tab does not scan a huge table to its end.
            while (_next is { } next && !more && clock.Elapsed < TimeSpan.FromMinutes(1))
            {
                (var rows, var after, more) = await ReadOnAsync(next, _fetched.Count, searching.Token);
                searching.Token.ThrowIfCancellationRequested();
                _next = after;
                if (rows.Count == 0) continue;
                Show(rows);
                Summarize(SearchState.Running);
            }
            Summarize(_next is null || more ? SearchState.Done : SearchState.Stopped);
        }
        catch (Exception) when (searching.IsCancellationRequested) { return; }
        catch (Exception e)
        {
            Error = CqlErrors.Describe(e);
            Summarize(SearchState.Stopped);
        }
        finally { if (_searching == searching) _searching = null; }
        HasNext = _next is not null; // after giving up, Next searches on
    }

    private void StopSearching()
    {
        if (_searching is not { } searching) return;
        _searching = null;
        searching.Cancel();
        // Stays this way only if what comes next fails.
        HasNext = _next is not null;
        Summarize(SearchState.Stopped);
    }

    private enum SearchState { Done, Running, Stopped }

    private void Summarize(SearchState state)
    {
        var partial = _fetched.Count < PageSize;
        Summary = (_fetched.Count == 0 && state == SearchState.Done ? "No rows" : $"Page {_previous.Count + 1}, {_fetched.Count:N0} rows")
            + (partial ? state switch { SearchState.Running => " so far, searching for more…", SearchState.Stopped => " so far, more of the table left to search", _ => "" } : "") + _summaryEnd;
    }

    [RelayCommand(CanExecute = nameof(HasNext))]
    private async Task NextAsync()
    {
        if (IsBusy || _next is not { } next || !await ConfirmDiscardAsync()) return;
        var before = RowOffset;
        _previous.Push((_page, before));
        RowOffset += Rows.Count(r => !r.IsNew);
        await LoadAsync(next);
        if (Error is not null) { _previous.TryPop(out _); RowOffset = before; }
    }

    [RelayCommand(CanExecute = nameof(HasPrevious))]
    private async Task PreviousAsync()
    {
        if (IsBusy || !await ConfirmDiscardAsync() || !_previous.TryPop(out var previous)) return;
        var before = RowOffset;
        RowOffset = previous.Offset;
        await LoadAsync(previous.Page);
        if (Error is not null) { _previous.Push(previous); RowOffset = before; }
    }

    /// <summary>Takes over the typed page size; an empty box goes back to the current one.</summary>
    private void ApplyPageSize()
    {
        if (PageSizeInput is { } size && size != PageSize)
        {
            PageSize = (int)size;
            Main.SaveSettings(Main.Settings with { PageSize = PageSize });
        }
        PageSizeInput = PageSize;
    }

    private CancellationTokenSource? _counting;
    [ObservableProperty] private string _countLabel = "Count rows";

    /// <summary>Counts what the query returns, or stops a count in progress. The grid stays usable meanwhile.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task CountRowsAsync()
    {
        if (_counting is { } running) { running.Cancel(); return; }
        using var counting = _counting = new CancellationTokenSource();
        (Error, CountLabel, Count) = (null, "Stop counting", "Counting…");
        long total = 0;
        try
        {
            var source = CqlCompletion.FindTable(_executed, Connection.Schema, Keyspace);
            await foreach (var page in Session.ExecutePagesAsync(new(SelectText.ForCounting(_executed, source)) { Keyspace = Keyspace, PageSize = 5000 }, counting.Token))
                Count = $"{total += page.Rows.Count:N0} rows so far…";
            Count = $"{total:N0} rows";
        }
        catch (OperationCanceledException) { Count = total > 0 ? $"stopped after {total:N0} rows" : null; }
        catch (Exception e) { Count = null; Error = CqlErrors.Describe(e); }
        finally { _counting = null; CountLabel = "Count rows"; }
    }

    private void UpdatePending() => PendingCount = Rows.Count(r => r.State != RowState.Unchanged);

    private async Task<bool> ConfirmDiscardAsync() => !HasPending || await Dialogs.ShowAsync(
        new ConfirmVm("Discard changes?", $"{PendingCount} row change(s) have not been applied and will be lost.", "Discard") { IsDanger = true });

    [RelayCommand]
    private void AddRow()
    {
        if (!IsEditable) return;
        // At the top, next to the button, and brought into view: a row's place has no meaning in CQL until it is stored.
        var row = new RowVm(Columns, new object?[Columns.Count], UpdatePending, isNew: true);
        Rows.Insert(0, row);
        UpdatePending();
        EditFirstKey(row);
    }

    private void EditFirstKey(RowVm row) =>
        EditRequested?.Invoke(row, Columns.Select((c, i) => (c, i)).FirstOrDefault(x => x.c.IsKey).i);

    [RelayCommand]
    private void DuplicateRows()
    {
        if (!IsEditable) return;
        RowVm? last = null;
        foreach (var source in SelectedRows.ToArray())
        {
            var copy = new RowVm(Columns, new object?[Columns.Count], UpdatePending, isNew: true);
            foreach (var (from, to) in source.Cells.Zip(copy.Cells))
                if (!from.IsNull && from.Column.Type.Name != "counter") { to.Text = from.Text; }
            Rows.Insert(Rows.IndexOf(source) + 1, copy);
            last = copy;
        }
        UpdatePending();
        if (last is not null) EditFirstKey(last); // the copy needs a key of its own
    }

    [RelayCommand]
    private void DeleteRows()
    {
        if (!IsEditable) return;
        foreach (var row in SelectedRows.ToArray())
            if (row.IsNew) Rows.Remove(row); else row.IsDeleted = true;
        UpdatePending();
    }

    [RelayCommand]
    private void RevertRows()
    {
        foreach (var row in SelectedRows.ToArray())
            if (row.IsNew) Rows.Remove(row); else row.Revert();
        UpdatePending();
    }

    [RelayCommand]
    private void SetNull()
    {
        if (IsEditable && CurrentCell is { } cell && (!cell.Column.IsKey || IsNewRow(cell))) cell.SetNull();
    }
    private bool IsNewRow(CellVm cell) => Rows.Any(r => r.IsNew && r.Cells.Contains(cell));

    [RelayCommand(CanExecute = nameof(HasPending))]
    private void Discard()
    {
        foreach (var row in Rows.ToArray())
            if (row.IsNew) Rows.Remove(row); else row.Revert();
        UpdatePending();
    }

    [RelayCommand(CanExecute = nameof(HasPending))]
    public async Task ReviewAsync()
    {
        Error = null;
        if (Ttl is { } seconds && (seconds != decimal.Truncate(seconds) || seconds is < 0 or > MutationBuilder.MaxTtl))
        {
            Error = $"TTL must be a whole number of seconds, up to {MaxTtl:N0}.";
            return;
        }
        List<(RowVm Row, IReadOnlyList<string> Cql)> work;
        try { work = Rows.Where(r => r.State != RowState.Unchanged).Select(r => (r, r.ToStatements(Table, UseConditions, (int?)Ttl))).ToList(); }
        catch (FormatException e) { Error = e.Message; return; }

        var statements = work.SelectMany(w => w.Cql).ToArray();
        string? batch = null;
        if (UseBatch && CanBatch && statements.Length > 1)
        {
            if (MutationBuilder.BatchBlocker(Table, work.Select(w => w.Row.ToBatchRow()).ToArray(), UseConditions) is { } reason)
            {
                Error = $"{reason} Untick “Batch” to write these changes one by one.";
                return;
            }
            batch = MutationBuilder.Batch(statements);
        }

        const string noStatic = "\nFor a change to static columns only, this also happens when the partition has no static value yet. If that is the case, untick “Check that rows exist”.";
        var done = 0;
        var applied = await Dialogs.ShowAsync(new ReviewVm(statements, async () =>
        {
            if (batch is not null)
            {
                try
                {
                    if ((await Session.ExecuteAsync(new(batch))).Applied == false)
                        throw new InvalidOperationException("Nothing was written: the server's data did not meet the conditions of every statement." + (work.Any(w => w.Row.ChangesOnlyStatic) ? noStatic : ""));
                }
                catch (Exception e) when (CqlErrors.IsUncertain(e))
                {
                    throw new InvalidOperationException("The server did not confirm the batch in time, and it may still be applied. Check the data before trying again.\n" + CqlErrors.Describe(e), e);
                }
                done = work.Count;
                return true;
            }
            // Resume after the rows already written if the user retries.
            while (done < work.Count)
            {
                foreach (var cql in work[done].Cql)
                    if ((await Session.ExecuteAsync(new(cql))).Applied == false)
                        throw new InvalidOperationException($"{done} of {work.Count} rows written. The server's data did not meet the condition of:\n{cql}{(work[done].Row.ChangesOnlyStatic ? noStatic : "")}");
                done++;
            }
            return true;
        }, batch));
        if (done == 0) return;
        // Rows that were written no longer count as pending, even if a later one failed.
        if (applied) { foreach (var (row, _) in work) Rows.Remove(row); UpdatePending(); await LoadAsync(_page); Main.Status = $"Applied {done} row change{(done == 1 ? "" : "s")} to {Table.QualifiedName}"; }
        else
        {
            foreach (var (row, _) in work.Take(done)) Rows.Remove(row);
            UpdatePending();
            Error = $"{done} of {work.Count} rows were written and are hidden until you refresh; the rest are still pending.";
        }
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        var export = new ExportVm(new(Table.Name, _resultColumns, Rows.Where(r => !r.IsNew).Select(r => r.Values.ToArray()).ToArray(),
            ct => Session.ExecutePagesAsync(Query with { PageSize = 1000 }, ct), SelectText.HasAliases(_executed) ? null : Table), Dialogs);
        if (await Dialogs.ShowAsync(export)) Main.Status = export.Outcome!;
    }

    [RelayCommand]
    public Task LoadDdlAsync() => Guard(async () => Ddl = await Session.DescribeAsync(Table.IsView ? "MATERIALIZED VIEW" : "TABLE", Table.Keyspace, Table.Name));

    [RelayCommand] private Task CopyDdlAsync() => Dialogs.CopyAsync(Ddl);
    [RelayCommand] private Task AddColumnAsync() => Dialogs.ShowAsync(new AddColumnVm(Connection, Table));
    [RelayCommand] private Task EditOptionsAsync() => Dialogs.ShowAsync(new TableOptionsVm(Connection, Table));
    [RelayCommand] private Task CreateIndexAsync() => Dialogs.ShowAsync(new IndexDialogVm(Connection, Table));
    [RelayCommand] private Task CreateViewAsync() => Dialogs.ShowAsync(new ViewDialogVm(Connection, Table));

    [RelayCommand]
    private async Task RenameColumnAsync(ColumnInfo column)
    {
        if (!column.IsKey) { Error = "CQL only allows renaming primary key columns."; return; }
        await Dialogs.ShowAsync(new RenameColumnVm(Connection, Table, column.Name));
    }

    [RelayCommand]
    private async Task DropColumnAsync(ColumnInfo column)
    {
        if (column.IsKey) { Error = "Primary key columns cannot be dropped."; return; }
        await Main.DropAsync(Connection, $"column {column.Name}", "delete", DdlBuilder.DropColumn(Table, column.Name), "The column and all of its data will be deleted.");
    }

    [RelayCommand]
    private Task DropIndexAsync(IndexInfo index) => Main.DropIndexAsync(Connection, index.Keyspace, index.Name);
}
