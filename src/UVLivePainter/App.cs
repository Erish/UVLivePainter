using Microsoft.UI.Xaml;

namespace UVLivePainter;

/// <summary>Step logging to %LocalAppData%\UVLivePainter\crash.log so a
/// startup failure names the last stage reached.</summary>
public static class StartupLog
{
    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "UVLivePainter", "crash.log");

    public static void Write(string step)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTimeOffset.Now:u} step: {step}\n");
        }
        catch { }
    }

    public static void WriteException(string context, Exception exception)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath,
                $"{DateTimeOffset.Now:u} {context}: {exception}\n\n");
        }
        catch { }
    }
}

public sealed partial class App : Application
{
    public App()
    {
        StartupLog.Write("App ctor start");
        InitializeComponent();
        StartupLog.Write("InitializeComponent done");

        UnhandledException += (_, e) =>
            StartupLog.WriteException("UnhandledException", e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        StartupLog.Write("OnLaunched");
        var window = new MainWindow();
        StartupLog.Write("MainWindow created");
        window.Activate();
        StartupLog.Write("Window activated");
    }
}
