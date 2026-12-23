using System.Collections.ObjectModel;
using Avalonia.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CQLient.App.ViewModels;

/// <summary>One combination of keys of a command.</summary>
public sealed record ShortcutKey(ShortcutRow Row, KeyGesture Gesture)
{
    public string Text => Shortcuts.Text(Gesture);
    public string RemoveLabel => $"Remove {Text} from {Row.Label}";
}

/// <summary>The commands that work in one place.</summary>
public sealed record ShortcutGroup(string Title, IReadOnlyList<ShortcutRow> Rows);

public sealed partial class ShortcutRow : ObservableObject
{
    public ShortcutRow(ShortcutCommand command, IEnumerable<KeyGesture> keys)
    {
        Command = command;
        Set(keys);
        Keys.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(IsChanged)); OnPropertyChanged(nameof(HasNoKeys)); };
    }

    public ShortcutCommand Command { get; }
    public string Label => Shortcuts.Label(Command);
    public string AddName => $"Add keys to {Label}";
    public string ResetName => $"Restore the default keys of {Label}";
    public ObservableCollection<ShortcutKey> Keys { get; } = [];
    public IEnumerable<KeyGesture> Gestures => Keys.Select(k => k.Gesture);
    public bool IsChanged => !Shortcuts.IsDefault(Command, Gestures);
    public bool HasNoKeys => Keys.Count == 0;
    /// <summary>Waiting for the user to press the new keys.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AddText))] private bool _isRecording;
    public string AddText => IsRecording ? "Press keys…" : "Add";

    public void Set(IEnumerable<KeyGesture> keys)
    {
        Keys.Clear();
        foreach (var gesture in keys) Keys.Add(new(this, gesture));
    }
}

/// <summary>Lists the commands and lets the user change their keys. Nothing applies until it is saved.</summary>
public sealed partial class ShortcutsVm(Shortcuts current, Action<Dictionary<string, string[]>?> save) : DialogVm("Keyboard shortcuts", "Save")
{
    public override double Width => 740;
    public IReadOnlyList<ShortcutRow> Rows { get; } = Shortcuts.Commands.Select(c => new ShortcutRow(c, current[c])).ToList();
    public IReadOnlyList<ShortcutGroup> Groups => Rows.GroupBy(r => Shortcuts.Scope(r.Command)).OrderBy(g => g.Key).Select(g => new ShortcutGroup(g.Key switch
    {
        ShortcutScope.Editor => "Query editor", ShortcutScope.Explorer => "Explorer", ShortcutScope.Results => "Results", _ => "Everywhere"
    }, g.ToList())).ToList();
    public ShortcutRow? Recording => Rows.FirstOrDefault(r => r.IsRecording);
    /// <summary>What the last change did to another command.</summary>
    [ObservableProperty] private string? _note;

    /// <summary>Starts waiting for keys, or stops if this row already was.</summary>
    [RelayCommand]
    private void Record(ShortcutRow row)
    {
        var start = !row.IsRecording;
        StopRecording();
        (Error, Note) = (null, null);
        row.IsRecording = start;
    }

    public void StopRecording()
    {
        foreach (var row in Rows) row.IsRecording = false;
    }

    /// <summary>Gives the pressed keys to the row being recorded. Unusable ones are explained, and it keeps waiting.</summary>
    public void Press(Key key, KeyModifiers modifiers)
    {
        if (Recording is not { } row) return;
        var gesture = Shortcuts.Create(key, modifiers);
        Error = Shortcuts.Problem(row.Command, gesture);
        if (Error is not null) return;
        StopRecording();
        Note = null;
        if (row.Gestures.Contains(gesture)) return;
        Take(gesture, row);
        row.Keys.Add(new(row, gesture));
    }

    /// <summary>Keys do one thing in one place, so they leave a command they would clash with.</summary>
    private void Take(KeyGesture gesture, ShortcutRow target)
    {
        foreach (var other in Rows.Where(r => r != target && Shortcuts.Overlap(r.Command, target.Command)))
            if (other.Keys.FirstOrDefault(k => k.Gesture.Equals(gesture)) is { } key)
            {
                other.Keys.Remove(key);
                Note = string.Join("\n", new[] { Note, $"{key.Text} moved from “{other.Label}” to “{target.Label}”." }.OfType<string>());
            }
    }

    [RelayCommand]
    private void Remove(ShortcutKey key)
    {
        CancelRecording();
        key.Row.Keys.Remove(key);
    }

    [RelayCommand]
    private void Reset(ShortcutRow row)
    {
        CancelRecording();
        var defaults = Shortcuts.Defaults(row.Command);
        foreach (var gesture in defaults) Take(gesture, row);
        row.Set(defaults);
    }

    [RelayCommand]
    private void ResetAll()
    {
        CancelRecording();
        foreach (var row in Rows) row.Set(Shortcuts.Defaults(row.Command));
    }

    public void CancelRecording()
    {
        StopRecording();
        (Error, Note) = (null, null);
    }

    protected override Task<bool> AcceptAsync()
    {
        save(Shortcuts.ToSaved(Rows.Select(r => (r.Command, (IReadOnlyList<KeyGesture>)r.Gestures.ToList()))));
        return Task.FromResult(true);
    }
}
