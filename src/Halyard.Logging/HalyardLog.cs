using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Halyard.Logging;

public sealed class HalyardLogOptions
{
    /// <summary>Name of the app: the start of the file names and, by default, the folder in %LOCALAPPDATA%.</summary>
    public required string AppName { get; init; }

    /// <summary>Folder of the log files (null = %LOCALAPPDATA%\AppName\Logs).</summary>
    public string? Folder { get; init; }

    /// <summary>
    /// The least important level to write: Trace = everything, Warning = only warnings and errors. Can be
    /// changed while the app runs, e.g. by a "Detailed log" setting: it works at once, for every logger.
    /// </summary>
    public LogLevel MinimumLevel { get; set; } = LogLevel.Information;

    /// <summary>A different level for the console (null = the same as <see cref="MinimumLevel"/>). Can be changed while the app runs.</summary>
    public LogLevel? ConsoleLevel { get; set; }

    /// <summary>Also write to the console. An app with no console (WPF, WinForms…) gets one: see <see cref="ConsoleWindow"/>.</summary>
    public bool Console { get; init; }

    /// <summary>Days of logs to keep, today included.</summary>
    public int KeepDays { get; init; } = 14;

    /// <summary>Above this size the day goes on in a new file ("App-2026-12-30.1.log").</summary>
    public long MaxFileBytes { get; init; } = 10 * 1024 * 1024;

    internal string ActualFolder => Folder ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName, "Logs");
}

public static class HalyardLog
{
    /// <summary>A ready-to-use logger factory. Dispose it when the app closes.</summary>
    public static ILoggerFactory Create(HalyardLogOptions options) =>
        // The factory lets everything through: file and console look at the options, which can change.
        LoggerFactory.Create(builder => builder.AddHalyard(options).SetMinimumLevel(LogLevel.Trace));

    /// <summary>
    /// For apps that already use Microsoft.Extensions.Logging (or the generic host). The filters of the app
    /// come first: levels changed while it runs cannot go below the ones it started with.
    /// </summary>
    public static ILoggingBuilder AddHalyard(this ILoggingBuilder builder, HalyardLogOptions options)
    {
        var console = options.Console ? options.ConsoleLevel ?? options.MinimumLevel : options.MinimumLevel;
        builder.SetMinimumLevel(console < options.MinimumLevel ? console : options.MinimumLevel);
        // Created by the container, not here: it only disposes (and so closes the file of) what it creates.
        builder.Services.AddSingleton<ILoggerProvider>(_ => new FileLoggerProvider(options));
        if (options.Console)
        {
            ConsoleWindow.Open();
            builder.Services.AddSingleton<ILoggerProvider>(_ => new ConsoleLoggerProvider(options));
        }
        return builder;
    }
}
