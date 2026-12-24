using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CQLient.Core.Schema;
using CQLient.Core.Session;
using CQLient.Core.Storage;

namespace CQLient.App.ViewModels;

/// <summary>One permission of the selected role on one resource.</summary>
public sealed record PermissionItem(Resource Resource, string Permission);

public sealed record PermissionGroup(Resource Resource, IReadOnlyList<PermissionItem> Permissions)
{
    public string Label => Resource.Label;
    /// <summary>False for a kind of resource this app cannot name in CQL.</summary>
    public bool CanRevoke => Resource.ToCql() is not null;
    public PermissionItem All => new(Resource, RoleBuilder.AllPermissions);
}

/// <summary>What the selected role may do on one resource because it has another role. Only that role can lose it.</summary>
public sealed record InheritedGroup(Resource Resource, string Role, string Permissions)
{
    public string Label => Resource.Label;
}

/// <summary>The roles of a server. They are read when this tab opens, not with the schema, because not every user may list them.</summary>
public sealed partial class RolesTabVm : TabVm
{
    public RolesTabVm(MainVm main, ConnectionVm connection) : base(main, connection) => Title = $"Roles of {connection.Profile.Name}";

    public override string Icon => "Role";
    public override SavedTab Capture() => new SavedRolesTab(SavedConnection);

