using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaEdit;
using CQLient.App.ViewModels;
using CQLient.App.Views;
using CQLient.Core.Cql;
using CQLient.Core.Schema;
using CQLient.Core.Session;
using CQLient.Core.Storage;
using static CQLient.App.Tests.InteractionTests;

namespace CQLient.App.Tests;

/// <summary>Saving and opening the open tabs, against a stand-in for the server.</summary>
public class SessionTests
{
    private static SchemaSnapshot Shop(bool hasObjects = true) => new([new("shop", new Dictionary<string, string>(), true)
    {
        Tables = [new("shop", "people", [new("id", CqlType.Of("int"), ColumnKind.PartitionKey), new("name", CqlType.Of("text"), ColumnKind.Regular)])
            { Indexes = hasObjects ? [new("shop", "people", "by_name", "name", "COMPOSITES")] : [] }],
        Types = hasObjects ? [new("shop", "address", [("zip", CqlType.Of("int"))])] : [],
        Functions = hasObjects ? [new("shop", "area", [("a", CqlType.Of("int")), ("b", CqlType.Of("int"))], CqlType.Of("int"), "lua", "return a * b", false),
            new("shop", "area", [("r", CqlType.Of("double"))], CqlType.Of("double"), "lua", "return r * r", false)] : [],
        Aggregates = hasObjects ? [new("shop", "product", [CqlType.Of("int")], "area", CqlType.Of("int"), null, "1", CqlType.Of("int"))] : []
    }]);

    private static readonly ConnectionProfile Profile = new() { Name = "Shop", Hosts = "db.example" };

    /// <summary>A freshly started app that knows the connection but has not connected.</summary>
    private static (MainVm Main, ScriptedDialogs Dialogs, FakeServer Server) Start(string folder, ConnectionProfile? profile = null)
    {
        var (storage, dialogs, server) = (new AppStorage(folder), new ScriptedDialogs(), new FakeServer(Shop()));
        server.Rows["people"] = [[1, "Ada"]];
        server.Reply("WHERE id = 1", server.Rows["people"]);
        storage.SaveProfiles([profile ?? Profile]);
        var main = new MainVm(storage, dialogs, new NoSecrets());
        main.Connections[0].Connector = (_, _) => Task.FromResult<ICqlSession>(server);
        dialogs.SavePath = dialogs.OpenPath = Path.Combine(folder, "work.cqlsession");
        return (main, dialogs, server);
    }

    private static async Task InFolder(Func<string, Task> test)
    {
        var folder = Directory.CreateTempSubdirectory("cqlient-session");
        try { await test(folder.FullName); }
        finally { folder.Delete(true); }
    }

    private static async Task<QueryTabVm> SaveSample(MainVm main, ScriptedDialogs dialogs)
    {
        var connection = main.Connections[0];
        await main.ConnectAsync(connection);
        Assert.False(main.SaveSessionCommand.CanExecute(null));
        var query = main.OpenQuery(connection, "shop", "");
        query.Document.Text = "DELETE FROM people WHERE id = 1;\nSELECT 'é' FROM people;";
        (query.Caret, query.Consistency, query.Tracing, query.Limit) = (40, "QUORUM", true, 12);
        await main.OpenTableAsync(connection, connection.Schema.Table("shop", "people")!);
        var table = (TableTabVm)main.SelectedTab!;
        table.AddFilterCommand.Execute(null);
        table.Filters[0].Value = "1";
        table.Limit = 7;
        await table.ApplyFiltersAsync();
        table.Document.Text += "\n-- note";
        table.UseConditions = table.UseBatch = true;
        main.OpenQuery(connection, null, "");
        main.SelectedTab = table;
        Assert.NotNull(query.UnsavedWork);
        await main.SaveSessionCommand.ExecuteAsync(null);
        Assert.Empty(dialogs.Shown);
        Assert.Null(query.UnsavedWork);
        return query;
    }

