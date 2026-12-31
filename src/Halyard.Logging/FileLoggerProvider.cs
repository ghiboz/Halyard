using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Halyard.Logging;

/// <summary>
/// One file per day, old ones deleted. Every line reaches the file at once, so the last lines before a
/// crash are there. A full disk or a locked file never stops the app: those lines are lost.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly HalyardLogOptions _options;
    private readonly TimeProvider _time;
    private readonly string _folder;
    private readonly Lock _lock = new();
    private FileStream? _stream;
    private DateOnly _day;
    private bool _disposed;

    public FileLoggerProvider(HalyardLogOptions options, TimeProvider? time = null)
    {
        _options = options;
        _time = time ?? TimeProvider.System;
        _folder = Path.GetFullPath(options.ActualFolder);
    }

    /// <summary>The file in use (null = nothing written yet), e.g. for an "Open log" menu item.</summary>
    public string? CurrentFile { get; private set; }

    public ILogger CreateLogger(string categoryName) => new LineLogger(categoryName, _time, () => _options.MinimumLevel, Write);

    private void Write(LogLevel level, DateTimeOffset now, string text)
    {
        lock (_lock)
        {
            if (_disposed) return;
            try
            {
                var day = DateOnly.FromDateTime(now.DateTime);
                if (_stream is null || day != _day || _stream.Length >= _options.MaxFileBytes) Open(day);
                _stream!.Seek(0, SeekOrigin.End); // during an update two versions may be writing
                _stream.Write(Encoding.UTF8.GetBytes(text));
                _stream.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Close(); // try again with the next line
            }
        }
    }

    private void Open(DateOnly day)
    {
        var newDay = day != _day;
        Close();
        Directory.CreateDirectory(_folder);
        for (var part = 0; ; part++)
        {
            var path = Path.Combine(_folder, $"{_options.AppName}-{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}{(part == 0 ? "" : $".{part}")}.log");
            var file = new FileInfo(path);
            if (file.Exists && file.Length >= _options.MaxFileBytes) continue;
            _stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            CurrentFile = path;
            break;
        }
        _day = day;
        if (newDay) DeleteOld(day);
    }

    private void DeleteOld(DateOnly today)
    {
        var oldest = today.AddDays(1 - Math.Max(1, _options.KeepDays));
        var prefix = _options.AppName + "-";
        foreach (var path in Directory.GetFiles(_folder, prefix + "*.log"))
        {
            // Only our own files: the date must come right after the name.
            var rest = Path.GetFileName(path)[prefix.Length..];
            if (rest.Length < 10 || !DateOnly.TryParseExact(rest[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
            if (day >= oldest) continue;
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next time */ }
        }
    }

    private void Close()
    {
        _stream?.Dispose();
        _stream = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            Close();
        }
    }
}
