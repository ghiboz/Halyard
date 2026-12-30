// A small app that updates itself.
//   Halyard.Sample --source github:owner/repo/App.exe [--console] [--restart]
using Halyard.Logging;
using Halyard.Updates;
using Microsoft.Extensions.Logging;

// First thing: if this start follows an update, wait for the old version to close and delete it.
var updated = AppUpdater.FinishUpdate(args);

using var logs = HalyardLog.Create(new() { AppName = "HalyardSample", Console = args.Contains("--console") });
var log = logs.CreateLogger("Sample");

var index = Array.IndexOf(args, "--source");
if (index < 0 || UpdateSource.Parse(args.ElementAtOrDefault(index + 1)) is not { } source)
{
    Console.WriteLine("Usage: Halyard.Sample --source github:owner/repo/App.exe [--console] [--restart]");
    return 1;
}

var version = typeof(Program).Assembly.GetName().Version!;
log.LogInformation("Version {Version} started{After}.", version, updated ? " after an update" : "");

using var updates = new UpdateMonitor(new AppUpdater(source, version)
{
    Log = (message, error) => log.Log(error is null ? LogLevel.Information : LogLevel.Error, error, "{Message}", message),
});

try
{
    // A real app calls updates.Start() and goes on; here one check is enough.
    var release = await updates.CheckAsync();
    Console.WriteLine(release is null ? $"{version} is up to date." : $"{version} -> {release.Version}");
}
catch (Exception ex)
{
    Console.WriteLine($"The check failed: {ex.Message}");
    return 2;
}

if (args.Contains("--restart")) updates.Restart(string.Join(' ', args.Skip(index).Take(2)) + (args.Contains("--console") ? " --console" : ""));
else updates.ApplyOnExit(); // the new version starts next time
return 0;
