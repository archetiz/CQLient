using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CQLient.Core.Cql;
using CQLient.Core.Schema;
using CQLient.Core.Session;
using CQLient.Core.Storage;

namespace CQLient.App.ViewModels;

public sealed partial class ConnectionDialogVm : DialogVm
{
    private readonly ConnectionProfile _original;
    private readonly ISecretProtector _protector;

    public ConnectionDialogVm(ConnectionProfile? profile, ISecretProtector protector) : base(profile is null ? "New connection" : "Edit connection", "Save")
    {
        _protector = protector;
        _original = profile ?? new ConnectionProfile();
        _name = _original.Name;
        _hosts = _original.Hosts;
        _username = _original.Username;
        _password = _original.ProtectedPassword is { } p ? protector.Unprotect(p) ?? "" : "";
        _savePassword = _original.SavePassword;
        _localDatacenter = _original.LocalDatacenter;
        _useTls = _original.UseTls;
        _trustAnyCertificate = _original.TrustAnyCertificate;
    }

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _hosts;
    [ObservableProperty] private string _username;
    [ObservableProperty] private string _password;
    [ObservableProperty] private bool _savePassword;
    [ObservableProperty] private string _localDatacenter;
    [ObservableProperty] private bool _useTls;
    [ObservableProperty] private bool _trustAnyCertificate;
    [ObservableProperty] private string? _testResult;

    public bool CanSavePassword => _protector.IsAvailable;
    public ConnectionProfile Profile { get; private set; } = new();

    private ConnectionProfile Build()
    {
        var profile = _original with
        {
            Name = Name.Trim().Length > 0 ? Name.Trim() : Hosts.Trim(), Hosts = Hosts.Trim(), Username = Username.Trim(),
            LocalDatacenter = LocalDatacenter.Trim(), UseTls = UseTls, TrustAnyCertificate = UseTls && TrustAnyCertificate,
            SavePassword = SavePassword && CanSavePassword,
            ProtectedPassword = SavePassword && CanSavePassword && Password.Length > 0 ? _protector.Protect(Password) : null
        };
        profile.ParseHosts();
        return profile;
    }

    [RelayCommand]
    private async Task TestAsync()
    {
        (Error, TestResult) = (null, "Connecting…");
        try
        {
            var session = await CqlSession.ConnectAsync(Build(), Password);
            TestResult = $"Connected to {session.Server}, cluster “{session.Server.ClusterName}”, data centre {string.Join(", ", session.Server.Datacenters)}.";
            await session.DisposeAsync();
        }
        catch (Exception e) { (Error, TestResult) = (CqlErrors.Describe(e), null); }
    }

    protected override Task<bool> AcceptAsync() { Profile = Build(); return Task.FromResult(true); }
}

/// <summary>A form whose preview is exactly the statement it runs.</summary>
public abstract class CqlDialogVm(ConnectionVm connection, string title, string okText) : DialogVm(title, okText)
{
    protected ConnectionVm Connection { get; } = connection;
    public override bool HasPreview => true;
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not (nameof(Preview) or nameof(Hint) or nameof(Error) or nameof(IsBusy))) Refresh();
    }
    protected override async Task<bool> AcceptAsync() { await Connection.ExecuteDdlAsync(Preview!); return true; }

    protected static CqlType ParseType(string text) => text.Trim().Length > 0 ? CqlType.Parse(text) : throw new FormatException("Choose a type.");
}

public sealed partial class ReplicationRow(string datacenter, string factor, Action changed) : ObservableObject
{
    public string Datacenter { get; } = datacenter;
    [ObservableProperty] private string _factor = factor;
    partial void OnFactorChanged(string value) => changed();
}

public sealed partial class KeyspaceDialogVm : CqlDialogVm
{
    private readonly bool _alter;

    public KeyspaceDialogVm(ConnectionVm connection, KeyspaceInfo? existing = null)
        : base(connection, existing is null ? "New keyspace" : $"Alter keyspace {existing.Name}", existing is null ? "Create" : "Alter")
    {
        _alter = existing is not null;
        _name = existing?.Name ?? "";
        _durableWrites = existing?.DurableWrites ?? true;
        _isSimple = existing?.Replication.GetValueOrDefault("class", "").EndsWith("SimpleStrategy") ?? false;
        _simpleFactor = existing?.Replication.GetValueOrDefault("replication_factor") ?? "1";
        foreach (var dc in connection.Session!.Server.Datacenters.Union(existing?.Replication.Keys.Where(k => k is not ("class" or "replication_factor")) ?? []))
            Datacenters.Add(new(dc, existing?.Replication.GetValueOrDefault(dc) ?? (_alter ? "0" : "1"), Refresh));
        Refresh();
    }

