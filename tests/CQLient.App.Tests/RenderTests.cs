using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using CQLient.App.ViewModels;
using CQLient.App.Views;
using CQLient.Core.Charts;
using CQLient.Core.Cql;
using CQLient.Core.Schema;

namespace CQLient.App.Tests;

/// <summary>Renders the real windows. Set CQLIENT_SCREENSHOTS to a folder to keep the pictures.</summary>
public class RenderTests
{
    internal static async Task Capture(Window window, string name)
    {
        await InteractionTests.Settle();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("CQLIENT_SCREENSHOTS") is { Length: > 0 } folder) frame.Save(Path.Combine(folder, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    private static T Find<T>(Window window) where T : Control => window.GetVisualDescendants().OfType<T>().First(c => c.IsEffectivelyVisible);

    [AvaloniaFact]
    public async Task Main_window_shows_every_section()
    {
        await using var w = await Workspace.ConnectedAsync();
        w.Server.Reply("GROUP BY station", [["Harbour", 14.4, 20.0], ["Hilltop", 16.4, 22.0], ["Riverside", 18.4, 24.0]],
            new("station", CqlType.Of("text"), w.Keyspace, "readings"), new("temperature", CqlType.Of("double")), new("peak", CqlType.Of("double")));
        var window = new MainWindow { Width = 1280, Height = 820 };
        window.Attach(w.Main);
        window.Show();
        var ks = w.Main.Tree[0].Children.Single(k => k.Title == w.Keyspace);
        ks.IsExpanded = ks.Children[0].IsExpanded = ks.Children[0].Children[1].IsExpanded = true;

        await w.Main.OpenTableAsync(w.Connection, w.Table("readings"));
        var table = (TableTabVm)w.Main.SelectedTab!;
        await Capture(window, "1-data");
        Assert.NotEmpty(window.GetVisualDescendants().OfType<DataGridRow>());
        table.AddRowCommand.Execute(null);
        table.Rows[0].Cells[0].Text = "New station";
        table.Rows[1].Cells[2].Text = "not a number";
        table.SelectedRows = [table.Rows[3]];
        table.DeleteRowsCommand.Execute(null);
        table.AddFilterCommand.Execute(null);
        await Capture(window, "2-editing");

        var sections = Find<TableTabView>(window).FindControl<TabControl>("Sections")!;
        foreach (var (index, name) in new[] { (2, "3-structure"), (3, "4-ddl") })
        {
            sections.SelectedIndex = index;
            if (name == "4-ddl") await InteractionTests.Until(() => table.Ddl.Length > 0); // read when first shown
            await Capture(window, name);
        }
        Assert.Contains("CREATE TABLE", table.Ddl);

        var query = w.Main.OpenQuery(w.Connection, w.Keyspace, "-- Average per station\nSELECT station, avg(temperature) AS temperature, max(temperature) AS peak\nFROM readings GROUP BY station;\n\nSELECT * FROM readings WHERE station = 'Harbour' AND at > '2025-06-01';");
        query.Tracing = true;
        query.Caret = 30;
        await query.RunAsync();
        await Capture(window, "5-query");
        var chart = query.SelectedResult!.Chart;
        foreach (var y in chart.YColumns) y.IsSelected = true;
        query.Panel = 1;
        await Capture(window, "6-chart-bars");
        query.Panel = 3;
        await Capture(window, "7-trace");

        query.Caret = query.Document.TextLength;
        await query.RunAsync();
        chart = query.SelectedResult!.Chart;
        chart.X = chart.XColumns.Single(c => c.Name == "at");
        chart.Kind = ChartKind.Line;
        foreach (var y in chart.YColumns) y.IsSelected = y.Name == "temperature";
        query.Panel = 1;
        Assert.Null(chart.Problem);
        w.Main.Theme = "Dark";
        await Capture(window, "8-chart-line-dark");
        chart.Kind = ChartKind.Histogram;
        chart.X = chart.XColumns.Single(c => c.Name == "humidity");
        await Capture(window, "9-histogram-dark");
        w.Main.SelectedTab = table;
        await Capture(window, "10-editing-dark");
        table.DiscardCommand.Execute(null);
        w.Main.Theme = "System";
        window.Hide();
    }

    [AvaloniaFact]
    public async Task Types_and_views_offer_what_can_be_altered()
    {
        await using var w = await Workspace.ConnectedAsync();
        TableInfo view = new(w.Keyspace, "by_note", w.Table("readings").Columns) { BaseTable = "readings" };
        w.Server.Change(k => k with { Types = [new(w.Keyspace, "place", [("street", CqlType.Of("text")), ("zip", CqlType.Of("int"))])], Views = [view] });
        await w.Connection.ReloadSchemaAsync();
        var window = new MainWindow { Width = 1280, Height = 820 };
        window.Attach(w.Main);
        window.Show();
        string[] Buttons() => window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).Select(b => b.Content as string).OfType<string>().ToArray();

        await w.Main.OpenTypeAsync(w.Connection, w.Keyspace, "place");
        await Capture(window, "11-type");
        Assert.Contains("Add field…", Buttons());
        Assert.Equal(2, Buttons().Count(b => b == "Rename…"));

        CqlType state = CqlType.Parse("tuple<int, bigint>");
        w.Server.Change(k => k with
        {
            Functions = [new(w.Keyspace, "average_state", [("state", state), ("val", CqlType.Of("int"))], state, "lua", "return {state[1] + 1, state[2] + val}", true)],
            Aggregates = [new(w.Keyspace, "average", [CqlType.Of("int")], "average_state", state, null, "(0, 0)", state)]
        });
        await w.Connection.ReloadSchemaAsync();
        var ks = w.Main.Tree[0].Children.Single(k => k.Title == w.Keyspace);
        ks.IsExpanded = ks.Children[^1].IsExpanded = ks.Children[^2].IsExpanded = true;
        await w.Main.OpenFunctionAsync(w.Connection, w.Keyspace, "average_state(tuple<int, bigint>, int)");
        await Capture(window, "13-function");
        Assert.DoesNotContain("Rename…", Buttons());
        await w.Main.OpenAggregateAsync(w.Connection, w.Keyspace, "average(int)");
        w.Main.Theme = "Dark";
        await Capture(window, "14-aggregate-dark");
        await w.Main.ActionsFor(ks).Single(a => a.Label == "New aggregate…").Run();
        await Capture(window, "15-aggregate-template-dark");
        w.Main.Theme = "System";

        await w.Main.OpenTableAsync(w.Connection, view);
        await InteractionTests.Settle();
        Find<TableTabView>(window).FindControl<TabControl>("Sections")!.SelectedIndex = 2;
        await Capture(window, "12-view-structure");
        Assert.Contains("View options…", Buttons());
        Assert.DoesNotContain("Add column…", Buttons());
        window.Hide();
    }

    [AvaloniaFact]
    public async Task Roles_are_shown_with_their_permissions()
    {
        await using var w = await Workspace.ConnectedAsync();
        w.AddRoles();
        var window = new MainWindow { Width = 1280, Height = 820 };
        window.Attach(w.Main);
        window.Show();
        await w.Main.OpenRolesAsync(w.Connection);
        await Capture(window, "16-roles-member");
        var tab = (RolesTabVm)w.Main.SelectedTab!;
        tab.SelectedRole = tab.Roles[2];
        await InteractionTests.Until(() => tab.HasDetails);
        await Capture(window, "17-roles");
        var chips = window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.CommandParameter is PermissionItem).ToArray();
        w.Dialogs.Answer = _ => false;
        await tab.DropCommand.ExecuteAsync(null);
        var drop = new DialogWindow { DataContext = w.Dialogs.Shown.Last() };
        drop.Show();
        await Capture(drop, "19-drop-role-dark");
        w.Main.Theme = "Light";
        await Capture(drop, "19-drop-role");
        w.Main.Theme = "Dark";
        drop.Close();
        Assert.Equal(6, chips.Length); // four permissions and two times all of them
        Assert.All(chips, c => Assert.NotNull(c.Command));
        w.Main.Theme = "Dark";
        await Capture(window, "18-roles-dark");
        w.Main.Theme = "System";
        window.Hide();
    }

