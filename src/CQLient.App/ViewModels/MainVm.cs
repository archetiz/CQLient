using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CQLient.Core.Cql;
using CQLient.Core.Schema;
using CQLient.Core.Session;
using CQLient.Core.Storage;

namespace CQLient.App.ViewModels;

public sealed record NodeAction(string Label, Func<Task> Run, bool IsDanger = false, bool IsEnabled = true)
{
    public ICommand Command => new AsyncRelayCommand(Run);
}

public sealed partial class MainVm : ObservableObject
{
    private readonly AppStorage _storage;
    private readonly ISecretProtector _protector;
    private readonly HashSet<string> _expanded = [];
    private readonly List<ConnectionVm> _connections = [];
    private int _queryCount;

    public MainVm(AppStorage storage, IDialogs dialogs, ISecretProtector protector)
    {
        (_storage, Dialogs, _protector) = (storage, dialogs, protector);
        Settings = storage.LoadSettings();
        _shortcuts = new(Settings.Shortcuts);
        History = new(storage.LoadHistory());
        _lastSession = storage.LoadLastSession();
        foreach (var profile in storage.LoadProfiles()) Track(new ConnectionVm(profile));
        RebuildTree();
    }

    public IDialogs Dialogs { get; }
    public AppSettings Settings { get; private set; }
    public ObservableCollection<HistoryEntry> History { get; }
    public ObservableCollection<NodeVm> Tree { get; } = [];
    public ObservableCollection<TabVm> Tabs { get; } = [];
    public IReadOnlyList<ConnectionVm> Connections => _connections;
    public bool HasNoConnections => _connections.Count == 0;
    public bool HasNoMatches => _connections.Count > 0 && Tree.Count == 0;
    public bool HasNoTabs => Tabs.Count == 0;
    [ObservableProperty] private NodeVm? _selectedNode;
    [ObservableProperty] private TabVm? _selectedTab;
    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private string _status = "Ready";
    [ObservableProperty] private Shortcuts _shortcuts;
    public event Action<string>? ThemeChanged;

    /// <summary>The connection the toolbar acts on: the one selected in the tree, else the open tab's.</summary>
    private ConnectionVm? CurrentConnection => SelectedNode?.Connection ?? SelectedTab?.Connection;
    /// <summary>Where a new query would run: never a different server from the one the user has selected.</summary>
    private ConnectionVm? QueryConnection =>
        (CurrentConnection ?? (_connections.Where(c => c.IsConnected).ToArray() is [var only] ? only : null)) is { IsConnected: true } c ? c : null;
    private bool CanQuery => QueryConnection is not null;
    public bool CanAct => SelectedNode is not null;
    public string ToggleLabel => CurrentConnection switch { { IsConnecting: true } => "Connecting…", { IsConnected: true } => "Disconnect", _ => "Connect" };
    public string? ToggleTip => CurrentConnection is { } c ? $"{ToggleLabel}: {c.Profile.Name}" : "Select a connection first";
    private bool CanToggle => CurrentConnection is { IsConnecting: false };

    [RelayCommand(CanExecute = nameof(CanToggle))]
    public async Task ToggleConnectionAsync()
    {
        if (CurrentConnection is not { } connection) return;
        if (connection.IsConnected) await DisconnectAsync(connection); else await ConnectAsync(connection);
    }

    private void UpdateToggle()
    {
        OnPropertyChanged(nameof(ToggleLabel));
        OnPropertyChanged(nameof(ToggleTip));
        OnPropertyChanged(nameof(CanAct));
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        NewQueryCommand.NotifyCanExecuteChanged();
    }
    partial void OnSelectedNodeChanged(NodeVm? value) => UpdateToggle();
    partial void OnSelectedTabChanged(TabVm? value) => UpdateToggle();

    partial void OnFilterChanged(string value) => RebuildTree();

    private void Track(ConnectionVm connection)
    {
        connection.Changed += RebuildTree;
        _connections.Add(connection);
    }

    /// <summary>Raised around replacing every tree node, so the view can keep the keyboard focus in the tree.</summary>
    public event Action? TreeRebuilding, TreeRebuilt;

    private void RebuildTree()
    {
        TreeRebuilding?.Invoke();
        var selected = SelectedNode;
        Tree.Clear();
        foreach (var connection in _connections)
            if (NodeVm.Build(connection, Filter.Trim(), _expanded) is { } root) Tree.Add(root);
        OnPropertyChanged(nameof(HasNoMatches));
        OnPropertyChanged(nameof(HasNoConnections));
        UpdateToggle();
        SelectedNode = selected is null ? null : Tree.SelectMany(Flatten).FirstOrDefault(n =>
            n.Kind == selected.Kind && n.Title == selected.Title && n.Connection == selected.Connection && n.Keyspace?.Name == selected.Keyspace?.Name && n.Table?.Name == selected.Table?.Name)
            ?? Tree.FirstOrDefault(n => n.Connection == selected.Connection); // e.g. after disconnecting
        TreeRebuilt?.Invoke();
    }

