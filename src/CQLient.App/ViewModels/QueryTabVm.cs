using System.Collections.ObjectModel;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CQLient.Core.Cql;
using CQLient.Core.Data;
using CQLient.Core.Schema;
using CQLient.Core.Session;
using CQLient.Core.Storage;

namespace CQLient.App.ViewModels;

public sealed partial class ResultVm : ObservableObject
{
    private readonly List<object?[]> _values = [];
    private byte[]? _next;

    public ResultVm(string title, QueryRequest request, ResultPage page, TableInfo? table)
    {
        (Title, Request, Table, Source) = (title, request, table, page.Columns);
        // Mark key columns when the result comes from a known table.
        Columns = page.Columns.Select(c => new GridColumn(c.Name, c.Type,
            table is not null && c.Table == table.Name && table.Column(c.Name) is { } known ? known.Kind : ColumnKind.Regular)).ToArray();
        Append(page);
    }

    public string Title { get; }
    public QueryRequest Request { get; }
    public TableInfo? Table { get; }
    public IReadOnlyList<ResultColumn> Source { get; }
    public IReadOnlyList<GridColumn> Columns { get; }
    public ObservableCollection<RowVm> Rows { get; } = [];
    public IReadOnlyList<object?[]> Values => _values;
    public ChartVm Chart { get; } = new();
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _hasMore;

    public QueryRequest NextRequest => Request with { Page = _next, Tracing = false };

    public void Append(ResultPage page)
    {
        _values.AddRange(page.Rows);
        foreach (var row in page.Rows) Rows.Add(new RowVm(Columns, row));
        _next = page.NextPage;
        HasMore = _next is not null;
        Summary = $"{_values.Count:N0} rows{(HasMore ? " loaded, more available" : "")}";
        Chart.Load(Source, _values.ToArray());
    }
    public override string ToString() => Title;
}

public sealed record MessageVm(string Text, bool IsError)
{
    public string Time { get; } = DateTime.Now.ToString("HH:mm:ss");
}

public sealed partial class QueryTabVm : TabVm, IGridHost, ICqlEditorHost
{
    private CancellationTokenSource? _running;
    private string _clean = "";

    public QueryTabVm(MainVm main, ConnectionVm connection, string? keyspace, string text, int number) : base(main, connection)
    {
        Title = $"Query {number}";
        Document = new TextDocument(text);
        _clean = text;
        _keyspace = keyspace;
        Keyspaces = connection.Schema.Keyspaces.Select(k => k.Name).ToArray();
        connection.Changed += OnSchemaChanged;
    }

    public QueryTabVm(MainVm main, ConnectionVm connection, SavedQueryTab saved) : this(main, connection, saved.Keyspace, saved.Text, 0)
    {
        Title = saved.Title;
        if (saved.IsUnsaved) _clean = "";
        if (!Keyspaces.Contains(Keyspace)) Keyspace = null;
        Caret = Math.Clamp(saved.Caret, 0, Document.TextLength);
        if (ConsistencyLevels.Contains(saved.Consistency)) Consistency = saved.Consistency;
        (Tracing, Limit) = (saved.Tracing, saved.Limit);
    }

    public override SavedTab Capture() => new SavedQueryTab(SavedConnection, Title, Keyspace, Document.Text, Caret, Consistency, Tracing, Limit, UnsavedWork is not null);
    public override void OnSessionSaved() => _clean = Document.Text;

    public override string Icon => "Query";
    public override string? UnsavedWork => Document.Text.Trim().Length > 0 && Document.Text != _clean ? $"{Title}: text that was not run or saved" : null;
    public override void OnClosed() { _running?.Cancel(); Connection.Changed -= OnSchemaChanged; }

    private void OnSchemaChanged()
    {
        var selected = Keyspace;
        Keyspaces = Connection.Schema.Keyspaces.Select(k => k.Name).ToArray();
        Keyspace = Keyspaces.Contains(selected) ? selected : null;
    }