    public ObservableCollection<RoleInfo> Roles { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRole), nameof(Summary)), NotifyCanExecuteChangedFor(nameof(AlterCommand), nameof(DropCommand), nameof(JoinCommand), nameof(GrantCommand))]
    private RoleInfo? _selectedRole;
    public bool HasRole => SelectedRole is not null;
    public string Summary => SelectedRole is not { } role ? "" : (role.CanLogin ? "Can log in" : "Cannot log in") + 
        (role.IsSuperuser ? ". Superuser: may do everything, whatever is listed below."
            : _graph.SuperusersOf(role.Name) is { Count: > 0 } through ? $". Superuser through {Listed(through)}: may do everything, whatever is listed below." : ".");
    /// <summary>Roles whose permissions the selected one has as well.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNoMemberships))] private IReadOnlyList<string> _memberships = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNoPermissions))] private IReadOnlyList<PermissionGroup> _permissions = [];
    /// <summary>Roles that have the selected one, so that changing it changes them too.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNoMembers))] private IReadOnlyList<string> _members = [];
    /// <summary>Those that have it only through other roles, or a note that some could not be read.</summary>
    [ObservableProperty] private string? _memberNote;
    public bool HasNoMembers => HasDetails && Members.Count == 0;
    /// <summary>Permissions the selected role has through others.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasInherited))] private IReadOnlyList<InheritedGroup> _inherited = [];
    public bool HasInherited => Inherited.Count > 0;
    /// <summary>The details belong to the selected role; false while they load and when the server refused.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNoMemberships), nameof(HasNoMembers), nameof(HasNoPermissions))] private bool _hasDetails;
    public bool HasNoMemberships => HasDetails && Memberships.Count == 0;
    public bool HasNoPermissions => HasDetails && Permissions.Count == 0;

    private bool _isLoading;
    private RoleGraph _graph = RoleGraph.Empty;

    [RelayCommand]
    public Task LoadAsync() => LoadAsync(SelectedRole?.Name);

    private async Task LoadAsync(string? select)
    {
        await Guard(async () =>
        {
            try { _graph = await RoleReader.GraphAsync(Session); }
            catch (Exception e) when (RoleReader.Explain(e) is { } reason) { throw new InvalidOperationException(reason, e); }
            var roles = _graph.Roles;
            _isLoading = true;
            try
            {
                Roles.Clear();
                foreach (var role in roles) Roles.Add(role);
                SelectedRole = Roles.FirstOrDefault(r => r.Name == select) ?? Roles.FirstOrDefault();
            }
            finally { _isLoading = false; }
        });
        if (Error is null) await LoadDetailsAsync();
    }

    async partial void OnSelectedRoleChanged(RoleInfo? value) { if (!_isLoading) await LoadDetailsAsync(); }

    private async Task LoadDetailsAsync()
    {
        (HasDetails, Memberships, Members, MemberNote, Permissions, Inherited, Error) = (false, [], [], null, [], [], null);
        if (SelectedRole is not { } role) return;
        try
        {
            var memberships = await RoleReader.MembershipsAsync(Session, role.Name);
            IReadOnlyList<RolePermission> permissions = [];
            string? missing = null;
            // Roles work without permissions, so show what there is.
            try { permissions = await RoleReader.PermissionsAsync(Session, role.Name); }
            catch (Exception e) when (RoleReader.HasNoPermissions(e)) { missing = RoleReader.Explain(e); }
            if (SelectedRole != role) return; // another one was chosen meanwhile
            Memberships = memberships;
            Members = _graph.Members(role.Name);
            var indirect = _graph.AllMembers(role.Name).Except(Members).ToArray();
            MemberNote = string.Join(" ", new[] { indirect.Length > 0 ? $"Through these also: {string.Join(", ", indirect)}." : "", Unreadable(_graph) }.Where(n => n.Length > 0)) is { Length: > 0 } note ? note : null;
            Permissions = permissions.Where(p => p.Role == role.Name).GroupBy(p => p.Resource).OrderBy(g => g.Key.Kind).ThenBy(g => g.Key.Label, StringComparer.Ordinal)
                .Select(g => new PermissionGroup(g.Key, g.Select(p => new PermissionItem(p.Resource, p.Permission)).ToArray())).ToArray();
            Inherited = permissions.Where(p => p.Role != role.Name).GroupBy(p => (p.Role, p.Resource)).OrderBy(g => g.Key.Role, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Resource.Kind).ThenBy(g => g.Key.Resource.Label, StringComparer.Ordinal)
                .Select(g => new InheritedGroup(g.Key.Resource, g.Key.Role, string.Join(", ", g.Select(p => p.Permission)))).ToArray();
            (HasDetails, Error) = (true, missing);
        }
        catch (Exception e) { if (SelectedRole == role) Error = CqlErrors.Describe(e); }
    }

    /// <summary>Selects the role that an inherited permission comes from, where it can be changed.</summary>
    [RelayCommand]
    private void GoTo(string role) => SelectedRole = Roles.FirstOrDefault(r => r.Name == role) ?? SelectedRole;

    private async Task ShowAsync(CqlDialogVm dialog, Func<string?> select, string done)
    {
        if (!await Dialogs.ShowAsync(dialog)) return;
        Main.Status = done;
        await LoadAsync(select());
    }

    private static string Unreadable(RoleGraph graph) => graph.Unreadable.Count == 0 ? ""
        : $"You may not see which roles these have, so they could be affected too: {Listed(graph.Unreadable)}.";

    private static string Listed(IReadOnlyList<string> names) => string.Join(", ", names.Take(10)) + (names.Count > 10 ? $" and {names.Count - 10} more" : "");

    /// <summary>What a confirmation says about other roles.</summary>
    /// <returns>A plain remark when there is nothing to warn about; a warning otherwise.</returns>
    private static (string Remark, string? Warning) Effect(RoleGraph graph, IReadOnlyList<RoleLoss> losses)
    {
        var lines = losses.Take(10).Select(l => $"• {l.Role} loses the permissions of {Listed(l.Roles)}{(l.LosesSuperuser ? ", and with them superuser status" : "")}")
            .Concat(losses.Count > 10 ? [$"• and {losses.Count - 10} more roles"] : []).ToArray();
        return (lines.Length > 0 ? "" : "\n\nNo other role is known to be affected.", Paragraphs(lines.Length > 0 ? "Other roles lose permissions too:\n" + string.Join("\n", lines) : "", Unreadable(graph)));
    }

    private static string? Paragraphs(params string[] texts) => string.Join("\n\n", texts.Where(t => t.Length > 0)) is { Length: > 0 } text ? text : null;

    /// <summary>Asks after reading again who has which role, so that the warning does not rest on what was true when the tab was opened.</summary>
    private async Task ConfirmAsync(Func<RoleGraph, ConfirmVm> confirm, string done)
    {
        RoleGraph? graph = null;
        await Guard(async () => graph = await RoleReader.GraphAsync(Session));
        if (graph is not null) await ConfirmAsync(confirm(graph), done);
    }

    private async Task ConfirmAsync(ConfirmVm confirm, string done)
    {
        if (!await Dialogs.ShowAsync(confirm)) return;
        await Guard(() => Session.ExecuteAsync(new(confirm.Detail!)));
        if (Error is not null) return;
        Main.Status = done;
        await LoadAsync(SelectedRole?.Name);
    }

    [RelayCommand]
    private Task CreateAsync()
    {
        var dialog = new RoleDialogVm(Connection);
        return ShowAsync(dialog, () => dialog.Name.Trim(), "Created the role");
    }

    [RelayCommand(CanExecute = nameof(HasRole))]
    private Task AlterAsync() => ShowAsync(new RoleDialogVm(Connection, SelectedRole, _graph.SuperusersOnlyThrough(SelectedRole!.Name)), () => SelectedRole?.Name, $"Changed role {SelectedRole.Name}");

    [RelayCommand(CanExecute = nameof(HasRole))]
    private Task DropAsync()
    {
        var name = SelectedRole!.Name;
        return ConfirmAsync(graph =>
        {
            var (remark, warning) = Effect(graph, graph.LossesOfDropping(name));
            return new($"Drop role {name}?", "Whoever logs in with it loses access. This cannot be undone." + remark, "Drop")
                { RequiredText = name, Detail = RoleBuilder.Drop(name), Warning = warning, IsDanger = true };
        }, $"Dropped role {name}");
    }

    [RelayCommand(CanExecute = nameof(HasRole))]
    private Task JoinAsync() => ShowAsync(new GrantRoleVm(Connection, SelectedRole!.Name, Roles.Select(r => r.Name).Except(Memberships).Where(r => r != SelectedRole.Name).ToArray()),
        () => SelectedRole?.Name, $"Changed role {SelectedRole.Name}");

    [RelayCommand]
    private Task LeaveAsync(string granted)
    {
        if (SelectedRole?.Name is not { } name) return Task.CompletedTask;
        return ConfirmAsync(graph =>
        {
            var losses = graph.LossesOfRevoking(granted, name);
            var own = losses.FirstOrDefault(l => l.Role == name);
            var consequence = own is null ? $"{name} keeps its permissions, because it also has {granted} through another role."
                : $"{name} loses the permissions of {Listed(own.Roles)}{(own.LosesSuperuser ? ", and with them superuser status" : "")}.";
            var (remark, warning) = Effect(graph, losses.Where(l => l.Role != name).ToArray());
            return new($"Revoke {granted} from {name}?", consequence + remark, "Revoke") { Detail = RoleBuilder.RevokeRole(granted, name), Warning = warning, IsDanger = true };
        }, $"Revoked {granted} from {name}");
    }

    [RelayCommand(CanExecute = nameof(HasRole))]
    private Task GrantAsync() => ShowAsync(new GrantPermissionVm(Connection, SelectedRole!.Name, Roles.Select(r => r.Name).ToArray()), () => SelectedRole?.Name, $"Granted a permission to {SelectedRole.Name}");

    [RelayCommand]
    private Task RevokeAsync(PermissionItem item)
    {
        if (SelectedRole?.Name is not { } name || item.Resource.ToCql() is null) return Task.CompletedTask;
        return ConfirmAsync(graph =>
        {
            var members = graph.AllMembers(name);
            return new($"Revoke {item.Permission}?", $"{name} loses this on: {item.Resource.Label}. It keeps what it has through other roles or a wider permission.", "Revoke")
            {
                Detail = RoleBuilder.Revoke(item.Permission, item.Resource, name), IsDanger = true,
                Warning = Paragraphs(members.Count > 0 ? $"Other roles lose it too, because they have {name}: {Listed(members)}" : "", Unreadable(graph))
            };
        }, $"Revoked {item.Permission} from {name}");
    }
}

