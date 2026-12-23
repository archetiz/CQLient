using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaEdit;
using CQLient.App.ViewModels;
using CQLient.App.Views;
using CQLient.Core.Cql;
using CQLient.Core.Session;
using CQLient.Core.Storage;
using static CQLient.App.Tests.InteractionTests;

namespace CQLient.App.Tests;

public class ToolbarTests
{
    [AvaloniaFact]
    public async Task New_connection_is_kept_and_asks_for_its_password()
    {
        await using var w = new Workspace();
        w.Dialogs.Answer = d =>
        {
            if (d is not ConnectionDialogVm c) return false; // no password yet, so it does not connect
            (c.Name, c.Hosts, c.Username) = ("Shop", "db.example:9043", "ada");
            return true;
        };
        await w.Main.NewConnectionAsync();
        Assert.IsType<PasswordVm>(w.Dialogs.Shown.Last());
        Assert.Equal(("Shop", "db.example:9043", false), (w.Connection.Profile.Name, w.Connection.Profile.Hosts, w.Connection.IsConnected));
        Assert.Same(w.Connection, w.Main.SelectedNode!.Connection);
        Assert.Equal("Shop", Assert.Single(new AppStorage(w.Folder).LoadProfiles()).Name);

        string? used = null;
        w.Connection.Connector = (_, password) => { used = password; return Task.FromResult<ICqlSession>(w.Server); };
        w.Dialogs.Answer = d => { ((PasswordVm)d).Password = "pw"; return true; };
        await w.Main.ToggleConnectionAsync();
        Assert.Equal(("pw", true), (used, w.Connection.IsConnected));
    }

    [AvaloniaFact]
    public async Task Toolbar_connects_and_disconnects()
    {
        await using var w = await Workspace.ConnectedAsync();
        Assert.Equal("Disconnect", w.Main.ToggleLabel);
        await w.Main.OpenTableAsync(w.Connection, w.Table("people"));
        await w.Main.ToggleConnectionAsync();
        Assert.Equal(("Connect", 0), (w.Main.ToggleLabel, w.Main.Tabs.Count));
        var node = w.Main.SelectedNode;
        Assert.False(w.Main.NewQueryCommand.CanExecute(null));
        Assert.True(w.Main.CanAct);
        string[] Enabled() => w.Main.ActionsFor(w.Main.SelectedNode!).Where(a => a.IsEnabled).Select(a => a.Label).ToArray();
        Assert.Equal(["Connect", "Edit connection…", "Remove connection…"], Enabled());
        w.Main.SelectedNode = null;
        Assert.False(w.Main.ToggleConnectionCommand.CanExecute(null));
        w.Main.SelectedNode = node;
        Assert.True(w.Main.ToggleConnectionCommand.CanExecute(null));
        await w.Main.ToggleConnectionAsync();
        Assert.True(w.Connection.IsConnected);
        Assert.Equal("Disconnect", w.Main.ToggleLabel);
        Assert.True(w.Main.CanAct && w.Main.NewQueryCommand.CanExecute(null));
        Assert.DoesNotContain("Connect", Enabled());
        Assert.Contains("Disconnect", Enabled());
    }

