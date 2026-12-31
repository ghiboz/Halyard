using Microsoft.Extensions.Logging;

namespace Halyard.Logging;

/// <summary>The same lines as in the file, on the console; warnings and errors in color.</summary>
/// <param name="options">Levels to write (null = everything).</param>
public sealed class ConsoleLoggerProvider(HalyardLogOptions? options) : ILoggerProvider
{
    public ConsoleLoggerProvider() : this(null) { }

    private static readonly Lock Gate = new();

    public ILogger CreateLogger(string categoryName) => new LineLogger(categoryName, TimeProvider.System,
        () => options is null ? LogLevel.Trace : options.ConsoleLevel ?? options.MinimumLevel, Write);

    private static void Write(LogLevel level, DateTimeOffset now, string text)
    {
        lock (Gate)
        {
            try
            {
                var color = level switch
                {
                    LogLevel.Warning => ConsoleColor.Yellow,
                    LogLevel.Error or LogLevel.Critical => ConsoleColor.Red,
                    _ => (ConsoleColor?)null,
                };
                if (color is null || Console.IsOutputRedirected)
                {
                    Console.Out.Write(text);
                    return;
                }
                Console.ForegroundColor = color.Value;
                Console.Out.Write(text);
                Console.ResetColor();
            }
            catch (IOException) { /* the console is gone */ }
        }
    }

    public void Dispose() { }
}
