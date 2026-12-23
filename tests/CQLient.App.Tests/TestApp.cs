using Avalonia;
using Avalonia.Headless;
using CQLient.App.ViewModels;
using CQLient.Core.Session;
using CQLient.Core.Storage;

[assembly: AvaloniaTestApplication(typeof(CQLient.App.Tests.TestAppBuilder))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace CQLient.App.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>Answers dialogs in code: the handler fills in the form, then the form's own OK logic runs.</summary>
public sealed class ScriptedDialogs : IDialogs
{
    public List<DialogVm> Shown { get; } = [];
    public Func<DialogVm, bool> Answer { get; set; } = _ => true;
    public string? SavePath { get; set; }
    public string? OpenPath { get; set; }
    public string? Copied { get; private set; }

    public async Task<bool> ShowAsync(DialogVm dialog)
    {
        Shown.Add(dialog);
        if (!Answer(dialog)) return false;
        var closed = false;
        dialog.Closed += ok => closed = ok;
        await dialog.OkAsync();
        return closed;
    }
    public Task<string?> PickSaveAsync(string suggestedName, string extension) => Task.FromResult(SavePath);
    public Task<string?> PickOpenAsync(string extension) => Task.FromResult(OpenPath);
    public Task CopyAsync(string text) { Copied = text; return Task.CompletedTask; }
}

public sealed class NoSecrets : ISecretProtector
{
    public bool IsAvailable => false;
    public string Protect(string secret) => throw new NotSupportedException();
    public string? Unprotect(string value) => null;
}

/// <summary>A main view model over temporary files and, for live tests, a throwaway keyspace with sample data.</summary>
public sealed class Workspace : IAsyncDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("cqlient-app");
    public ScriptedDialogs Dialogs { get; } = new();
    public MainVm Main { get; }
    public string Folder => _folder.FullName;
    public string Keyspace { get; } = "cqlient_test_" + Guid.NewGuid().ToString("N")[..12];
    public ConnectionVm Connection => Main.Connections[0];

    public Workspace() => Main = new MainVm(new AppStorage(Folder), Dialogs, new NoSecrets());

    public static async Task<Workspace> LiveAsync()
    {
        var endpoint = Environment.GetEnvironmentVariable("CQLIENT_TEST_ENDPOINT");
        Assert.SkipWhen(string.IsNullOrEmpty(endpoint), "Set CQLIENT_TEST_ENDPOINT (host:port) to run live tests.");
        var w = new Workspace();
        w.Dialogs.Answer = d => { if (d is ConnectionDialogVm c) (c.Name, c.Hosts) = ("Local ScyllaDB", endpoint!); return true; };
        await w.Main.NewConnectionAsync();
        Assert.True(w.Connection.IsConnected, w.Main.Status);
        w.Dialogs.Shown.Clear();
        await w.Run($"CREATE KEYSPACE {w.Keyspace} WITH replication = {{'class': 'NetworkTopologyStrategy', '{w.Connection.Session!.Server.Datacenters[0]}': 1}}"
            + (w.Connection.Session.Server.IsScylla ? " AND tablets = {'enabled': false}" : ""));
        await w.Run($"CREATE TABLE {w.Keyspace}.readings (station text, at timestamp, temperature double, humidity int, tags set<text>, note text, PRIMARY KEY (station, at)) WITH CLUSTERING ORDER BY (at DESC)");
        await w.Run($"CREATE TABLE {w.Keyspace}.people (id int PRIMARY KEY, name text, email text)");
        var writes = new List<Task>();
        foreach (var (station, s) in new[] { "Harbour", "Hilltop", "Riverside" }.Select((n, i) => (n, i)))
            for (var h = 0; h < 40; h++)
                writes.Add(w.Run($"INSERT INTO {w.Keyspace}.readings (station, at, temperature, humidity, tags, note) VALUES ('{station}', '2025-06-{1 + h / 24:00} {h % 24:00}:00:00Z', "
                    + $"{14 + s * 2 + 6 * Math.Sin((h - 8) / 24.0 * 2 * Math.PI):0.0}, {60 + (h * 7 + s * 5) % 30}, {{'auto', 'v{s}'}}, {(h % 5 == 0 ? "'checked'" : "null")})"));
        await Task.WhenAll(writes);
        await w.Connection.ReloadSchemaAsync();
        return w;
    }

    public Task<ResultPage> Run(string cql) => Connection.Session!.ExecuteAsync(new(cql));
    public Core.Schema.TableInfo Table(string name) => Connection.Schema.Table(Keyspace, name)!;

    public async ValueTask DisposeAsync()
    {
        // A test that failed while disconnected must still clean up after itself.
        if (Main.Connections.Count > 0) await Connection.ConnectAsync(null);
        if (Main.Connections.Count > 0 && Connection.IsConnected) await Run($"DROP KEYSPACE IF EXISTS {Keyspace}");
        await Main.ShutdownAsync();
        _folder.Delete(true);
    }
}
