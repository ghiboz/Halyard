using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Halyard.Logging;

public sealed class HalyardLogOptions
{
    /// <summary>Name of the app: the start of the file names and, by default, the folder in %LOCALAPPDATA%.</summary>
    public required string AppName { get; init; }

    /// <summary>Folder of the log files (null = %LOCALAPPDATA%\AppName\Logs).</summary>
    public string? Folder { get; init; }

    public LogLevel MinimumLevel { get; init; } = LogLevel.Information;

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
        LoggerFactory.Create(builder => builder.AddHalyard(options));

    /// <summary>For apps that already use Microsoft.Extensions.Logging (or the generic host).</summary>
    public static ILoggingBuilder AddHalyard(this ILoggingBuilder builder, HalyardLogOptions options)
    {
        builder.SetMinimumLevel(options.MinimumLevel);
        // Created by the container, not here: it only disposes (and so closes the file of) what it creates.
        builder.Services.AddSingleton<ILoggerProvider>(_ => new FileLoggerProvider(options));
        if (options.Console)
        {
            ConsoleWindow.Open();
            builder.Services.AddSingleton<ILoggerProvider>(_ => new ConsoleLoggerProvider());
        }
        return builder;
    }
}
