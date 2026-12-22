using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CQLient.App.ViewModels;

namespace CQLient.App.Views;

public partial class DialogWindow : Window
{
    public DialogWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is DialogVm vm) vm.Closed += result => Close(result);
        };
        // Enter accepts, except in multi-line boxes and for destructive actions, which need a deliberate click.
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || e.Handled || DataContext is not DialogVm { IsDanger: false } vm) return;
            e.Handled = true;
            vm.OkCommand.Execute(null);
        };
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        var first = this.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t is { IsReadOnly: false, IsEffectivelyVisible: true, IsEffectivelyEnabled: true });
        if (first is not null) first.Focus(); else Ok.Focus();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Closing the window mid-operation behaves like Cancel, so a running export is stopped first.
        if (DataContext is DialogVm { IsBusy: true } vm && !e.IsProgrammatic) { e.Cancel = true; vm.Cancel(); }
        base.OnClosing(e);
    }
}
