using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CQLient.Core.Schema;
using CQLient.Core.Storage;

namespace CQLient.App.ViewModels;

public sealed record ObjectDetail(string Name, string Value);

/// <summary>Another schema object that can be opened from an <see cref="ObjectTabVm"/>.</summary>
public sealed record ObjectLink(string Name, string Detail, string Icon, IAsyncRelayCommand Open);

/// <summary>Shows a schema object that has no rows of its own: what it consists of, what it belongs to, and its CQL.</summary>
public abstract partial class ObjectTabVm : TabVm
{
    protected ObjectTabVm(MainVm main, ConnectionVm connection, string keyspace, string name) : base(main, connection)
    {
        (Keyspace, Name, Title) = (keyspace, name, name);
        connection.Changed += OnSchemaChanged;
    }

    public string Keyspace { get; }
    public string Name { get; }
    public abstract string DetailsHeading { get; }
    public abstract string LinksHeading { get; }
    public abstract string NoLinks { get; }
    /// <summary>The object's kind as CQL spells it.</summary>
    protected abstract string CqlKind { get; }
    [ObservableProperty] private IReadOnlyList<ObjectDetail> _details = [];
    [ObservableProperty] private IReadOnlyList<ObjectLink> _links = [];
    [ObservableProperty] private string _ddl = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEditFields)), NotifyCanExecuteChangedFor(nameof(DropCommand))] private bool _exists;
    private bool CanDrop => Exists && !KeyspaceInfo.IsSystemName(Keyspace);

    /// <summary>Whether <see cref="Details"/> are fields that can be added to and renamed.</summary>
    public bool CanEditFields => HasFields && CanDrop;
    protected virtual bool HasFields => false;

    /// <returns>False when the schema no longer has this object.</returns>
    protected abstract bool ReadSchema();

    protected ObjectLink LinkTo(TableInfo table, string detail) =>
        new(table.Name, detail, table.IsView ? "View" : "Table", new AsyncRelayCommand(() => Main.OpenTableAsync(Connection, table)));

    public async Task LoadAsync()
    {
        Exists = ReadSchema();
        if (!Exists) { Error = $"This {CqlKind.ToLowerInvariant()} no longer exists."; return; }
        await Guard(async () => Ddl = await Session.DescribeAsync(CqlKind, Keyspace, Name));
    }

    private async void OnSchemaChanged() { if (Connection.IsConnected) await LoadAsync(); }
    public override void OnClosed() => Connection.Changed -= OnSchemaChanged;

    [RelayCommand] private Task CopyDdlAsync() => Dialogs.CopyAsync(Ddl);
    [RelayCommand(CanExecute = nameof(CanDrop))] private Task DropAsync() => DropObjectAsync();
    protected abstract Task DropObjectAsync();
    [RelayCommand] protected virtual Task AddFieldAsync() => Task.CompletedTask;
    [RelayCommand] protected virtual Task RenameFieldAsync(ObjectDetail field) => Task.CompletedTask;
}

public sealed class TypeTabVm(MainVm main, ConnectionVm connection, string keyspace, string name) : ObjectTabVm(main, connection, keyspace, name)
{
    public override string Icon => "Type";
    public override string DetailsHeading => "Fields";
    public override string LinksHeading => "Used by";
    public override string NoLinks => "No table, view or type uses this type";
    protected override string CqlKind => "TYPE";
    protected override bool HasFields => true;
    public override SavedTab Capture() => new SavedTypeTab(SavedConnection, Keyspace, Name);
    protected override Task DropObjectAsync() => Main.DropTypeAsync(Connection, Keyspace, Name);
    protected override Task AddFieldAsync() => ShowAsync(type => new AddFieldVm(Connection, type));
    protected override Task RenameFieldAsync(ObjectDetail field) => ShowAsync(type => new RenameFieldVm(Connection, type, field.Name));
    private Task ShowAsync(Func<TypeInfo, DialogVm> dialog) =>
        Connection.Schema.Type(Keyspace, Name) is { } type ? Dialogs.ShowAsync(dialog(type)) : Task.CompletedTask;

    protected override bool ReadSchema()
    {
        if (Connection.Schema.Keyspace(Keyspace) is not { } ks || Connection.Schema.Type(Keyspace, Name) is not { } type) return false;
        Details = type.Fields.Select(f => new ObjectDetail(f.Name, f.Type.ToString())).ToArray();
        Links =
        [
            .. from t in ks.Tables.Concat(ks.Views)
               let columns = t.Columns.Where(c => c.Type.Uses(Name)).Select(c => c.Name).ToArray()
               where columns.Length > 0
               select LinkTo(t, string.Join(", ", columns)),
            .. from t in ks.Types
               let fields = t.Fields.Where(f => f.Type.Uses(Name)).Select(f => f.Name).ToArray()
               where fields.Length > 0
               select new ObjectLink(t.Name, string.Join(", ", fields), "Type", new AsyncRelayCommand(() => Main.OpenTypeAsync(Connection, Keyspace, t.Name)))
        ];
        return true;
    }
}

public sealed class IndexTabVm(MainVm main, ConnectionVm connection, string keyspace, string name) : ObjectTabVm(main, connection, keyspace, name)
{
    public override string Icon => "Index";
    public override string DetailsHeading => "Details";
    public override string LinksHeading => "Table";
    public override string NoLinks => "The table was not found";
    protected override string CqlKind => "INDEX";
    public override SavedTab Capture() => new SavedIndexTab(SavedConnection, Keyspace, Name);
    protected override Task DropObjectAsync() => Main.DropIndexAsync(Connection, Keyspace, Name);

    protected override bool ReadSchema()
    {
        if (Connection.Schema.Index(Keyspace, Name) is not { } index) return false;
        Details = [new("Target", index.Target), new("Kind", index.Kind.ToLowerInvariant()),
            .. index.Options.Where(o => o.Key is not ("target" or "index_version")).OrderBy(o => o.Key != "class_name").ThenBy(o => o.Key)
                .Select(o => new ObjectDetail(o.Key == "class_name" ? "Class" : o.Key, o.Value))];
        Links = Connection.Schema.Table(Keyspace, index.Table) is { } table ? [LinkTo(table, "")] : [];
        return true;
    }
}