    public bool IsNew => !_alter;
    public bool ShowTablets => IsNew && Connection.Session!.Server.IsScylla;
    public ObservableCollection<ReplicationRow> Datacenters { get; } = [];
    public IReadOnlyList<TabletMode> TabletModes { get; } = Enum.GetValues<TabletMode>();
    [ObservableProperty] private string _name;
    [ObservableProperty] private bool _isSimple;
    [ObservableProperty] private string _simpleFactor;
    [ObservableProperty] private bool _durableWrites;
    [ObservableProperty] private TabletMode _tablets;

    private static int Factor(string text) => int.TryParse(text, out var n) ? n : throw new FormatException("Replication factor must be a whole number.");

    protected override string BuildPreview()
    {
        var factors = IsSimple ? [] : Datacenters.Select(d => (d.Datacenter, Factor: Factor(d.Factor))).Where(d => d.Factor != 0 || _alter).ToDictionary(d => d.Datacenter, d => d.Factor);
        if (!IsSimple && factors.Count == 0) throw new FormatException("At least one data centre needs a replica.");
        return DdlBuilder.Keyspace(Name.Trim(), factors, IsSimple ? Factor(SimpleFactor) : 0, DurableWrites, Tablets, _alter);
    }
}

public enum ColumnRole { Regular, PartitionKey, ClusteringAsc, ClusteringDesc, Static }

public sealed partial class ColumnDraft(Action changed) : ObservableObject
{
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _type = "text";
    [ObservableProperty] private ColumnRole _role;
    public static IReadOnlyList<ColumnRole> Roles { get; } = Enum.GetValues<ColumnRole>();
    protected override void OnPropertyChanged(PropertyChangedEventArgs e) { base.OnPropertyChanged(e); changed(); }
}

public static class TypeSuggestions
{
    public static IReadOnlyList<string> For(KeyspaceInfo? keyspace) =>
        [.. CqlType.PrimitiveNames, "list<text>", "set<text>", "map<text, text>", "tuple<int, text>", "vector<float, 3>",
         .. (keyspace?.Types ?? []).Select(t => $"frozen<{CqlName.Quote(t.Name)}>")];
}

public sealed partial class TableDialogVm : CqlDialogVm
{
    private readonly KeyspaceInfo _keyspace;

    public TableDialogVm(ConnectionVm connection, KeyspaceInfo keyspace) : base(connection, $"New table in {keyspace.Name}", "Create")
    {
        _keyspace = keyspace;
        Types = TypeSuggestions.For(keyspace);
        Columns.Add(new(Refresh) { Name = "id", Type = "uuid", Role = ColumnRole.PartitionKey });
        Columns.Add(new(Refresh));
        Refresh();
    }

    public override double Width => 720;
    public IReadOnlyList<string> Types { get; }
    public ObservableCollection<ColumnDraft> Columns { get; } = [];
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _comment = "";
    [ObservableProperty] private string _ttl = "";

    [RelayCommand] private void AddColumn() { Columns.Add(new(Refresh)); Refresh(); }
    [RelayCommand] private void RemoveColumn(ColumnDraft column) { Columns.Remove(column); Refresh(); }
    [RelayCommand] private void MoveUp(ColumnDraft column)
    {
        var i = Columns.IndexOf(column);
        if (i > 0) { Columns.Move(i, i - 1); Refresh(); }
    }

    protected override string BuildPreview()
    {
        var ttl = Ttl.Trim().Length == 0 ? 0 : int.TryParse(Ttl, out var t) && t >= 0 ? t : throw new FormatException("Default TTL must be a number of seconds.");
        return DdlBuilder.CreateTable(new TableInfo(_keyspace.Name, Name.Trim(), Columns.Select(c => new ColumnInfo(c.Name.Trim(), ParseType(c.Type), c.Role switch
        {
            ColumnRole.PartitionKey => ColumnKind.PartitionKey,
            ColumnRole.ClusteringAsc or ColumnRole.ClusteringDesc => ColumnKind.Clustering,
            ColumnRole.Static => ColumnKind.Static,
            _ => ColumnKind.Regular
        }, 0, c.Role == ColumnRole.ClusteringDesc)).ToArray()) { Comment = Comment, DefaultTtl = ttl });
    }
}

