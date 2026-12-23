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

namespace CQLient.App.Tests;

/// <summary>Drives the real controls with mouse and keyboard.</summary>
public class InteractionTests
{
    internal static async Task Settle()
    {
        for (var i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); await Task.Delay(20); }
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
        var w = await Workspace.LiveAsync();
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
        await w.Run($"INSERT INTO {w.Keyspace}.people (id, name, email) VALUES (1, 'Ada', 'ada@example.org')");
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
        for (var i = 0; i < 100 && (tab.IsBusy || tab.Results.Count == 0); i++) await Task.Delay(50);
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
        for (var i = 0; i < 100 && w.Main.SelectedTab is not { IsBusy: false }; i++) await Task.Delay(50);
        Assert.Equal("people", Assert.IsType<TableTabVm>(w.Main.SelectedTab).Table.Name);
        await Click(window, Node().GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "people"), MouseButton.Right);
        Assert.Equal("people", w.Main.SelectedNode!.Title);
        Assert.Contains(w.Main.ActionsFor(w.Main.SelectedNode), a => a.Label == "Drop table…" && a.IsDanger);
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
        for (var i = 0; i < 100 && w.Main.SelectedTab is not { IsBusy: false }; i++) await Task.Delay(50);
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