/// <summary>Creates or alters a role. The preview hides the password, so it is not exactly the statement that runs.</summary>
public sealed partial class RoleDialogVm : CqlDialogVm
{
    private const string Hidden = "••••••";
    private readonly RoleInfo? _role;

    /// <param name="superusersThrough">Other roles that are superusers only because they have this one.</param>
    public RoleDialogVm(ConnectionVm connection, RoleInfo? role = null, IReadOnlyList<string>? superusersThrough = null) : base(connection, role is null ? "New role" : $"Alter role {role.Name}", role is null ? "Create" : "Alter")
    {
        SuperuserWarning = "This role will only keep the permissions it was given one by one or through other roles."
            + (superusersThrough is { Count: > 0 } ? $" These roles are superusers only through it, and lose that status too: {string.Join(", ", superusersThrough)}." : "");
        (_role, _name, _canLogin, _isSuperuser) = (role, role?.Name ?? "", role?.CanLogin ?? true, role?.IsSuperuser ?? false);
        Refresh();
    }

    public bool IsNew => _role is null;
    public string PasswordLabel => IsNew ? "Password (empty for none)" : "New password (empty to keep the current one)";
    [ObservableProperty] private string _name;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPassword))] private string? _password;
    public bool HasPassword => !string.IsNullOrEmpty(Password);
    [ObservableProperty] private bool _canLogin;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LosesSuperuser))] private bool _isSuperuser;
    public string SuperuserWarning { get; }
    public bool LosesSuperuser => _role is { IsSuperuser: true } && !IsSuperuser;

    private string Build(string? password)
    {
        var role = new RoleInfo(Name.Trim(), IsSuperuser, CanLogin);
        return _role is null ? RoleBuilder.Create(role, password) : RoleBuilder.Alter(_role, role, password);
    }

    protected override string BuildPreview() => Build(HasPassword ? Hidden : null);
    protected override Task ExecuteAsync() => Connection.ExecuteAsync(Build(Password));
}

