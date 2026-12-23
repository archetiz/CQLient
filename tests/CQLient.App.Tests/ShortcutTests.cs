using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaEdit;
using CQLient.App.ViewModels;
using CQLient.App.Views;
using CQLient.Core.Storage;
using static CQLient.App.Tests.InteractionTests;

namespace CQLient.App.Tests;

public class ShortcutTests
{
    private const RawInputModifiers Ctrl = RawInputModifiers.Control;

    private static Button AddButton(Window dialog, ShortcutCommand command) => dialog.GetVisualDescendants().OfType<Button>()
        .Single(b => b.DataContext is ShortcutRow row && row.Command == command && b.Content is "Add" or "Press keys…");

    private static ShortcutRow Row(ShortcutsVm vm, ShortcutCommand command) => vm.Rows.Single(r => r.Command == command);

    [AvaloniaFact]
    public async Task Recorded_keys_apply_once_saved_and_are_kept()
    {
        var (w, window) = await OpenAsync();
        await using var _ = w;
        w.Dialogs.Answer = _ => false;
        await w.Main.EditShortcutsAsync();
        var vm = Assert.IsType<ShortcutsVm>(w.Dialogs.Shown.Last());
        var dialog = new DialogWindow { DataContext = vm };
        dialog.Show();
        await RenderTests.Capture(dialog, "30-shortcuts");

        // Esc stops recording without closing; keys needed for typing or editing are refused.
        await Click(dialog, AddButton(dialog, ShortcutCommand.NewQuery));
        Assert.Equal(ShortcutCommand.NewQuery, vm.Recording?.Command);
        await Press(dialog, PhysicalKey.Escape);
        Assert.True(vm.Recording is null && dialog.IsVisible);
        await Click(dialog, AddButton(dialog, ShortcutCommand.NewQuery));
        foreach (var (key, modifiers) in new[] { (PhysicalKey.K, RawInputModifiers.None), (PhysicalKey.Enter, RawInputModifiers.Shift), (PhysicalKey.C, Ctrl), (PhysicalKey.F3, RawInputModifiers.None) })
        {
            vm.Error = null;
            await Press(dialog, key, modifiers);
            Assert.True(vm.Error is not null && vm.Recording is not null, key.ToString());
        }
        await RenderTests.Capture(dialog, "31-shortcuts-refused");
        await Press(dialog, PhysicalKey.ControlLeft, Ctrl);
        await Press(dialog, PhysicalKey.K, Ctrl);
        Assert.Null(vm.Recording);
        Assert.Null(vm.Error);
        Assert.Equal(2, Row(vm, ShortcutCommand.NewQuery).Keys.Count);

        // Leaving the button stops recording.
        await Click(dialog, AddButton(dialog, ShortcutCommand.Run));
        await Press(dialog, PhysicalKey.Tab);
        Assert.Null(vm.Recording);

        // Keys in use move, and the dialog says so.
        await Click(dialog, AddButton(dialog, ShortcutCommand.Suggest));
        await Press(dialog, PhysicalKey.W, Ctrl);
        Assert.Contains("Close tab", vm.Note);
        Assert.True(Row(vm, ShortcutCommand.CloseTab).HasNoKeys);
        vm.RemoveCommand.Execute(Row(vm, ShortcutCommand.NewQuery).Keys[0]);
        await RenderTests.Capture(dialog, "32-shortcuts-changed");

        await Press(window, PhysicalKey.K, Ctrl);
        Assert.Empty(w.Main.Tabs); // not saved yet
        await vm.OkAsync();
        await Until(() => !dialog.IsVisible);

        await Press(window, PhysicalKey.N, Ctrl);
        Assert.Empty(w.Main.Tabs);
        await Press(window, PhysicalKey.K, Ctrl);
        var tab = Assert.IsType<QueryTabVm>(Assert.Single(w.Main.Tabs));
        var area = window.GetVisualDescendants().OfType<TextEditor>().First(e => e.IsEffectivelyVisible).TextArea;
        area.Focus();
        await Press(window, PhysicalKey.W, Ctrl);
        Assert.Same(tab, Assert.Single(w.Main.Tabs));
        Assert.NotEmpty(window.GetVisualDescendants().OfType<AvaloniaEdit.CodeCompletion.CompletionList>());

        var saved = new AppStorage(w.Folder).LoadSettings().Shortcuts!;
        Assert.Equal(["CloseTab", "NewQuery", "Suggest"], saved.Keys.Order());
        var loaded = new Shortcuts(saved);
        Assert.All(Shortcuts.Commands, c => Assert.Equal(w.Main.Shortcuts[c], loaded[c]));
        window.Hide();
    }

    [AvaloniaFact]
    public void Resetting_takes_the_default_keys_back()
    {
        Dictionary<string, string[]>? saved = new() { ["Run"] = [] };
        var vm = new ShortcutsVm(new Shortcuts(new Dictionary<string, string[]> { ["Run"] = ["Control+N"], ["NewQuery"] = [] }), s => saved = s);
        Assert.Equal("", new Shortcuts(saved).RunHint);
        vm.ResetCommand.Execute(Row(vm, ShortcutCommand.NewQuery));
        Assert.False(Row(vm, ShortcutCommand.NewQuery).IsChanged);
        Assert.True(Row(vm, ShortcutCommand.Run).HasNoKeys);
        vm.ResetAllCommand.Execute(null);
        vm.OkCommand.Execute(null);
        Assert.Null(saved);
        Assert.Equal(" (F5 or Ctrl+Enter)", new Shortcuts(saved).RunHint);
    }

