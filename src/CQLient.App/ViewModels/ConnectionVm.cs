using CommunityToolkit.Mvvm.ComponentModel;
using CQLient.Core.Cql;
using CQLient.Core.Schema;
using CQLient.Core.Session;

namespace CQLient.App.ViewModels;

public sealed partial class ConnectionVm(ConnectionProfile profile) : ObservableObject
{
    [ObservableProperty] private ConnectionProfile _profile = profile;
    [ObservableProperty] private bool _isConnecting;
    [ObservableProperty] private SchemaSnapshot _schema = SchemaSnapshot.Empty;

    /// <summary>Replaced in tests that run without a server.</summary>
    public Func<ConnectionProfile, string?, Task<ICqlSession>> Connector { get; set; } = async (profile, password) => await CqlSession.ConnectAsync(profile, password);
    public ICqlSession? Session { get; private set; }
    public bool IsConnected => Session is not null;
    /// <summary>Raised after connecting, disconnecting and every schema reload.</summary>
    public event Action? Changed;

    public async Task ConnectAsync(string? password)
    {
        if (IsConnected || IsConnecting) return;
        IsConnecting = true;
        Changed?.Invoke();
        ICqlSession? session = null;
        try
        {
            session = await Connector(Profile, password);
            Schema = await session.ReadSchemaAsync();
            Session = session;
        }
        catch
        {
            if (session is not null) await session.DisposeAsync();
            throw;
        }
        finally
        {
            IsConnecting = false;
            Changed?.Invoke();
        }
    }

    public async Task DisconnectAsync()
    {
        if (Session is not { } session) return;
        Session = null;
        Schema = SchemaSnapshot.Empty;
        Changed?.Invoke();
        await session.DisposeAsync();
    }

    public async Task ReloadSchemaAsync()
    {
        if (Session is null) return;
        Schema = await Session.ReadSchemaAsync();
        Changed?.Invoke();
    }

    public async Task ExecuteDdlAsync(string cql)
    {
        await ExecuteAsync(cql);
        await ReloadSchemaAsync();
    }

    /// <summary>Runs a statement that does not affect the schema.</summary>
    public Task ExecuteAsync(string cql) => Session?.ExecuteAsync(new(cql) { Timeout = TimeSpan.FromMinutes(1) }) ?? throw new InvalidOperationException("Not connected.");
}

public enum NodeKind { Connection, Keyspace, Folder, Table, View, Index, Type, Function, Aggregate, Column }

public sealed partial class NodeVm(NodeKind kind, string title, ConnectionVm connection) : ObservableObject
{
    public NodeKind Kind { get; } = kind;
    public string Title { get; } = title;
    public ConnectionVm Connection { get; } = connection;
    public string Detail { get; init; } = "";
    public string Icon { get; init; } = kind.ToString();
    public bool IsDimmed { get; init; }
    public KeyspaceInfo? Keyspace { get; init; }
    public TableInfo? Table { get; init; }
    public IReadOnlyList<NodeVm> Children { get; init; } = [];
    [ObservableProperty] private bool _isExpanded;

    /// <returns>Null when a filter is active and nothing in this connection matches it.</returns>
    public static NodeVm? Build(ConnectionVm connection, string filter, ISet<string> expanded)
    {
        var filtering = filter.Length > 0;
        if (filtering)
        {
            bool Has(string name) => name.Contains(filter, StringComparison.OrdinalIgnoreCase);
            var inside = connection.Schema.Keyspaces.Any(k => Has(k.Name) || k.Tables.Concat(k.Views).Any(t => Has(t.Name)) || k.Indexes.Any(i => Has(i.Name)) || k.Types.Any(t => Has(t.Name))
                || k.Functions.Any(f => Has(f.Signature)) || k.Aggregates.Any(a => Has(a.Signature)));
            // Prefer the matches inside; a connection found only by its name is shown whole.
            if (!inside) return Has(connection.Profile.Name) ? Build(connection, "", expanded) : null;
        }
        bool Matches(string name) => !filtering || name.Contains(filter, StringComparison.OrdinalIgnoreCase);
        // An active filter opens the path to each match; otherwise the user's own expansion is kept.
        NodeVm Track(string path, NodeVm node, bool open = false)
        {
            path = connection.Profile.Id + "/" + path;
            node.IsExpanded = open || expanded.Contains(path);
            node.PropertyChanged += (_, e) =>
            {
                if (filtering || e.PropertyName != nameof(IsExpanded)) return;
                if (node.IsExpanded) expanded.Add(path); else expanded.Remove(path);
            };
            return node;
        }

        var keyspaces = new List<NodeVm>();
        foreach (var ks in connection.Schema.Keyspaces)
        {
            var whole = Matches(ks.Name);
            NodeVm TableNode(TableInfo t) => Track($"{ks.Name}/{t.Name}", new(t.IsView ? NodeKind.View : NodeKind.Table, t.Name, connection)
            {
                Keyspace = ks, Table = t, IsDimmed = ks.IsSystem,
                Children = t.Columns.Select(c => new NodeVm(NodeKind.Column, c.Name, connection)
                    { Keyspace = ks, Table = t, Detail = c.Type.ToString(), Icon = c.IsKey ? "Key" : "Column" }).ToArray()
            });
            NodeVm Folder(string title, IEnumerable<NodeVm> children)
            {
                var items = children.Where(c => whole || Matches(c.Title)).ToArray();
                return Track($"{ks.Name}//{title}", new(NodeKind.Folder, title, connection) { Keyspace = ks, Detail = items.Length.ToString(), Children = items }, filtering);
            }

            NodeVm[] folders =
            [
                Folder("Tables", ks.Tables.Select(TableNode)),
                Folder("Materialized views", ks.Views.Select(TableNode)),
                Folder("Indexes", ks.Indexes.Select(i => new NodeVm(NodeKind.Index, i.Name, connection) { Keyspace = ks, Detail = $"{i.Table} ({i.Target})" })),
                Folder("Types", ks.Types.Select(t => new NodeVm(NodeKind.Type, t.Name, connection)
                    { Keyspace = ks, Detail = string.Join(", ", t.Fields.Select(f => f.Name)) })),
                Folder("Functions", ks.Functions.Select(f => new NodeVm(NodeKind.Function, f.Signature, connection) { Keyspace = ks, Detail = f.ReturnType.ToString() })),
                Folder("Aggregates", ks.Aggregates.Select(a => new NodeVm(NodeKind.Aggregate, a.Signature, connection) { Keyspace = ks, Detail = a.ReturnType.ToString() }))
            ];
            var visible = folders.Where(f => f.Children.Count > 0 || (f.Title == "Tables" && !filtering)).ToArray();
            if (filtering && !whole && visible.Length == 0) continue;
            keyspaces.Add(Track(ks.Name, new(NodeKind.Keyspace, ks.Name, connection)
                { Keyspace = ks, Children = visible, IsDimmed = ks.IsSystem, Detail = ks.IsSystem ? "system" : "" }, filtering));
        }
        var root = Track("", new NodeVm(NodeKind.Connection, connection.Profile.Name, connection)
        {
            Children = keyspaces, IsDimmed = !connection.IsConnected,
            Detail = connection.IsConnecting ? "connecting…" : (connection.Session is { } s ? $"{s.Server.Product} {s.Server.Version.Split('-')[0]}" : "not connected")
        }, filtering);
        return root;
    }

    public override string ToString() => Title;
}