public sealed partial class GrantRoleVm : CqlDialogVm
{
    private readonly string _to;
    public GrantRoleVm(ConnectionVm connection, string to, IReadOnlyList<string> roles) : base(connection, $"Grant a role to {to}", "Grant")
    {
        (_to, Roles, _role) = (to, roles, roles.FirstOrDefault());
        Refresh();
    }
    public IReadOnlyList<string> Roles { get; }
    [ObservableProperty] private string? _role;
    protected override string BuildPreview() => Role is null ? throw new FormatException("There is no other role to grant.") : RoleBuilder.GrantRole(Role, _to);
    protected override Task ExecuteAsync() => Connection.ExecuteAsync(Preview!);
}

public sealed partial class GrantPermissionVm : CqlDialogVm
{
    private readonly string _to;
    private readonly IReadOnlyList<string> _roles;

    public GrantPermissionVm(ConnectionVm connection, string to, IReadOnlyList<string> roles) : base(connection, $"Grant a permission to {to}", "Grant")
    {
        (_to, _roles) = (to, roles);
        Keyspaces = connection.Schema.Keyspaces.Select(k => k.Name).ToArray();
        _keyspace = connection.Schema.Keyspaces.FirstOrDefault(k => !k.IsSystem)?.Name ?? Keyspaces.FirstOrDefault();
        _kind = _keyspace is null ? ResourceKind.AllKeyspaces : ResourceKind.Keyspace;
        _permissions = PermissionsOf(_kind);
        _permission = _permissions[0];
        _items = [];
        Refresh();
    }

    public static IReadOnlyList<ResourceKind> Kinds { get; } = [ResourceKind.AllKeyspaces, ResourceKind.Keyspace, ResourceKind.Table, ResourceKind.AllFunctions,
        ResourceKind.KeyspaceFunctions, ResourceKind.Function, ResourceKind.AllRoles, ResourceKind.Role];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasKeyspace), nameof(HasItem), nameof(ItemLabel))] private ResourceKind _kind;
    public IReadOnlyList<string> Keyspaces { get; }
    [ObservableProperty] private string? _keyspace;
    /// <summary>The tables, functions or roles to choose from.</summary>
    [ObservableProperty] private IReadOnlyList<string> _items;
    [ObservableProperty] private string? _item;
    [ObservableProperty] private IReadOnlyList<string> _permissions;
    [ObservableProperty] private string? _permission;

    public bool HasKeyspace => Kind is ResourceKind.Keyspace or ResourceKind.Table or ResourceKind.KeyspaceFunctions or ResourceKind.Function;
    public bool HasItem => Kind is ResourceKind.Table or ResourceKind.Function or ResourceKind.Role;
    public string ItemLabel => Kind switch { ResourceKind.Function => "Function", ResourceKind.Role => "Role", _ => "Table" };

    private IReadOnlyList<string> PermissionsOf(ResourceKind kind) => [.. Resource.PermissionsFor(kind, Connection.Session!.Server), RoleBuilder.AllPermissions];

    partial void OnKindChanged(ResourceKind value)
    {
        UpdateItems();
        var chosen = Permission;
        Permissions = PermissionsOf(value);
        Permission = Permissions.Contains(chosen) ? chosen : Permissions[0];
    }
    partial void OnKeyspaceChanged(string? value) => UpdateItems();

    private void UpdateItems()
    {
        var keyspace = Connection.Schema.Keyspace(Keyspace);
        Items = Kind switch
        {
            ResourceKind.Table => keyspace?.Tables.Select(t => t.Name).ToArray() ?? [],
            ResourceKind.Function => keyspace?.Functions.Select(f => f.Signature).ToArray() ?? [],
            ResourceKind.Role => _roles,
            _ => []
        };
        Item = Items.FirstOrDefault();
    }

    protected override string BuildPreview()
    {
        if (HasKeyspace && Keyspace is null) throw new FormatException("Choose a keyspace.");
        if (HasItem && Item is null) throw new FormatException($"There is no {ItemLabel.ToLowerInvariant()} to choose.");
        var resource = Kind switch
        {
            ResourceKind.Keyspace or ResourceKind.KeyspaceFunctions => new Resource(Kind, Keyspace!),
            ResourceKind.Table => new(Kind, Keyspace!, Item!),
            ResourceKind.Function => Resource.Of(Connection.Schema.Function(Keyspace!, Item!) ?? throw new FormatException("This function no longer exists.")),
            ResourceKind.Role => new(Kind, "", Item!),
            _ => new(Kind)
        };
        return RoleBuilder.Grant(Permission ?? throw new FormatException("Choose a permission."), resource, _to);
    }
    protected override Task ExecuteAsync() => Connection.ExecuteAsync(Preview!);
}
