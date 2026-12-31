using System.Windows;
using Halyard.App;
using Halyard.Logging;
using Halyard.Updates;
using Microsoft.Extensions.Logging;

namespace Halyard.WpfSample;

public partial class App : Application
{
    private ILoggerFactory? _logs;
    private SingleInstance? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        // First thing: if this start follows an update, wait for the old version to close and delete it.
        var updated = AppUpdater.FinishUpdate(e.Args);
        base.OnStartup(e);

        // Then: already open? The other one comes to the front and this one closes.
        _instance = SingleInstance.Start("HalyardWpfSample", e.Args);
        if (!_instance.IsFirst)
        {
            Shutdown();
            return;
        }

        // The console is on by default here, to try it. A real app would do the opposite.
        _logs = HalyardLog.Create(new() { AppName = "HalyardWpfSample", Console = !e.Args.Contains("--no-console") });
        var window = new MainWindow(_logs.CreateLogger("Sample"), updated);
        window.Show();
        _instance.Activated += window.StartedAgain;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _logs?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
