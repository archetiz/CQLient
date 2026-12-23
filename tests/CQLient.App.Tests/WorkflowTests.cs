using Avalonia.Headless.XUnit;
using CQLient.App.ViewModels;
using CQLient.Core.Charts;
using CQLient.Core.Cql;
using CQLient.Core.Export;
using CQLient.Core.Schema;

namespace CQLient.App.Tests;

public class WorkflowTests
{
    [Fact]
    public void Font_languages_resolve_without_exceptions_and_formats_stay_neutral()
    {
        Assert.NotNull(new System.Globalization.CultureInfo(1033)); // what Avalonia does for each font
        Assert.Equal("1,234.5", 1234.5.ToString("N1", new System.Globalization.CultureInfo("de-DE")));
    }

    [Fact]
    public void Cell_tracks_null_edit_and_problem()
    {
        var row = new RowVm([new("id", CqlType.Of("int"), ColumnKind.PartitionKey), new("n", CqlType.Of("int"), ColumnKind.Regular)], [1, null]);
        var cell = row.Cells[1];
        cell.Text = "";
        Assert.True(cell.IsNull && !cell.IsModified);
        cell.Text = "x";
        Assert.NotNull(cell.Problem);
        cell.Text = "5";
        Assert.Null(cell.Problem);
        Assert.Equal(RowState.Modified, row.State);
        cell.SetNull();
        Assert.Equal(RowState.Unchanged, row.State);
    }

    [Fact]
    public void Typing_a_counter_value_becomes_an_increment()
    {
        var table = new TableInfo("k", "c", [new("id", CqlType.Of("int"), ColumnKind.PartitionKey), new("n", CqlType.Of("counter"), ColumnKind.Regular)]);
        var row = new RowVm(table.Columns.Select(c => new GridColumn(c.Name, c.Type, c.Kind)).ToArray(), [1, 10L]);
        row.Cells[1].Text = "7";
        Assert.Equal("UPDATE k.c SET n = n - 3 WHERE id = 1;", row.ToStatements(table, false).Single());
    }

    [AvaloniaFact]
    public async Task Rows_can_be_added_edited_and_deleted()
    {
        await using var w = await Workspace.LiveAsync();
        await w.Main.OpenTableAsync(w.Connection, w.Table("people"));
        var tab = (TableTabVm)w.Main.SelectedTab!;
        tab.AddRowCommand.Execute(null);
        (tab.Rows[0].Cells[0].Text, tab.Rows[0].Cells[2].Text) = ("1", "O'Brien");
        Assert.NotNull(tab.UnsavedWork);
        await tab.ReviewAsync();
        Assert.Null(tab.Error);
        Assert.Contains("'O''Brien'", ((ReviewVm)w.Dialogs.Shown.Last()).Text);
        Assert.Equal(("O'Brien", 0), (tab.Rows.Single().Cells[2].Text, tab.PendingCount));

        tab.Rows[0].Cells[1].Text = "a@example.org";
        tab.Rows[0].Cells[2].SetNull();
        tab.UseConditions = true;
        await tab.ReviewAsync();
        Assert.True(tab.Rows[0].Cells[2].IsNull);

        // The row disappears behind our back: a conditional edit must report that, not recreate it.
        await w.Run($"DELETE FROM {w.Keyspace}.people WHERE id = 1");
        tab.Rows[0].Cells[2].Text = "ghost";
        await tab.ReviewAsync();
        Assert.Contains("did not meet", w.Dialogs.Shown.Last().Error);
        Assert.Equal(1, tab.PendingCount);
        Assert.Empty((await w.Run($"SELECT * FROM {w.Keyspace}.people")).Rows);

        tab.DiscardCommand.Execute(null);
        await w.Run($"INSERT INTO {w.Keyspace}.people (id) VALUES (2)");
        await tab.RefreshAsync();
        tab.SelectedRows = [tab.Rows[0]];
        tab.DeleteRowsCommand.Execute(null);
        await tab.ReviewAsync();
        Assert.Empty((await w.Run($"SELECT * FROM {w.Keyspace}.people")).Rows);
    }