    [AvaloniaFact]
    public async Task Every_dialog_renders()
    {
        await using var w = await Workspace.ConnectedAsync();
        var ks = w.Connection.Schema.Keyspace(w.Keyspace)!;
        var readings = w.Table("readings");
        var draft = new TableDialogVm(w.Connection, ks) { Name = "orders" };
        draft.Columns[1].Name = "total";
        TypeInfo place = new(w.Keyspace, "place", [("street", CqlType.Of("text"))]);
        draft.Storage.Compaction = "TimeWindowCompactionStrategy";
        DialogVm[] dialogs =
        [
            new ConnectionDialogVm(null, new NoSecrets()), new KeyspaceDialogVm(w.Connection) { Name = "shop" }, draft, new TypeDialogVm(w.Connection, ks),
            new AddColumnVm(w.Connection, readings), new IndexDialogVm(w.Connection, readings), new ViewDialogVm(w.Connection, readings) { Name = "by_humidity" }, new TableOptionsVm(w.Connection, readings),
            new RenameColumnVm(w.Connection, readings, "at"), new AddFieldVm(w.Connection, place), new RenameFieldVm(w.Connection, place, "street"),
            new RoleDialogVm(w.Connection) { Name = "ann", Password = "secret" }, new GrantRoleVm(w.Connection, "ann", ["reader"]), new GrantPermissionVm(w.Connection, "ann", ["reader"]) { Kind = ResourceKind.Table },
            new ExportVm(new("readings", [], [], null, readings), w.Dialogs), new PasswordVm("admin", "prod"),
            new ConfirmVm("Drop table orders?", "The table and all of its data will be deleted. This cannot be undone.", "Drop") { RequiredText = "orders", Detail = "DROP TABLE shop.orders;", IsDanger = true },
            new ReviewVm(["A;", "B;"], () => Task.FromResult(true), "BEGIN BATCH\nA;\nB;\nAPPLY BATCH;"), new ValueVm("tags", "{\n  \"a\": 1\n}", w.Dialogs)
        ];
        TableInfo docs = new(w.Keyspace, "docs", [new("id", CqlType.Of("int"), ColumnKind.PartitionKey), new("e", CqlType.Parse("vector<float, 3>"), ColumnKind.Regular), new("lang", CqlType.Of("text"), ColumnKind.Regular)]);
        async Task ShowIndex(string version, string column, IndexType type, string name)
        {
            w.Server.Server = new(version.StartsWith('5') ? "Cassandra" : "ScyllaDB", version, "test", ["dc1"]);
            var vm = new IndexDialogVm(w.Connection, docs) { Column = docs.Column(column)! };
            var window = new DialogWindow { DataContext = vm };
            window.Show();
            if (vm.HasTypes) vm.Type = type;
            await Capture(window, name);
            Assert.Equal(type, vm.Type);
            // The lists follow the column without the boxes losing their choice.
            vm.Column = docs.Column(column == "e" ? "lang" : "e")!;
            await InteractionTests.Settle();
            Assert.NotNull(vm.Type);
            Assert.NotNull(vm.Target);
            window.Close();
        }
        await ShowIndex("5.0.9", "lang", IndexType.Sai, "dialog-index-text");
        await ShowIndex("2026.4.2", "e", IndexType.Vector, "dialog-index-vector");
        foreach (var vm in dialogs)
        {
            var window = new DialogWindow { DataContext = vm };
            window.Show();
            await Capture(window, "dialog-" + vm.GetType().Name);
            if (window.GetVisualDescendants().OfType<Expander>().FirstOrDefault() is { } more)
            {
                more.IsExpanded = true;
                await Capture(window, $"dialog-{vm.GetType().Name}-more");
            }
            Assert.True(window.Bounds.Height > 80, vm.GetType().Name);
            window.Close();
        }
    }
}
