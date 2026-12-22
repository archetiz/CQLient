using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CQLient.Core.Export;
using CQLient.Core.Schema;
using CQLient.Core.Session;

namespace CQLient.App.ViewModels;

/// <param name="All">Streams everything from the server; null when only the loaded rows are available.</param>
public sealed record ExportSource(string Name, IReadOnlyList<ResultColumn> Columns, IReadOnlyList<object?[]> Loaded,
    Func<CancellationToken, IAsyncEnumerable<ResultPage>>? All, TableInfo? Table);

public sealed partial class ExportVm : DialogVm
{
    private readonly ExportSource _source;
    private readonly IDialogs _dialogs;
    private CancellationTokenSource? _running;

    public ExportVm(ExportSource source, IDialogs dialogs) : base($"Export {source.Name}", "Export…")
    {
        (_source, _dialogs) = (source, dialogs);
        Formats = Exporter.CanExportCql(source.Columns, source.Table) ? [ExportFormat.Csv, ExportFormat.Json, ExportFormat.Cql] : [ExportFormat.Csv, ExportFormat.Json];
        _allRows = source.All is not null;
    }

    public IReadOnlyList<ExportFormat> Formats { get; }
    public IReadOnlyList<string> Delimiters { get; } = ["Comma", "Semicolon", "Tab", "Pipe"];
    public bool CanExportAll => _source.All is not null;
    public string LoadedLabel => $"Only the {_source.Loaded.Count:N0} loaded rows";
    [ObservableProperty] private bool _allRows;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCsv))] private ExportFormat _format;
    [ObservableProperty] private string _delimiter = "Comma";
    [ObservableProperty] private bool _header = true;
    [ObservableProperty] private string _nullText = "";
    [ObservableProperty] private string? _progress;
    public bool IsCsv => Format == ExportFormat.Csv;
    /// <summary>Summary for the status bar once the export has finished.</summary>
    public string? Outcome { get; private set; }

    public ExportOptions Options => new(Format)
    {
        Delimiter = Delimiter switch { "Semicolon" => ';', "Tab" => '\t', "Pipe" => '|', _ => ',' },
        Header = Header, NullText = NullText, Table = _source.Table
    };

    protected override async Task<bool> AcceptAsync()
    {
        var path = await _dialogs.PickSaveAsync(_source.Name, Format.ToString().ToLowerInvariant());
        if (path is null) return false;
        using var running = _running = new CancellationTokenSource();
        try
        {
            var pages = AllRows && _source.All is { } all ? all(running.Token) : Loaded(running.Token);
            var report = new Progress<long>(n => { if (_running is not null) Progress = $"{n:N0} rows written"; });
            var options = Options;
            var rows = await Task.Run(() => Exporter.ToFileAsync(path, pages, options, report, running.Token));
            Outcome = $"Exported {rows:N0} rows to {path}";
            return true;
        }
        catch (OperationCanceledException) { Progress = "Export cancelled; no file was written."; return false; }
        finally { _running = null; }
    }

    private async IAsyncEnumerable<ResultPage> Loaded([EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        yield return new ResultPage(_source.Columns, _source.Loaded);
        await Task.CompletedTask;
    }

    /// <summary>The first Cancel stops a running export; the next closes the form.</summary>
    public override void Cancel()
    {
        if (_running is { } running) running.Cancel();
        else base.Cancel();
    }
}
