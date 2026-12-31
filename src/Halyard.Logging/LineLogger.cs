using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Halyard.Logging;

/// <summary>Turns a log entry into text: "2026-12-30 13:28:05.120 [INF] Category: message", then the exception.</summary>
internal sealed class LineLogger(string category, TimeProvider time, Func<LogLevel> minimum, Action<LogLevel, DateTimeOffset, string> write) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel level) => level != LogLevel.None && level >= minimum();

    public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(level)) return;
        var now = time.GetLocalNow();
        var text = new StringBuilder()
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(" [").Append(Short(level)).Append("] ")
            .Append(category).Append(": ").AppendLine(formatter(state, exception));
        if (exception is not null) text.AppendLine(exception.ToString());
        write(level, now, text.ToString());
    }

    private static string Short(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        _ => "CRT",
    };
}