    [AvaloniaFact]
    public Task A_session_restores_tabs_and_queries_after_a_restart() => InFolder(async folder =>
    {
        var (first, firstDialogs, _) = Start(folder);
        await SaveSample(first, firstDialogs);

        var (main, dialogs, server) = Start(folder);
        await main.OpenSessionCommand.ExecuteAsync(null);
        Assert.Empty(dialogs.Shown);
        Assert.Equal(["Query 1", "people", "Query 2"], main.Tabs.Select(t => t.Title));
        var query = (QueryTabVm)main.Tabs[0];
        Assert.Equal("DELETE FROM people WHERE id = 1;\nSELECT 'é' FROM people;", query.Document.Text);
        Assert.Equal(("shop", 40, "QUORUM", true, 12m, null), (query.Keyspace, query.Caret, query.Consistency, query.Tracing, query.Limit, query.UnsavedWork));
        var table = Assert.IsType<TableTabVm>(main.SelectedTab);
        Assert.Null(table.Error);
        Assert.EndsWith("LIMIT 7;\n-- note", table.Document.Text);
        Assert.Equal(("id", "1", 7m, true), (table.Filters.Single().Column.Name, table.Filters[0].Value, table.Limit, table.UseConditions));
        Assert.True(table.UseBatch);
        Assert.Single(table.Rows);
        // Only the table's SELECT ran, not the DELETE in the query tab.
        Assert.Equal("SELECT * FROM shop.people WHERE id = 1 LIMIT 7", Assert.Single(server.Executed));
        Assert.Equal("Query 3", main.OpenQuery(main.Connections[0], null, "").Title);
    });

    [AvaloniaFact]
    public Task Opened_tabs_are_added_to_the_current_ones() => InFolder(async folder =>
    {
        var (first, firstDialogs, _) = Start(folder);
        await SaveSample(first, firstDialogs);

        // The same server under another id is recognised.
        var (main, dialogs, server) = Start(folder, Profile with { Id = Guid.NewGuid() });
        await main.ConnectAsync(main.Connections[0]);
        var mine = main.OpenQuery(main.Connections[0], null, "");
        mine.Document.Text = "SELECT";
        await main.OpenSessionAsync();
        Assert.Empty(dialogs.Shown);
        Assert.Same(mine, main.Tabs[0]);
        Assert.Equal(["Query 1", "Query 2", "people", "Query 3"], main.Tabs.Select(t => t.Title));
        Assert.Same(main.Tabs[2], main.SelectedTab);
        Assert.Single(server.Executed);
        Assert.True(main.HasSessionChanges); // no file holds this combination

        // A different server with the same name is not.
        var (other, otherDialogs, _) = Start(folder, new() { Name = "Shop", Hosts = "other.example" });
        await other.OpenSessionAsync();
        Assert.Empty(other.Tabs);
        Assert.Contains("db.example", ((ConfirmVm)otherDialogs.Shown.Single()).Message);
    });

    [AvaloniaFact]
    public Task The_last_session_is_kept_and_can_be_reopened() => InFolder(async folder =>
    {
        var (first, _, _) = Start(folder);
        Assert.False(first.ReopenLastSessionCommand.CanExecute(null));
        await first.ConnectAsync(first.Connections[0]);
        first.OpenQuery(first.Connections[0], "shop", "").Document.Text = "SELECT 1;\nALTER ROLE x WITH PASSWORD = 'secret';\nSELECT 2;";
        await first.OpenTableAsync(first.Connections[0], first.Connections[0].Schema.Table("shop", "people")!);
        Assert.True(first.AutoSaveSession());
        var kept = Path.Combine(folder, "last-session.json");
        Assert.DoesNotContain("secret", File.ReadAllText(kept));
        // Losing every tab at once, or starting without opening any, does not lose the session.
        await first.ToggleConnectionAsync();
        Assert.Empty(first.Tabs);
        first.AutoSaveSession();

        // Without the server the tabs stay available, even while others are opened and kept.
        var (second, secondDialogs, _) = Start(folder);
        var connector = second.Connections[0].Connector;
        second.Connections[0].Connector = (_, _) => throw new InvalidOperationException("down");
        await second.ReopenLastSessionCommand.ExecuteAsync(null);
        Assert.Equal(2, secondDialogs.Shown.Count);
        Assert.True(second.CanReopenLastSession);
        second.Connections[0].Connector = connector;
        await second.ConnectAsync(second.Connections[0]);
        second.OpenQuery(second.Connections[0], null, "SELECT 3");
        Assert.True(second.CanReopenBesideTabs);
        second.AutoSaveSession();
        Assert.Equal(3, SavedSession.Load(kept).Tabs.Count);

        var (main, dialogs, _) = Start(folder);
        await main.ReopenLastSessionCommand.ExecuteAsync(null);
        Assert.Empty(dialogs.Shown);
        Assert.False(main.CanReopenLastSession);
        Assert.Equal(["Query 1", "Query 2", "people"], main.Tabs.Select(t => t.Title).Order());
        var query = main.Tabs.OfType<QueryTabVm>().Single(t => t.Document.Text.Contains("SELECT 1"));
        Assert.Matches(@"^SELECT 1;\n/\*.*\*/;\nSELECT 2;$", query.Document.Text);
        // It was never saved to a file, so it still asks.
        Assert.NotNull(query.UnsavedWork);
        Assert.True(main.HasSessionChanges);
    });

