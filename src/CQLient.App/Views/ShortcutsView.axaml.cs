using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CQLient.App.ViewModels;

namespace CQLient.App.Views;

public partial class ShortcutsView : UserControl
{
    public ShortcutsView()
    {
        InitializeComponent();
        // Before the buttons and the dialog, which act on Space, Enter and Esc.
        AddHandler(KeyDownEvent, RecordKeys, RoutingStrategies.Tunnel);
    }

    private void RecordKeys(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ShortcutsVm { Recording: not null } vm) return;
        // Tab still leaves the button, which stops the recording.
        if (e.Key == Key.Tab && (e.KeyModifiers & ~KeyModifiers.Shift) == 0) return;
        e.Handled = true;
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) vm.CancelRecording();
        else if (e.Key is not (Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin
            or Key.CapsLock or Key.NumLock or Key.Scroll or Key.System or Key.ImeProcessed or Key.DeadCharProcessed)) vm.Press(e.Key, e.KeyModifiers);
    }

    private void RecordingLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ShortcutRow { IsRecording: true } row }) row.IsRecording = false;
    }
}