    [AvaloniaFact]
    public async Task Paging_filters_and_export_work_together()
    {
        await using var w = await Workspace.LiveAsync();
        await w.Main.OpenTableAsync(w.Connection, w.Table("readings"));
        var tab = (TableTabVm)w.Main.SelectedTab!;
        Assert.Equal(100, tab.Rows.Count);
        await tab.NextCommand.ExecuteAsync(null);
        Assert.Equal((20, false, true), (tab.Rows.Count, tab.HasNext, tab.HasPrevious));
        await tab.PreviousCommand.ExecuteAsync(null);
        Assert.Equal((100, false), (tab.Rows.Count, tab.HasPrevious));

        tab.AddFilterCommand.Execute(null);
        (tab.Filters[0].Column, tab.Filters[0].Value) = (tab.Table.Column("station")!, "Harbour");
        await tab.ApplyFiltersAsync();
        Assert.Equal(40, tab.Rows.Count);
        Assert.Empty(w.Dialogs.Shown); // a key lookup needs no scan warning

        tab.Filters[0].Column = tab.Table.Column("humidity")!;
        await tab.ApplyFiltersAsync();
        Assert.Contains("Expected a whole number", tab.Error);
        (tab.Filters[0].Operator, tab.Filters[0].Value) = (">", "80");
        await tab.ApplyFiltersAsync();
        Assert.Contains("ALLOW FILTERING", ((ConfirmVm)w.Dialogs.Shown.Single()).Detail);
        var matching = tab.Rows.Count;
        Assert.Equal(35, matching);

        w.Dialogs.SavePath = Path.Combine(w.Folder, "out.csv");
        await tab.ExportCommand.ExecuteAsync(null);
        Assert.Equal(matching + 1, File.ReadAllLines(w.Dialogs.SavePath).Length);
        await tab.CountRowsCommand.ExecuteAsync(null);
        Assert.Equal($"{matching} rows", tab.Count);
    }

    [AvaloniaFact]
    public async Task Queries_run_with_history_errors_and_tab_local_keyspace()
    {
        await using var w = await Workspace.LiveAsync();
        var tab = w.Main.OpenQuery(w.Connection, null, $"USE {w.Keyspace};\nSELECT * FROM people;\nSELECT station, avg(temperature) AS mean FROM readings GROUP BY station;\nSELEC nope;\nSELECT * FROM people;");
        await tab.RunAllAsync();
        Assert.Equal(w.Keyspace, tab.Keyspace);
        Assert.Equal(2, tab.Results.Count);
        Assert.Equal(2, tab.Panel);
        Assert.Single(tab.Messages, m => m.IsError);
        Assert.Equal(4, w.Main.History.Count); // the statement after the error never ran
        Assert.Null(w.Main.OpenQuery(w.Connection, null, "").Keyspace);

        tab.Tracing = true;
        tab.Caret = tab.Document.Text.IndexOf("avg", StringComparison.Ordinal);
        await tab.RunAsync();
        Assert.Equal(3, tab.Results.Single().Rows.Count);
        Assert.NotEmpty(tab.Trace!.Events);

        tab.Document.Text = "ALTER ROLE x WITH PASSWORD = 'secret'";
        await tab.RunAllAsync();
        Assert.DoesNotContain(w.Main.History, h => h.Cql.Contains("secret"));

        w.Dialogs.Answer = _ => false;
        tab.Document.Text = "DROP TABLE people";
        await tab.RunAllAsync();
        Assert.NotNull((await w.Connection.Session!.ReadSchemaAsync()).Table(w.Keyspace, "people"));
    }

