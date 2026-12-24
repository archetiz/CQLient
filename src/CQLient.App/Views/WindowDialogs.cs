using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using CQLient.App.ViewModels;

namespace CQLient.App.Views;

public sealed class WindowDialogs(Window owner) : IDialogs
{
    // Dialogs can open further dialogs, so attach to whichever is on top.
    private Window Top
    {
        get
        {
            var top = owner;
            while (top.OwnedWindows.LastOrDefault(w => w.IsVisible) is { } child) top = child;
            return top;
        }
    }

    public async Task<bool> ShowAsync(DialogVm dialog) => await new DialogWindow { DataContext = dialog }.ShowDialog<bool?>(Top) == true;

    public async Task<string?> PickSaveAsync(string suggestedName, string extension)
    {
        var file = await Top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = suggestedName, DefaultExtension = extension, ShowOverwritePrompt = true, FileTypeChoices = [Type(extension)]
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickOpenAsync(string extension)
    {
        var files = await Top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { FileTypeFilter = [Type(extension), FilePickerFileTypes.All] });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    private static FilePickerFileType Type(string extension) => new(extension.ToUpperInvariant() + " file") { Patterns = ["*." + extension] };

    public async Task CopyAsync(string text)
    {
        if (Top.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }
}

/// <summary>Resolves an icon name such as "Table", given as the value or else as the parameter, to its geometry in App.axaml.</summary>
public sealed class IconConverter : Avalonia.Data.Converters.IValueConverter
{
    public static readonly IconConverter Instance = new();
    public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        Avalonia.Application.Current!.TryGetResource("Icon." + (parameter ?? value), null, out var icon) ? icon : null;
    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
}
