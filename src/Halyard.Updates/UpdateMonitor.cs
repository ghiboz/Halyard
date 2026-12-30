namespace Halyard.Updates;

/// <summary>What <see cref="UpdateMonitor"/> does when it finds a newer version.</summary>
public enum UpdateMode
{
    /// <summary>Downloads it in the background; the app decides when to install it.</summary>
    Automatic,

    /// <summary>Only says that it exists; <see cref="UpdateMonitor.DownloadAsync"/> is up to the app.</summary>
    NotifyOnly,

    /// <summary>No scheduled checks, e.g. in a Microsoft Store build, which Windows updates by itself.</summary>
    Disabled,
}

/// <summary>Where an update has got to.</summary>
public enum UpdateState { None, Available, Downloading, Ready, Installed }

public sealed class UpdateMonitorOptions
{
    public UpdateMode Mode { get; init; } = UpdateMode.Automatic;
    public TimeSpan FirstCheck { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(3);

    /// <summary>Do nothing on a schedule when started from the IDE or "dotnet run" (default).</summary>
    public bool OnlyWhenPublished { get; init; } = true;
}

/// <summary>
/// Looks for updates shortly after startup and then every few hours, one operation at a time.
/// It never restarts the app by itself. Events are raised on the synchronization context it was
/// created on (the UI thread in WPF, WinForms and Avalonia), otherwise on a pool thread.
/// </summary>
public sealed class UpdateMonitor(AppUpdater updater, UpdateMonitorOptions? options = null) : IDisposable
{
    private readonly UpdateMonitorOptions _options = options ?? new();
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Version? _announced;
    private bool _started;

    public AppUpdater Updater { get; } = updater;

    /// <summary>Can be changed while running, e.g. from the app's settings.</summary>
    public UpdateMode Mode { get; set; } = (options ?? new()).Mode;

    public UpdateState State { get; private set; }

    /// <summary>The newer version (null = none known).</summary>
    public UpdateRelease? Available { get; private set; }

    /// <summary>0–1 while downloading, otherwise null.</summary>
    public double? Progress { get; private set; }

    /// <summary>Why the last operation failed (null = it worked). Show it: silent failures are hard to track down.</summary>
    public Exception? LastError { get; private set; }

    /// <summary>State, progress or error changed.</summary>
    public event Action? Changed;

    /// <summary>A newer version was found (once per version).</summary>
    public event Action<UpdateRelease>? Found;

    /// <summary>The newer version is downloaded and verified: ready to install.</summary>
    public event Action<UpdateRelease>? Ready;

    /// <summary>Starts the scheduled checks.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        if (_options.OnlyWhenPublished && !AppUpdater.IsPublishedSingleFile)
        {
            Updater.Log?.Invoke("Scheduled update checks are off: not a published single-file exe.", null);
            return;
        }
        _ = Task.Run(LoopAsync);
    }

    /// <summary>
    /// Checks now (e.g. from a menu) and, in <see cref="UpdateMode.Automatic"/>, downloads what it finds.
    /// Returns the newer version, or null if up to date. Failures are thrown and also kept in <see cref="LastError"/>.
    /// </summary>
    public async Task<UpdateRelease?> CheckAsync(CancellationToken ct = default)
    {
        await RunAsync(async token =>
        {
            if (State == UpdateState.Installed) return;
            var release = await Updater.CheckAsync(token).ConfigureAwait(false);
            if (release is null)
            {
                Available = null;
                State = UpdateState.None;
            }
            else if (release.Version != Available?.Version)
            {
                Available = release;
                State = await Updater.IsDownloadedAsync(release, token).ConfigureAwait(false) ? UpdateState.Ready : UpdateState.Available;
            }
        }, ct).ConfigureAwait(false);

        if (Available is { } found && found.Version != _announced)
        {
            _announced = found.Version;
            Raise(() => Found?.Invoke(found));
            if (State == UpdateState.Ready) Raise(() => Ready?.Invoke(found));
        }
        if (State == UpdateState.Available && Mode == UpdateMode.Automatic) await DownloadAsync(ct).ConfigureAwait(false);
        return Available;
    }

    /// <summary>Downloads and verifies <see cref="Available"/>. Failures are thrown and kept in <see cref="LastError"/>.</summary>
    /// <exception cref="UnauthorizedAccessException">The exe's folder cannot be written: send the user to the download page.</exception>
    public async Task DownloadAsync(CancellationToken ct = default)
    {
        UpdateRelease? done = null;
        await RunAsync(async token =>
        {
            if (State != UpdateState.Available || Available is not { } release) return;
            if (!Updater.CanReplace) throw new UnauthorizedAccessException("The folder of the app cannot be written.");
            State = UpdateState.Downloading;
            Progress = 0;
            RaiseChanged();
            try
            {
                await Updater.DownloadAsync(release, new Reporter(this), token).ConfigureAwait(false);
                State = UpdateState.Ready;
                done = release;
            }
            finally
            {
                if (State == UpdateState.Downloading) State = UpdateState.Available;
                Progress = null;
            }
        }, ct).ConfigureAwait(false);
        if (done is not null) Raise(() => Ready?.Invoke(done));
    }

    /// <summary>
    /// Installs the downloaded version and starts it. The app must then close.
    /// Returns false if nothing is ready.
    /// </summary>
    /// <exception cref="IOException">The files cannot be swapped: nothing has changed.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">The new version is in place but did not start.</exception>
    public bool Restart(string? extraArguments = null)
    {
        if (State != UpdateState.Ready) return false;
        try
        {
            Updater.ApplyAndRestart(extraArguments: extraArguments);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            State = UpdateState.Installed;
            throw;
        }
        State = UpdateState.Installed;
        return true;
    }

    /// <summary>
    /// To call when the app closes: puts the downloaded version in place, it starts next time.
    /// Never throws for a file problem: it will be tried again at the next exit.
    /// </summary>
    public bool ApplyOnExit()
    {
        if (State != UpdateState.Ready) return false;
        try
        {
            Updater.Apply();
            State = UpdateState.Installed;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastError = ex;
            Updater.Log?.Invoke("The update could not be installed on exit.", ex);
            return false;
        }
    }

    public void Dispose() => _stop.Cancel();

    private async Task LoopAsync()
    {
        try
        {
            await Task.Delay(_options.FirstCheck, _stop.Token).ConfigureAwait(false);
            while (true)
            {
                if (Mode != UpdateMode.Disabled)
                {
                    try { await CheckAsync(_stop.Token).ConfigureAwait(false); }
                    catch (Exception) when (!_stop.IsCancellationRequested) { /* logged and in LastError: try again later */ }
                }
                await Task.Delay(_options.Interval, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* the app is closing */ }
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            await operation(linked.Token).ConfigureAwait(false);
            LastError = null;
        }
        catch (Exception ex) when (!linked.IsCancellationRequested)
        {
            LastError = ex;
            Updater.Log?.Invoke("Update failed.", ex);
            throw;
        }
        finally
        {
            _gate.Release();
            RaiseChanged();
        }
    }

    private void RaiseChanged() => Raise(() => Changed?.Invoke());

    private void Raise(Action action)
    {
        if (_context is null) action();
        else _context.Post(_ => action(), null);
    }

    /// <summary>Progress in steps of 1%: a download reports thousands of times.</summary>
    private sealed class Reporter(UpdateMonitor owner) : IProgress<double>
    {
        private int _percent;

        public void Report(double value)
        {
            var percent = (int)(value * 100);
            if (percent == _percent) return;
            _percent = percent;
            owner.Progress = value;
            owner.RaiseChanged();
        }
    }
}
