![Halyard: self-update, logging and single instance for .NET desktop apps in one exe](https://raw.githubusercontent.com/ghiboz/Halyard/main/assets/banner.png)

[![NuGet](https://img.shields.io/nuget/v/Halyard?logo=nuget&label=NuGet&color=34679A)](https://www.nuget.org/packages/Halyard)
[![Downloads](https://img.shields.io/nuget/dt/Halyard?label=downloads&color=34679A)](https://www.nuget.org/packages/Halyard)
[![Publish](https://github.com/ghiboz/Halyard/actions/workflows/publish.yml/badge.svg)](https://github.com/ghiboz/Halyard/actions/workflows/publish.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet)](https://dotnet.microsoft.com)
[![License: MIT](https://img.shields.io/badge/license-MIT-green)](https://github.com/ghiboz/Halyard/blob/main/LICENSE)

Self-update, logging and single instance for .NET desktop apps shipped as **a single exe**.
No installer, no update server: publish a GitHub release and your users get it.

| Package | Version | Downloads | What it does | Dependencies |
| --- | --- | --- | --- | --- |
| `Halyard.Updates` | [![NuGet](https://img.shields.io/nuget/v/Halyard.Updates?label=&color=34679A)](https://www.nuget.org/packages/Halyard.Updates) | ![Downloads](https://img.shields.io/nuget/dt/Halyard.Updates?label=&color=34679A) | Finds, downloads, verifies and installs new versions | none |
| `Halyard.Logging` | [![NuGet](https://img.shields.io/nuget/v/Halyard.Logging?label=&color=34679A)](https://www.nuget.org/packages/Halyard.Logging) | ![Downloads](https://img.shields.io/nuget/dt/Halyard.Logging?label=&color=34679A) | Daily log files with clean-up, optional console | `Microsoft.Extensions.Logging` |
| `Halyard.App` | [![NuGet](https://img.shields.io/nuget/v/Halyard.App?label=&color=34679A)](https://www.nuget.org/packages/Halyard.App) | ![Downloads](https://img.shields.io/nuget/dt/Halyard.App?label=&color=34679A) | Single instance: a second start tells the first one and closes | none |

```
dotnet add package Halyard.Updates
dotnet add package Halyard.Logging
dotnet add package Halyard.App
```

Or `Halyard`, which installs them all. The packages are independent. None has any UI, so they work with WPF, WinForms, Avalonia and console apps.
They need .NET 10. Updates are made for Windows.

## Updates

```csharp
using Halyard.Updates;

// First thing at startup, before any single-instance check:
AppUpdater.FinishUpdate(args);

// Then, on the UI thread:
var updates = new UpdateMonitor(new AppUpdater(new GitHubReleasesSource("owner", "repo", "App.exe")));
updates.Ready += release => ShowMessage($"Version {release.Version} is ready");
updates.Start();          // checks after 15 seconds, then every 3 hours

// When the user clicks "Restart to update":
if (updates.Restart()) CloseTheApp();

// Or when the app closes; the new version starts next time:
updates.ApplyOnExit();
```

`UpdateMonitor` never restarts the app by itself. Its `Mode` can be:

- `Automatic`: downloads in the background, then raises `Ready`;
- `NotifyOnly`: only raises `Found`; call `DownloadAsync` when the user agrees;
- `Disabled`: no scheduled checks, for example in a Microsoft Store build.

Use `AppUpdater` directly if you want to drive each step yourself.

### Publishing a version

Create a GitHub release in a public repository and attach the exe. The version is read from the release
title (`0.3.1`, `App 0.3.1`) or, if there is none, from the tag (`v0.3.1`), and must match the file version
of the exe. Drafts are ignored.

**Pre-releases are ignored too**, unless you ask for them. If all your releases are marked as pre-releases, users get
no updates without this:

```csharp
new GitHubReleasesSource("owner", "repo", "App.exe", includePrereleases: true)
UpdateSource.Parse("github:owner/repo/App.exe", includePrereleases: true)   // the same, from a setting
```

GitHub allows 60 requests per hour per IP address without a token, which is plenty for a check every few hours.

Not on GitHub? Put an `update.json` next to the exe on any https site and use `ManifestSource`:

```json
{ "version": "0.3.1", "url": "App.exe", "sha256": "...", "date": "2026-12-30", "notes": "- What changed" }
```

### How it works

1. The new exe is downloaded next to the running one, as `App.new.exe`.
2. Its SHA-256 and file version are checked. If they are wrong, it is deleted.
3. The running exe is renamed `App.old.exe` (Windows lets you rename a running exe, not overwrite it) and the
   new one takes its name. If that fails, the old one is put back.
4. At the next start `FinishUpdate` waits for the old process to close and deletes the old exe.

Name and folder never change, so shortcuts and "start with Windows" keep working.

### Limits

- The app must be **one file** (`PublishSingleFile`). Other files next to the exe are not updated.
- The folder must be writable. In `Program Files` it is not: `AppUpdater.CanReplace` is false, so send the
  user to the download page.
- The checksum comes from the same place as the exe. It catches damaged downloads, but not a release published
  by someone who got into your GitHub account. Protect the account, and sign your exe if you can.

Need installers, delta updates or many files? Use [Velopack](https://velopack.io).

## Logging

```csharp
using Halyard.Logging;
using Microsoft.Extensions.Logging;

using var logs = HalyardLog.Create(new() { AppName = "App", Console = args.Contains("--console") });
var log = logs.CreateLogger("Main");
log.LogInformation("Started");
```

It writes to `%LOCALAPPDATA%\App\Logs\App-2026-12-30.log`:

```
2026-12-30 13:28:05.120 [INF] Main: Started
```

- One file per day, and a new one above 10 MB. Files older than 14 days are deleted. Both limits are options.
- Every line is written at once, so the last lines before a crash are there.
- If the file cannot be written, the app goes on.
- With `Console = true` a windowed app uses the terminal it was started from, or opens a console window.
  Closing that window closes the app: that is how Windows works.

### Levels

`MinimumLevel` is the least important level to write (default: `Information`). For example everything in Debug
builds and only warnings and errors in Release:

```csharp
var options = new HalyardLogOptions
{
    AppName = "App",
#if DEBUG
    MinimumLevel = LogLevel.Trace,
#else
    MinimumLevel = LogLevel.Warning,
#endif
};
using var logs = HalyardLog.Create(options);
```

With `Warning` you also lose the lines on versions and updates, which help when a user sends you a log.

- `ConsoleLevel` gives the console a level of its own, e.g. everything there and only `Information` in the file.
- Both can change while the app runs, for a "Detailed log" setting: `options.MinimumLevel = LogLevel.Trace;`

Already using `Microsoft.Extensions.Logging`? Call `builder.AddHalyard(options)`.

To log what the updater does:

```csharp
new AppUpdater(source)
{
    Log = (message, error) => log.Log(error is null ? LogLevel.Information : LogLevel.Error, error, "{Message}", message),
}
```

## Single instance

```csharp
using Halyard.App;

AppUpdater.FinishUpdate(args);   // first, if you use Halyard.Updates
using var instance = SingleInstance.Start("App", args);
if (!instance.IsFirst) return;   // already open: the other one has been told

instance.Activated += otherArgs => ShowMainWindow();   // on the UI thread, if added there
```

- One instance per user session. Different users on the same PC do not meet.
- The first instance receives the arguments of the later start, for example a file to open.
- It is also allowed to come to the foreground, which Windows normally denies to an app in the background.
- Starts that arrive while the app is still opening are kept until you add the handler.

## Building

```
dotnet test
dotnet pack -c Release -o artifacts/nuget
```

`samples/Halyard.Sample` is a small console app that updates itself.

To watch an update without publishing anything, run `samples\Halyard.WpfSample\try-update.ps1`. It builds
versions 1.0.0 and 2.0.0 of a WPF app and starts the first. Change the version in its `update.json` to `2.0.0`
and the app updates itself.

### Releasing

Publish a GitHub release with a tag like `v0.1.1`: `.github/workflows/publish.yml` runs the tests and pushes the
packages to nuget.org with that version.

If it fails halfway, fix the problem and start it by hand (Actions > Publish > Run workflow) with the version: packages
already published are skipped. With no version it is only a test.

## License

[MIT](https://github.com/ghiboz/Halyard/blob/main/LICENSE)