    [AvaloniaFact]
    public async Task Limits_apply_to_the_table_query_and_to_query_tabs()
    {
        var (w, window) = await OpenAsync();
        await using var _ = w;
        await w.Main.OpenTableAsync(w.Connection, w.Table("readings"));
        var tab = (TableTabVm)w.Main.SelectedTab!;
        await Settle();
        Task Idle(int rows) => Until(() => !tab.IsBusy && tab.Rows.Count == rows);
        var box = window.GetVisualDescendants().OfType<NumericUpDown>().First(n => n.Name == "LimitBox");
        await Click(window, box);
        // Typing alone changes neither the query nor the rows, not even after a pause.
        async Task Unchanged(int rows, string query) { await Task.Delay(300); await Settle(); Assert.Equal((rows, query, false), (tab.Rows.Count, tab.Document.Text, tab.IsBusy)); }
        var original = tab.Document.Text;
        foreach (var digit in "17") { window.KeyTextInput(digit.ToString()); await Settle(); }
        await Unchanged(100, original);
        await Press(window, PhysicalKey.Enter);
        await Idle(17);
        Assert.EndsWith(".readings LIMIT 17;", tab.Document.Text);

        // Run applies a typed limit too; without one, a LIMIT edited in the text wins and shows in the box.
        tab.Limit = 9;
        await Unchanged(17, tab.Document.Text);
        await Press(window, PhysicalKey.F5);
        await Idle(9);
        Assert.EndsWith(".readings LIMIT 9;", tab.Document.Text);
        tab.Document.Text = original.Replace(";", " LIMIT 7;");
        await tab.RunAsync();
        Assert.Equal((7, 7m), (tab.Rows.Count, tab.Limit));

        // Filters keep the limit; clearing the limit keeps the filters.
        tab.AddFilterCommand.Execute(null);
        tab.Filters[0].Value = "Harbour";
        await tab.ApplyFiltersAsync();
        Assert.EndsWith("WHERE station = 'Harbour' LIMIT 7;", tab.Document.Text);
        await RenderTests.Capture(window, "14-limit");
        tab.Limit = null;
        await tab.RunAsync();
        await Idle(40);
        Assert.EndsWith("WHERE station = 'Harbour';", tab.Document.Text);
        Assert.Single(tab.Filters);
        var pageSize = window.GetVisualDescendants().OfType<NumericUpDown>().First(n => n.Name == "PageSizeBox");
        await Click(window, pageSize);
        await Press(window, PhysicalKey.A, RawInputModifiers.Control);
        foreach (var digit in "33") { window.KeyTextInput(digit.ToString()); await Settle(); }
        await Unchanged(40, tab.Document.Text);
        await Press(window, PhysicalKey.Enter);
        await Idle(33);
        Assert.Equal(33, w.Main.Settings.PageSize);

        var query = w.Main.OpenQuery(w.Connection, w.Keyspace, "SELECT * FROM readings; SELECT * FROM readings LIMIT 3;");
        query.Limit = 12;
        await query.RunAllAsync();
        Assert.Equal([12, 3], query.Results.Select(r => r.Rows.Count));
        window.Hide();
    }

    [AvaloniaFact]
    public async Task Dropping_a_column_asks_for_the_word_delete()
    {
        await using var w = await Workspace.ConnectedAsync();
        await w.Main.OpenTableAsync(w.Connection, w.Table("people"));
        var tab = (TableTabVm)w.Main.SelectedTab!;
        w.Server.Reply("ALTER TABLE demo.people DROP email;", () => w.Server.Replace(tab.Table with { Columns = tab.Table.Columns.Where(c => c.Name != "email").ToArray() }));
        foreach (var (typed, dropped) in new[] { ("email", false), ("delete", true) })
        {
            w.Dialogs.Answer = d => { if (d is ConfirmVm c) c.Typed = typed; return true; };
            await tab.DropColumnCommand.ExecuteAsync(tab.Table.Column("email"));
            Assert.Equal(dropped, w.Table("people").Column("email") is null);
        }
    }

    [AvaloniaFact]
    public async Task Search_finds_connections_by_name()
    {
        await using var w = await Workspace.ConnectedAsync();
        w.Main.Filter = "local scy";
        Assert.Contains(Assert.Single(w.Main.Tree).Children, k => k.Title == w.Keyspace);
        w.Main.Filter = "no such thing";
        Assert.True(w.Main.HasNoMatches);
        await w.Main.ToggleConnectionAsync(); // nothing selected or open
        w.Main.Filter = "";
        w.Main.SelectedNode = w.Main.Tree[0];
        await w.Main.ToggleConnectionAsync();
        w.Main.Filter = "LOCAL";
        Assert.False(Assert.Single(w.Main.Tree).Connection.IsConnected);
        w.Main.Filter = "";
        w.Main.SelectedNode = w.Main.Tree[0];
        await w.Main.ToggleConnectionAsync();
    }
}