    public TextDocument Document { get; }
    public int Caret { get; set; }
    public string Selection { get; set; } = "";
    public event Action<int>? RevealRequested;

    [ObservableProperty] private IReadOnlyList<string> _keyspaces;
    [ObservableProperty] private string? _keyspace;
    public static IReadOnlyList<string> ConsistencyLevels => CqlSession.ConsistencyLevels;
    [ObservableProperty] private string _consistency = "LOCAL_ONE";
    [ObservableProperty] private bool _tracing;
    /// <summary>Added to SELECT statements that do not set a LIMIT themselves; empty for none.</summary>
    [ObservableProperty] private decimal? _limit;
    public ObservableCollection<ResultVm> Results { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasResults))] private ResultVm? _selectedResult;
    public bool HasResults => SelectedResult is not null;
    public ObservableCollection<MessageVm> Messages { get; } = [];
    [ObservableProperty] private TraceInfo? _trace;
    [ObservableProperty] private string _traceSummary = "Turn on Trace and run a statement to see how the server executed it.";
    /// <summary>0 results, 1 chart, 2 messages, 3 trace, 4 history.</summary>
    [ObservableProperty] private int _panel;
    public ObservableCollection<HistoryEntry> History => Main.History;

    public IReadOnlyList<RowVm> SelectedRows { get; set; } = [];
    public CellVm? CurrentCell { get; set; }

    [RelayCommand]
    public Task RunAsync()
    {
        if (Selection.Trim().Length > 0) return RunStatementsAsync(CqlScript.Split(Selection), highlight: false);
        return RunStatementsAsync(CqlScript.At(Document.Text, Caret) is { } statement ? [statement] : [], highlight: true);
    }

    [RelayCommand] public Task RunAllAsync() => RunStatementsAsync(CqlScript.Split(Document.Text), highlight: true);
    [RelayCommand] private void Stop() => _running?.Cancel();

    private async Task RunStatementsAsync(IReadOnlyList<CqlStatement> statements, bool highlight)
    {
        if (IsBusy || statements.Count == 0) return;
        var destructive = statements.Where(s => s.IsDestructive).ToArray();
        if (destructive.Length > 0 && !await Dialogs.ShowAsync(new ConfirmVm("Run destructive statements?", "This permanently deletes data or schema.", "Run")
            { Detail = string.Join(";\n", destructive.Select(s => s.Text)), IsDanger = true })) return;

        _clean = Document.Text;
        Error = null;
        IsBusy = true;
        Results.Clear();
        Messages.Clear();
        (SelectedResult, Trace) = (null, null);
        var schemaChanged = false;
        using var running = _running = new CancellationTokenSource();
        try
        {
            foreach (var statement in statements)
            {
                var ok = false;
                try
                {
                    if (statement.IsCqlshCommand) throw new FormatException($"{statement.Verb} is a cqlsh command, not CQL. Use the options above the editor instead.");
                    if (statement.UseKeyspace is { } target)
                    {
                        if (Connection.Schema.Keyspace(target) is null) throw new FormatException($"Keyspace '{target}' does not exist.");
                        Keyspace = target;
                        Messages.Add(new($"Using keyspace {target}", false));
                    }
                    else
                    {
                        await ExecuteAsync(statement, running.Token);
                        schemaChanged |= statement.ChangesSchema;
                    }
                    ok = true;
                }
                catch (Exception e)
                {
                    Messages.Add(new($"{CqlErrors.Describe(e)}\n    {FirstLine(statement.Text)}", true));
                    if (highlight) RevealRequested?.Invoke(statement.Start);
                }
                finally { Main.AddHistory(new(DateTimeOffset.Now, Connection.Profile.Name, Keyspace, statement.Text, ok)); }
                if (!ok) break;
            }
            SelectedResult = Results.LastOrDefault();
            Panel = Messages.Any(m => m.IsError) || Results.Count == 0 ? 2 : Panel is 1 or 3 && Results.Count > 0 ? Panel : 0;
            if (schemaChanged) await Connection.ReloadSchemaAsync();
        }
        catch (Exception e) { Error = CqlErrors.Describe(e); }
        finally { IsBusy = false; _running = null; }
    }

    private async Task ExecuteAsync(CqlStatement statement, CancellationToken ct)
    {
        var limited = Limit is not null && statement.IsSelect && !SelectText.HasLimit(statement.Text);
        var request = new QueryRequest(limited ? SelectText.WithLimit(statement.Text, (int?)Limit) : statement.Text) { Keyspace = Keyspace, PageSize = Main.Settings.PageSize, Consistency = Consistency, Tracing = Tracing };
        var page = await Session.ExecuteAsync(request, ct);
        if (page.Columns.Count > 0)
            Results.Add(new ResultVm($"Result {Results.Count + 1}", request, page,
                SelectText.HasAliases(statement.Text) ? null : CqlCompletion.FindTable(statement.Text, Connection.Schema, Keyspace)));
        var outcome = page.Applied switch { true => "applied", false => "not applied: the condition was not met", _ => page.Columns.Count > 0 ? $"{page.Rows.Count:N0} rows{(limited ? $" (LIMIT {Limit} added)" : "")}" : "done" };
        Messages.Add(new($"{FirstLine(statement.Text)}  →  {outcome}, {page.Elapsed.TotalMilliseconds:N0} ms, {page.Coordinator}", false));
        foreach (var warning in page.Warnings) Messages.Add(new("⚠ " + warning, false));
        if (page.TraceId is { } id)
        {
            Trace = await Session.ReadTraceAsync(id, ct);
            TraceSummary = $"{FirstLine(statement.Text)}\nCoordinator {Trace.Coordinator}, server time {(Trace.Duration is { } d ? $"{d.TotalMilliseconds:N2} ms" : "not reported yet")}";
        }
    }

    private static string FirstLine(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        return line.Length > 120 ? line[..119] + "…" : line;
    }

    [RelayCommand]
    private Task LoadMoreAsync() => SelectedResult is not { HasMore: true } result || IsBusy ? Task.CompletedTask : Guard(async () =>
    {
        using var running = _running = new CancellationTokenSource();
        try { result.Append(await Session.ExecuteAsync(result.NextRequest, running.Token)); }
        finally { _running = null; }
    });

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (SelectedResult is not { } result) return;
        var isSelect = CqlScript.Split(result.Request.Cql) is [{ IsSelect: true }];
        // Only a SELECT can safely be run again to fetch everything.
        var export = new ExportVm(new(result.Table?.Name ?? "result", result.Source, result.Values,
            isSelect ? ct => Session.ExecutePagesAsync(result.Request with { PageSize = 1000, Tracing = false }, ct) : null, result.Table), Dialogs);
        if (await Dialogs.ShowAsync(export)) Main.Status = export.Outcome!;
    }

    [RelayCommand]
    private Task OpenAsync() => Guard(async () =>
    {
        if (await Dialogs.PickOpenAsync("cql") is not { } path) return;
        if (UnsavedWork is { } work && !await Dialogs.ShowAsync(new ConfirmVm("Replace the text?", work, "Replace") { IsDanger = true })) return;
        Document.Text = _clean = await File.ReadAllTextAsync(path);
        Title = Path.GetFileName(path);
    });

    [RelayCommand]
    private Task SaveAsync() => Guard(async () =>
    {
        if (await Dialogs.PickSaveAsync(Path.GetFileNameWithoutExtension(Title), "cql") is not { } path) return;
        await File.WriteAllTextAsync(path, Document.Text);
        _clean = Document.Text;
        Title = Path.GetFileName(path);
    });

    public void InsertFromHistory(HistoryEntry entry)
    {
        var separator = Document.TextLength == 0 ? "" : Document.Text.TrimEnd().EndsWith(';') ? "\n\n" : ";\n\n";
        Document.Insert(Document.TextLength, separator + entry.Cql + ";");
    }

    [RelayCommand] private Task ClearHistoryAsync() => Main.ClearHistoryAsync();
}