    private static IEnumerable<NodeVm> Flatten(NodeVm node) => node.Children.SelectMany(Flatten).Prepend(node);

    public void SaveSettings(AppSettings settings) { Settings = settings; _storage.SaveSettings(settings); }

    public static IReadOnlyList<string> Themes { get; } = ["System", "Light", "Dark"];
    public string Theme
    {
        get => Settings.Theme;
        set
        {
            if (value is null || value == Settings.Theme) return;
            SaveSettings(Settings with { Theme = value });
            OnPropertyChanged();
            ThemeChanged?.Invoke(value);
        }
    }

    // ---- layout ----

    /// <summary>Shared by all tabs of a kind, so a panel stays where it was put when switching tabs.</summary>
    public PanelLayout? ExplorerLayout { get => Settings.Layout.Explorer; set => SaveLayout(Settings.Layout with { Explorer = value }); }
    public PanelLayout? ResultsLayout { get => Settings.Layout.Results; set => SaveLayout(Settings.Layout with { Results = value }); }
    public PanelLayout? TableQueryLayout { get => Settings.Layout.TableQuery; set => SaveLayout(Settings.Layout with { TableQuery = value }); }
    public WindowLayout? WindowLayout { get => Settings.Layout.Window; set => SaveLayout(Settings.Layout with { Window = value }); }
    public event Action? LayoutReset;

