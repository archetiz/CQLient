using System.Xml;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;
using CQLient.App.ViewModels;
using CQLient.Core.Cql;

namespace CQLient.App.Views;

/// <summary>Text editor with CQL colours and schema-aware completion, driven by an <see cref="ICqlEditorHost"/>.</summary>
public sealed class CqlEditor : UserControl
{
    private readonly TextEditor _editor = new() { ShowLineNumbers = true, FontSize = 14, Padding = new Thickness(6, 4) };
    private CompletionWindow? _completion;
    private ICqlEditorHost? _vm;

    /// <summary>Take the keyboard focus when shown.</summary>
    public bool AutoFocus { get; set; }

    public CqlEditor()
    {
        Content = _editor;
        _editor.Options.ConvertTabsToSpaces = true;
        _editor.Options.HighlightCurrentLine = false;
        _editor.Bind(TextEditor.FontFamilyProperty, this.GetResourceObservable("Mono"));
        _editor.TextArea.Caret.PositionChanged += (_, _) => { if (_vm is not null) _vm.Caret = _editor.CaretOffset; };
        _editor.TextArea.SelectionChanged += (_, _) => { if (_vm is not null) _vm.Selection = _editor.SelectedText; };
        _editor.TextArea.TextEntered += (_, e) =>
        {
            if (_completion is null && e.Text is { Length: 1 } typed && (char.IsLetter(typed[0]) || typed[0] is '.' or '_')) Complete();
        };
        _editor.TextArea.TextEntering += (_, e) =>
        {
            // Typing past a word keeps what was typed; only Enter and Tab accept a suggestion.
            if (e.Text is { Length: > 0 } text && !CqlTokenizer.IsWordChar(text[0])) _completion?.Close();
        };
        // Before the editor's own keys, since the user can choose any.
        _editor.TextArea.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (_vm?.Shortcuts.Matches(ShortcutCommand.Suggest, e) != true) return;
            e.Handled = true;
            Complete();
        }, RoutingStrategies.Tunnel);
        ActualThemeVariantChanged += (_, _) => ApplyColours();
        AttachedToVisualTree += (_, _) => ApplyColours();
        // After the tab strip has finished selecting the tab, which takes the focus itself.
        Loaded += (_, _) => { if (AutoFocus) Dispatcher.UIThread.Post(() => _editor.TextArea.Focus(), DispatcherPriority.Background); };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.RevealRequested -= Reveal;
        _vm = DataContext as ICqlEditorHost;
        if (_vm is null) return;
        var caret = _vm.Caret;
        _editor.Document = _vm.Document;
        _editor.CaretOffset = Math.Min(caret, _vm.Document.TextLength);
        _vm.RevealRequested += Reveal;
    }

    private void Reveal(int start)
    {
        if (start > _editor.Document.TextLength) return;
        _editor.CaretOffset = start;
        _editor.ScrollTo(_editor.TextArea.Caret.Line, 1);
    }

    private void ApplyColours()
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        using var stream = AssetLoader.Open(new Uri("avares://CQLient/Assets/cql.xshd"));
        using var reader = XmlReader.Create(stream);
        var definition = HighlightingLoader.Load(reader, HighlightingManager.Instance);
        foreach (var (name, light, darkColour) in new[]
        {
            ("Comment", "#5d6970", "#8b989f"), ("String", "#8a4b08", "#e0a86a"), ("Keyword", "#0b5f8a", "#6cb8e6"), ("Type", "#0b6e4f", "#6fcf9f"), ("Number", "#8c2f6b", "#e08cc0")
        })
            definition.GetNamedColor(name).Foreground = new SimpleHighlightingBrush(Color.Parse(dark ? darkColour : light));
        _editor.SyntaxHighlighting = definition;
    }

    private void Complete()
    {
        if (_vm is null) return;
        var result = CqlCompletion.Suggest(_editor.Document.Text, _editor.CaretOffset, _vm.Connection.Schema, _vm.Keyspace);
        if (result.Items.Count == 0) return;
        _completion?.Close();
        var window = new CompletionWindow(_editor.TextArea) { StartOffset = result.Start, MinWidth = 260 };
        foreach (var item in result.Items) window.CompletionList.CompletionData.Add(new Suggestion(item));
        window.Closed += (_, _) => _completion = null;
        _completion = window;
        window.Show();
        window.CompletionList.SelectItem(_editor.Document.GetText(result.Start, _editor.CaretOffset - result.Start));
    }

    private sealed class Suggestion(CompletionItem item) : ICompletionData
    {
        public IImage? Image => null;
        public string Text => item.Text;
        // Same look as the explorer: the name, then its type in small muted text.
        public object Content
        {
            get
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children = { new TextBlock { Text = item.Text, VerticalAlignment = VerticalAlignment.Center } } };
                if (item.Detail.Length > 0)
                    line.Children.Add(new TextBlock { Text = item.Detail, FontSize = 11.5, Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center });
                return line;
            }
        }
        public object? Description => null;
        // Schema names first, then the rest in their own order.
        public double Priority => item.Kind is CompletionKind.Column or CompletionKind.Table ? 1 : 0;
        public void Complete(TextArea textArea, ISegment segment, EventArgs e) => textArea.Document.Replace(segment, item.Text);
    }
}
