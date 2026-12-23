using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using CQLient.Core.Storage;

namespace CQLient.App.Views;

/// <summary>Two children with a splitter between them: a movable panel, which can sit on any side, and then the content that fills the rest.</summary>
public sealed class DockSplit : Grid
{
    private const double SplitterSize = 5, MinPanelWidth = 200, MinPanelHeight = 80;

    public static readonly StyledProperty<PanelLayout?> PlacementProperty = AvaloniaProperty.Register<DockSplit, PanelLayout?>(nameof(Placement));
    public static readonly StyledProperty<bool> IsBusyProperty = AvaloniaProperty.Register<DockSplit, bool>(nameof(IsBusy));

    private readonly GridSplitter _splitter = new();
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, IsVisible = false };
    private readonly Border _preview = new() { IsVisible = false, IsHitTestVisible = false, Opacity = 0.3, ZIndex = 1 };

    public DockSplit()
    {
        _splitter.Bind(BackgroundProperty, _splitter.GetResourceObservable("Line"));
        _preview.Bind(Border.BackgroundProperty, _preview.GetResourceObservable("Accent"));
        _progress[!IsVisibleProperty] = this[!IsBusyProperty];
        Children.AddRange([_splitter, _progress, _preview]);
        _splitter.DragCompleted += (_, _) => StoreSize();
        _splitter.AddHandler(KeyUpEvent, (_, _) => StoreSize(), RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>What the user changed; anything unset uses the defaults below.</summary>
    public PanelLayout? Placement { get => GetValue(PlacementProperty); set => SetValue(PlacementProperty, value); }
    /// <summary>Shows progress on top of the splitter.</summary>
    public bool IsBusy { get => GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }
    public PanelSide DefaultSide { get; set; }
    /// <summary>The panel's size when it is beside, and when it is above or below, the content.</summary>
    public double DefaultWidth { get; set; }
    public double DefaultHeight { get; set; }
    /// <summary>Sizes are shares of the available space, from 0 to 1, instead of pixels.</summary>
    public bool IsProportional { get; set; }

    public PanelSide Side => Placement?.Side ?? DefaultSide;
    private static bool IsBeside(PanelSide side) => side is PanelSide.Left or PanelSide.Right;
    private static bool IsFirst(PanelSide side) => side is PanelSide.Left or PanelSide.Top;
    private double SizeAt(PanelSide side)
    {
        var size = IsBeside(side) ? Placement?.Width ?? DefaultWidth : Placement?.Height ?? DefaultHeight;
        return IsProportional ? Math.Clamp(size, 0.02, 0.98) : Math.Max(size, 0);
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        Rebuild();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PlacementProperty && IsInitialized) Rebuild();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        LimitPanel();
    }

    private void Rebuild()
    {
        var (panel, content) = (Children[3], Children[4]);
        var (side, size) = (Side, SizeAt(Side));
        var (beside, first) = (IsBeside(side), IsFirst(side));
        var panelLength = IsProportional ? new GridLength(size, GridUnitType.Star) : new GridLength(size);
        var contentLength = new GridLength(IsProportional ? 1 - size : 1, GridUnitType.Star);
        var (before, after) = first ? (panelLength, contentLength) : (contentLength, panelLength);

        ColumnDefinitions.Clear();
        RowDefinitions.Clear();
        if (beside)
            ColumnDefinitions.AddRange([new(before) { MinWidth = MinPanelWidth }, new(new GridLength(SplitterSize)), new(after) { MinWidth = MinPanelWidth }]);
        else
            RowDefinitions.AddRange([new(before) { MinHeight = MinPanelHeight }, new(new GridLength(SplitterSize)), new(after) { MinHeight = MinPanelHeight }]);

        void Place(Control child, int index) { SetColumn(child, beside ? index : 0); SetRow(child, beside ? 0 : index); }
        Place(panel, first ? 0 : 2);
        Place(_splitter, 1);
        Place(_progress, 1);
        Place(content, first ? 2 : 0);
        SetColumnSpan(_preview, beside ? 3 : 1);
        SetRowSpan(_preview, beside ? 1 : 3);
        _splitter.ResizeDirection = beside ? GridResizeDirection.Columns : GridResizeDirection.Rows;
        _progress.Orientation = beside ? Orientation.Vertical : Orientation.Horizontal;
        (_progress.MinWidth, _progress.MinHeight) = beside ? (SplitterSize, 0.0) : (0.0, SplitterSize);
        LimitPanel();
    }

    /// <summary>Keeps a panel sized in a large window from pushing everything else out of a small one.</summary>
    private void LimitPanel()
    {
        if (IsProportional || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var index = IsFirst(Side) ? 0 : 2;
        if (ColumnDefinitions.Count > 0) ColumnDefinitions[index].MaxWidth = Math.Max(MinPanelWidth, Bounds.Width - SplitterSize - MinPanelWidth);
        else if (RowDefinitions.Count > 0) RowDefinitions[index].MaxHeight = Math.Max(MinPanelHeight, Bounds.Height - SplitterSize - MinPanelHeight);
    }

    private void StoreSize()
    {
        var beside = IsBeside(Side);
        var lengths = beside ? ColumnDefinitions.Select(c => c.Width.Value).ToArray() : RowDefinitions.Select(r => r.Height.Value).ToArray();
        var (panel, content) = IsFirst(Side) ? (lengths[0], lengths[2]) : (lengths[2], lengths[0]);
        var size = IsProportional ? Math.Round(panel / (panel + content), 4) : Math.Round(panel);
        if (Math.Abs(size - SizeAt(Side)) < (IsProportional ? 0.001 : 1)) return;
        var placement = Placement ?? new();
        SetCurrentValue(PlacementProperty, beside ? placement with { Width = size } : placement with { Height = size });
    }

    public void MoveTo(PanelSide side)
    {
        if (side != Side) SetCurrentValue(PlacementProperty, (Placement ?? new()) with { Side = side });
    }

    // ---- moving either child, driven by its DockGrip; moving the content puts the panel on the opposite side ----

    private bool IsInContent(DockGrip grip) => Children[4].IsVisualAncestorOf(grip);
    private static PanelSide Opposite(PanelSide side) => side switch
    {
        PanelSide.Left => PanelSide.Right, PanelSide.Right => PanelSide.Left, PanelSide.Top => PanelSide.Bottom, _ => PanelSide.Top
    };
    internal PanelSide SideOf(DockGrip grip) => IsInContent(grip) ? Opposite(Side) : Side;
    internal void Move(DockGrip grip, PanelSide side) => MoveTo(IsInContent(grip) ? Opposite(side) : side);

    /// <returns>The side nearest to the point, or null outside this control.</returns>
    private PanelSide? SideAt(Point point)
    {
        if (!new Rect(Bounds.Size).Contains(point)) return null;
        var (x, y) = (point.X / Bounds.Width, point.Y / Bounds.Height);
        return new[] { (PanelSide.Left, x), (PanelSide.Right, 1 - x), (PanelSide.Top, y), (PanelSide.Bottom, 1 - y) }.MinBy(s => s.Item2).Item1;
    }

    internal void ShowPreview(DockGrip grip, Point point)
    {
        _preview.IsVisible = SideAt(point) is not null;
        if (SideAt(point) is not { } side) return;
        var beside = IsBeside(side);
        var (space, min) = beside ? (Bounds.Width, MinPanelWidth) : (Bounds.Height, MinPanelHeight);
        var size = Math.Clamp(IsProportional ? SizeAt(side) * space : SizeAt(side), min, Math.Max(min, space - SplitterSize - min));
        if (IsInContent(grip)) size = Math.Max(min, space - SplitterSize - size);
        (_preview.Width, _preview.Height) = beside ? (size, double.NaN) : (double.NaN, size);
        _preview.HorizontalAlignment = side switch { PanelSide.Left => HorizontalAlignment.Left, PanelSide.Right => HorizontalAlignment.Right, _ => HorizontalAlignment.Stretch };
        _preview.VerticalAlignment = side switch { PanelSide.Top => VerticalAlignment.Top, PanelSide.Bottom => VerticalAlignment.Bottom, _ => VerticalAlignment.Stretch };
    }

    internal void HidePreview() => _preview.IsVisible = false;
    internal void Drop(DockGrip grip, Point point) { if (SideAt(point) is { } side) Move(grip, side); }
}

/// <summary>Moves the half of a <see cref="DockSplit"/> it sits in: drag it to a side, or click it for a menu.</summary>
public sealed class DockGrip : Button
{
    private Point? _pressed;
    private bool _dragging;

    public DockGrip()
    {
        Classes.Add("flat");
        Cursor = new Cursor(StandardCursorType.SizeAll);
        ToolTip.SetTip(this, "Drag to another side, or click to choose one");
    }

    protected override Type StyleKeyOverride => typeof(Button);
    /// <summary>What the panel is called, for screen readers.</summary>
    public string PanelName { set => AutomationProperties.SetName(this, $"Move {value}"); }
    private DockSplit? Split => this.FindAncestorOfType<DockSplit>();

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) _pressed = e.GetPosition(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_pressed is not { } start || Split is not { } split) return;
        var moved = e.GetPosition(this) - start;
        _dragging |= Math.Abs(moved.X) > 6 || Math.Abs(moved.Y) > 6;
        if (_dragging) split.ShowPreview(this, e.GetPosition(split));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        var drop = _dragging;
        base.OnPointerReleased(e);
        EndDrag();
        if (drop && Split is { } split) split.Drop(this, e.GetPosition(split));
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_dragging && e.Key == Key.Escape) { EndDrag(); e.Handled = true; }
        else base.OnKeyDown(e);
    }

    private void EndDrag()
    {
        (_pressed, _dragging) = (null, false);
        Split?.HidePreview();
    }

    protected override void OnClick()
    {
        if (_dragging || Split is not { } split) return;
        base.OnClick();
        var menu = new MenuFlyout();
        foreach (var side in Enum.GetValues<PanelSide>())
        {
            var item = new MenuItem { Header = $"Move to {side.ToString().ToLowerInvariant()}", IsEnabled = side != split.SideOf(this) };
            item.Click += (_, _) => split.Move(this, side);
            menu.Items.Add(item);
        }
        menu.ShowAt(this);
    }
}
