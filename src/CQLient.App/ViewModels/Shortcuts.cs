using Avalonia;
using Avalonia.Input;

namespace CQLient.App.ViewModels;

/// <summary>What a shortcut can do. The names are written to the settings file.</summary>
public enum ShortcutCommand { Run, RunAll, Suggest, NewQuery, CloseTab, SaveSession, OpenSession, OpenItem, ToggleItem, EditCell, Copy, DeleteRows }

/// <summary>Where a shortcut works.</summary>
public enum ShortcutScope { Window, Editor, Explorer, Results }

/// <summary>The keys of every command: the user's choices on top of the defaults. No two commands that work in the same place share keys.</summary>
public sealed class Shortcuts
{
    private readonly Dictionary<ShortcutCommand, IReadOnlyList<KeyGesture>> _keys = [];

    /// <param name="saved">Only the commands the user changed. Anything unreadable is skipped.</param>
    public Shortcuts(IReadOnlyDictionary<string, string[]>? saved = null)
    {
        var custom = new Dictionary<ShortcutCommand, IEnumerable<KeyGesture>>();
        foreach (var command in Commands)
            if (saved?.GetValueOrDefault(command.ToString()) is { } texts) custom[command] = texts.Select(Parse).OfType<KeyGesture>().Where(g => Problem(command, g) is null);
        // The user's choices come first, so that a default never takes keys away from them.
        foreach (var command in Commands.OrderBy(c => custom.ContainsKey(c) ? 0 : 1))
            _keys[command] = (custom.GetValueOrDefault(command) ?? Defaults(command)).Distinct()
                .Where(g => !_keys.Any(other => Overlap(command, other.Key) && other.Value.Contains(g))).ToList();
    }

    public static ShortcutScope Scope(ShortcutCommand command) => command switch
    {
        ShortcutCommand.Suggest => ShortcutScope.Editor,
        ShortcutCommand.OpenItem or ShortcutCommand.ToggleItem => ShortcutScope.Explorer,
        ShortcutCommand.EditCell or ShortcutCommand.Copy or ShortcutCommand.DeleteRows => ShortcutScope.Results,
        _ => ShortcutScope.Window
    };

    /// <summary>Whether the same keys could mean both. The Explorer and the results can each use Enter, say.</summary>
    public static bool Overlap(ShortcutCommand a, ShortcutCommand b) => Scope(a) == Scope(b) || Scope(a) == ShortcutScope.Window || Scope(b) == ShortcutScope.Window;

    public static IReadOnlyList<ShortcutCommand> Commands { get; } = Enum.GetValues<ShortcutCommand>();
    public IReadOnlyList<KeyGesture> this[ShortcutCommand command] => _keys[command];
    public bool Matches(ShortcutCommand command, KeyEventArgs e) => this[command].Any(g => g.Matches(e));

    /// <summary>The keys in brackets, to follow a tooltip; empty without keys.</summary>
    public string RunHint => Hint(ShortcutCommand.Run);
    public string RunAllHint => Hint(ShortcutCommand.RunAll);
    private string Hint(ShortcutCommand command) => this[command].Count == 0 ? "" : $" ({string.Join(" or ", this[command].Select(Text))})";

    /// <summary>Ctrl on Windows and Linux, Cmd on macOS.</summary>
    private static KeyModifiers CommandModifier => Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;

    public static IReadOnlyList<KeyGesture> Defaults(ShortcutCommand command) => command switch
    {
        ShortcutCommand.Run => [new(Key.F5), new(Key.Enter, CommandModifier)],
        ShortcutCommand.RunAll => [new(Key.F5, KeyModifiers.Shift)],
        ShortcutCommand.Suggest => [new(Key.Space, KeyModifiers.Control)],
        ShortcutCommand.NewQuery => [new(Key.N, CommandModifier)],
        ShortcutCommand.CloseTab => [new(Key.W, CommandModifier)],
        ShortcutCommand.SaveSession => [new(Key.S, CommandModifier | KeyModifiers.Shift)],
        ShortcutCommand.OpenSession => [new(Key.O, CommandModifier | KeyModifiers.Shift)],
        ShortcutCommand.OpenItem => [new(Key.Enter)],
        ShortcutCommand.ToggleItem => [new(Key.Space)],
        ShortcutCommand.EditCell => [new(Key.F2)],
        ShortcutCommand.Copy => [new(Key.C, CommandModifier)],
        ShortcutCommand.DeleteRows => [new(Key.Delete)],
        _ => []
    };