    [AvaloniaFact]
    public Task Types_and_indexes_are_part_of_a_session() => InFolder(async folder =>
    {
        var (first, firstDialogs, _) = Start(folder);
        var connection = first.Connections[0];
        await first.ConnectAsync(connection);
        first.OpenQuery(connection, "shop", "");
        await first.SaveSessionAsync();
        Assert.Equal(1, SavedSession.Load(firstDialogs.SavePath!).Version); // older releases can still read it
        await first.OpenTypeAsync(connection, "shop", "address");
        await first.OpenIndexAsync(connection, "shop", "by_name");
        await first.SaveSessionAsync();
        Assert.Equal(2, SavedSession.Load(firstDialogs.SavePath!).Version);
        Assert.False(first.HasSessionChanges);

        var (main, dialogs, _) = Start(folder);
        await main.OpenSessionAsync();
        Assert.Empty(dialogs.Shown);
        Assert.Equal(new("zip", "int"), Assert.Single(Assert.IsType<TypeTabVm>(main.Tabs[1]).Details));
        Assert.Equal("people", Assert.Single(Assert.IsType<IndexTabVm>(main.SelectedTab).Links).Name);

        // Those that are gone are reported; the rest still opens.
        var (other, otherDialogs, server) = Start(folder);
        server.Schema = Shop(hasObjects: false);
        await other.OpenSessionAsync();
        Assert.Single(other.Tabs);
        var message = ((ConfirmVm)otherDialogs.Shown.Single()).Message;
        Assert.Contains("shop.address: this type no longer exists", message);
        Assert.Contains("shop.by_name: this index no longer exists", message);
    });

    [AvaloniaFact]
    public Task Functions_and_aggregates_are_part_of_a_session() => InFolder(async folder =>
    {
        var (first, firstDialogs, _) = Start(folder);
        var connection = first.Connections[0];
        await first.ConnectAsync(connection);
        await first.OpenFunctionAsync(connection, "shop", "area(double)");
        await first.OpenAggregateAsync(connection, "shop", "product(int)");
        await first.OpenRolesAsync(connection);
        first.SelectedTab = first.Tabs[1];
        await first.SaveSessionAsync();
        Assert.Equal(3, SavedSession.Load(firstDialogs.SavePath!).Version);

        var (main, dialogs, _) = Start(folder);
        await main.OpenSessionAsync();
        Assert.Empty(dialogs.Shown);
        Assert.Contains("return r * r", Assert.IsType<FunctionTabVm>(main.Tabs[0]).Ddl); // the right one of the two
        Assert.Equal("area(int, int)", Assert.Single(Assert.IsType<AggregateTabVm>(main.SelectedTab).Links).Name);
        Assert.IsType<RolesTabVm>(main.Tabs[2]);

        var (other, otherDialogs, server) = Start(folder);
        server.Schema = Shop(hasObjects: false);
        await other.OpenSessionAsync();
        var message = ((ConfirmVm)otherDialogs.Shown.Single()).Message;
        Assert.Contains("shop.area(double): this function no longer exists", message);
        Assert.Contains("shop.product(int): this aggregate no longer exists", message);
    });

