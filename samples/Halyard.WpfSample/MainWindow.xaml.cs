using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using Halyard.Updates;
using Microsoft.Extensions.Logging;

namespace Halyard.WpfSample;

/// <summary>
/// Shows every step of an update. The "website" is the server folder next to the exe (see
/// <see cref="LocalServer"/>): change the version in its update.json and watch what happens.
/// </summary>
public partial class MainWindow : Window
{
    private readonly ILogger _log;
    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "server");
    private readonly LocalServer? _server;
    private readonly UpdateMonitor? _updates;

    public MainWindow(ILogger log, bool updated)
    {
        InitializeComponent();
        _log = log;

        var version = AppUpdater.FileVersionOf(Environment.ProcessPath!);
        VersionText.Text = $"Version {version}";
        Write($"Version {version} started{(updated ? " after an update" : "")}.", null);

        if (!AppUpdater.IsPublishedSingleFile || !Directory.Exists(_folder))
        {
            Commands.IsEnabled = false;
            StatusText.Text = "Updates need the published exe: run try-update.ps1 in the folder of the sample.";
            return;
        }

        try
        {
            _server = new LocalServer(_folder);
        }
        catch (HttpListenerException ex)
        {
            Commands.IsEnabled = false;
            StatusText.Text = "The local server did not start. Is the sample already running?";
            Write("The local server did not start.", ex);
            return;
        }

        // Every 10 seconds, to see a change at once. A real app is fine with the default (3 hours).
        _updates = new UpdateMonitor(
            new AppUpdater(new ManifestSource(_server.Manifest)) { Log = Write },
            new() { FirstCheck = TimeSpan.FromSeconds(2), Interval = TimeSpan.FromSeconds(10) });
        _updates.Changed += Refresh;

        ModeBox.ItemsSource = Enum.GetValues<UpdateMode>();
        ModeBox.SelectedItem = _updates.Mode;
        Refresh();
        _updates.Start();
    }

    private void Refresh()
    {
        if (_updates is null) return;
        var version = _updates.Available?.Version;
        StatusText.Text = _updates.State switch
        {
            UpdateState.Available => $"Version {version} is available.",
            UpdateState.Downloading => $"Downloading version {version}...",
            UpdateState.Ready => $"Version {version} is ready: restart now, or close the app and open it again.",
            UpdateState.Installed => $"Version {version} is in place.",
            _ => "Up to date.",
        };
        ErrorText.Text = _updates.LastError?.Message ?? "";
        DownloadBar.Value = _updates.Progress ?? 0;
        DownloadButton.IsEnabled = _updates.State == UpdateState.Available;
        RestartButton.IsEnabled = _updates.State == UpdateState.Ready;
    }

    private void ModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updates is not null && ModeBox.SelectedItem is UpdateMode mode) _updates.Mode = mode;
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        try { await _updates!.CheckAsync(); }
        catch (Exception) { /* shown by Refresh, from LastError */ }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        try { await _updates!.DownloadAsync(); }
        catch (Exception) { /* shown by Refresh, from LastError */ }
    }

    private void Restart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_updates!.Restart()) Application.Current.Shutdown();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            ErrorText.Text = ex.Message;
        }
    }

    private void Edit_Click(object sender, RoutedEventArgs e) =>
        Process.Start("notepad.exe", $"\"{Path.Combine(_folder, "update.json")}\"");

    /// <summary>The app was started again while open: to the front.</summary>
    public void StartedAgain(string[] args)
    {
        Write($"Started again{(args.Length == 0 ? "" : " with: " + string.Join(' ', args))}.", null);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>To the log (file and console) and to the window. Called on any thread.</summary>
    private void Write(string message, Exception? error)
    {
        _log.Log(error is null ? LogLevel.Information : LogLevel.Error, error, "{Message}", message);
        Dispatcher.BeginInvoke(() =>
        {
            LogBox.AppendText($"{DateTime.Now:HH:mm:ss} {message}{(error is null ? "" : " " + error.Message)}{Environment.NewLine}");
            LogBox.ScrollToEnd();
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _updates?.ApplyOnExit(); // the new version starts next time
        _updates?.Dispose();
        _server?.Dispose();
    }
}
