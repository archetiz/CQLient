using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using CQLient.App.ViewModels;
using CQLient.App.Views;
using CQLient.Core.Storage;

namespace CQLient.App;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            var main = new MainVm(AppStorage.Default(), new WindowDialogs(window), SecretProtector.ForCurrentPlatform());
            window.Attach(main);
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }

    public void ApplyTheme(string theme) => RequestedThemeVariant = theme switch
    {
        "Light" => ThemeVariant.Light, "Dark" => ThemeVariant.Dark, _ => ThemeVariant.Default
    };
}
