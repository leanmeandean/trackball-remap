using System;
using System.IO;
using System.Windows;

namespace TrackballRemap;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            MessageBox.Show(
                "Trackball Remap hit an unexpected error:\n\n" + args.Exception.Message +
                "\n\nA crash log was written next to config.json in %AppData%\\TrackballRemap.",
                "Trackball Remap", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogCrash(ex);
        };
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Config.ConfigStore.ConfigDirectory);
            File.AppendAllText(
                Path.Combine(Config.ConfigStore.ConfigDirectory, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { }
    }
}