    [AvaloniaFact]
    public async Task Schema_can_be_created_altered_and_dropped()
    {
        await using var w = await Workspace.LiveAsync();
        var ks = w.Connection.Schema.Keyspace(w.Keyspace)!;
        var create = new TableDialogVm(w.Connection, ks);
        Assert.Contains("table name", create.Hint);
        (create.Name, create.Columns[1].Name, create.Columns[1].Type) = ("made", "labels", "map<text, int>");
        Assert.Contains("labels map<text, int>", create.Preview);
        Assert.True(await w.Dialogs.ShowAsync(create));
        Assert.True(await w.Dialogs.ShowAsync(new AddColumnVm(w.Connection, w.Table("made")) { Name = "extra", Type = "int" }));
        Assert.True(await w.Dialogs.ShowAsync(new IndexDialogVm(w.Connection, w.Table("made")) { Column = w.Table("made").Column("labels")!, Target = "KEYS", Name = "by_label" }));
        Assert.Equal("by_label", w.Table("made").Indexes.Single().Name);
        Assert.NotNull(w.Table("made").Column("extra"));

        // A rejected statement keeps the form open with the server's message.
        var clash = new TableDialogVm(w.Connection, ks) { Name = "people" };
        clash.Columns[1].Name = "x";
        Assert.False(await w.Dialogs.ShowAsync(clash));
        Assert.Contains("exist", clash.Error);

        var made = w.Table("made");
        NodeAction Drop() => w.Main.ActionsFor(new NodeVm(NodeKind.Table, "made", w.Connection) { Keyspace = ks, Table = made }).Single(a => a.Label.StartsWith("Drop"));
        await Drop().Run(); // the name was not typed
        Assert.NotNull(w.Table("made"));
        w.Dialogs.Answer = d => { if (d is ConfirmVm c) c.Typed = "made"; return true; };
        await Drop().Run();
        Assert.Null(w.Connection.Schema.Table(w.Keyspace, "made"));
    }

    [AvaloniaFact]
    public async Task Views_can_be_created_from_a_table()
    {
        await using var w = await Workspace.LiveAsync();
        NodeAction New(TableInfo t) => w.Main.ActionsFor(new NodeVm(t.IsView ? NodeKind.View : NodeKind.Table, t.Name, w.Connection) { Keyspace = w.Connection.Schema.Keyspace(t.Keyspace), Table = t })
            .Single(a => a.Label == "New materialized view…");
        w.Dialogs.Answer = d =>
        {
            var view = Assert.IsType<ViewDialogVm>(d);
            ViewColumnDraft Column(string name) => view.Columns.Single(c => c.Column.Name == name);
            Assert.Contains("view name", view.Hint);
            Assert.False(Column("station").CanExclude);
            Assert.Equal([ColumnRole.Regular], Column("tags").Roles);
            view.Name = "by_humidity";
            Column("station").Role = ColumnRole.ClusteringAsc;
            Assert.Contains("partition key", view.Hint);
            Column("humidity").Role = ColumnRole.PartitionKey;
            Column("note").IsIncluded = false;
            view.MoveUpCommand.Execute(Column("at")); // sorted by time before station
            return true;
        };
        await New(w.Table("readings")).Run();
        Assert.Null(w.Dialogs.Shown.Single().Error);
        var made = w.Table("by_humidity");
        Assert.Equal("readings", made.BaseTable);
        Assert.Equal([("humidity", false), ("at", true), ("station", false)], made.KeyColumns.Select(c => (c.Name, c.Descending)));
        Assert.Null(made.Column("note"));
        Assert.NotNull(made.Column("tags"));

        Assert.False(New(made).IsEnabled);
        Assert.False(New(w.Connection.Schema.Table("system", "local")!).IsEnabled);
    }

    [AvaloniaFact]
    public async Task System_tables_are_read_only_and_tree_filter_finds_tables()
    {
        await using var w = await Workspace.LiveAsync();
        await w.Main.OpenTableAsync(w.Connection, w.Connection.Schema.Table("system", "local")!);
        var tab = (TableTabVm)w.Main.SelectedTab!;
        Assert.Null(tab.Error);
        tab.AddRowCommand.Execute(null);
        Assert.Equal(0, tab.PendingCount);
        w.Main.Filter = "readi";
        var keyspace = Assert.Single(w.Main.Tree.Single().Children, k => k.Title == w.Keyspace);
        Assert.Equal("readings", keyspace.Children.Single().Children.Single().Title);
    }
}
