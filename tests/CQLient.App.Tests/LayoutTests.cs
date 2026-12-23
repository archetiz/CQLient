using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaEdit;
using CQLient.App.ViewModels;
using CQLient.App.Views;
using CQLient.Core.Schema;
using CQLient.Core.Session;
using CQLient.Core.Storage;
using static CQLient.App.Tests.InteractionTests;

namespace CQLient.App.Tests;

/// <summary>Panels move, resize, persist and reset. None of this needs a server.</summary>
public class LayoutTests
{
    private static async Task<MainWindow> ShowAsync(MainVm main)
    {
        var window = new MainWindow();
        window.Attach(main);
        window.Show();
        await Settle();
        return window;
    }

    private static MainVm Reload(Workspace w) => new(new AppStorage(w.Folder), w.Dialogs, new NoSecrets());
    private static T Named<T>(Window window, string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
    /// <summary>The movable panel's place within its split.</summary>
    private static Rect Panel(DockSplit split) => split.Children[3].Bounds;
    private static Point At(Window window, Visual visual, double x, double y) =>
        visual.TranslatePoint(new Point(visual.Bounds.Width * x, visual.Bounds.Height * y), window)!.Value;

    private static async Task Drag(Window window, Point from, Point to, bool release = true)
    {
        window.MouseMove(from);
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(from + (to - from) / 2, RawInputModifiers.LeftMouseButton);
        window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        await Settle();
        if (!release) return;
        window.MouseUp(to, MouseButton.Left);
        await Settle();
    }

    private static Point Grip(Window window, DockSplit split) =>
        At(window, split.GetVisualDescendants().OfType<DockGrip>().First(g => g.FindAncestorOfType<DockSplit>() == split), 0.5, 0.5);

    [AvaloniaFact]
    public async Task Explorer_moves_resizes_persists_and_resets()
    {
        await using var w = new Workspace();
        var window = await ShowAsync(w.Main);
        var split = Named<DockSplit>(window, "ExplorerSplit");
        Assert.Equal((0, 336), (Panel(split).X, Panel(split).Width));

        // Escape and dropping outside leave everything as it was.
        await Drag(window, Grip(window, split), At(window, split, 0.95, 0.5), release: false);
        await RenderTests.Capture(window, "15-dragging");
        await Press(window, PhysicalKey.Escape);
        window.MouseUp(At(window, split, 0.95, 0.5), MouseButton.Left);
        await Drag(window, Grip(window, split), new Point(-50, 300));
        Assert.Equal(PanelSide.Left, split.Side);

        await Drag(window, Grip(window, split), At(window, split, 0.95, 0.5));
        Assert.Equal(PanelSide.Right, split.Side);
        Assert.Equal((split.Bounds.Width, 336), (Panel(split).Right, Panel(split).Width));

        var splitter = At(window, split.Children[0], 0.5, 0.5);
        await Drag(window, splitter, splitter - new Point(100, 0));
        Assert.Equal(436, Panel(split).Width);
        await RenderTests.Capture(window, "16-explorer-right");
        (window.Width, window.Height) = (1100, 700);
        await Settle();
        window.Close();
        for (var i = 0; i < 100 && w.Main.WindowLayout is null; i++) await Task.Delay(20);

        var main = Reload(w);
        window = await ShowAsync(main);
        split = Named<DockSplit>(window, "ExplorerSplit");
        Assert.Equal((PanelSide.Right, 436), (split.Side, Panel(split).Width));
        Assert.Equal(new Size(1100, 700), window.ClientSize);

        // A panel never pushes the documents out of a smaller window.
        main.ExplorerLayout = new(PanelSide.Left, Width: 5000);
        await Settle();
        Assert.InRange(Panel(split).Width, 200, split.Bounds.Width - 200);

        await Click(window, window.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Reset layout"));
        await Settle();
        Assert.Equal((PanelSide.Left, 336), (split.Side, Panel(split).Width));
        Assert.Equal(new Size(1280, 820), window.ClientSize);
        Assert.Equal(new InterfaceLayout(), Reload(w).Settings.Layout);
        window.Hide();
    }

    [AvaloniaFact]
    public async Task Panels_inside_tabs_move_and_every_tab_follows()
    {
        await using var w = new Workspace();
        var window = await ShowAsync(w.Main);
        var connection = new ConnectionVm(new ConnectionProfile());
        w.Main.OpenQuery(connection, null, "SELECT 1");
        await Settle();
        var split = Named<DockSplit>(window, "ResultsSplit");
        var editor = split.GetVisualDescendants().OfType<TextEditor>().Single();
        Assert.Equal(PanelSide.Bottom, split.Side);
        Assert.Equal(0.6, Panel(split).Height / (split.Bounds.Height - 5), 2);
        await Drag(window, Grip(window, split), At(window, split, 0.98, 0.5));
        Assert.Equal(PanelSide.Right, split.Side);
        var splitter = At(window, split.Children[0], 0.5, 0.5);
        await Drag(window, splitter, splitter - new Point(90, 0));
        Assert.InRange(w.Main.ResultsLayout!.Width!.Value, 0.55, 0.65);
        await RenderTests.Capture(window, "17-results-right");
        Assert.Same(editor, split.GetVisualDescendants().OfType<TextEditor>().Single());

        w.Main.OpenQuery(connection, null, "SELECT 2");
        await Settle();
        Assert.Equal(PanelSide.Right, Named<DockSplit>(window, "ResultsSplit").Side);
        Assert.Equal(w.Main.ResultsLayout, Reload(w).ResultsLayout);

        // Clicking a grip offers the sides instead.
        await Click(window, Named<DockSplit>(window, "ResultsSplit").Children[3].GetVisualDescendants().OfType<DockGrip>().Single());
        await Settle();
        var item = window.GetVisualDescendants().OfType<MenuItem>().First(m => m.Header is "Move to top");
        await Click(window, item);
        await Settle();
        Assert.Equal(PanelSide.Top, w.Main.ResultsLayout!.Side);

        // The editor has a grip of its own; the results take the opposite side.
        split = Named<DockSplit>(window, "ResultsSplit");
        Point Query() => At(window, split.Children[4].GetVisualDescendants().OfType<DockGrip>().Single(), 0.5, 0.5);
        await Drag(window, Query(), At(window, split, 0.98, 0.5));
        Assert.Equal((PanelSide.Left, 0), (w.Main.ResultsLayout!.Side, Panel(split).X));
        await RenderTests.Capture(window, "21-query-right");
        await Drag(window, Query(), At(window, split, 0.5, 0.02));
        Assert.Equal(PanelSide.Bottom, w.Main.ResultsLayout!.Side);
        await Drag(window, Query(), At(window, split, 0.02, 0.5));
        Assert.Equal(PanelSide.Right, Reload(w).ResultsLayout!.Side);

        w.Main.ResetLayoutCommand.Execute(null);
        await Settle();
        Assert.Equal(PanelSide.Bottom, Named<DockSplit>(window, "ResultsSplit").Side);
        window.Hide();
    }

    [AvaloniaFact]
    public async Task Table_query_moves_beside_its_rows()
    {
        var (w, window) = await OpenAsync();
        await using var _ = w;
        await w.Main.OpenTableAsync(w.Connection, w.Table("readings"));
        await Settle();
        var split = Named<DockSplit>(window, "QuerySplit");
        Assert.Equal((0, 96), (Panel(split).Y, Panel(split).Height));
        await RenderTests.Capture(window, "18-table-default");
        await Drag(window, Grip(window, split), At(window, split, 0.02, 0.5));
        Assert.Equal((PanelSide.Left, 360), (split.Side, Panel(split).Width));

        // The results have a grip of their own; the query takes the opposite side.
        Point Results() => At(window, split.Children[4].GetVisualDescendants().OfType<DockGrip>().Single(), 0.5, 0.5);
        await Drag(window, Results(), At(window, split, 0.5, 0.05), release: false);
        await RenderTests.Capture(window, "20-dragging-results");
        window.MouseUp(At(window, split, 0.5, 0.05), MouseButton.Left);
        await Settle();
        Assert.Equal((PanelSide.Bottom, 96), (split.Side, Panel(split).Height));
        Assert.Equal(0, split.Children[4].Bounds.Y);
        await Drag(window, Results(), At(window, split, 0.02, 0.5));
        Assert.Equal(PanelSide.Right, split.Side);
        Assert.Equal(PanelSide.Right, Reload(w).TableQueryLayout!.Side);
        await Click(window, split.Children[4].GetVisualDescendants().OfType<DockGrip>().Single());
        var item = window.GetVisualDescendants().OfType<MenuItem>().First(m => m.Header is "Move to right");
        Assert.False(window.GetVisualDescendants().OfType<MenuItem>().First(m => m.Header is "Move to left").IsEnabled);
        await Click(window, item);
        Assert.Equal(PanelSide.Left, split.Side);
        w.Main.ExplorerLayout = new(PanelSide.Bottom);
        await RenderTests.Capture(window, "19-table-left-explorer-bottom");
        window.Hide();
    }
}
