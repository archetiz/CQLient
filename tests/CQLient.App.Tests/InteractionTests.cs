using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using CQLient.App.ViewModels;
using CQLient.App.Views;
using CQLient.Core.Cql;
using CQLient.Core.Schema;

namespace CQLient.App.Tests;

/// <summary>Drives the real controls with mouse and keyboard.</summary>
public class InteractionTests
{
    /// <summary>Lets the window finish everything already under way: events, layout and rendering. For work that takes real time, use <see cref="Until"/>.</summary>
    internal static async Task Settle()
    {
        // Several rounds, because layout and rendering can queue more work.
        for (var i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); await Task.Yield(); }
    }

    /// <summary>Waits for something that happens on its own time, such as a timer or a file being written.</summary>
    internal static async Task Until(Func<bool> done, [CallerArgumentExpression(nameof(done))] string? what = null)
    {
        var clock = Stopwatch.StartNew();
        await Settle();
        while (!done())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Still waiting for: {what}");
            await Task.Delay(5);
            await Settle();
        }
    }

    internal static async Task Click(Window window, Visual target, MouseButton button = MouseButton.Left, int times = 1)
    {
        var at = target.TranslatePoint(new Point(20, target.Bounds.Height / 2), window)!.Value;
        window.MouseMove(at);
        for (var i = 0; i < times; i++) { window.MouseDown(at, button); window.MouseUp(at, button); }
        await Settle();
    }

    internal static async Task Press(Window window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        await Settle();
    }

    internal static async Task<(Workspace, MainWindow)> OpenAsync()
    {
        var w = await Workspace.ConnectedAsync();
        var window = new MainWindow { Width = 1280, Height = 820 };
        window.Attach(w.Main);
        window.Show();
        await Settle();
        return (w, window);
    }

    private static DataGridCell CellWith(Window window, string text) => window.GetVisualDescendants().OfType<DataGridCell>()
        .First(c => c.IsEffectivelyVisible && c.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text));

    [AvaloniaFact]
    public async Task Grid_cells_are_edited_in_place()
    {
        var (w, window) = await OpenAsync();
        await using var _ = w;
        w.Server.Rows["people"] = [[1, "ada@example.org", "Ada"]];
        await w.Main.OpenTableAsync(w.Connection, w.Table("people"));
        var tab = (TableTabVm)w.Main.SelectedTab!;
        await Settle();

        await Click(window, CellWith(window, "Ada"));
        Assert.Equal("name", tab.CurrentCell!.Column.Name);
        await Press(window, PhysicalKey.F2);
        window.KeyTextInput("Grace");
        await Press(window, PhysicalKey.Enter);
        Assert.Equal(("Grace", 1), (tab.Rows[0].Cells[2].Text, tab.PendingCount));

        await Click(window, CellWith(window, "Grace"));
        await Press(window, PhysicalKey.F2);
        window.KeyTextInput("zzz");
        await Press(window, PhysicalKey.Escape);
        await Press(window, PhysicalKey.Escape);
        Assert.Equal("Grace", tab.Rows[0].Cells[2].Text);

        // The key of an existing row cannot be edited.
        await Click(window, CellWith(window, "1"));
        await Press(window, PhysicalKey.F2);
        window.KeyTextInput("9");
        await Press(window, PhysicalKey.Enter);
        Assert.Equal("1", tab.Rows[0].Cells[0].Text);

        await Click(window, CellWith(window, "Grace"));
        await Press(window, PhysicalKey.C, RawInputModifiers.Control);
        Assert.Equal("Grace", w.Dialogs.Copied);
        await Press(window, PhysicalKey.Delete);
        Assert.Equal(RowState.Deleted, tab.Rows[0].State);
        tab.DiscardCommand.Execute(null);
        window.Hide();
    }

    [AvaloniaFact]
    public async Task Editor_completes_and_runs_from_the_keyboard()
    {
        var (w, window) = await OpenAsync();
        await using var _ = w;
        var tab = w.Main.OpenQuery(w.Connection, w.Keyspace, "");
        await Settle();
        window.GetVisualDescendants().OfType<TextEditor>().First().TextArea.Focus();
        foreach (var c in "SELECT * FROM rea") { window.KeyTextInput(c.ToString()); await Settle(); }
        await Press(window, PhysicalKey.Enter);
        Assert.Equal("SELECT * FROM readings", tab.Document.Text);

        // Column suggestions show the type apart from the name, in the explorer's muted style.
        foreach (var c in " WHERE t") { window.KeyTextInput(c.ToString()); await Settle(); }
        var detail = window.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text == "set<text>" && t.FindAncestorOfType<AvaloniaEdit.CodeCompletion.CompletionList>() is not null);
        await RenderTests.Capture(window, "13-completion");
        Assert.True(detail is not null && detail.Classes.Contains("muted"));
        await Press(window, PhysicalKey.Escape);
        tab.Document.Text = "SELECT * FROM readings";
        await Press(window, PhysicalKey.Enter, RawInputModifiers.Control);
        await Until(() => !tab.IsBusy && tab.Results.Count > 0);
        Assert.Equal(100, tab.Results.Single().Rows.Count);
        Assert.Equal("SELECT * FROM readings", tab.Document.Text);
        window.Hide();
    }

    [AvaloniaFact]
    public async Task Tree_opens_tables_and_offers_actions()
    {
        var (w, window) = await OpenAsync();
        await using var _ = w;
        w.Main.Filter = "people";
        await Settle();
        TreeViewItem Node() => window.GetVisualDescendants().OfType<TreeViewItem>().First(i => i.DataContext is NodeVm { Kind: NodeKind.Table } n && n.Keyspace!.Name == w.Keyspace);
        await Click(window, Node().GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "people"), times: 2);
        await Until(() => w.Main.SelectedTab is { IsBusy: false });
        Assert.Equal("people", Assert.IsType<TableTabVm>(w.Main.SelectedTab).Table.Name);
        await Click(window, Node().GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "people"), MouseButton.Right);
        Assert.Equal("people", w.Main.SelectedNode!.Title);
        Assert.Contains(w.Main.ActionsFor(w.Main.SelectedNode), a => a.Label == "Drop table…" && a.IsDanger);
        window.Hide();
    }

    [AvaloniaFact]
    public async Task Tree_opens_views_types_and_indexes()
    {
        var (w, window) = await OpenAsync();
        await using var _ = w;
        ColumnInfo id = new("id", CqlType.Of("int"), ColumnKind.PartitionKey), name = new("name", CqlType.Of("text"), ColumnKind.Regular);
        var shops = new TableInfo(w.Keyspace, "zz_shops", [id, name, new("places", CqlType.Parse("list<frozen<zz_address>>"), ColumnKind.Regular)])
            { Indexes = [new(w.Keyspace, "zz_shops", "zz_by_name", "name", "COMPOSITES")] };
        w.Server.Change(k => k with
        {
            Tables = [.. k.Tables, shops],
            Views = [new(w.Keyspace, "zz_names", [name with { Kind = ColumnKind.PartitionKey }, id with { Kind = ColumnKind.Clustering }]) { BaseTable = "zz_shops" }],
            Types = [new(w.Keyspace, "zz_address", [("street", CqlType.Of("text")), ("zip", CqlType.Of("int"))]), new(w.Keyspace, "zz_contact", [("home", CqlType.Parse("frozen<zz_address>"))])]
        });
        await w.Connection.ReloadSchemaAsync();
        w.Main.Filter = "zz_";
        await Settle();
        TextBlock Text(string text) => window.GetVisualDescendants().OfType<TreeViewItem>().First(i => i.DataContext is NodeVm n && n.Title == text && n.Keyspace?.Name == w.Keyspace)
            .GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == text);
        async Task<T> Opened<T>() where T : TabVm
        {
            await Until(() => w.Main.SelectedTab is T { IsBusy: false });
            var tab = Assert.IsType<T>(w.Main.SelectedTab);
            Assert.Null(tab.Error);
            return tab;
        }

        await Click(window, Text("zz_names"), times: 2);
        Assert.True((await Opened<TableTabVm>()).Table.IsView);

        await Click(window, Text("zz_address"));
        await Press(window, PhysicalKey.Enter);
        var type = await Opened<TypeTabVm>();
        Assert.Equal([new("street", "text"), new("zip", "int")], type.Details);
        Assert.Equal([("zz_shops", "places"), ("zz_contact", "home")], type.Links.Select(l => (l.Name, l.Detail)));
        Assert.Contains("CREATE TYPE", type.Ddl);
        await RenderTests.Capture(window, "25-type");

        await Click(window, Text("zz_by_name"), times: 2);
        var index = await Opened<IndexTabVm>();
        Assert.Equal("name", index.Details[0].Value);
        Assert.Contains("INDEX", index.Ddl);
        await RenderTests.Capture(window, "26-index");
        await index.Links.Single().Open.ExecuteAsync(null);
        Assert.Equal("zz_shops", (await Opened<TableTabVm>()).Table.Name);

        // Opening one again shows the tab it already has.
        var count = w.Main.Tabs.Count;
        await Click(window, Text("zz_address"), times: 2);
        Assert.Same(type, w.Main.SelectedTab);
        Assert.Equal(count, w.Main.Tabs.Count);

        // A dropped object says so and cannot be dropped again.
        w.Main.SelectedTab = index;
        w.Dialogs.Answer = d => { if (d is ConfirmVm c) c.Typed = c.RequiredText ?? ""; return true; };
        w.Server.Reply("DROP INDEX demo.zz_by_name", () => w.Server.Replace(shops with { Indexes = [] }));
        await index.DropCommand.ExecuteAsync(null);
        Assert.Equal("This index no longer exists.", index.Error);
        Assert.False(index.DropCommand.CanExecute(null));
        window.Hide();
    }

    [AvaloniaFact]
    public async Task Tree_opens_on_enter_and_expands_on_space()
    {
        var (w, window) = await OpenAsync();
        await using var _ = w;
        w.Main.Filter = "people";
        await Settle();
        TextBlock Text(string text) => window.GetVisualDescendants().OfType<TreeViewItem>().First(i => i.DataContext is NodeVm n && n.Title == text && n.Keyspace?.Name == w.Keyspace)
            .GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == text);

        await Click(window, Text("people"));
        var table = w.Main.SelectedNode!;
        Assert.False(table.IsExpanded);
        await Press(window, PhysicalKey.Space);
        Assert.True(table.IsExpanded);
        await Press(window, PhysicalKey.Space);
        Assert.False(table.IsExpanded);
        Assert.Empty(w.Main.Tabs);

        await Press(window, PhysicalKey.Enter);
        await Until(() => w.Main.SelectedTab is { IsBusy: false });
        Assert.Equal("people", Assert.IsType<TableTabVm>(w.Main.SelectedTab).Table.Name);
        Assert.False(table.IsExpanded);

        // Items that open nothing still expand and collapse on Enter.
        await Click(window, Text("Tables"));
        var folder = w.Main.SelectedNode!;
        Assert.True(folder.IsExpanded);
        await Press(window, PhysicalKey.Enter);
        Assert.False(folder.IsExpanded);
        await Press(window, PhysicalKey.Space);
        Assert.True(folder.IsExpanded);
        window.Hide();
    }
}
