using Avalonia.Headless.XUnit;
using CQLient.App.ViewModels;
using CQLient.Core.Charts;
using CQLient.Core.Cql;
using CQLient.Core.Data;
using CQLient.Core.Export;
using CQLient.Core.Schema;
using CQLient.Core.Session;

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
        await using var w = await Workspace.ConnectedAsync();
        await w.Main.OpenTableAsync(w.Connection, w.Table("people"));
        var tab = (TableTabVm)w.Main.SelectedTab!;
        tab.AddRowCommand.Execute(null);
        (tab.Rows[0].Cells[0].Text, tab.Rows[0].Cells[2].Text) = ("1", "O'Brien");
        Assert.NotNull(tab.UnsavedWork);
        w.Server.Reply("INSERT", () => w.Server.Rows["people"] = [[1, null, "O'Brien"]]);
        await tab.ReviewAsync();
        Assert.Null(tab.Error);
        Assert.Contains("'O''Brien'", ((ReviewVm)w.Dialogs.Shown.Last()).Text);
        Assert.Equal(("O'Brien", 0), (tab.Rows.Single().Cells[2].Text, tab.PendingCount));

        Assert.Contains("INSERT INTO demo.people (id, name) VALUES (1, 'O''Brien');", w.Server.Executed);

        tab.Rows[0].Cells[1].Text = "a@example.org";
        tab.Rows[0].Cells[2].SetNull();
        tab.UseConditions = true;
        w.Server.ReplyApplied(" IF EXISTS", true);
        await tab.ReviewAsync();
        Assert.Contains("UPDATE demo.people SET email = 'a@example.org', name = null WHERE id = 1 IF EXISTS;", w.Server.Executed);
        Assert.Equal(0, tab.PendingCount);

        // The row disappears behind our back: that must be reported, and the edit kept.
        w.Server.ReplyApplied(" IF EXISTS", false);
        tab.Rows[0].Cells[2].Text = "ghost";
        await tab.ReviewAsync();
        Assert.Contains("did not meet", w.Dialogs.Shown.Last().Error);
        Assert.Equal(1, tab.PendingCount);

        tab.DiscardCommand.Execute(null);
        tab.UseConditions = false;
        tab.SelectedRows = [tab.Rows[0]];
        tab.DeleteRowsCommand.Execute(null);
        w.Server.Reply("DELETE FROM demo.people WHERE id = 1;", () => w.Server.Rows["people"] = []);
        await tab.ReviewAsync();
        Assert.Empty(tab.Rows);
        Assert.Equal(0, tab.PendingCount);
    }

    [AvaloniaFact]
    public async Task A_ttl_applies_to_the_pending_changes_only()
    {
        await using var w = await Workspace.ConnectedAsync();
        w.Server.Rows["people"] = [[1, null, "Ann"], [2, null, "Bob"]];
        await w.Main.OpenTableAsync(w.Connection, w.Table("people"));
        var tab = (TableTabVm)w.Main.SelectedTab!;
        Assert.True(tab.CanExpire);
        string Reviewed() => ((ReviewVm)w.Dialogs.Shown.Last()).Text;

        tab.Rows[0].Cells[2].Text = "Anna";
        tab.SelectedRows = [tab.Rows[1]];
        tab.DeleteRowsCommand.Execute(null);
        foreach (var bad in new[] { 0.5m, -1m, 630_720_001m })
        {
            tab.Ttl = bad;
            await tab.ReviewAsync();
            Assert.Contains("TTL must be", tab.Error);
        }
        Assert.Empty(w.Dialogs.Shown);

        // Cancelling the review keeps the TTL; applying the changes clears it.
        tab.Ttl = 60;
        w.Dialogs.Answer = _ => false;
        await tab.ReviewAsync();
        Assert.Equal(60, tab.Ttl);
        w.Dialogs.Answer = _ => true;
        await tab.ReviewAsync();
        Assert.Equal("UPDATE demo.people USING TTL 60 SET name = 'Anna' WHERE id = 1;\nDELETE FROM demo.people WHERE id = 2;", Reviewed());
        Assert.Null(tab.Ttl);

        tab.Rows[0].Cells[2].Text = "Eve";
        tab.Ttl = 60;
        tab.DiscardCommand.Execute(null);
        Assert.Null(tab.Ttl);
        tab.Rows[0].Cells[2].Text = "Eve";
        await tab.ReviewAsync();
        Assert.DoesNotContain("TTL", Reviewed());

        TableInfo hits = new(w.Keyspace, "hits", [new("id", CqlType.Of("int"), ColumnKind.PartitionKey), new("n", CqlType.Of("counter"), ColumnKind.Regular)]);
        await w.Main.OpenTableAsync(w.Connection, hits);
        Assert.False(((TableTabVm)w.Main.SelectedTab!).CanExpire);
    }

    [AvaloniaFact]
    public async Task Changes_can_be_applied_as_one_batch()
    {
        await using var w = await Workspace.ConnectedAsync();
        w.Server.Rows["people"] = [[1, null, "Ann"], [2, null, "Bob"], [3, null, "Cat"]];
        await w.Main.OpenTableAsync(w.Connection, w.Table("people"));
        var tab = (TableTabVm)w.Main.SelectedTab!;
        ReviewVm Review() => (ReviewVm)w.Dialogs.Shown.Last();
        int Writes() => w.Server.Executed.Count(c => !c.StartsWith("SELECT"));
        Assert.True(tab.CanBatch);
        tab.UseBatch = true;

        // One statement needs no batch.
        tab.Rows[0].Cells[2].Text = "Anna";
        await tab.ReviewAsync();
        Assert.Equal("UPDATE demo.people SET name = 'Anna' WHERE id = 1;", Review().Text);
        Assert.True(tab.UseBatch);

        void Edit()
        {
            tab.Rows[0].Cells[2].Text = "Eve";
            tab.SelectedRows = [tab.Rows[1]];
            tab.DeleteRowsCommand.Execute(null);
        }
        Edit();
        tab.Ttl = 60;
        const string batch = "BEGIN BATCH\nUPDATE demo.people USING TTL 60 SET name = 'Eve' WHERE id = 1;\nDELETE FROM demo.people WHERE id = 2;\nAPPLY BATCH;";

        // A failure leaves every change pending.
        var writes = Writes();
        w.Server.Reply("BEGIN BATCH", () => throw new InvalidOperationException("Batch too large"));
        await tab.ReviewAsync();
        Assert.Equal(("Batch too large", 2, 1), (Review().Error, tab.PendingCount, Writes() - writes));
        w.Server.Reply("BEGIN BATCH", () => throw new InvalidOperationException("write_timeout_exception"));
        await tab.ReviewAsync();
        Assert.Contains("may still be applied", Review().Error);
        w.Server.ReplyApplied("BEGIN BATCH", false);
        await tab.ReviewAsync();
        Assert.Contains("Nothing was written", Review().Error);
        Assert.Equal(2, tab.PendingCount);

        w.Server.Reply("BEGIN BATCH", () => { });
        writes = Writes();
        await tab.ReviewAsync();
        Assert.Equal((batch, 0, 1, null), (Review().Text, tab.PendingCount, Writes() - writes, tab.Error));
        Assert.Contains(batch, w.Server.Executed);
        Assert.Contains("all of them or none", Review().Explanation);

        // Refusals come before anything is shown or sent.
        var shown = w.Dialogs.Shown.Count;
        Edit();
        tab.UseConditions = true;
        await tab.ReviewAsync();
        Assert.Contains("same partition key", tab.Error);
        tab.UseConditions = false;
        tab.AddRowCommand.Execute(null);
        tab.Rows.Single(r => r.IsNew).Cells[0].Text = "2"; // the row being deleted
        await tab.ReviewAsync();
        Assert.Contains("same row (id = 2)", tab.Error);
        Assert.Equal(shown, w.Dialogs.Shown.Count);
        tab.UseBatch = false;
        await tab.ReviewAsync();
        Assert.Equal((null, 0), (tab.Error, tab.PendingCount));
    }

    [AvaloniaFact]
    public async Task A_failed_check_of_a_static_column_is_explained()
    {
        await using var w = await Workspace.ConnectedAsync();
        TableInfo rooms = new(w.Keyspace, "rooms", [new("house", CqlType.Of("int"), ColumnKind.PartitionKey), new("room", CqlType.Of("int"), ColumnKind.Clustering),
            new("owner", CqlType.Of("text"), ColumnKind.Static), new("note", CqlType.Of("text"), ColumnKind.Regular)]);
        w.Server.Add(rooms);
        w.Server.Rows["rooms"] = [[1, 1, null, "a"], [1, 2, null, "b"]];
        await w.Connection.ReloadSchemaAsync();
        await w.Main.OpenTableAsync(w.Connection, rooms);
        var tab = (TableTabVm)w.Main.SelectedTab!;
        tab.UseConditions = true;
        w.Server.ReplyApplied("IF EXISTS", false);
        string? Problem() => w.Dialogs.Shown.Last().Error;

        tab.Rows[0].Cells[2].Text = "Ann";
        await tab.ReviewAsync();
        Assert.Contains("no static value yet", Problem());
        tab.UseBatch = true;
        tab.Rows[1].Cells[3].Text = "c";
        await tab.ReviewAsync();
        Assert.Contains("no static value yet", Problem());

        // With a regular column in the same row, the check is about the row and needs no such hint.
        tab.Rows[1].Revert();
        tab.Rows[0].Cells[3].Text = "c";
        await tab.ReviewAsync();
        Assert.Equal("UPDATE demo.rooms SET owner = 'Ann', note = 'c' WHERE house = 1 AND room = 1 IF EXISTS;", w.Server.Executed.Last());
        Assert.Contains("did not meet", Problem());
        Assert.DoesNotContain("static", Problem());
    }

    [AvaloniaFact]
    public async Task Vectors_can_be_indexed_and_searched()
    {
        await using var w = await Workspace.ConnectedAsync();
        TableInfo docs = new(w.Keyspace, "docs", [new("id", CqlType.Of("int"), ColumnKind.PartitionKey), new("e", CqlType.Parse("vector<float, 2>"), ColumnKind.Regular),
            new("lang", CqlType.Of("text"), ColumnKind.Regular)]);
        w.Server.Server = new("Cassandra", "5.0.9", "test", ["dc1"]);
        w.Server.Add(docs);
        w.Server.Rows["docs"] = Enumerable.Range(0, 30).Select(i => new object?[] { i, new CqlSequence([1f, 2f]), "en" }).ToArray();
        await w.Connection.ReloadSchemaAsync();

        var index = new IndexDialogVm(w.Connection, docs);
        Assert.Equal(["e", "lang"], index.Columns.Select(c => c.Name)); // the key needs no index
        Assert.Equal((false, true, false, false), (index.HasTypes, index.HasSimilarity, index.HasTextOptions, index.IsVectorSearch));
        index.Similarity = "EUCLIDEAN";
        Assert.Equal("CREATE INDEX ON demo.docs (e)\n    USING 'sai'\n    WITH OPTIONS = {'similarity_function': 'EUCLIDEAN'};", index.Preview);
        index.Column = docs.Columns[2];
        Assert.Equal((true, false, IndexType.Sai), (index.HasTypes, index.HasSimilarity, index.Type));
        (index.IsCaseSensitive, index.FoldToAscii) = (false, true);
        Assert.EndsWith("(lang)\n    USING 'sai'\n    WITH OPTIONS = {'case_sensitive': 'false', 'ascii': 'true'};", index.Preview);
        index.Type = IndexType.Standard;
        Assert.Equal("CREATE INDEX ON demo.docs (lang);", index.Preview);

        await w.Main.OpenTableAsync(w.Connection, docs);
        var tab = (TableTabVm)w.Main.SelectedTab!;
        tab.AddFilterCommand.Execute(null);
        var filter = tab.Filters[0];
        Assert.DoesNotContain(Filter.Nearest, filter.Operators);
        filter.Column = docs.Columns[1];
        Assert.Equal(Filter.Nearest, filter.Operator);
        filter.Value = "[1, 2]";
        await tab.ApplyFiltersAsync();
        Assert.Contains("needs a vector index", tab.Error);

        IndexInfo Sai(string column) => new(w.Keyspace, "docs", column + "_i", column, "CUSTOM")
            { Options = new Dictionary<string, string> { ["class_name"] = "sai", ["target"] = column, ["similarity_function"] = "COSINE" } };
        w.Server.Replace(docs with { Indexes = [Sai("e")] });
        await w.Connection.ReloadSchemaAsync();
        await tab.ApplyFiltersAsync();
        Assert.Equal((null, 10m, 10, false), (tab.Error, tab.Limit, tab.Rows.Count, tab.HasNext));
        Assert.Equal("SELECT * FROM demo.docs ORDER BY e ANN OF [1, 2] LIMIT 10;", tab.Document.Text);
        tab.Limit = 1001;
        await tab.ApplyFiltersAsync();
        Assert.Contains("at most", tab.Error);
        tab.Limit = 5;
        tab.AddFilterCommand.Execute(null);
        (tab.Filters[1].Column, tab.Filters[1].Value) = (docs.Columns[2], "en");
        await tab.ApplyFiltersAsync();
        Assert.Contains("SAI index", tab.Error);
        Assert.Empty(w.Dialogs.Shown); // scanning is not offered, as it would not work
        filter.Column = docs.Columns[0];
        Assert.Equal("=", filter.Operator);

        // ScyllaDB filters by key inside the index, which needs ALLOW FILTERING but no warning, and not by other columns.
        w.Server.Replace(docs with { Indexes = [Sai("e") with { Options = new Dictionary<string, string> { ["class_name"] = "vector_index" } }] });
        await w.Connection.ReloadSchemaAsync();
        (filter.Column, filter.Value) = (docs.Columns[1], "[1, 2]");
        await tab.ApplyFiltersAsync();
        Assert.Contains("columns that the vector index includes", tab.Error);
        w.Server.Reply("WHERE id = 3", [w.Server.Rows["docs"][3]]);
        (tab.Filters[1].Column, tab.Filters[1].Value) = (docs.Columns[0], "3");
        await tab.ApplyFiltersAsync();
        Assert.Null(tab.Error);
        Assert.Equal("SELECT * FROM demo.docs WHERE id = 3 ORDER BY e ANN OF [1, 2] LIMIT 5 ALLOW FILTERING;", tab.Document.Text);
        Assert.Empty(w.Dialogs.Shown);
        w.Server.Replace(docs with { Indexes = [Sai("e")] });
        await w.Connection.ReloadSchemaAsync();

        await w.Main.OpenIndexAsync(w.Connection, w.Keyspace, "e_i");
        Assert.Equal([new("Target", "e"), new("Kind", "custom"), new("Class", "sai"), new("similarity_function", "COSINE")], ((IndexTabVm)w.Main.SelectedTab!).Details);
    }

    [AvaloniaFact]
    public async Task Paging_filters_and_export_work_together()
    {
        await using var w = await Workspace.ConnectedAsync();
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
        w.Server.Reply("WHERE humidity > 80 ALLOW FILTERING", Workspace.Readings().Where(r => (int)r[2]! > 80).ToArray());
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
        await using var w = await Workspace.ConnectedAsync();
        w.Server.Reply("GROUP BY station", [["Harbour", 14.4], ["Hilltop", 16.4], ["Riverside", 18.4]], new("station", CqlType.Of("text")), new("mean", CqlType.Of("double")));
        w.Server.Reply("SELEC nope", () => throw new InvalidOperationException("line 1:0 no viable alternative"));
        var tab = w.Main.OpenQuery(w.Connection, null, $"USE {w.Keyspace};\nSELECT * FROM people;\nSELECT station, avg(temperature) AS mean FROM readings GROUP BY station;\nSELEC nope;\nSELECT * FROM people;");
        await tab.RunAllAsync();
        Assert.Equal(w.Keyspace, tab.Keyspace);
        Assert.All(w.Server.Requests, r => Assert.Equal(w.Keyspace, r.Keyspace)); // USE itself is not sent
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
        Assert.DoesNotContain(w.Server.Executed, c => c.StartsWith("DROP"));
    }

    [AvaloniaFact]
    public async Task Schema_can_be_created_altered_and_dropped()
    {
        await using var w = await Workspace.ConnectedAsync();
        var ks = w.Connection.Schema.Keyspace(w.Keyspace)!;
        var create = new TableDialogVm(w.Connection, ks);
        Assert.Contains("table name", create.Hint);
        (create.Name, create.Columns[1].Name, create.Columns[1].Type) = ("made", "labels", "map<text, int>");
        Assert.Contains("labels map<text, int>", create.Preview);
        TableInfo made = new(w.Keyspace, "made", [new("id", CqlType.Of("uuid"), ColumnKind.PartitionKey), new("labels", CqlType.Parse("map<text, int>"), ColumnKind.Regular)]);
        w.Server.Reply("CREATE TABLE demo.made", () => w.Server.Add(made));
        Assert.True(await w.Dialogs.ShowAsync(create));
        Assert.Equal(create.Preview, w.Server.Executed.Last());
        Assert.True(await w.Dialogs.ShowAsync(new AddColumnVm(w.Connection, w.Table("made")) { Name = "extra", Type = "int" }));
        Assert.True(await w.Dialogs.ShowAsync(new IndexDialogVm(w.Connection, w.Table("made")) { Column = w.Table("made").Column("labels")!, Target = "KEYS", Name = "by_label" }));
        Assert.Equal(["ALTER TABLE demo.made ADD extra int;", "CREATE INDEX by_label ON demo.made (KEYS(labels));"], w.Server.Executed.TakeLast(2));

        // A rejected statement keeps the form open with the server's message.
        w.Server.Reply("CREATE TABLE demo.people", () => throw new InvalidOperationException("Table people already exists"));
        var clash = new TableDialogVm(w.Connection, ks) { Name = "people" };
        clash.Columns[1].Name = "x";
        Assert.False(await w.Dialogs.ShowAsync(clash));
        Assert.Contains("exist", clash.Error);

        w.Server.Reply("DROP TABLE demo.made;", () => w.Server.Change(k => k with { Tables = k.Tables.Where(t => t.Name != "made").ToArray() }));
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
        await using var w = await Workspace.ConnectedAsync();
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
        TableInfo made = new(w.Keyspace, "by_humidity", w.Table("readings").Columns) { BaseTable = "readings" };
        w.Server.Reply("CREATE MATERIALIZED VIEW", () => w.Server.Change(k => k with { Views = [made] }));
        await New(w.Table("readings")).Run();
        Assert.Null(w.Dialogs.Shown.Single().Error);
        var cql = w.Server.Executed.Last();
        Assert.Contains("PRIMARY KEY (humidity, at, station)", cql);
        Assert.Contains("CLUSTERING ORDER BY (at DESC, station ASC)", cql);
        Assert.Contains("tags", cql);
        Assert.DoesNotContain("note", cql);

        Assert.False(New(w.Table("by_humidity")).IsEnabled);
        Assert.False(New(w.Connection.Schema.Table("system", "local")!).IsEnabled);
    }

    [AvaloniaFact]
    public async Task Types_and_view_options_can_be_altered()
    {
        await using var w = await Workspace.ConnectedAsync();
        TypeInfo place = new(w.Keyspace, "place", [("street", CqlType.Of("text"))]);
        TableInfo view = new(w.Keyspace, "by_note", w.Table("readings").Columns) { BaseTable = "readings", Comment = "old" };
        w.Server.Change(k => k with { Types = [.. k.Types, place], Views = [view] });
        await w.Connection.ReloadSchemaAsync();
        IReadOnlyList<NodeAction> Actions(NodeKind kind, string name, string keyspace, TableInfo? table = null) =>
            w.Main.ActionsFor(new NodeVm(kind, name, w.Connection) { Keyspace = w.Connection.Schema.Keyspace(keyspace), Table = table });

        await w.Main.OpenTypeAsync(w.Connection, w.Keyspace, "place");
        var tab = Assert.IsType<TypeTabVm>(w.Main.SelectedTab);
        Assert.True(tab.CanEditFields);
        w.Dialogs.Answer = d =>
        {
            var add = Assert.IsType<AddFieldVm>(d);
            Assert.Contains("field name", add.Hint);
            Assert.DoesNotContain("frozen<place>", add.Types);
            (add.Name, add.FieldType) = ("zip", "int");
            return true;
        };
        w.Server.Reply("ALTER TYPE demo.place ADD zip int;", () => w.Server.Change(k => k with { Types = [place with { Fields = [.. place.Fields, ("zip", CqlType.Of("int"))] }] }));
        await tab.AddFieldCommand.ExecuteAsync(null);
        Assert.Equal(["street", "zip"], tab.Details.Select(f => f.Name)); // the open tab follows
        w.Dialogs.Answer = d => { Assert.IsType<RenameFieldVm>(d).Name = "code"; return true; };
        await tab.RenameFieldCommand.ExecuteAsync(tab.Details[1]);
        Assert.Equal("ALTER TYPE demo.place RENAME zip TO code;", w.Server.Executed.Last());
        Assert.True(Actions(NodeKind.Type, "place", w.Keyspace).Single(a => a.Label == "Add field…").IsEnabled);

        await w.Main.OpenTableAsync(w.Connection, view);
        var viewTab = Assert.IsType<TableTabVm>(w.Main.SelectedTab);
        Assert.Equal((false, true, "View options…"), (viewTab.CanAlter, viewTab.CanEditOptions, viewTab.OptionsLabel));
        w.Dialogs.Answer = d =>
        {
            var options = Assert.IsType<TableOptionsVm>(d);
            Assert.Equal(("old", false), (options.Comment, options.HasTtl));
            options.Comment = "new";
            return true;
        };
        await Actions(NodeKind.View, "by_note", w.Keyspace, view).Single(a => a.Label == "View options…").Run();
        Assert.Equal("ALTER MATERIALIZED VIEW demo.by_note WITH comment = 'new';", w.Server.Executed.Last());
        Assert.False(Actions(NodeKind.Table, "local", "system", w.Connection.Schema.Table("system", "local")).Single(a => a.Label == "Table options…").IsEnabled);
    }

    [AvaloniaFact]
    public async Task Storage_options_send_only_changes_and_keep_what_is_not_shown()
    {
        await using var w = await Workspace.ConnectedAsync();
        var create = new TableDialogVm(w.Connection, w.Connection.Schema.Keyspace(w.Keyspace)!) { Name = "made" };
        create.Columns[1].Name = "x";
        Assert.DoesNotContain("WITH", create.Preview);
        create.Storage.Compaction = "TimeWindowCompactionStrategy";
        Assert.Contains("WITH compaction = {'class': 'TimeWindowCompactionStrategy'};", create.Preview);
        create.Storage.Settings.Single(s => s.Key == "compaction_window_unit").Value = "HOURS";
        create.Storage.Compression = StorageVm.None;
        Assert.Contains("WITH compaction = {'class': 'TimeWindowCompactionStrategy', 'compaction_window_unit': 'HOURS'}\n    AND compression = {'sstable_compression': ''};", create.Preview);

        var table = w.Table("readings") with
        {
            Options = new(new Dictionary<string, string> { ["class"] = "org.apache.LeveledCompactionStrategy", ["tombstone_threshold"] = "0.3" },
                new Dictionary<string, string> { ["class"] = "org.apache.ZstdCompressor", ["compression_level"] = "5" },
                new Dictionary<string, string> { ["keys"] = "ALL", ["rows_per_partition"] = "NONE" }, 864000, 0.01)
        };
        var options = new TableOptionsVm(w.Connection, table);
        var storage = options.Storage;
        Assert.Contains("Nothing", options.Hint);
        void Expect(string clause) => Assert.Equal($"ALTER TABLE demo.readings WITH {clause};", options.Preview);

        storage.Settings.Single().Value = "200";
        Expect("compaction = {'class': 'org.apache.LeveledCompactionStrategy', 'tombstone_threshold': '0.3', 'sstable_size_in_mb': '200'}");
        storage.Compaction = "IncrementalCompactionStrategy";
        Expect("compaction = {'class': 'IncrementalCompactionStrategy'}");
        storage.Compaction = "LeveledCompactionStrategy"; // back to what it was
        Assert.Contains("Nothing", options.Hint);
        storage.Chunk = "64";
        Expect("compression = {'class': 'org.apache.ZstdCompressor', 'compression_level': '5', 'chunk_length_in_kb': '64'}");
        storage.Compression = "LZ4Compressor";
        Expect("compression = {'sstable_compression': 'LZ4Compressor'}");
        storage.Compression = "ZstdCompressor";
        (storage.CachedRows, storage.GcGrace) = ("100", "0");
        Expect("caching = {'keys': 'ALL', 'rows_per_partition': '100'}\n    AND gc_grace_seconds = 0");
        foreach (var (rows, grace, bloom) in new[] { ("some", "1", "0.1"), ("ALL", "-1", "0.1"), ("ALL", "1", "0"), ("ALL", "1", "0,1") })
        {
            (storage.CachedRows, storage.GcGrace, storage.BloomFilter) = (rows, grace, bloom);
            Assert.Null(options.Preview);
        }

        var view = new TableOptionsVm(w.Connection, table with { BaseTable = "people" });
        view.Storage.GcGrace = "0";
        Assert.Contains("at least 1", view.Hint);
        view.Storage.GcGrace = "60";
        Assert.Equal("ALTER MATERIALIZED VIEW demo.readings WITH gc_grace_seconds = 60;", view.Preview);

        // Uncompressed data stays so until something else is chosen.
        var plain = new TableOptionsVm(w.Connection, table with { Options = table.Options with { Compression = new Dictionary<string, string>() } });
        Assert.Equal((StorageVm.None, false), (plain.Storage.Compression, plain.Storage.HasChunk));
        Assert.Contains("Nothing", plain.Hint);
    }

    [AvaloniaFact]
    public async Task Functions_and_aggregates_are_explored_started_and_dropped()
    {
        await using var w = await Workspace.ConnectedAsync();
        CqlType whole = CqlType.Of("int"), real = CqlType.Of("double");
        FunctionInfo area = new(w.Keyspace, "area", [("a", whole), ("b", whole)], whole, "lua", "return a * b", false), square = area with { Arguments = [("r", real)], ReturnType = real };
        w.Server.Change(k => k with { Functions = [square, area], Aggregates = [new(w.Keyspace, "product", [whole], "area", whole, null, "1", whole)] });
        await w.Connection.ReloadSchemaAsync();
        NodeVm Folder(string title) => w.Main.Tree[0].Children.Single(k => k.Title == w.Keyspace).Children.Single(f => f.Title == title);
        Assert.Equal(["area(double)", "area(int, int)"], Folder("Functions").Children.Select(n => n.Title));

        await w.Main.ActivateAsync(Folder("Functions").Children[1]);
        var function = Assert.IsType<FunctionTabVm>(w.Main.SelectedTab);
        Assert.Equal([new("a", "int"), new("b", "int"), new("Returns", "int"), new("Language", "lua"), new("If an argument is null", "the result is null")], function.Details);
        Assert.Equal(DdlBuilder.CreateFunction(area), function.Ddl);
        Assert.False(function.CanEditFields);
        await function.Links.Single().Open.ExecuteAsync(null);
        var aggregate = Assert.IsType<AggregateTabVm>(w.Main.SelectedTab);
        Assert.Equal(("area(int, int)", "state function"), (aggregate.Links.Single().Name, aggregate.Links.Single().Detail));
        await w.Main.ActivateAsync(Folder("Functions").Children[0]);
        Assert.Empty(((FunctionTabVm)w.Main.SelectedTab!).Links); // the aggregate uses the other one

        NodeAction Action(NodeVm node, string label) => w.Main.ActionsFor(node).Single(a => a.Label == label);
        await Action(Folder("Aggregates").Children[0], "Show CQL definition").Run();
        Assert.StartsWith("CREATE AGGREGATE demo.product(int)", ((QueryTabVm)w.Main.SelectedTab!).Document.Text);

        // Starting a new one only writes an example; nothing runs yet.
        var before = w.Server.Requests.Count;
        await Action(Folder("Tables"), "New function…").Run();
        Assert.Contains("LANGUAGE lua", ((QueryTabVm)w.Main.SelectedTab!).Document.Text);
        w.Server.Server = new("Cassandra", "5.0.9", "test", ["dc1"]);
        await Action(Folder("Tables"), "New aggregate…").Run();
        Assert.Contains("LANGUAGE java", ((QueryTabVm)w.Main.SelectedTab!).Document.Text);
        Assert.Null(w.Main.SelectedTab.UnsavedWork);
        Assert.Equal(before, w.Server.Requests.Count);

        w.Dialogs.Answer = d => { ((ConfirmVm)d).Typed = "area"; return true; };
        w.Server.Reply("DROP FUNCTION demo.area(int, int);", () => w.Server.Change(k => k with { Functions = [square], Aggregates = [] }));
        await Action(Folder("Functions").Children[1], "Drop function…").Run();
        Assert.Equal(["area(double)"], Folder("Functions").Children.Select(n => n.Title));
        Assert.Contains("no longer exists", function.Error);
        Assert.DoesNotContain(w.Main.Tree[0].Children.Single(k => k.Title == w.Keyspace).Children, f => f.Title == "Aggregates");
        w.Main.Filter = "are";
        Assert.Equal(["area(double)"], Folder("Functions").Children.Select(n => n.Title));
    }

    [AvaloniaFact]
    public async Task Roles_and_permissions_are_managed()
    {
        await using var w = await Workspace.ConnectedAsync();
        w.AddRoles();
        await w.Main.ActionsFor(w.Main.Tree[0]).Single(a => a.Label == "Roles and permissions").Run();
        var tab = Assert.IsType<RolesTabVm>(w.Main.SelectedTab);
        Assert.Equal(["Ann", "admin", "reader"], tab.Roles.Select(r => r.Name));
        Assert.Equal(("Ann", "reader"), (tab.SelectedRole!.Name, tab.Memberships.Single()));
        // Ann's own permission can be revoked; those through the reader role are listed apart, with where they come from.
        Assert.Equal("ALTER", Assert.Single(Assert.Single(tab.Permissions).Permissions).Permission);
        Assert.Equal(["Keyspace demo: SELECT from reader", "Table demo.people: SELECT, MODIFY from reader"], tab.Inherited.Select(i => $"{i.Label}: {i.Permissions} from {i.Role}"));
        tab.GoToCommand.Execute("reader");
        await InteractionTests.Until(() => tab.HasDetails);
        Assert.Equal(("reader", false), (tab.SelectedRole.Name, tab.HasInherited));
        Assert.Equal(["Keyspace demo: SELECT", "Table demo.people: SELECT, MODIFY", "<all mbeans>: EXECUTE"], tab.Permissions.Select(g => $"{g.Label}: {string.Join(", ", g.Permissions.Select(p => p.Permission))}"));
        Assert.Equal([true, true, false], tab.Permissions.Select(g => g.CanRevoke));

        // Revoking shows its statement first; what cannot be named in CQL is left alone.
        string Last() => w.Server.Executed.Last(c => !c.StartsWith("LIST"));
        await tab.RevokeCommand.ExecuteAsync(tab.Permissions[2].Permissions[0]);
        Assert.Empty(w.Dialogs.Shown);
        await tab.RevokeCommand.ExecuteAsync(tab.Permissions[1].Permissions[1]);
        Assert.Equal("REVOKE MODIFY PERMISSION ON TABLE demo.people FROM reader;", Last());
        Assert.Equal(Last(), ((ConfirmVm)w.Dialogs.Shown.Single()).Detail);
        Assert.Equal("reader", tab.SelectedRole!.Name); // still selected after reloading
        await tab.RevokeCommand.ExecuteAsync(tab.Permissions[1].All);
        Assert.Equal("REVOKE ALL PERMISSIONS ON TABLE demo.people FROM reader;", Last());

        w.Dialogs.Answer = d =>
        {
            var grant = Assert.IsType<GrantPermissionVm>(d);
            Assert.Equal("GRANT SELECT PERMISSION ON KEYSPACE demo TO reader;", grant.Preview);
            grant.Permission = "CREATE";
            grant.Kind = ResourceKind.Table; // a table has no CREATE
            Assert.Equal(["people", "readings"], grant.Items);
            Assert.Equal("SELECT", grant.Permission);
            grant.Kind = ResourceKind.Function;
            Assert.Contains("no function", grant.Hint);
            (grant.Kind, grant.Item, grant.Permission) = (ResourceKind.Role, "Ann", "DROP");
            return true;
        };
        await tab.GrantCommand.ExecuteAsync(null);
        Assert.Equal("GRANT DROP PERMISSION ON ROLE \"Ann\" TO reader;", Last());
        w.Dialogs.Answer = d => { Assert.Equal(["Ann", "admin"], Assert.IsType<GrantRoleVm>(d).Roles); return true; };
        await tab.JoinCommand.ExecuteAsync(null);
        Assert.Equal("GRANT \"Ann\" TO reader;", Last());

        w.Dialogs.Answer = _ => true;
        await tab.DropCommand.ExecuteAsync(null); // the name was not typed
        Assert.DoesNotContain(w.Server.Executed, c => c.StartsWith("DROP"));
        w.Dialogs.Answer = d => { ((ConfirmVm)d).Typed = "reader"; return true; };
        await tab.DropCommand.ExecuteAsync(null);
        Assert.Equal("DROP ROLE reader;", Last());

        // A user who may not see a role's permissions gets the server's answer, and the list stays.
        w.Server.Reply("LIST ALL PERMISSIONS OF admin", () => throw new InvalidOperationException("You are not authorized to view admin's permissions"));
        tab.SelectedRole = tab.Roles[1];
        await InteractionTests.Until(() => tab.Error is not null);
        Assert.Equal((3, false, false), (tab.Roles.Count, tab.HasDetails, tab.HasNoPermissions));
        tab.SelectedRole = tab.Roles[0];
        await InteractionTests.Until(() => tab.HasDetails);
        Assert.Null(tab.Error);
    }

    [AvaloniaFact]
    public async Task Dropping_or_revoking_names_the_roles_it_affects()
    {
        await using var w = await Workspace.ConnectedAsync();
        w.AddRoles();
        ResultColumn[] columns = [new("role", CqlType.Of("text"))];
        // Ann has reader; at first nobody has Ann.
        await w.Main.OpenRolesAsync(w.Connection);
        var tab = (RolesTabVm)w.Main.SelectedTab!;
        Assert.True(tab.HasNoMembers);
        // Someone else grants Ann to admin while the tab is open.
        w.Server.Reply("LIST ROLES OF admin", [["admin"], ["Ann"]], columns);
        w.Dialogs.Answer = _ => false;
        string Message() => ((ConfirmVm)w.Dialogs.Shown.Last()).Message;
        string? Warning() => ((ConfirmVm)w.Dialogs.Shown.Last()).Warning;

        await tab.DropCommand.ExecuteAsync(null);
        Assert.Equal("Other roles lose permissions too:\n• admin loses the permissions of Ann, reader", Warning());
        await tab.LeaveCommand.ExecuteAsync("reader");
        Assert.StartsWith("Ann loses the permissions of reader.", Message());
        Assert.Contains("• admin loses the permissions of reader", Warning());
        await tab.RevokeCommand.ExecuteAsync(tab.Permissions[0].All);
        Assert.Contains("because they have Ann: admin", Warning());

        await tab.LoadAsync();
        Assert.Equal(["admin"], tab.Members);
        tab.GoToCommand.Execute("reader");
        await InteractionTests.Until(() => tab.HasDetails);
        Assert.Equal("Ann", tab.Members.Single());
        Assert.Contains("also: admin", tab.MemberNote);
        tab.GoToCommand.Execute("admin");
        await InteractionTests.Until(() => tab.HasDetails);
        await tab.DropCommand.ExecuteAsync(null);
        Assert.Contains("No other role is known to be affected", Message());
        Assert.Null(Warning());
        Assert.DoesNotContain(w.Server.Executed, c => c.StartsWith("DROP") || c.StartsWith("REVOKE"));
    }

    [AvaloniaFact]
    public async Task Superusers_through_other_roles_are_named()
    {
        await using var w = await Workspace.ConnectedAsync();
        w.AddRoles();
        w.Server.Reply("LIST ROLES OF \"Ann\"", [["Ann"], ["admin"]], new ResultColumn("role", CqlType.Of("text")));
        await w.Main.OpenRolesAsync(w.Connection);
        var tab = (RolesTabVm)w.Main.SelectedTab!;
        Assert.StartsWith("Can log in. Superuser through admin:", tab.Summary);
        w.Dialogs.Answer = _ => false;
        await tab.LeaveCommand.ExecuteAsync("admin");
        Assert.Contains("and with them superuser status", ((ConfirmVm)w.Dialogs.Shown.Last()).Message);
        tab.GoToCommand.Execute("admin");
        await InteractionTests.Until(() => tab.HasDetails);
        await tab.DropCommand.ExecuteAsync(null);
        Assert.Contains("and with them superuser status", ((ConfirmVm)w.Dialogs.Shown.Last()).Warning);
        await tab.AlterCommand.ExecuteAsync(null);
        Assert.EndsWith("lose that status too: Ann.", ((RoleDialogVm)w.Dialogs.Shown.Last()).SuperuserWarning);
    }

    [AvaloniaFact]
    public async Task Servers_without_logins_or_permissions_are_explained()
    {
        await using var w = await Workspace.ConnectedAsync();
        w.AddRoles();
        w.Server.Reply("LIST ALL PERMISSIONS", () => throw new InvalidOperationException("LIST PERMISSIONS operation is not supported by AllowAllAuthorizer"));
        await w.Main.OpenRolesAsync(w.Connection);
        var tab = (RolesTabVm)w.Main.SelectedTab!;
        Assert.StartsWith("This server checks logins but not permissions", tab.Error);
        Assert.Equal(("reader", true), (tab.Memberships.Single(), tab.HasDetails)); // roles still work

        w.Server.Reply("LIST ROLES", () => throw new InvalidOperationException("You have to be logged in and not anonymous to perform this request"));
        await tab.LoadAsync();
        Assert.StartsWith("This server does not check logins", tab.Error);
    }

    [AvaloniaFact]
    public async Task Passwords_of_roles_are_sent_but_never_shown_or_kept()
    {
        await using var w = await Workspace.ConnectedAsync();
        w.AddRoles();
        await w.Main.OpenRolesAsync(w.Connection);
        var tab = (RolesTabVm)w.Main.SelectedTab!;
        const string secret = "s3cret'word";
        w.Dialogs.Answer = d =>
        {
            var role = Assert.IsType<RoleDialogVm>(d);
            (role.Name, role.Password) = ("bob", secret);
            Assert.Equal("CREATE ROLE bob WITH PASSWORD = '••••••' AND LOGIN = true AND SUPERUSER = false;", role.Preview);
            return true;
        };
        await tab.CreateCommand.ExecuteAsync(null);
        Assert.Contains("CREATE ROLE bob WITH PASSWORD = 's3cret''word' AND LOGIN = true AND SUPERUSER = false;", w.Server.Executed);

        tab.SelectedRole = tab.Roles.Single(r => r.Name == "admin");
        w.Dialogs.Answer = d =>
        {
            var role = Assert.IsType<RoleDialogVm>(d);
            Assert.Contains("Nothing", role.Hint);
            role.IsSuperuser = false;
            Assert.True(role.LosesSuperuser);
            role.IsSuperuser = true;
            role.Password = secret;
            Assert.Equal("ALTER ROLE admin WITH PASSWORD = '••••••';", role.Preview);
            return true;
        };
        await tab.AlterCommand.ExecuteAsync(null);
        Assert.Contains("ALTER ROLE admin WITH PASSWORD = 's3cret''word';", w.Server.Executed);

        Assert.DoesNotContain(w.Main.History, h => h.Cql.Contains("s3cret"));
        Assert.DoesNotContain("s3cret", w.Main.Status);
        await w.Main.ShutdownAsync();
        Assert.All(Directory.GetFiles(w.Folder, "*", SearchOption.AllDirectories), f => Assert.DoesNotContain("s3cret", File.ReadAllText(f)));
    }

    [AvaloniaFact]
    public async Task System_tables_are_read_only_and_tree_filter_finds_tables()
    {
        await using var w = await Workspace.ConnectedAsync();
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
