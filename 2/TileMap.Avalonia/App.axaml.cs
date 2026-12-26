using System;
using System.IO;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using AvaloniaWebView;

namespace TileMapAvalonia;

public partial class App : Application
{
    public static AppConfig Config { get; private set; } =
        AppConfig.Load(Directory.GetCurrentDirectory());

    public static void ReloadConfig() => Config = AppConfig.Load(Config.Directory);

    public override void RegisterServices()
    {
        base.RegisterServices();
        AvaloniaWebViewBuilder.Initialize(default);
    }

    public override void Initialize()
    {
        Config = AppConfig.Load(Directory.GetCurrentDirectory());
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