    public static string Label(ShortcutCommand command) => command switch
    {
        ShortcutCommand.Run => "Run selection, statement or table query",
        ShortcutCommand.RunAll => "Run every statement",
        ShortcutCommand.Suggest => "Show suggestions",
        ShortcutCommand.NewQuery => "New query",
        ShortcutCommand.CloseTab => "Close tab",
        ShortcutCommand.SaveSession => "Save session",
        ShortcutCommand.OpenSession => "Open session",
        ShortcutCommand.OpenItem => "Open or connect",
        ShortcutCommand.ToggleItem => "Expand or collapse",
        ShortcutCommand.EditCell => "Edit cell",
        ShortcutCommand.Copy => "Copy value or selected rows",
        ShortcutCommand.DeleteRows => "Delete rows",
        _ => command.ToString()
    };

    /// <summary>As this system writes it, e.g. with ⌘ on macOS.</summary>
    public static string Text(KeyGesture gesture)
    {
        var text = gesture.ToString("p", null);
        // Keys with two names come out under the less familiar one.
        foreach (var (key, name, familiar) in new[] { (Key.Enter, "Return", "Enter"), (Key.PageDown, "Next", "PageDown"), (Key.PageUp, "Prior", "PageUp") })
            if (gesture.Key == key && text.EndsWith(name)) return text[..^name.Length] + familiar;
        return text;
    }

    /// <summary>What the settings file keeps: only the commands that differ from their defaults.</summary>
    public static Dictionary<string, string[]>? ToSaved(IEnumerable<(ShortcutCommand Command, IReadOnlyList<KeyGesture> Keys)> keys)
    {
        var changed = keys.Where(k => !IsDefault(k.Command, k.Keys)).ToDictionary(k => k.Command.ToString(), k => k.Keys.Select(Write).ToArray());
        return changed.Count == 0 ? null : changed;
    }

    public static bool IsDefault(ShortcutCommand command, IEnumerable<KeyGesture> keys) => Defaults(command).ToHashSet().SetEquals(keys);

    // Plain enum names, the same on every system and for every key.
    private static string Write(KeyGesture gesture) =>
        string.Concat(new[] { KeyModifiers.Control, KeyModifiers.Alt, KeyModifiers.Shift, KeyModifiers.Meta }.Where(m => gesture.KeyModifiers.HasFlag(m)).Select(m => m + "+")) + gesture.Key;

    private static KeyGesture? Parse(string? text)
    {
        var parts = (text ?? "").Split('+');
        var modifiers = KeyModifiers.None;
        foreach (var part in parts[..^1])
        {
            if (!Enum.TryParse<KeyModifiers>(part, true, out var modifier)) return null;
            modifiers |= modifier;
        }
        return Enum.TryParse<Key>(parts[^1], true, out var key) && key != Key.None ? Create(key, modifiers) : null;
    }

    /// <summary>Avalonia treats these number pad keys and their twins as the same key.</summary>
    public static KeyGesture Create(Key key, KeyModifiers modifiers) => new(key switch
    {
        Key.Add => Key.OemPlus, Key.Subtract => Key.OemMinus, Key.Decimal => Key.OemPeriod, _ => key
    }, modifiers);

    /// <summary>Why these keys cannot be used for this command, or null. Shortcuts win over typing, editing and moving around, so those keys stay free.</summary>
    public static string? Problem(ShortcutCommand command, KeyGesture gesture)
    {
        var (key, modifiers) = (gesture.Key, gesture.KeyModifiers);
        var withoutShift = modifiers & ~KeyModifiers.Shift;
        var moves = key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.Tab;
        bool reserved;
        if (Scope(command) is ShortcutScope.Explorer or ShortcutScope.Results)
        {
            // Nothing is typed here, so single keys are fine.
            reserved = withoutShift == KeyModifiers.None && (moves || key is Key.PageUp or Key.PageDown or Key.Escape)
                || withoutShift == CommandModifier && (moves || key == Key.A);
        }
        else
        {
            if (key is not (>= Key.F1 and <= Key.F24) && withoutShift == KeyModifiers.None)
                return $"{Text(gesture)} is needed for typing. Add {(CommandModifier == KeyModifiers.Meta ? "Cmd" : "Ctrl")} or Alt, or use a function key.";
            reserved = withoutShift == KeyModifiers.None && key == Key.F3
                || withoutShift == CommandModifier && (moves || key is Key.A or Key.C or Key.F or Key.V or Key.X or Key.Y or Key.Z or Key.Back or Key.Delete or Key.Insert);
        }
        return reserved || (modifiers == KeyModifiers.Alt && key == Key.F4) ? $"{Text(gesture)} is reserved for editing and moving around." : null;
    }
}
