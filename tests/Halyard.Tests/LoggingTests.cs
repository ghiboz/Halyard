using Halyard.Logging;
using Microsoft.Extensions.Logging;

namespace Halyard.Tests;

public class LoggingTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [Fact]
    public void Writes_at_once_with_level_category_and_exception()
    {
        using var folder = new TempFolder();
        using var provider = new FileLoggerProvider(new() { AppName = "App", Folder = folder.Path }, new Clock());
        provider.CreateLogger("Main").LogError(new InvalidOperationException("boom"), "Failed {Count} times", 3);

        using var stream = new FileStream(provider.CurrentFile!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var text = new StreamReader(stream).ReadToEnd();
        Assert.StartsWith("2026-12-30 12:00:00.000 [ERR] Main: Failed 3 times", text);
        Assert.Contains("boom", text);
    }

    [Fact]
    public void One_file_per_day_and_only_our_old_ones_are_deleted()
    {
        using var folder = new TempFolder();
        var old = folder.File("App-2026-12-01.log", "x");
        var other = folder.File("App-Other-2026-12-01.log", "x");
        var clock = new Clock();
        using (var provider = new FileLoggerProvider(new() { AppName = "App", Folder = folder.Path, KeepDays = 2 }, clock))
        {
            var log = provider.CreateLogger("Main");
            log.LogInformation("day 1");
            Assert.False(File.Exists(old));
            clock.Now = clock.Now.AddDays(1);
            log.LogInformation("day 2");
            Assert.True(File.Exists(folder.File("App-2026-12-30.log")));
            clock.Now = clock.Now.AddDays(1);
            log.LogInformation("day 3");
        }
        Assert.False(File.Exists(folder.File("App-2026-12-30.log")));
        Assert.True(File.Exists(folder.File("App-2026-12-31.log")));
        Assert.True(File.Exists(folder.File("App-2027-01-01.log")));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void A_big_file_goes_on_in_another()
    {
        using var folder = new TempFolder();
        using var provider = new FileLoggerProvider(new() { AppName = "App", Folder = folder.Path, MaxFileBytes = 10 }, new Clock());
        var log = provider.CreateLogger("Main");
        log.LogInformation("one");
        log.LogInformation("two");
        Assert.True(File.Exists(folder.File("App-2026-12-30.1.log")));
    }

    [Fact]
    public void A_folder_that_cannot_be_used_does_not_throw()
    {
        using var folder = new TempFolder();
        var file = folder.File("not-a-folder", "x");
        using var provider = new FileLoggerProvider(new() { AppName = "App", Folder = file });
        provider.CreateLogger("Main").LogInformation("lost");
        Assert.Null(provider.CurrentFile);
    }

    [Fact]
    public void The_level_can_change_while_running()
    {
        using var folder = new TempFolder();
        var options = new HalyardLogOptions { AppName = "App", Folder = folder.Path };
        using (var factory = HalyardLog.Create(options))
        {
            var log = factory.CreateLogger("Main");
            log.LogDebug("before");
            Assert.False(log.IsEnabled(LogLevel.Debug));
            options.MinimumLevel = LogLevel.Trace;
            Assert.True(log.IsEnabled(LogLevel.Trace));
            log.LogDebug("detailed");
            options.MinimumLevel = LogLevel.Error;
            log.LogWarning("after");
        }
        var text = File.ReadAllText(Directory.GetFiles(folder.Path)[0]);
        Assert.Contains("[DBG] Main: detailed", text);
        Assert.DoesNotContain("before", text);
        Assert.DoesNotContain("after", text);
    }

    [Fact]
    public void The_console_can_have_its_own_level()
    {
        var options = new HalyardLogOptions { AppName = "App", MinimumLevel = LogLevel.Warning };
        using var provider = new ConsoleLoggerProvider(options);
        var log = provider.CreateLogger("Main");
        Assert.False(log.IsEnabled(LogLevel.Information)); // the same as the file
        options.ConsoleLevel = LogLevel.Debug;
        Assert.True(log.IsEnabled(LogLevel.Debug));
        Assert.False(log.IsEnabled(LogLevel.Trace));
    }

    [Fact]
    public void In_an_app_with_its_own_logging_the_other_loggers_keep_their_filters()
    {
        using var folder = new TempFolder();
        using (var factory = LoggerFactory.Create(b => b
            .AddHalyard(new() { AppName = "App", Folder = folder.Path, MinimumLevel = LogLevel.Debug })
            .AddFilter("Noisy", LogLevel.Error)))
        {
            factory.CreateLogger("Noisy.Part").LogWarning("no");
            factory.CreateLogger("Main").LogDebug("yes");
        }
        var text = File.ReadAllText(Directory.GetFiles(folder.Path)[0]);
        Assert.Contains("Main: yes", text);
        Assert.DoesNotContain("Noisy", text);
    }

    [Fact]
    public void The_factory_applies_the_minimum_level_and_closes_the_file()
    {
        using var folder = new TempFolder();
        ILogger log;
        using (var factory = HalyardLog.Create(new() { AppName = "App", Folder = folder.Path, MinimumLevel = LogLevel.Warning }))
        {
            log = factory.CreateLogger("Main");
            log.LogInformation("no");
            log.LogWarning("yes");
        }
        log.LogWarning("too late"); // disposing the factory must close the file
        var text = File.ReadAllText(Directory.GetFiles(folder.Path)[0]);
        Assert.Contains("yes", text);
        Assert.DoesNotContain("Main: no", text);
        Assert.DoesNotContain("too late", text);
    }
}
