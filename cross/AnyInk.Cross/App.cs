using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace AnyInk.Cross;

public sealed class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        var view = new MainView();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new Window
            {
                Title = "AnyInk",
                Width = 1280, Height = 800,
                Content = view,
                Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://AnyInk.Cross/Assets/icon.png"))),
            };
        else if (ApplicationLifetime is ISingleViewApplicationLifetime single)
            single.MainView = view;
        base.OnFrameworkInitializationCompleted();
    }
}
