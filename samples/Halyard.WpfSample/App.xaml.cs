using System.Windows;
using Halyard.Logging;
using Halyard.Updates;
using Microsoft.Extensions.Logging;

namespace Halyard.WpfSample;

public partial class App : Application
{
    private ILoggerFactory? _logs;

    protected override void OnStartup(StartupEventArgs e)
    {
        // First thing: if this start follows an update, wait for the old version to close and delete it.
        var updated = AppUpdater.FinishUpdate(e.Args);
        base.OnStartup(e);

        // The console is on by default here, to try it. A real app would do the opposite.
        _logs = HalyardLog.Create(new() { AppName = "HalyardWpfSample", Console = !e.Args.Contains("--no-console") });
        new MainWindow(_logs.CreateLogger("Sample"), updated).Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _logs?.Dispose();
        base.OnExit(e);
    }
}