    [AvaloniaFact]
    public Task Session_files_leave_out_passwords() => InFolder(async folder =>
    {
        var (main, dialogs, _) = Start(folder);
        await main.ConnectAsync(main.Connections[0]);
        var plain = main.OpenQuery(main.Connections[0], "shop", "");
        plain.Document.Text = "-- the password is elsewhere\nSELECT 1;";
        var role = main.OpenQuery(main.Connections[0], "shop", "");
        role.Document.Text = "SELECT 1;\nALTER ROLE x WITH PASSWORD = 'secret';\n-- ALTER ROLE y WITH password='secret';\nSELECT 2;";
        await main.SaveSessionAsync();
        Assert.Empty(dialogs.Shown);
        Assert.Contains("without statements containing PASSWORD", main.Status);
        Assert.Contains("secret", role.Document.Text); // the open tab is untouched

        var saved = SavedSession.Load(dialogs.SavePath!);
        Assert.DoesNotContain("secret", saved.ToJson());
        var tabs = saved.Tabs.Cast<SavedQueryTab>().ToArray();
        Assert.Equal(plain.Document.Text, tabs[0].Text);
        Assert.Matches(@"^SELECT 1;\n/\*.*\*/;\n/\*.*\*/\nSELECT 2;$", tabs[1].Text);
        Assert.All(tabs, t => Assert.False(t.IsUnsaved));

        // Only the tab whose text is not completely in the file still asks before it closes.
        Assert.False(main.HasSessionChanges);
        Assert.Null(plain.UnsavedWork);
        Assert.NotNull(role.UnsavedWork);
        plain.Document.Text += " ";
        dialogs.Answer = _ => false;
        Assert.False(await main.ConfirmCloseAsync());
        Assert.Contains($"{role.Title}: statements containing PASSWORD", ((ConfirmVm)dialogs.Shown.Single()).Message);
    });

    [AvaloniaFact]
    public Task Closing_offers_to_save_a_changed_session() => InFolder(async folder =>
    {
        var (main, dialogs, _) = Start(folder);
        Assert.True(await main.ConfirmCloseAsync());
        var query = await SaveSample(main, dialogs);
        query.Caret = 3;
        main.SelectedTab = query;
        Assert.True(await main.ConfirmCloseAsync()); // moving around is not a change
        Assert.Empty(dialogs.Shown);

        query.Document.Text += " ";
        var table = main.Tabs.OfType<TableTabVm>().Single();
        table.AddRowCommand.Execute(null);
        dialogs.Answer = _ => false;
        Assert.False(await main.ConfirmCloseAsync());
        Assert.Contains("people: 1 unapplied", ((ConfirmVm)dialogs.Shown.Single()).Message);
        var before = File.ReadAllBytes(dialogs.SavePath!);
        dialogs.Answer = d => { d.Alternate(); return true; };
        Assert.True(await main.ConfirmCloseAsync());
        Assert.Equal(before, File.ReadAllBytes(dialogs.SavePath!));
        dialogs.Answer = _ => true;
        var path = dialogs.SavePath;
        dialogs.SavePath = null; // the file picker was cancelled
        Assert.False(await main.ConfirmCloseAsync());
        dialogs.SavePath = path;
        Assert.True(await main.ConfirmCloseAsync());
        Assert.False(main.HasSessionChanges);
        Assert.NotEqual(before, File.ReadAllBytes(path!));
    });

