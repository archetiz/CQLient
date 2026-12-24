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
        await Guard(async () => Ddl = await ReadDdlAsync());
    }

    protected virtual Task<string> ReadDdlAsync() => Session.DescribeAsync(CqlKind, Keyspace, Name);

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

/// <param name="signature">Tells apart functions of the same name. The CQL comes from the schema, as DESCRIBE returns all of those.</param>
public sealed class FunctionTabVm(MainVm main, ConnectionVm connection, string keyspace, string signature) : ObjectTabVm(main, connection, keyspace, signature)
{
    private FunctionInfo? Function => Connection.Schema.Function(Keyspace, Name);
    public override string Icon => "Function";
    public override string DetailsHeading => "Arguments and result";
    public override string LinksHeading => "Used by";
    public override string NoLinks => "No aggregate uses this function";
    protected override string CqlKind => "FUNCTION";
    public override SavedTab Capture() => new SavedFunctionTab(SavedConnection, Keyspace, Name);
    protected override Task DropObjectAsync() => Main.DropFunctionAsync(Connection, Keyspace, Name);
    protected override Task<string> ReadDdlAsync() => Task.FromResult(Function is { } f ? DdlBuilder.CreateFunction(f) : "");

    protected override bool ReadSchema()
    {
        if (Function is not { } function) return false;
        Details =
        [
            .. function.Arguments.Select(a => new ObjectDetail(a.Name, a.Type.ToString())),
            new("Returns", function.ReturnType.ToString()), new("Language", function.Language),
            new("If an argument is null", function.CalledOnNull ? "the function is called" : "the result is null")
        ];
        Links = (from a in Connection.Schema.Keyspace(Keyspace)!.Aggregates
                 let roles = a.Calls().Where(c => c.Signature == Name).Select(c => c.Role).ToArray()
                 where roles.Length > 0
                 select new ObjectLink(a.Signature, string.Join(", ", roles), "Aggregate", new AsyncRelayCommand(() => Main.OpenAggregateAsync(Connection, Keyspace, a.Signature)))).ToArray();
        return true;
    }
}

/// <param name="signature">Tells apart aggregates of the same name.</param>
public sealed class AggregateTabVm(MainVm main, ConnectionVm connection, string keyspace, string signature) : ObjectTabVm(main, connection, keyspace, signature)
{
    private AggregateInfo? Aggregate => Connection.Schema.Aggregate(Keyspace, Name);
    public override string Icon => "Aggregate";
    public override string DetailsHeading => "Details";
    public override string LinksHeading => "Uses";
    public override string NoLinks => "Its functions were not found";
    protected override string CqlKind => "AGGREGATE";
    public override SavedTab Capture() => new SavedAggregateTab(SavedConnection, Keyspace, Name);
    protected override Task DropObjectAsync() => Main.DropAggregateAsync(Connection, Keyspace, Name);
    protected override Task<string> ReadDdlAsync() => Task.FromResult(Aggregate is { } a ? DdlBuilder.CreateAggregate(a) : "");

    protected override bool ReadSchema()
    {
        if (Aggregate is not { } aggregate) return false;
        Details =
        [
            new("Arguments", string.Join(", ", aggregate.Arguments)), new("Returns", aggregate.ReturnType.ToString()),
            new("State", aggregate.StateType.ToString()), new("Initial state", aggregate.InitialState ?? "null")
        ];
        Links = aggregate.Calls().Where(c => Connection.Schema.Function(Keyspace, c.Signature) is not null)
            .Select(c => new ObjectLink(c.Signature, c.Role, "Function", new AsyncRelayCommand(() => Main.OpenFunctionAsync(Connection, Keyspace, c.Signature)))).ToArray();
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
