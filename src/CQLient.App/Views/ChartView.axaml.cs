using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using CQLient.App.ViewModels;
using CQLient.Core.Charts;
using ScottPlot;

namespace CQLient.App.Views;

public partial class ChartView : UserControl
{
    // Validated colour-blind-safe order; one set per theme. Colours are assigned by position and never cycled.
    private static readonly string[] LightSeries = ["#257de0", "#f47230", "#00b894", "#f2a600", "#ee7fac", "#008a17", "#6a4ce2", "#ec4647"];
    private static readonly string[] DarkSeries = ["#338ced", "#e76624", "#00a888", "#d28e05", "#e24d8b", "#0aac23", "#9887ef", "#eb6263"];
    private ChartVm? _vm;

    public ChartView()
    {
        InitializeComponent();
        ActualThemeVariantChanged += (_, _) => Draw();
        Plot.PointerMoved += ShowTip;
        Plot.PointerExited += (_, _) => Tip.IsVisible = false;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        _vm = DataContext as ChartVm;
        if (_vm is not null) _vm.PropertyChanged += OnVmChanged;
        Draw();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(ChartVm.Data)) Draw(); }

    private void Draw()
    {
        // Start afresh: axes keep their type (such as dates) when only the data is cleared.
        Plot.Reset();
        var plot = Plot.Plot;
        Tip.IsVisible = false;
        Plot.IsVisible = _vm?.Data is not null;
        if (_vm?.Data is not { } data) return;

        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var colours = (dark ? DarkSeries : LightSeries).Select(c => ScottPlot.Color.FromHex(c)).ToArray();
        var surface = ScottPlot.Color.FromHex(dark ? "#1b2125" : "#e9edef");
        plot.FigureBackground.Color = plot.DataBackground.Color = surface;
        plot.Grid.MajorLineColor = ScottPlot.Color.FromHex(dark ? "#2a3237" : "#d0d8dc");

        var many = data.Series.Count > 1;
        for (var s = 0; s < data.Series.Count; s++)
        {
            var (series, colour) = (data.Series[s], colours[s]);
            if (data.Kind is ChartKind.Bar or ChartKind.Histogram)
            {
                // Bars of one category sit side by side, with a gap between neighbours.
                var slot = data.Kind == ChartKind.Histogram ? data.BinWidth : 0.8 / data.Series.Count;
                var offset = data.Kind == ChartKind.Histogram ? 0 : (s - (data.Series.Count - 1) / 2.0) * slot;
                var bars = series.Xs.Zip(series.Ys).Where(p => !double.IsNaN(p.Second))
                    .Select(p => new Bar { Position = p.First + offset, Value = p.Second, Size = slot * 0.92, FillColor = colour, LineWidth = 0 }).ToArray();
                plot.Add.Bars(bars).LegendText = many ? series.Name : "";
            }
            else
            {
                var scatter = data.Kind == ChartKind.Line ? plot.Add.Scatter(series.Xs, series.Ys, colour) : plot.Add.ScatterPoints(series.Xs, series.Ys, colour);
                scatter.LineWidth = data.Kind == ChartKind.Line ? 2 : 0;
                scatter.MarkerSize = data.Kind == ChartKind.Scatter || series.Xs.Length <= 60 ? 8 : 0;
                scatter.LegendText = many ? series.Name : "";
            }
        }

        if (data.XIsDate)
            plot.Axes.DateTimeTicksBottom().TickGenerator = new ScottPlot.TickGenerators.DateTimeAutomatic
                { LabelFormatter = t => t.TimeOfDay == TimeSpan.Zero ? t.ToString("yyyy-MM-dd") : t.ToString("MM-dd\nHH:mm" + (t.Second != 0 ? ":ss" : "")) };
        if (data.YLabel == "Rows") plot.Axes.Left.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic { IntegerTicksOnly = true };
        plot.Axes.Color(ScottPlot.Color.FromHex(dark ? "#9aa7ae" : "#5d6970")); // after the axes above were replaced
        if (data.Categories is { } names)
        {
            // Thin out labels rather than letting them overlap; the tooltip still names every bar.
            var step = Math.Max(1, (int)Math.Ceiling(names.Count / 16.0));
            var shown = Enumerable.Range(0, names.Count).Where(i => i % step == 0).ToArray();
            plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual(shown.Select(i => (double)i).ToArray(), shown.Select(i => names[i]).ToArray());
            var slanted = shown.Sum(i => names[i].Length) > 90;
            plot.Axes.Bottom.TickLabelStyle.Rotation = slanted ? 35 : 0;
            plot.Axes.Bottom.TickLabelStyle.Alignment = slanted ? Alignment.MiddleLeft : Alignment.UpperCenter;
            plot.Axes.Bottom.MinimumSize = slanted ? 110 : 0;
        }
        plot.XLabel(data.XLabel, 12);
        plot.YLabel(data.YLabel, 12);
        if (many)
        {
            var legend = plot.ShowLegend(Edge.Top).Legend;
            legend.Orientation = ScottPlot.Orientation.Horizontal;
            legend.BackgroundColor = surface;
            legend.FontColor = ScottPlot.Color.FromHex(dark ? "#e8edef" : "#191f23");
            legend.OutlineWidth = 0;
            legend.ShadowColor = Colors.Transparent;
        }
        plot.Axes.AutoScale();
        // Bar lengths are only comparable when they start at zero.
        if (data.Kind is ChartKind.Bar or ChartKind.Histogram) plot.Axes.Margins(bottom: data.Series.All(s => s.Ys.All(y => !(y < 0))) ? 0 : 0.05);
        Plot.Refresh();
    }

    private void ShowTip(object? sender, PointerEventArgs e)
    {
        if (_vm?.Data is not { } data) return;
        var mouse = e.GetPosition(Plot);
        var scale = Plot.DisplayScale;
        var nearest = data.Series.SelectMany((s, n) => s.Xs.Zip(s.Ys).Where(p => !double.IsNaN(p.Second)).Select(p =>
        {
            var offset = data.Kind == ChartKind.Bar ? (n - (data.Series.Count - 1) / 2.0) * 0.8 / data.Series.Count : 0;
            var pixel = Plot.Plot.GetPixel(new Coordinates(p.First + offset, p.Second));
            var dx = pixel.X / scale - mouse.X;
            // Bars are picked by their column, so the target is far larger than the mark.
            var dy = data.Kind is ChartKind.Bar or ChartKind.Histogram ? 0 : pixel.Y / scale - mouse.Y;
            return (Series: s, X: p.First, Y: p.Second, Distance: Math.Sqrt(dx * dx + dy * dy));
        })).OrderBy(p => p.Distance).FirstOrDefault();
        if (nearest.Series is null || nearest.Distance > 40) { Tip.IsVisible = false; return; }

        string X(double x) => data.Categories is { } names ? names[(int)x] : data.XIsDate ? DateTime.FromOADate(x).ToString("yyyy-MM-dd HH:mm:ss") : x.ToString("#,0.####");
        var where = data.Kind == ChartKind.Histogram ? $"{X(nearest.X - data.BinWidth / 2)} – {X(nearest.X + data.BinWidth / 2)}" : X(nearest.X);
        TipText.Text = $"{where}\n{nearest.Series.Name}: {nearest.Y:#,0.####}";
        Tip.IsVisible = true;
        Tip.Measure(Size.Infinity);
        Tip.Margin = new Thickness(Math.Max(0, Math.Min(mouse.X + 22, Bounds.Width - Tip.DesiredSize.Width - 8)), Math.Max(0, mouse.Y - 40), 0, 0);
    }

    private async void SaveImage(object? sender, RoutedEventArgs e)
    {
        if (_vm?.Data is null || TopLevel.GetTopLevel(this) is not Window window) return;
        var dialogs = new WindowDialogs(window);
        if (await dialogs.PickSaveAsync("chart", "png") is not { } path) return;
        try { Plot.Plot.SavePng(path, 1600, 900); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { await dialogs.ShowAsync(new ConfirmVm("Could not save the image", error.Message, "Close") { IsMessage = true }); }
    }
}
