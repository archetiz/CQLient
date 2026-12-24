using Avalonia;
using Avalonia.Headless;
using CQLient.App.ViewModels;
using CQLient.Core.Cql;
using CQLient.Core.Schema;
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

/// <summary>A main view model over temporary files, connected on request to a <see cref="FakeServer"/> with sample data.</summary>
public sealed class Workspace : IAsyncDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("cqlient-app");
    public ScriptedDialogs Dialogs { get; } = new();
    public MainVm Main { get; }
    public FakeServer Server { get; } = new(SampleSchema());
    public string Folder => _folder.FullName;
    public string Keyspace => "demo";
    public ConnectionVm Connection => Main.Connections[0];

    /// <param name="profiles">The connections the app already knows.</param>
    public Workspace(params ConnectionProfile[] profiles)
    {
        var storage = new AppStorage(Folder);
        if (profiles.Length > 0) storage.SaveProfiles(profiles);
        Main = new MainVm(storage, Dialogs, new NoSecrets());
        foreach (var connection in Main.Connections) connection.Connector = (_, _) => Task.FromResult<ICqlSession>(Server);
    }

    public static async Task<Workspace> ConnectedAsync()
    {
        var w = new Workspace(new ConnectionProfile { Name = "Local ScyllaDB", Hosts = "db.example" });
        w.Server.Rows["readings"] = Readings().ToArray();
        w.Server.Reply("WHERE station = 'Harbour'", Readings("Harbour").ToArray());
        w.Main.SelectedNode = w.Main.Tree[0];
        await w.Main.ConnectAsync(w.Connection);
        Assert.True(w.Connection.IsConnected, w.Main.Status);
        return w;
    }

    private static ColumnInfo Column(string name, string type, ColumnKind kind = ColumnKind.Regular, bool descending = false) => new(name, CqlType.Parse(type), kind, 0, descending);

    private static SchemaSnapshot SampleSchema() => new(
    [
        new("demo", new Dictionary<string, string>(), true)
        {
            Tables =
            [
                new("demo", "people", [Column("id", "int", ColumnKind.PartitionKey), Column("email", "text"), Column("name", "text")]),
                new("demo", "readings", [Column("station", "text", ColumnKind.PartitionKey), Column("at", "timestamp", ColumnKind.Clustering, true),
                    Column("humidity", "int"), Column("note", "text"), Column("tags", "set<text>"), Column("temperature", "double")])
            ]
        },
        new("system", new Dictionary<string, string>(), true) { Tables = [new("system", "local", [Column("key", "text", ColumnKind.PartitionKey), Column("cluster_name", "text")])] }
    ]);

    /// <summary>40 hourly rows for each of three stations, newest first.</summary>
    public static IEnumerable<object?[]> Readings(string? only = null) =>
        from station in new[] { "Harbour", "Hilltop", "Riverside" }.Select((name, i) => (name, i))
        where only is null || station.name == only
        from h in Enumerable.Range(0, 40).Reverse()
        select new object?[] { station.name, new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero).AddHours(h), 60 + (h * 7 + station.i * 5) % 30, h % 5 == 0 ? "checked" : null,
            new CqlSequence(["auto", $"v{station.i}"]), Math.Round(14 + station.i * 2 + 6 * Math.Sin((h - 8) / 24.0 * 2 * Math.PI), 1) };

    /// <summary>Two roles; the reader may read demo.people and run something this app does not know.</summary>
    public void AddRoles()
    {
        ResultColumn Text(string name) => new(name, CqlType.Of("text"));
        ResultColumn[] roles = [Text("role"), new("super", CqlType.Of("boolean")), new("login", CqlType.Of("boolean"))], permissions = [Text("role"), Text("resource"), Text("permission")];
        Server.Reply("LIST ROLES", [["reader", false, false], ["Ann", false, true], ["admin", true, true]], roles);
        Server.Reply("LIST ROLES OF", [], roles);
        Server.Reply("LIST ROLES OF \"Ann\"", [["reader", false, false], ["Ann", false, true]], roles);
        Server.Reply("LIST ALL PERMISSIONS", [], permissions);
        Server.Reply("LIST ALL PERMISSIONS OF \"Ann\"", [["Ann", "<table demo.people>", "ALTER"], ["reader", "<table demo.people>", "SELECT"], ["reader", "<table demo.people>", "MODIFY"],
            ["reader", "<keyspace demo>", "SELECT"]], permissions);
        Server.Reply("LIST ALL PERMISSIONS OF reader", [["reader", "<table demo.people>", "SELECT"], ["reader", "<table demo.people>", "MODIFY"], ["reader", "<all mbeans>", "EXECUTE"],
            ["reader", "<keyspace demo>", "SELECT"]], permissions);
    }

    public TableInfo Table(string name) => Connection.Schema.Table(Keyspace, name)!;

    public async ValueTask DisposeAsync()
    {
        await Main.ShutdownAsync();
        _folder.Delete(true);
    }
}
