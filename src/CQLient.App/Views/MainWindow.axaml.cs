using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using CQLient.App.ViewModels;
using CQLient.Core.Storage;

namespace CQLient.App.Views;

public partial class MainWindow : Window
{
    private bool _closeConfirmed;
    private readonly Size _defaultSize;
    private Size _normalSize;

    public MainWindow()
    {
        InitializeComponent();
        _normalSize = _defaultSize = new Size(Width, Height);
        // Maximizing can report the new size before the new state, so look at both once they have settled.
        SizeChanged += (_, _) => Dispatcher.UIThread.Post(() => { if (WindowState == WindowState.Normal) _normalSize = ClientSize; });
        // Tree items mark double taps as handled when they expand, so ask for handled ones too.
        Tree.AddHandler(DoubleTappedEvent, TreeDoubleTapped, RoutingStrategies.Bubble, handledEventsToo: true);
        // Tree items expand and collapse on Enter themselves, so get to the keys first.
        Tree.AddHandler(KeyDownEvent, TreeKeyDown, RoutingStrategies.Tunnel);
        Documents.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            // Tab pages contain tab strips of their own; only the document tabs close.
            if (e.InitialPressMouseButton != MouseButton.Middle || (e.Source as Avalonia.Visual)?.FindAncestorOfType<TabItem>(true) is not { } item
                || Documents.ItemFromContainer(item) is not TabVm tab) return;
            e.Handled = true;
            Main?.CloseTabCommand.Execute(tab);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }
    private MainVm? Main => DataContext as MainVm;

    public void Attach(MainVm main)
    {
        DataContext = main;
        var app = (App)Avalonia.Application.Current!;
        app.ApplyTheme(main.Settings.Theme);
        main.ThemeChanged += app.ApplyTheme;
        if (main.WindowLayout is { } saved) RestoreSize(saved);
        main.LayoutReset += () =>
        {
            WindowState = WindowState.Normal;
            (Width, Height) = (_defaultSize.Width, _defaultSize.Height);
        };

        StartAutoSave(main);
        KeepTreeFocus(main);

        BindShortcuts(main);
        main.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainVm.Shortcuts)) BindShortcuts(main); };
    }

    private void BindShortcuts(MainVm main)
    {
        static void Execute(System.Windows.Input.ICommand command) { if (command.CanExecute(null)) command.Execute(null); }
        void Run(bool all)
        {
            if (main.SelectedTab is QueryTabVm query) (all ? query.RunAllCommand : query.RunCommand).Execute(null);
            else if (main.SelectedTab is TableTabVm table) table.RunCommand.Execute(null);
        }
        KeyBindings.Clear();
        foreach (var shortcut in Shortcuts.Commands)
        {
            Action? action = shortcut switch
            {
                ShortcutCommand.Run => () => Run(false),
                ShortcutCommand.RunAll => () => Run(true),
                ShortcutCommand.NewQuery => () => Execute(main.NewQueryCommand),
                ShortcutCommand.CloseTab => () => main.CloseTabCommand.Execute(null),
                ShortcutCommand.SaveSession => () => Execute(main.SaveSessionCommand),
                ShortcutCommand.OpenSession => () => Execute(main.OpenSessionCommand),
                _ => null // handled where they work: the editor, the Explorer and the results
            };
            if (action is null) continue;
            foreach (var keys in main.Shortcuts[shortcut]) KeyBindings.Add(new KeyBinding { Gesture = keys, Command = new RelayCommand(action) });
        }
    }

    /// <summary>Rebuilding the tree removes the focused item; its replacement takes over the focus.</summary>
    private void KeepTreeFocus(MainVm main)
    {
        // The last focus within this window, which also holds while a dialog or menu is open.
        bool inTree = false, restore = false, pending = false;
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (e.Source is Avalonia.Visual v && GetTopLevel(v) == this) inTree = Tree.IsVisualAncestorOf(v);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        void Focus()
        {
            pending = false;
            Tree.UpdateLayout(); // creates the new items
            var item = main.SelectedNode is { } node ? Tree.TreeContainerFromItem(node) : null;
            (item ?? Tree.ContainerFromIndex(0))?.Focus();
        }
        main.TreeRebuilding += () => restore = inTree;
        main.TreeRebuilt += () =>
        {
            if (!restore) return;
            inTree = true; // removing the focused item may have moved the focus
            // Never take the focus from an open dialog.
            if (IsActive) Focus(); else pending = true;
        };
        Activated += (_, _) => Dispatcher.UIThread.Post(() => { if (pending && inTree) Focus(); pending = false; });
    }

    private void StartAutoSave(MainVm main)
    {
        // Often enough that a crash loses little; nothing is written while nothing changes.
        var timer = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, _) => { if (IsVisible) main.AutoSaveSession(); });
        timer.Start();
        Closed += (_, _) => timer.Stop();
    }

    private void RestoreSize(WindowLayout saved)
    {
        // The window may have been sized on a larger screen.
        var screen = Screens.Primary is { } s ? s.WorkingArea.Size.ToSize(s.Scaling) : Size.Infinity;
        Width = Math.Max(MinWidth, Math.Min(saved.Width, screen.Width));
        Height = Math.Max(MinHeight, Math.Min(saved.Height, screen.Height));
        _normalSize = new Size(Width, Height);
        if (saved.IsMaximized) WindowState = WindowState.Maximized;
    }

    private NodeVm? NodeAt(object? source) => (source as Avalonia.Visual)?.FindAncestorOfType<TreeViewItem>(true)?.DataContext as NodeVm;

    private async void TreeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Main is { } main && NodeAt(e.Source) is { } node) await main.ActivateAsync(node);
    }

    private async void TreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (Main is not { } main || NodeAt(e.Source) is not { } node) return;
        var open = main.Shortcuts.Matches(ShortcutCommand.OpenItem, e);
        if (open && MainVm.CanActivate(node))
        {
            e.Handled = true;
            await main.ActivateAsync(node);
        }
        else if (open || main.Shortcuts.Matches(ShortcutCommand.ToggleItem, e))
        {
            e.Handled = true;
            if (node.Children.Count > 0) node.IsExpanded = !node.IsExpanded;
        }
        else if (e.Key == Key.Enter) e.Handled = true; // the tree's own key, which the user gave up
    }

    private void TreeContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Main is not { } main || (NodeAt(e.Source) ?? main.SelectedNode) is not { } node) return;
        main.SelectedNode = node;
        e.Handled = true;
        Menu(main, node).ShowAt(Tree, true);
    }

    private void ShowNodeActions(object? sender, RoutedEventArgs e)
    {
        if (Main is { SelectedNode: { } node } main) Menu(main, node).ShowAt(ActionsButton);
    }

    private static MenuFlyout Menu(MainVm main, NodeVm node)
    {
        var menu = new MenuFlyout();
        foreach (var action in main.ActionsFor(node))
        {
            var item = new MenuItem { Header = action.Label, Command = action.Command, IsEnabled = action.IsEnabled };
            if (action.IsDanger) item.Classes.Add("danger");
            menu.Items.Add(item);
        }
        return menu;
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closeConfirmed || Main is not { } main) return;
        e.Cancel = true;
        if (!await main.ConfirmCloseAsync()) return;
        _closeConfirmed = true;
        main.WindowLayout = new(_normalSize.Width, _normalSize.Height, WindowState == WindowState.Maximized);
        // Leave promptly even if a server no longer answers.
        await Task.WhenAny(main.ShutdownAsync(), Task.Delay(2000));
        Close();
    }
}