    [AvaloniaTheory]
    [InlineData(new[] { 1, 0, 0 }, 1, false)] // the rest of the table has no match
    [InlineData(new[] { 1, 0, 2 }, 3, false)] // later matches join the page
    [InlineData(new[] { 4, 0, 0 }, 4, false)] // a full page that is also the last
    [InlineData(new[] { 4, 0, 1 }, 4, true)]
    [InlineData(new[] { 3, 0, 2, 1 }, 3, true)] // does not fit, so it waits for the next page
    public Task Next_is_offered_only_when_there_is_another_row(int[] pages, int rows, bool hasNext) => InFolder(async folder =>
    {
        var (main, _, server) = Start(folder);
        main.SaveSettings(main.Settings with { PageSize = 4 });
        await main.ConnectAsync(main.Connections[0]);
        await main.OpenTableAsync(main.Connections[0], main.Connections[0].Schema.Table("shop", "people")!);
        var tab = (TableTabVm)main.SelectedTab!;
        async Task Until(Func<bool> done) { for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10); Assert.True(done(), tab.Summary); }

        server.Pages = pages;
        server.Gate.SetResult();
        tab.Document.Text = "SELECT * FROM shop.people WHERE name = 'x' ALLOW FILTERING;";
        await tab.RunAsync();
        await Until(() => tab.HasNext == hasNext && !tab.Summary.Contains("searching"));
        await Task.Delay(50);
        Assert.Equal((rows, hasNext, null), (tab.Rows.Count, tab.NextCommand.CanExecute(null), tab.Error));
        if (!hasNext) return;
        await tab.NextCommand.ExecuteAsync(null);
        Assert.Equal((pages.Sum() - rows, false, true), (tab.Rows.Count, tab.HasNext, tab.HasPrevious)); // nothing skipped or repeated
    });

    [AvaloniaFact]
    public Task A_new_query_ends_the_search_of_the_previous_one() => InFolder(async folder =>
    {
        var (main, _, server) = Start(folder);
        main.SaveSettings(main.Settings with { PageSize = 4 });
        await main.ConnectAsync(main.Connections[0]);
        server.Pages = [4, 1];
        await main.OpenTableAsync(main.Connections[0], main.Connections[0].Schema.Table("shop", "people")!);
        var tab = (TableTabVm)main.SelectedTab!;
        Assert.False(tab.HasNext); // not known yet, but the rows are there
        Assert.Equal(4, tab.Rows.Count);
        server.Pages = [2];
        await tab.RefreshAsync();
        server.Gate.SetResult();
        await Task.Delay(100);
        Assert.Equal((2, false, null), (tab.Rows.Count, tab.HasNext, tab.Error));
        Assert.DoesNotContain("so far", tab.Summary);
    });

    [AvaloniaFact]
    public Task Damaged_and_altered_files_are_handled() => InFolder(async folder =>
    {
        var (main, dialogs, server) = Start(folder);
        await SaveSample(main, dialogs);
        var path = dialogs.OpenPath!;
        var good = SavedSession.Load(path).ToJson();
        var binary = File.ReadAllBytes(path);
        Assert.True(binary[0] == 0x89 && !System.Text.Encoding.UTF8.GetString(binary).Contains("SELECT"));
        foreach (var bad in new[] { "", "{oops", "null", "[]", "{}", """{"Version":1,"SelectedTab":0,"Tabs":[null]}""", """{"Version":1,"SelectedTab":0,"Tabs":[{"Kind":"Other"}]}""", """{"Version":1,"SelectedTab":0,"Tabs":[{}]}""", """{"Version":99}""" })
        {
            File.WriteAllText(path, bad);
            dialogs.Shown.Clear();
            await main.OpenSessionAsync();
            Assert.Contains(bad.Contains("99") ? "newer version" : "not a CQLient session", ((ConfirmVm)dialogs.Shown.Single()).Message);
            Assert.Equal(3, main.Tabs.Count);
        }
        foreach (var tab in main.Tabs.ToArray()) await main.CloseTabAsync(tab);

        // Damaged binary files are recognised too, wherever they break off.
        foreach (var bad in new[] { binary[..5], binary[..6], binary[..20], binary[..^30], [.. binary[..40], (byte)(binary[40] ^ 0xff), .. binary[41..]], [.. binary[..5], 2, .. binary[6..]] })
        {
            File.WriteAllBytes(path, bad);
            Assert.Throws<FormatException>(() => SavedSession.Load(path));
        }
        File.WriteAllBytes(path, binary);
        Assert.Equal(good, SavedSession.Load(path).ToJson());

        // A file must not be able to run anything but a SELECT; a missing table does not stop the rest.
        dialogs.Shown.Clear();
        server.Requests.Clear();
        var session = SavedSession.Load(Write(good));
        var table = (SavedTableTab)session.Tabs[1];
        (session with { Tabs = [table with { Executed = "TRUNCATE shop.people" }, table with { Table = "gone" }, session.Tabs[0]], SelectedTab = 50 }).Save(path);
        await main.OpenSessionAsync();
        Assert.Equal(["people", "Query 1"], main.Tabs.Select(t => t.Title));
        Assert.Same(main.Tabs[0], main.SelectedTab);
        Assert.Contains("shop.gone", ((ConfirmVm)dialogs.Shown.Single()).Message);
        Assert.Equal("SELECT * FROM shop.people", Assert.Single(server.Executed));

        string Write(string text) { File.WriteAllText(path, text); return path; }
    });

    [AvaloniaFact]
    public Task Shortcuts_save_and_open_in_the_window() => InFolder(async folder =>
    {
        var (main, dialogs, _) = Start(folder);
        var window = new MainWindow { Width = 1280, Height = 820 };
        window.Attach(main);
        window.Show();
        await main.ConnectAsync(main.Connections[0]);
        main.OpenQuery(main.Connections[0], "shop", "SELECT * FROM people;").Caret = 9;
        await Settle();
        await Press(window, PhysicalKey.S, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.True(File.Exists(dialogs.SavePath));
        await main.CloseTabAsync(null);
        await Press(window, PhysicalKey.O, RawInputModifiers.Control | RawInputModifiers.Shift);
        var tab = Assert.IsType<QueryTabVm>(Assert.Single(main.Tabs));
        var editor = window.GetVisualDescendants().OfType<TextEditor>().First(e => e.IsEffectivelyVisible);
        Assert.Equal(("SELECT * FROM people;", 9, "shop"), (editor.Text, editor.CaretOffset, tab.Keyspace));
        await RenderTests.Capture(window, "15-session");

        // The window keeps the tabs on its own, and asks before closing with changes.
        main.OpenQuery(main.Connections[0], null, "");
        var kept = Path.Combine(folder, "last-session.json");
        await Until(() => File.Exists(kept) && SavedSession.Load(kept).Tabs.Count == 2);
        dialogs.Answer = _ => false;
        window.Close();
        await Settle();
        Assert.True(window.IsVisible);
        dialogs.Answer = d => { d.Alternate(); return true; };
        window.Close();
        await Until(() => !window.IsVisible);

        var (next, _, _) = Start(folder);
        window = new MainWindow { Width = 820, Height = 520 };
        window.Attach(next);
        window.Show();
        await RenderTests.Capture(window, "22-reopen-empty");
        await next.ConnectAsync(next.Connections[0]);
        next.OpenQuery(next.Connections[0], null, "");
        await RenderTests.Capture(window, "23-reopen-beside-tabs");
        await Click(window, window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Content is "Reopen last session"));
        Assert.Equal(3, next.Tabs.Count);
        window.Hide();

        var dialog = new DialogWindow { DataContext = dialogs.Shown.Last() };
        dialog.Show();
        await RenderTests.Capture(dialog, "24-close");
        dialog.Close();
    });

    [AvaloniaFact]
    public Task Explorer_keeps_the_keyboard_focus_when_connecting() => InFolder(async folder =>
    {
        var (main, _, server) = Start(folder);
        var window = new MainWindow { Width = 1280, Height = 820 };
        window.Attach(main);
        window.Show();
        await InteractionTests.Settle();
        var answer = new TaskCompletionSource<ICqlSession>();
        main.Connections[0].Connector = (_, _) => answer.Task;

        await InteractionTests.Click(window, window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Shop"), times: 2);
        Assert.True(main.Connections[0].IsConnecting);
        answer.SetResult(server);
        await InteractionTests.Settle();
        Assert.True(main.Connections[0].IsConnected);
        Assert.Equal("Shop", main.SelectedNode?.Title);
        await InteractionTests.Press(window, PhysicalKey.ArrowDown);
        Assert.Equal("shop", main.SelectedNode?.Title);

        // A rebuild leaves the focus alone when it is elsewhere, such as in the search box.
        var search = window.GetVisualDescendants().OfType<TextBox>().First(t => t.PlaceholderText?.StartsWith("Find") == true);
        search.Focus();
        window.KeyTextInput("p");
        await InteractionTests.Settle();
        window.KeyTextInput("e");
        await InteractionTests.Settle();
        Assert.Equal("pe", main.Filter);
        Assert.True(search.IsFocused);
        window.Hide();
    });
}