    private void SaveLayout(InterfaceLayout layout)
    {
        if (layout == Settings.Layout) return;
        try { SaveSettings(Settings with { Layout = layout }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status = "Could not save the layout: " + e.Message; }
        OnPropertyChanged(nameof(ExplorerLayout));
        OnPropertyChanged(nameof(ResultsLayout));
        OnPropertyChanged(nameof(TableQueryLayout));
    }

    [RelayCommand]
    public void ResetLayout()
    {
        SaveLayout(new());
        LayoutReset?.Invoke();
        Status = "Layout reset";
    }

    private Task ShowErrorAsync(string title, Exception e) => Dialogs.ShowAsync(new ConfirmVm(title, CqlErrors.Describe(e), "Close") { IsMessage = true });

    // ---- connections ----

    [RelayCommand]
    public Task EditShortcutsAsync() => Dialogs.ShowAsync(new ShortcutsVm(Shortcuts, saved =>
    {
        SaveSettings(Settings with { Shortcuts = saved });
        Shortcuts = new(saved);
    }));

    private void SaveProfiles() => _storage.SaveProfiles(_connections.Select(c => c.Profile));

    [RelayCommand]
    public async Task NewConnectionAsync()
    {
        var dialog = new ConnectionDialogVm(null, _protector);
        if (!await Dialogs.ShowAsync(dialog)) return;
        var connection = new ConnectionVm(dialog.Profile);
        Track(connection);
        SaveProfiles();
        Filter = ""; // or the new connection could be hidden
        RebuildTree();
        SelectedNode = Tree.First(n => n.Connection == connection);
        await ConnectAsync(connection, dialog.Password);
    }

    private async Task EditConnectionAsync(ConnectionVm connection)
    {
        var dialog = new ConnectionDialogVm(connection.Profile, _protector);
        if (!await Dialogs.ShowAsync(dialog)) return;
        connection.Profile = dialog.Profile;
        SaveProfiles();
        RebuildTree();
        if (connection.IsConnected) Status = "Reconnect to use the new settings.";
    }

    private async Task RemoveConnectionAsync(ConnectionVm connection)
    {
        if (!await Dialogs.ShowAsync(new ConfirmVm("Remove connection?", $"“{connection.Profile.Name}” will be removed from CQLient. The database is not affected.", "Remove") { IsDanger = true })) return;
        if (!await DisconnectAsync(connection)) return;
        _connections.Remove(connection);
        SaveProfiles();
        RebuildTree();
    }

    public async Task ConnectAsync(ConnectionVm connection, string? password = null)
    {
        if (connection.IsConnected || connection.IsConnecting) return;
        var profile = connection.Profile;
        if (profile.NeedsPassword && string.IsNullOrEmpty(password))
        {
            password = profile.ProtectedPassword is { } saved ? _protector.Unprotect(saved) : null;
            if (password is null)
            {
                var prompt = new PasswordVm(profile.Username, profile.Name);
                if (!await Dialogs.ShowAsync(prompt)) return;
                password = prompt.Password;
            }
        }
        Status = $"Connecting to {profile.Name}…";
        try
        {
            _expanded.Add(profile.Id + "/");
            await connection.ConnectAsync(password);
            Status = $"Connected to {connection.Session!.Server}";
        }
        catch (Exception e)
        {
            Status = "Connection failed";
            await ShowErrorAsync($"Could not connect to {profile.Name}", e);
        }
    }

    /// <returns>False when the user kept unsaved work instead.</returns>
    private async Task<bool> DisconnectAsync(ConnectionVm connection)
    {
        var tabs = Tabs.Where(t => t.Connection == connection).ToArray();
        if (!await ConfirmLosingAsync(tabs)) return false;
        foreach (var tab in tabs) Remove(tab);
        await connection.DisconnectAsync();
        Status = $"Disconnected from {connection.Profile.Name}";
        return true;
    }

    private async Task RefreshSchemaAsync(ConnectionVm connection)
    {
        try { await connection.ReloadSchemaAsync(); Status = "Schema reloaded"; }
        catch (Exception e) { await ShowErrorAsync("Could not reload the schema", e); }
    }

    // ---- tabs ----

    private void Open(TabVm tab)
    {
        Tabs.Add(tab);
        SelectedTab = tab;
        TabsChanged();
    }

    private void TabsChanged()
    {
        OnPropertyChanged(nameof(HasNoTabs));
        SaveSessionCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanReopenBesideTabs));
    }

    private void Remove(TabVm tab)
    {
        var index = Tabs.IndexOf(tab);
        var wasSelected = SelectedTab == tab;
        tab.OnClosed();
        Tabs.Remove(tab);
        if (wasSelected || SelectedTab is null) SelectedTab = Tabs.ElementAtOrDefault(Math.Min(index, Tabs.Count - 1));
        TabsChanged();
    }

    public async Task<bool> ConfirmLosingAsync(IEnumerable<TabVm> tabs)
    {
        var work = tabs.Select(t => t.UnsavedWork).OfType<string>().ToArray();
        return work.Length == 0 || await Dialogs.ShowAsync(new ConfirmVm("Discard unsaved work?", string.Join("\n", work), "Discard") { IsDanger = true });
    }

    [RelayCommand]
    public async Task CloseTabAsync(TabVm? tab)
    {
        tab ??= SelectedTab;
        if (tab is not null && await ConfirmLosingAsync([tab])) Remove(tab);
    }

    [RelayCommand(CanExecute = nameof(CanQuery))]
    public void NewQuery()
    {
        if (QueryConnection is not { } connection) return;
        OpenQuery(connection, SelectedNode?.Connection == connection ? SelectedNode?.Keyspace?.Name : null, "");
    }

    public QueryTabVm OpenQuery(ConnectionVm connection, string? keyspace, string text)
    {
        var tab = new QueryTabVm(this, connection, keyspace, text, NextQueryNumber());
        Open(tab);
        return tab;
    }

    /// <summary>Skips numbers that tabs from an opened session already use.</summary>
    private int NextQueryNumber()
    {
        do _queryCount++; while (Tabs.Any(t => t.Title == $"Query {_queryCount}"));
        return _queryCount;
    }

    public async Task OpenTableAsync(ConnectionVm connection, TableInfo table)
    {
        if (Tabs.OfType<TableTabVm>().FirstOrDefault(t => t.Connection == connection && t.Table.Keyspace == table.Keyspace && t.Table.Name == table.Name) is { } open)
        {
            SelectedTab = open;
            return;
        }
        var tab = new TableTabVm(this, connection, table);
        Open(tab);
        await tab.RefreshAsync();
    }

    public Task OpenTypeAsync(ConnectionVm connection, string keyspace, string name) =>
        OpenObjectAsync(connection, keyspace, name, () => new TypeTabVm(this, connection, keyspace, name));

    public Task OpenIndexAsync(ConnectionVm connection, string keyspace, string name) =>
        OpenObjectAsync(connection, keyspace, name, () => new IndexTabVm(this, connection, keyspace, name));

    public Task OpenFunctionAsync(ConnectionVm connection, string keyspace, string signature) =>
        OpenObjectAsync(connection, keyspace, signature, () => new FunctionTabVm(this, connection, keyspace, signature));

    public Task OpenAggregateAsync(ConnectionVm connection, string keyspace, string signature) =>
        OpenObjectAsync(connection, keyspace, signature, () => new AggregateTabVm(this, connection, keyspace, signature));

    public async Task OpenRolesAsync(ConnectionVm connection)
    {
        if (Tabs.OfType<RolesTabVm>().FirstOrDefault(t => t.Connection == connection) is { } open)
        {
            SelectedTab = open;
            return;
        }
        var tab = new RolesTabVm(this, connection);
        Open(tab);
        await tab.LoadAsync();
    }

    private async Task OpenObjectAsync<T>(ConnectionVm connection, string keyspace, string name, Func<T> create) where T : ObjectTabVm
    {
        if (Tabs.OfType<T>().FirstOrDefault(t => t.Connection == connection && t.Keyspace == keyspace && t.Name == name) is { } open)
        {
            SelectedTab = open;
            return;
        }
        var tab = create();
        Open(tab);
        await tab.LoadAsync();
    }

    // ---- sessions ----

    private string _sessionName = "session";
    /// <summary>What the user's session file holds, in the form of <see cref="SavedSession.Content"/>.</summary>
    private string? _savedContent;
    private string? _autoSaved;
    /// <summary>Tabs of the last session that wait for a connection; still kept in the background until they are opened.</summary>
    private IReadOnlyList<SavedTab> _notReopened = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanReopenLastSession), nameof(CanReopenBesideTabs)), NotifyCanExecuteChangedFor(nameof(ReopenLastSessionCommand))]
    private SavedSession? _lastSession;
    public bool CanReopenLastSession => LastSession is not null;
    /// <summary>Without tabs, the empty page offers it instead.</summary>
    public bool CanReopenBesideTabs => CanReopenLastSession && !HasNoTabs;
    private bool CanSaveSession => Tabs.Count > 0;

    private SavedSession CaptureSession()
    {
        var tabs = Tabs.Select(t => t.Capture()).ToArray();
        return new(SavedSession.VersionFor(tabs), SelectedTab is { } selected ? Tabs.IndexOf(selected) : 0, tabs);
    }

    /// <summary>Whether the open tabs differ from the session file last saved or opened.</summary>
    public bool HasSessionChanges => Tabs.Count > 0 && CaptureSession().Content() != _savedContent;

    /// <summary>The open tabs with statements that session files leave out because they may contain a password.</summary>
    private TabVm[] TabsWithPasswords()
    {
        var open = CaptureSession();
        var kept = open.WithoutPasswords();
        return Tabs.Where((_, i) => open.Tabs[i] != kept.Tabs[i]).ToArray();
    }

    /// <summary>Writes the open tabs to a file. Results, unapplied row changes and statements with passwords are not part of it.</summary>
    [RelayCommand(CanExecute = nameof(CanSaveSession))]
    public Task SaveSessionAsync() => TrySaveSessionAsync();

    /// <returns>False when nothing was saved, because the user cancelled or it failed.</returns>
    private async Task<bool> TrySaveSessionAsync()
    {
        try
        {
            if (await Dialogs.PickSaveAsync(_sessionName, SavedSession.Extension) is not { } path) return false;
            var session = CaptureSession();
            var incomplete = TabsWithPasswords();
            (session with { Tabs = session.Tabs.Select(t => t is SavedQueryTab q ? q with { IsUnsaved = false } : t).ToArray() }).WithoutPasswords().Save(path);
            // The others still hold text that is in no file, so closing them keeps asking.
            foreach (var tab in Tabs.Except(incomplete)) tab.OnSessionSaved();
            _savedContent = session.Content();
            _sessionName = Path.GetFileNameWithoutExtension(path);
            var left = new List<string>();
            if (Tabs.OfType<TableTabVm>().Any(t => t.HasPending)) left.Add("the row changes that are not applied yet");
            if (incomplete.Length > 0) left.Add("statements containing PASSWORD");
            Status = $"Session saved to {path}" + (left.Count > 0 ? ", without " + string.Join(" and ", left) : "");
            return true;
        }
        catch (Exception e) { await ShowErrorAsync("Could not save the session", e); return false; }
    }

    /// <summary>Keeps the open tabs for <see cref="ReopenLastSessionAsync"/>. With none open, the previous ones stay.</summary>
    /// <returns>Whether the open tabs are kept.</returns>
    public bool AutoSaveSession()
    {
        if (Tabs.Count == 0) return false;
        var open = CaptureSession();
        SavedTab[] tabs = [.. open.Tabs, .. _notReopened];
        var session = (open with { Version = SavedSession.VersionFor(tabs), Tabs = tabs, IsUnsaved = open.Content() != _savedContent }).WithoutPasswords();
        var json = session.ToJson();
        if (json == _autoSaved) return true;
        try
        {
            _storage.SaveLastSession(session);
            _autoSaved = json;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status = "Could not keep the open tabs: " + e.Message; return false; }
    }

    /// <summary>Asks what to do with work that closing the window would lose.</summary>
    /// <returns>False when the window should stay open.</returns>
    public async Task<bool> ConfirmCloseAsync()
    {
        var kept = AutoSaveSession();
        if (!HasSessionChanges) return await ConfirmLosingAsync(Tabs);
        var message = (Tabs.Count == 1 ? "The open tab has" : $"The {Tabs.Count} open tabs have") + " changes that are not saved in a session file."
            + (kept ? " Without saving, “Reopen last session” can bring the tabs back the next time you start CQLient." : "");
        var pending = Tabs.OfType<TableTabVm>().Select(t => t.UnsavedWork).OfType<string>()
            .Concat(TabsWithPasswords().Select(t => $"{t.Title}: statements containing PASSWORD")).ToArray();
        if (pending.Length > 0) message += "\n\nThese are lost either way, because sessions do not include them:\n" + string.Join("\n", pending);
        var dialog = new ConfirmVm("Save the session before closing?", message, "Save session…") { AlternateText = "Close without saving" };
        return await Dialogs.ShowAsync(dialog) && (dialog.ChoseAlternate || await TrySaveSessionAsync());
    }

    /// <summary>Adds the tabs of a session file to the open ones.</summary>
    [RelayCommand]
    public async Task OpenSessionAsync()
    {
        SavedSession session;
        string path;
        try
        {
            if (await Dialogs.PickOpenAsync(SavedSession.Extension) is not { } picked) return;
            session = SavedSession.Load(path = picked);
        }
        catch (Exception e) { await ShowErrorAsync("Could not open the session", e); return; }
        var name = Path.GetFileNameWithoutExtension(path);
        await AddTabsAsync(session, $"Opened session {name}", "The session file still contains them.", (_, alone) => { if (alone) _sessionName = name; });
    }

    /// <summary>Adds the tabs that were open when the app last closed.</summary>
    [RelayCommand(CanExecute = nameof(CanReopenLastSession))]
    public async Task ReopenLastSessionAsync()
    {
        if (LastSession is not { } session) return;
        await AddTabsAsync(session, "Reopened the last session", "Tabs that only lack a connection can be reopened once it works.", (offline, _) =>
        {
            _notReopened = offline;
            LastSession = offline.Count > 0 ? session with { Tabs = offline } : null;
        });
    }

    /// <summary>Opens the tabs next to the current ones, connecting where needed. Query tabs are not run.</summary>
    /// <param name="added">Called before rows load, with the tabs that had no connection and whether no other tabs were open.</param>
    private async Task AddTabsAsync(SavedSession session, string done, string hint, Action<IReadOnlyList<SavedTab>, bool> added)
    {
        var connections = session.Tabs.Select(t => t.Connection).Distinct().ToDictionary(c => c, FindConnection);
        foreach (var connection in connections.Values.OfType<ConnectionVm>().Distinct()) await ConnectAsync(connection);

        var problems = new List<string>();
        var offline = new List<SavedTab>();
        var tabs = new List<TabVm>();
        var alone = Tabs.Count == 0;
        TabVm? selected = null;
        foreach (var saved in session.Tabs)
        {
            var name = saved switch
            {
                SavedTableTab s => $"{s.Keyspace}.{s.Table}",
                SavedObjectTab o => $"{o.Keyspace}.{o.Name}",
                SavedRolesTab => $"Roles of {saved.Connection.Name}",
                _ => ((SavedQueryTab)saved).Title
            };
            if (connections[saved.Connection] is not { IsConnected: true } connection)
            {
                offline.Add(saved);
                problems.Add($"{name}: " + (connections[saved.Connection] is { } known ? $"not connected to {known.Profile.Name}" : $"there is no connection “{saved.Connection.Name}” ({saved.Connection.Hosts})"));
                continue;
            }
            TabVm tab;
            if (saved is SavedTableTab table)
            {
                if (connection.Schema.Table(table.Keyspace, table.Table) is not { } info)
                {
                    problems.Add($"{name}: this table no longer exists on {connection.Profile.Name}");
                    continue;
                }
                tab = new TableTabVm(this, connection, info, table);
            }
            else if (saved is SavedObjectTab item)
            {
                var (schema, ks, id) = (connection.Schema, item.Keyspace, item.Name);
                (string What, object? Found, Func<ObjectTabVm> Create) known = item switch
                {
                    SavedTypeTab => ("type", schema.Type(ks, id), () => new TypeTabVm(this, connection, ks, id)),
                    SavedFunctionTab => ("function", schema.Function(ks, id), () => new FunctionTabVm(this, connection, ks, id)),
                    SavedAggregateTab => ("aggregate", schema.Aggregate(ks, id), () => new AggregateTabVm(this, connection, ks, id)),
                    _ => ("index", schema.Index(ks, id), () => new IndexTabVm(this, connection, ks, id))
                };
                if (known.Found is null)
                {
                    problems.Add($"{name}: this {known.What} no longer exists on {connection.Profile.Name}");
                    continue;
                }
                tab = known.Create();
            }
            else if (saved is SavedRolesTab) tab = new RolesTabVm(this, connection);
            else
            {
                tab = new QueryTabVm(this, connection, (SavedQueryTab)saved);
                // Two tabs called “Query 1” could not be told apart; names of files stay.
                if (Tabs.Any(t => t.Title == tab.Title) && tab.Title.StartsWith("Query ") && int.TryParse(tab.Title[6..], out _)) tab.Title = $"Query {NextQueryNumber()}";
            }
            Tabs.Add(tab);
            tabs.Add(tab);
            if (ReferenceEquals(saved, session.Tabs.ElementAtOrDefault(session.SelectedTab))) selected = tab;
        }
        if (tabs.Count > 0) SelectedTab = selected ?? tabs[0];
        // Next to other tabs the combination is new, so it counts as not saved.
        if (alone && !session.IsUnsaved && tabs.Count > 0) _savedContent = CaptureSession().Content();
        added(offline, alone && tabs.Count > 0);
        TabsChanged();
        if (tabs.Count > 0 || problems.Count == 0) Status = done;
        await Task.WhenAll(tabs.OfType<TableTabVm>().Select(t => t.RefreshAsync()).Concat(tabs.OfType<ObjectTabVm>().Select(t => t.LoadAsync()))
            .Concat(tabs.OfType<RolesTabVm>().Select(t => t.LoadAsync())));
        if (problems.Count > 0)
            await Dialogs.ShowAsync(new ConfirmVm(tabs.Count > 0 ? "Some tabs could not be opened" : "Could not open the session",
                string.Join("\n", problems) + "\n\n" + hint, "Close") { IsMessage = true });
    }

    /// <summary>The connection a session was saved with, or one to the same server under the same name, e.g. on another computer.</summary>
    private ConnectionVm? FindConnection(SavedConnection saved) => _connections.FirstOrDefault(c => c.Profile.Id == saved.Id)
        ?? _connections.FirstOrDefault(c => c.Profile.Name == saved.Name && c.Profile.Hosts == saved.Hosts);

    // ---- history ----

    public void AddHistory(HistoryEntry entry)
    {
        if (CqlTokenizer.MentionsPassword(entry.Cql)) return;
        if (History.FirstOrDefault() is { } last && last.Cql == entry.Cql && last.Keyspace == entry.Keyspace) History.RemoveAt(0);
        History.Insert(0, entry);
        while (History.Count > 500) History.RemoveAt(History.Count - 1);
        try { _storage.SaveHistory(History); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status = "Could not save history: " + e.Message; }
    }

    public async Task ClearHistoryAsync()
    {
        if (!await Dialogs.ShowAsync(new ConfirmVm("Clear history?", $"{History.Count} saved statements will be deleted.", "Clear") { IsDanger = true })) return;
        History.Clear();
        _storage.SaveHistory(History);
    }

    // ---- schema objects ----

    public async Task DropAsync(ConnectionVm connection, string what, string typeToConfirm, string cql, string consequence)
    {
        if (!await Dialogs.ShowAsync(new ConfirmVm($"Drop {what}?", consequence + " This cannot be undone.", "Drop") { RequiredText = typeToConfirm, Detail = cql, IsDanger = true })) return;
        await RunDdlAsync(connection, cql, $"Dropped {what}");
    }

    public Task DropIndexAsync(ConnectionVm connection, string keyspace, string name) =>
        DropAsync(connection, $"index {name}", name, DdlBuilder.Drop("INDEX", keyspace, name), "Queries that rely on this index will stop working.");

    public Task DropTypeAsync(ConnectionVm connection, string keyspace, string name) =>
        DropAsync(connection, $"type {name}", name, DdlBuilder.Drop("TYPE", keyspace, name), "The server refuses while any table uses this type.");

    public Task DropFunctionAsync(ConnectionVm connection, string keyspace, string signature) => connection.Schema.Function(keyspace, signature) is not { } function ? Task.CompletedTask
        : DropAsync(connection, $"function {signature}", function.Name, DdlBuilder.DropFunction(function), "Queries that call it will stop working. The server refuses while an aggregate uses it.");

    public Task DropAggregateAsync(ConnectionVm connection, string keyspace, string signature) => connection.Schema.Aggregate(keyspace, signature) is not { } aggregate ? Task.CompletedTask
        : DropAsync(connection, $"aggregate {signature}", aggregate.Name, DdlBuilder.DropAggregate(aggregate), "Queries that call it will stop working. Its functions stay.");

    private async Task RunDdlAsync(ConnectionVm connection, string cql, string done)
    {
        try { await connection.ExecuteDdlAsync(cql); Status = done; }
        catch (Exception e) { await ShowErrorAsync("The server rejected the statement", e); }
    }

    private async Task DescribeAsync(NodeVm node, string kind, string? name)
    {
        try { OpenQuery(node.Connection, node.Keyspace!.Name, await node.Connection.Session!.DescribeAsync(kind, node.Keyspace.Name, name)); }
        catch (Exception e) { await ShowErrorAsync("Could not read the definition", e); }
    }

    /// <summary>Whether <see cref="ActivateAsync"/> does anything for this node.</summary>
    public static bool CanActivate(NodeVm node) => node.Kind is NodeKind.Table or NodeKind.View or NodeKind.Index or NodeKind.Type or NodeKind.Function or NodeKind.Aggregate || node is { Kind: NodeKind.Connection, Connection.IsConnected: false };

    public Task ActivateAsync(NodeVm node) => node.Kind switch
    {
        NodeKind.Connection when !node.Connection.IsConnected => ConnectAsync(node.Connection),
        NodeKind.Table or NodeKind.View => OpenTableAsync(node.Connection, node.Table!),
        NodeKind.Index => OpenIndexAsync(node.Connection, node.Keyspace!.Name, node.Title),
        NodeKind.Type => OpenTypeAsync(node.Connection, node.Keyspace!.Name, node.Title),
        NodeKind.Function => OpenFunctionAsync(node.Connection, node.Keyspace!.Name, node.Title),
        NodeKind.Aggregate => OpenAggregateAsync(node.Connection, node.Keyspace!.Name, node.Title),
        _ => Task.CompletedTask
    };

    public IReadOnlyList<NodeAction> ActionsFor(NodeVm node)
    {
        var connection = node.Connection;
        Task Sync(Action action) { action(); return Task.CompletedTask; }
        Task Show(Func<DialogVm> dialog) => Dialogs.ShowAsync(dialog());
        var writable = node.Keyspace is { IsSystem: false };
        var ks = node.Keyspace;
        var actions = new List<NodeAction>();
        switch (node.Kind)
        {
            // Every option is always listed, so the menu keeps its shape; those that do not apply now are disabled.
            case NodeKind.Connection:
                var (on, idle) = (connection.IsConnected, !connection.IsConnecting);
                actions.Add(new("Connect", () => ConnectAsync(connection), IsEnabled: !on && idle));
                actions.Add(new("Disconnect", () => DisconnectAsync(connection), IsEnabled: on));
                actions.Add(new("New query", () => Sync(() => OpenQuery(connection, null, "")), IsEnabled: on));
                actions.Add(new("New keyspace…", () => Show(() => new KeyspaceDialogVm(connection)), IsEnabled: on));
                actions.Add(new("Roles and permissions", () => OpenRolesAsync(connection), IsEnabled: on));
                actions.Add(new("Reload schema", () => RefreshSchemaAsync(connection), IsEnabled: on));
                actions.Add(new("Edit connection…", () => EditConnectionAsync(connection), IsEnabled: idle));
                actions.Add(new("Remove connection…", () => RemoveConnectionAsync(connection), true, idle));
                break;
            case NodeKind.Keyspace or NodeKind.Folder:
                actions.Add(new("New query", () => Sync(() => OpenQuery(connection, ks!.Name, ""))));
                actions.Add(new("New table…", () => Show(() => new TableDialogVm(connection, ks!)), IsEnabled: writable));
                actions.Add(new("New type…", () => Show(() => new TypeDialogVm(connection, ks!)), IsEnabled: writable));
                actions.Add(new("New function…", () => Sync(() => OpenQuery(connection, ks!.Name, FunctionTemplates.Function(connection.Session!.Server, ks.Name))), IsEnabled: writable));
                actions.Add(new("New aggregate…", () => Sync(() => OpenQuery(connection, ks!.Name, FunctionTemplates.Aggregate(connection.Session!.Server, ks.Name))), IsEnabled: writable));
                if (node.Kind == NodeKind.Folder) break;
                actions.Add(new("Show CQL definition", () => DescribeAsync(node, "KEYSPACE", null)));
                actions.Add(new("Alter keyspace…", () => Show(() => new KeyspaceDialogVm(connection, ks)), IsEnabled: writable));
                actions.Add(new("Drop keyspace…", () => DropAsync(connection, $"keyspace {ks!.Name}", ks.Name, DdlBuilder.Drop("KEYSPACE", ks.Name),
                    $"All {ks.Tables.Count} tables in it, with their data, will be deleted."), true, writable));
                break;
            case NodeKind.Table or NodeKind.View:
                var table = node.Table!;
                var (noun, kind) = table.IsView ? ("view", "MATERIALIZED VIEW") : ("table", "TABLE");
                actions.Add(new("Open", () => OpenTableAsync(connection, table)));
                actions.Add(new("Query this " + noun, () => Sync(() => OpenQuery(connection, ks!.Name, $"SELECT * FROM {table.QualifiedName};"))));
                actions.Add(new("Show CQL definition", () => DescribeAsync(node, kind, table.Name)));
                actions.Add(new("New index…", () => Show(() => new IndexDialogVm(connection, table)), IsEnabled: writable && !table.IsView));
                actions.Add(new("New materialized view…", () => Show(() => new ViewDialogVm(connection, table)), IsEnabled: writable && table is { IsView: false, IsCounter: false }));
                actions.Add(new(table.IsView ? "View options…" : "Table options…", () => Show(() => new TableOptionsVm(connection, table)), IsEnabled: writable));
                actions.Add(new("Delete all rows…", () => TruncateAsync(connection, table), true, writable && !table.IsView));
                actions.Add(new($"Drop {noun}…", () => DropAsync(connection, $"{noun} {table.Name}", table.Name, DdlBuilder.Drop(kind, table.Keyspace, table.Name),
                    table.IsView ? "The base table is not affected." : "The table and all of its data will be deleted."), true, writable));
                break;
            case NodeKind.Index:
                actions.Add(new("Open", () => ActivateAsync(node)));
                actions.Add(new("Show CQL definition", () => DescribeAsync(node, "INDEX", node.Title)));
                actions.Add(new("Drop index…", () => DropIndexAsync(connection, ks!.Name, node.Title), true, writable));
                break;
            case NodeKind.Type:
                actions.Add(new("Open", () => ActivateAsync(node)));
                actions.Add(new("Show CQL definition", () => DescribeAsync(node, "TYPE", node.Title)));
                actions.Add(new("Add field…", () => connection.Schema.Type(ks!.Name, node.Title) is { } type ? Show(() => new AddFieldVm(connection, type)) : Task.CompletedTask, IsEnabled: writable));
                actions.Add(new("Drop type…", () => DropTypeAsync(connection, ks!.Name, node.Title), true, writable));
                break;
        }
        if (node.Kind is NodeKind.Function or NodeKind.Aggregate)
        {
            var isFunction = node.Kind == NodeKind.Function;
            var function = connection.Schema.Function(ks!.Name, node.Title);
            var aggregate = connection.Schema.Aggregate(ks.Name, node.Title);
            var cql = isFunction ? function is null ? "" : DdlBuilder.CreateFunction(function) : aggregate is null ? "" : DdlBuilder.CreateAggregate(aggregate);
            actions.Add(new("Open", () => ActivateAsync(node)));
            actions.Add(new("Show CQL definition", () => Sync(() => OpenQuery(connection, ks.Name, cql)), IsEnabled: cql.Length > 0));
            actions.Add(isFunction ? new("Drop function…", () => DropFunctionAsync(connection, ks.Name, node.Title), true, writable)
                : new("Drop aggregate…", () => DropAggregateAsync(connection, ks.Name, node.Title), true, writable));
        }
        if (node.Kind is not (NodeKind.Connection or NodeKind.Folder)) actions.Add(new("Copy name", () => Dialogs.CopyAsync(node.Title)));
        return actions;
    }

    private async Task TruncateAsync(ConnectionVm connection, TableInfo table)
    {
        var cql = DdlBuilder.Truncate(table);
        if (!await Dialogs.ShowAsync(new ConfirmVm($"Delete all rows of {table.Name}?", "Every row will be deleted. The table itself stays. This cannot be undone.", "Delete all rows")
            { RequiredText = table.Name, Detail = cql, IsDanger = true })) return;
        await RunDdlAsync(connection, cql, $"Deleted all rows of {table.QualifiedName}");
        foreach (var tab in Tabs.OfType<TableTabVm>().Where(t => t.Connection == connection && t.Table.QualifiedName == table.QualifiedName).ToArray()) await tab.RefreshAsync();
    }

    public async Task ShutdownAsync()
    {
        foreach (var connection in _connections) await connection.DisconnectAsync();
    }
}