public sealed partial class TypeDialogVm : CqlDialogVm
{
    private readonly KeyspaceInfo _keyspace;
    public TypeDialogVm(ConnectionVm connection, KeyspaceInfo keyspace) : base(connection, $"New type in {keyspace.Name}", "Create")
    {
        _keyspace = keyspace;
        Types = TypeSuggestions.For(keyspace);
        Fields.Add(new(Refresh));
        Refresh();
    }
    public IReadOnlyList<string> Types { get; }
    public ObservableCollection<ColumnDraft> Fields { get; } = [];
    [ObservableProperty] private string _name = "";
    [RelayCommand] private void AddField() { Fields.Add(new(Refresh)); Refresh(); }
    [RelayCommand] private void RemoveField(ColumnDraft field) { Fields.Remove(field); Refresh(); }
    protected override string BuildPreview() =>
        DdlBuilder.CreateType(new TypeInfo(_keyspace.Name, Name.Trim(), Fields.Select(f => (f.Name.Trim(), ParseType(f.Type))).ToArray()));
}

public sealed partial class AddColumnVm : CqlDialogVm
{
    private readonly TableInfo _table;
    public AddColumnVm(ConnectionVm connection, TableInfo table) : base(connection, $"Add column to {table.Name}", "Add")
    {
        _table = table;
        Types = TypeSuggestions.For(connection.Schema.Keyspace(table.Keyspace));
        Refresh();
    }
    public IReadOnlyList<string> Types { get; }
    public bool CanBeStatic => _table.ClusteringKey.Any();
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _type = "text";
    [ObservableProperty] private bool _isStatic;
    protected override string BuildPreview() => DdlBuilder.AddColumn(_table, Name.Trim(), ParseType(Type), IsStatic);
}

public sealed partial class RenameColumnVm : CqlDialogVm
{
    private readonly TableInfo _table;
    private readonly string _column;
    public RenameColumnVm(ConnectionVm connection, TableInfo table, string column) : base(connection, $"Rename column {column}", "Rename")
    {
        (_table, _column, _name) = (table, column, column);
        Refresh();
    }
    [ObservableProperty] private string _name;
    protected override string BuildPreview() => Name.Trim() == _column ? throw new FormatException("Enter a new name.") : DdlBuilder.RenameColumn(_table, _column, Name.Trim());
}

public sealed partial class TableOptionsVm : CqlDialogVm
{
    private readonly TableInfo _table;
    public TableOptionsVm(ConnectionVm connection, TableInfo table) : base(connection, $"Options of {table.Name}", "Alter")
    {
        (_table, _comment, _ttl) = (table, table.Comment, table.DefaultTtl.ToString());
        Refresh();
    }
    [ObservableProperty] private string _comment;
    [ObservableProperty] private string _ttl;
    protected override string BuildPreview() =>
        DdlBuilder.AlterOptions(_table, Comment, int.TryParse(Ttl, out var t) && t >= 0 ? t : throw new FormatException("Default TTL must be a number of seconds."));
}

public sealed partial class IndexDialogVm : CqlDialogVm
{
    private readonly TableInfo _table;
    public IndexDialogVm(ConnectionVm connection, TableInfo table) : base(connection, $"New index on {table.Name}", "Create")
    {
        _table = table;
        Columns = table.Columns.Where(c => c.Type.Name != "counter").ToArray();
        _column = Columns.FirstOrDefault(c => !c.IsKey) ?? Columns[0];
        _targets = TargetsOf(_column);
        _target = _targets[0];
        Refresh();
    }
    private const string Whole = "(whole column)";
    public IReadOnlyList<ColumnInfo> Columns { get; }
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private ColumnInfo _column;
    [ObservableProperty] private IReadOnlyList<string> _targets;
    [ObservableProperty] private string? _target;

    private static string[] TargetsOf(ColumnInfo c) => !c.Type.IsCollection ? [Whole] : c.Type.IsFrozen ? ["FULL"]
        : c.Type.Name == "map" ? ["VALUES", "KEYS", "ENTRIES"] : ["VALUES"];
    partial void OnColumnChanged(ColumnInfo value) { Targets = TargetsOf(value); Target = Targets[0]; }

    protected override string BuildPreview() => DdlBuilder.CreateIndex(_table, Name.Trim(), Column.Name, Target is null or Whole ? "" : Target);
}
