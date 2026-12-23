using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CQLient.App.ViewModels;

namespace CQLient.App.Views;

public partial class TableTabView : UserControl
{
    public TableTabView()
    {
        InitializeComponent();
        OnEnter(LimitBox, vm => vm.RunCommand.Execute(null));
        OnEnter(PageSizeBox, vm => vm.RefreshCommand.Execute(null));
        OnEnter(TtlBox, vm => vm.ReviewCommand.Execute(null));
        Sections.SelectionChanged += async (_, e) =>
        {
            if (e.Source == Sections && Sections.SelectedItem == DdlSection && DataContext is TableTabVm vm) await vm.LoadDdlAsync();
        };
    }

    // The boxes handle Enter themselves to commit their text, so listen for handled keys too.
    private void OnEnter(Control box, Action<TableTabVm> action) => box.AddHandler(KeyDownEvent, (_, e) =>
    {
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && DataContext is TableTabVm vm) action(vm);
    }, RoutingStrategies.Bubble, handledEventsToo: true);

    private void FilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not TableTabVm vm) return;
        e.Handled = true;
        vm.ApplyFiltersCommand.Execute(null);
    }
}
