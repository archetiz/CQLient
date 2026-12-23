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
using CQLient.Core.Schema;
using CQLient.Core.Session;
using static CQLient.App.Tests.InteractionTests;

namespace CQLient.App.Tests;

public class TableViewTests
{
    [AvaloniaFact]
    public async Task Tabs_close_with_middle_click_and_shortcut_wherever_the_focus_is()
    {
        var (w, window) = await OpenAsync();
        await using var _ = w;
        await w.Main.OpenTableAsync(w.Connection, w.Table("readings"));
        var first = w.Main.SelectedTab;
        await w.Main.OpenTableAsync(w.Connection, w.Table("people"));
        await Settle();
        // Middle-clicking a section inside the page must not close the page.
        await Click(window, window.GetVisualDescendants().OfType<TabItem>().First(t => t.IsEffectivelyVisible && Equals(t.Header, "Structure")), MouseButton.Middle);
        Assert.Equal(2, w.Main.Tabs.Count);
        await Click(window, window.GetVisualDescendants().OfType<TabItem>().First(t => t.DataContext == first), MouseButton.Middle);
        Assert.Equal("people", Assert.Single(w.Main.Tabs).Title);

        w.Main.OpenQuery(w.Connection, w.Keyspace, "");
        await Settle();
        Assert.True(window.GetVisualDescendants().OfType<TextEditor>().First(e => e.IsEffectivelyVisible).TextArea.IsFocused);
        await Press(window, PhysicalKey.W, RawInputModifiers.Control);
        Assert.Single(w.Main.Tabs);
        window.GetVisualDescendants().OfType<DataGrid>().First(g => g.IsEffectivelyVisible).Focus();
        await Press(window, PhysicalKey.W, RawInputModifiers.Control);
        Assert.Empty(w.Main.Tabs);
        window.Hide();
    }

    [AvaloniaFact]
    public async Task New_row_is_brought_into_view_with_a_generated_key()
    {
        var (w, window) = await OpenAsync();
        await using var _ = w;
        w.Server.Add(new(w.Keyspace, "items", [new("id", CqlType.Of("uuid"), ColumnKind.PartitionKey), new("name", CqlType.Of("text"), ColumnKind.Regular)]));
        w.Server.Rows["items"] = Enumerable.Range(0, 90).Select(i => new object?[] { Guid.NewGuid(), $"item {i}" }).ToArray();
        await w.Connection.ReloadSchemaAsync();
        await w.Main.OpenTableAsync(w.Connection, w.Table("items"));
        var tab = (TableTabVm)w.Main.SelectedTab!;
        await Settle();
        var grid = window.GetVisualDescendants().OfType<DataGrid>().First(g => g.IsEffectivelyVisible);
        grid.ScrollIntoView(tab.Rows[^1], null);
        await Settle();
        bool Visible(RowVm row) => grid.GetVisualDescendants().OfType<DataGridRow>().Any(r => r.IsVisible && r.DataContext == row);
        Assert.False(Visible(tab.Rows[0]));

        tab.AddRowCommand.Execute(null);
        await Settle();
        var added = tab.Rows[0];
        Assert.True(added.IsNew && Visible(added));
        var editor = Assert.IsType<TextBox>(TopLevel.GetTopLevel(window)!.FocusManager!.GetFocusedElement());

        await Click(window, editor.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible));
        Assert.True(Guid.TryParse(added.Cells[0].Text, out var generated));
        Assert.Equal(added.Cells[0].Text, editor.Text);
        await Press(window, PhysicalKey.Enter);
        await RenderTests.Capture(window, "11-new-row");