    [AvaloniaFact]
    public void Unusable_settings_are_skipped_and_every_key_survives_saving()
    {
        var shortcuts = new Shortcuts(new Dictionary<string, string[]> { ["Run"] = ["nonsense", "", "K", "Control+C", null!, "Control+W"], ["CloseTab"] = null!, ["Unknown"] = ["F9"] });
        Assert.Equal([new KeyGesture(Key.W, KeyModifiers.Control)], shortcuts[ShortcutCommand.Run]);
        Assert.Empty(shortcuts[ShortcutCommand.CloseTab]); // its default now belongs to Run
        foreach (var key in new[] { Key.D1, Key.OemPlus, Key.Add, Key.OemComma, Key.PageDown, Key.F12, Key.Enter, Key.OemQuestion })
        {
            var gesture = Shortcuts.Create(key, KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift | KeyModifiers.Meta);
            Assert.Equal([gesture], new Shortcuts(Shortcuts.ToSaved([(ShortcutCommand.Run, [gesture])]))[ShortcutCommand.Run]);
        }
    }

    [AvaloniaFact]
    public async Task Explorer_and_results_use_the_chosen_keys_instead_of_the_built_in_ones()
    {
        var (w, window) = await OpenAsync();
        await using var _ = w;
        w.Main.Shortcuts = new(new Dictionary<string, string[]>
        {
            ["OpenItem"] = ["O"], ["ToggleItem"] = ["Control+E"], ["EditCell"] = ["Enter"], ["Copy"] = ["F8"], ["DeleteRows"] = ["Control+Delete"]
        });
        var tree = window.GetVisualDescendants().OfType<TreeView>().Single();
        async Task Select(NodeVm node)
        {
            w.Main.SelectedNode = node;
            await Settle();
            tree.TreeContainerFromItem(node)!.Focus();
        }
        var keyspace = w.Main.Tree[0].Children.Single(k => k.Title == w.Keyspace);
        w.Main.Tree[0].IsExpanded = true;
        await Select(keyspace);
        await Press(window, PhysicalKey.Enter);
        await Press(window, PhysicalKey.Space);
        Assert.False(keyspace.IsExpanded);
        await Press(window, PhysicalKey.E, Ctrl);
        Assert.True(keyspace.IsExpanded);
        await Press(window, PhysicalKey.O); // nothing to open, so it folds, as Enter does
        Assert.False(keyspace.IsExpanded);
        keyspace.IsExpanded = keyspace.Children[0].IsExpanded = true;
        await Select(keyspace.Children[0].Children.Single(t => t.Title == "people"));
        w.Server.Rows["people"] = [[1, "ada@example.org", "Ada"]];
        await Press(window, PhysicalKey.Enter);
        Assert.Empty(w.Main.Tabs);
        await Press(window, PhysicalKey.O);
        var tab = Assert.IsType<TableTabVm>(Assert.Single(w.Main.Tabs));
        await Settle();

        await Click(window, window.GetVisualDescendants().OfType<DataGridCell>().First(c => c.IsEffectivelyVisible && c.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Ada")));
        object? Focused() => TopLevel.GetTopLevel(window)!.FocusManager!.GetFocusedElement();
        await Press(window, PhysicalKey.F2);
        Assert.IsNotType<TextBox>(Focused());
        await Press(window, PhysicalKey.Enter);
        Assert.IsType<TextBox>(Focused());
        window.KeyTextInput("Grace");
        await Press(window, PhysicalKey.Enter); // accepts, as always
        Assert.Equal("Grace", tab.Rows[0].Cells[2].Text);
        await Press(window, PhysicalKey.C, Ctrl);
        Assert.Null(w.Dialogs.Copied);
        await Press(window, PhysicalKey.F8);
        Assert.Equal("Grace", w.Dialogs.Copied);
        await Press(window, PhysicalKey.Delete);
        Assert.False(tab.Rows[0].IsDeleted);
        await Press(window, PhysicalKey.Delete, Ctrl);
        Assert.True(tab.Rows[0].IsDeleted);
        window.Hide();
    }

    [AvaloniaFact]
    public void Keys_clash_only_where_both_commands_work()
    {
        var vm = new ShortcutsVm(new Shortcuts(), _ => { });
        void Record(ShortcutCommand command, Key key, KeyModifiers modifiers = KeyModifiers.None) { vm.RecordCommand.Execute(Row(vm, command)); vm.Press(key, modifiers); }
        Record(ShortcutCommand.EditCell, Key.Enter); // also opens Explorer items
        Assert.Null(vm.Note);
        Assert.False(Row(vm, ShortcutCommand.OpenItem).HasNoKeys);
        Record(ShortcutCommand.RunAll, Key.F2);
        Assert.Contains("Edit cell", vm.Note);
        Assert.Equal([new KeyGesture(Key.Enter)], Row(vm, ShortcutCommand.EditCell).Gestures);
        Record(ShortcutCommand.OpenItem, Key.Down);
        Assert.NotNull(vm.Error);
    }
}
