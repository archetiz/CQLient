using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CQLient.App.ViewModels;
using CQLient.Core.Storage;

namespace CQLient.App.Views;

public partial class QueryTabView : UserControl
{
    public QueryTabView()
    {
        InitializeComponent();
        LimitBox.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && DataContext is QueryTabVm vm) vm.RunCommand.Execute(null);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void HistoryDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: HistoryEntry entry } && DataContext is QueryTabVm vm) vm.InsertFromHistory(entry);
    }
}