        // The button stays available on the finished cell, and only on new rows.
        await Click(window, grid.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Command == added.Cells[0].GenerateCommand));
        Assert.NotEqual(generated.ToString(), added.Cells[0].Text);
        Assert.False(tab.Rows[1].Cells[0].CanGenerate || added.Cells[1].CanGenerate);
        added.Cells[1].Text = "made here";
        await tab.ReviewAsync();
        Assert.Equal((null, 0), (tab.Error, tab.PendingCount));
        Assert.Contains($"INSERT INTO demo.items (id, name) VALUES ({added.Cells[0].Text}, 'made here');", w.Server.Executed);
        window.Hide();
    }

    [AvaloniaFact]
    public async Task Query_above_the_grid_is_edited_and_run()
    {
        await using var w = await Workspace.ConnectedAsync();
        await w.Main.OpenTableAsync(w.Connection, w.Table("readings"));
        var tab = (TableTabVm)w.Main.SelectedTab!;
        Assert.Equal($"SELECT * FROM {w.Keyspace}.readings;", tab.Document.Text);
        Assert.True(tab.IsEditable);
        w.Server.Reply("WHERE station = 'Hilltop'", Workspace.Readings("Hilltop").ToArray());
        ResultColumn Text(string name) => new(name, CqlType.Of("text"), w.Keyspace, "readings");
        w.Server.Reply("note AS tags", [], Text("station"), Text("at"), Text("tags"));
        w.Server.Reply("count(*)", [["Harbour", 40L]], Text("station"), new("count", CqlType.Of("bigint")));
        async Task Run(string text) { tab.Document.Text = text; tab.Caret = 0; await tab.RunAsync(); }

        // A partial result that includes the key can still be edited, and other columns are left alone.
        await Run("SELECT station, at, humidity FROM readings WHERE station = 'Hilltop' LIMIT 5");
        Assert.Equal((5, true, 3), (tab.Rows.Count, tab.IsEditable, tab.Columns.Count));
        tab.Rows[0].Cells[2].Text = "99";
        await tab.ReviewAsync();
        Assert.Equal((null, 0, 5), (tab.Error, tab.PendingCount, tab.Rows.Count));
        Assert.Equal(["UPDATE demo.readings SET humidity = 99 WHERE station = 'Hilltop' AND at = '2025-06-02 15:00:00.000Z';",
            "SELECT station, at, humidity FROM readings WHERE station = 'Hilltop' LIMIT 5"], w.Server.Executed.TakeLast(2)); // written, then read again
        await tab.CountRowsAsync();
        Assert.Equal(("5 rows", 5m), (tab.Count, tab.Limit));

        foreach (var (text, reason) in new[]
        {
            ("SELECT station, humidity FROM readings", "select at too"), ("SELECT station, at, note AS tags FROM readings", "renamed"),
            ("SELECT station, count(*) FROM readings GROUP BY station", "calculated"), ("SELECT * FROM people", "does not read readings")
        })
        {
            await Run(text);
            Assert.Null(tab.Error);
            Assert.False(tab.IsEditable, text);
            Assert.Contains(reason, tab.EditNote);
            tab.AddRowCommand.Execute(null);
            Assert.Equal(0, tab.PendingCount);
        }

        await Run("DELETE FROM readings WHERE station = 'Hilltop'");
        Assert.Contains("Only SELECT", tab.Error);
        Assert.DoesNotContain(w.Server.Executed, c => c.StartsWith("DELETE"));

        // The filter bar writes into the same query; a hand-written one then clears it.
        tab.AddFilterCommand.Execute(null);
        tab.Filters[0].Value = "Harbour";
        await tab.ApplyFiltersAsync();
        Assert.Equal($"SELECT * FROM {w.Keyspace}.readings WHERE station = 'Harbour';", tab.Document.Text);
        Assert.Equal((40, true), (tab.Rows.Count, tab.IsEditable));
        await tab.CountRowsCommand.ExecuteAsync(null);
        Assert.Equal("40 rows", tab.Count);
        await Run("SELECT * FROM readings");
        Assert.Empty(tab.Filters);
        await Until(() => tab.HasNext); // found out after the rows are shown
    }

    [AvaloniaFact]
    public async Task Lines_are_numbered_and_header_edges_fit_columns()
    {
        var (w, window) = await OpenAsync();
        await using var _ = w;
        var wide = new string('W', 60);
        w.Server.Rows["people"] = [[1, wide, "x"]];
        await w.Main.OpenTableAsync(w.Connection, w.Table("people"));
        await Settle();
        var grid = window.GetVisualDescendants().OfType<DataGrid>().First(g => g.IsEffectivelyVisible);
        var (email, name) = (grid.Columns[1], grid.Columns[2]);
        DataGridColumnHeader Header(DataGridColumn c) => grid.GetVisualDescendants().OfType<DataGridColumnHeader>().First(h => ReferenceEquals(h.Content, c.Header));
        async Task DoubleClick(DataGridColumn c, double x)
        {
            var at = Header(c).TranslatePoint(new Point(x, 12), window)!.Value;
            window.MouseMove(at);
            for (var i = 0; i < 2; i++) { window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left); }
            await Settle();
        }
        var before = email.ActualWidth;
        await DoubleClick(email, Header(email).Bounds.Width - 2);
        Assert.True(email.ActualWidth > before + 200, $"{before} -> {email.ActualWidth}");
        var text = grid.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == wide);
        Assert.False(text.TextLayout.TextLines[0].HasCollapsed);
        // The left edge of a header belongs to the column before it; the middle resizes nothing.
        email.Width = new DataGridLength(100);
        await Settle();
        await DoubleClick(name, 2);
        Assert.True(email.ActualWidth > 400);
        var kept = name.ActualWidth;
        await DoubleClick(name, 40);
        Assert.Equal(kept, name.ActualWidth);

        string[] Numbers() => window.GetVisualDescendants().OfType<DataGrid>().First(g => g.IsEffectivelyVisible).GetVisualDescendants().OfType<DataGridRow>()
            .Where(r => r.IsVisible).OrderBy(r => r.Index).Select(r => ((TextBlock)r.Header!).Text!).ToArray();
        await w.Main.OpenTableAsync(w.Connection, w.Table("readings"));
        await Settle();
        Assert.Equal(["1", "2", "3"], Numbers()[..3]);
        var tab = (TableTabVm)w.Main.SelectedTab!;
        tab.AddRowCommand.Execute(null);
        await Settle();
        Assert.Equal(["1", "2", "3"], Numbers()[..3]);
        tab.DiscardCommand.Execute(null);
        await tab.NextCommand.ExecuteAsync(null);
        await Settle();
        Assert.Equal("101", Numbers()[0]);
        await RenderTests.Capture(window, "12-numbers");
        window.Hide();
    }

    private sealed class GridHost : IGridHost
    {
        public Shortcuts Shortcuts { get; } = new();
        public IReadOnlyList<RowVm> SelectedRows { get; set; } = [];
        public CellVm? CurrentCell { get; set; }
        public IDialogs Dialogs { get; } = new ScriptedDialogs();
    }

    [AvaloniaFact]
    public async Task Right_click_beside_the_last_column_offers_row_actions_only()
    {
        GridColumn[] columns = [new("id", CqlType.Parse("int"), ColumnKind.PartitionKey), new("name", CqlType.Parse("text"), ColumnKind.Regular)];
        RowVm[] rows = [new(columns, [1, "Ada"]), new(columns, [2, "Grace"])];
        var host = new GridHost();
        var window = new Window { Width = 1000, Height = 400, Content = new ResultGrid { DataContext = host, Columns = columns, Rows = rows } };
        var labels = new List<string>();
        using var _ = Control.LoadedEvent.AddClassHandler<MenuItem>((item, _) => labels.Add((string)item.Header!));
        window.Show();
        await Settle();
        var second = window.GetVisualDescendants().OfType<DataGridRow>().Single(r => r.DataContext == rows[1]);
        async Task RightClick(double x)
        {
            labels.Clear();
            var at = second.TranslatePoint(new Point(x, second.Bounds.Height / 2), window)!.Value;
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            await Settle();
        }

        await RightClick(second.Bounds.Width - 20);
        Assert.Equal(rows[1], Assert.Single(host.SelectedRows));
        Assert.Equal(["Copy selected rows"], labels);
        await Press(window, PhysicalKey.Escape);

        await RightClick(80);
        Assert.Equal(rows[1].Cells[0], host.CurrentCell);
        Assert.Equal(["View value", "Copy value", "Copy selected rows"], labels);
        window.Hide();
    }
}
