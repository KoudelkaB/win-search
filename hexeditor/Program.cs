using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace HexEditor;

internal sealed class App : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect()
            .With(new X11PlatformOptions { WmClass = "hex-editor" });
        if (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            builder = builder.With(new WaylandPlatformOptions { AppId = "io.github.koudelkab.HexEditor" })
                .UseWaylandWithFallback();
        return builder.StartWithClassicDesktopLifetime(args);
    }

    public override void Initialize()
    {
        // Only the companion process receives the File Search Manager window's theme.
        RequestedThemeVariant = Environment.GetEnvironmentVariable("WIN_SEARCH_HEX_THEME") switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new EditorWindow(desktop.Args ?? []);
        base.OnFrameworkInitializationCompleted();
    }
}
