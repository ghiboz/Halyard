using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Halyard.App;

/// <summary>
/// Keeps one instance of the app per user session. The first start owns a named mutex; a later start
/// finds it taken, sends its arguments to the first one through a named pipe and should then close.
/// <code>
/// AppUpdater.FinishUpdate(args);                          // first: after an update the old version is still closing
/// using var instance = SingleInstance.Start("MyApp", args);
/// if (!instance.IsFirst) return;
/// instance.Activated += otherArgs => ShowMainWindow();
/// </code>
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const int MaxMessageBytes = 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly Mutex? _mutex;
    private readonly string _pipe;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lock = new();
    private readonly List<string[]> _waiting = [];
    private readonly List<(Action<string[]> Handler, SynchronizationContext? Context)> _handlers = [];
    private bool _disposed;

    private SingleInstance(string id, string[] args)
    {
        // Pipes are visible to the whole PC, unlike "Local\" mutexes: session and user go in the name.
        _pipe = $"{id}.{Process.GetCurrentProcess().SessionId}.{Environment.UserName}";
        var mutex = new Mutex(initiallyOwned: false, @"Local\" + id, out var isFirst);
        IsFirst = isFirst;
        if (isFirst)
        {
            _mutex = mutex; // the name is taken as long as this is open
            _ = Task.Run(ListenAsync);
        }
        else
        {
            mutex.Dispose();
            NotifiedFirst = Notify(args);
        }
    }

    /// <summary>To call at startup, before opening any window.</summary>
    /// <param name="id">Name of the app, always the same in every version. No backslashes.</param>
    /// <param name="args">Arguments of this start: the first instance receives them in <see cref="Activated"/>.</param>
    public static SingleInstance Start(string id, string[] args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(args);
        if (id.Contains('\\') || id.Contains('/')) throw new ArgumentException("The id cannot contain slashes.", nameof(id));
        return new SingleInstance(id, args);
    }

    /// <summary>False: the app is already running, this process should close.</summary>
    public bool IsFirst { get; }

    /// <summary>
    /// For a later start: whether the first instance was told. False if it did not answer, e.g. because it is
    /// closing, is stuck or runs as administrator.
    /// </summary>
    public bool NotifiedFirst { get; }

    /// <summary>
    /// The app was started again, with these arguments: bring the window to the front, open the file...
    /// On Windows this process is allowed to come to the foreground. Raised on the synchronization context where
    /// the handler was added (the UI thread), otherwise on a pool thread. Starts that arrive before the
    /// first handler are kept for it.
    /// </summary>
    public event Action<string[]>? Activated
    {
        add
        {
            if (value is null) return;
            string[][] waiting;
            var entry = (value, SynchronizationContext.Current);
            lock (_lock)
            {
                _handlers.Add(entry);
                waiting = [.. _waiting];
                _waiting.Clear();
            }
            foreach (var args in waiting) Raise(entry, args);
        }
        remove
        {
            lock (_lock)
            {
                var index = _handlers.FindLastIndex(h => h.Handler == value);
                if (index >= 0) _handlers.RemoveAt(index);
            }
        }
    }

    /// <summary>To call when the app closes: from now on a new start is a first one.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _stop.Cancel();
        _mutex?.Dispose();
    }

    // --- First instance -----------------------------------------------------------------------------

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(_pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                // The same pipe for every start: closing and reopening it could lose one that arrives in between.
                while (true)
                {
                    await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    timeout.CancelAfter(Timeout); // a client that says nothing must not block the others
                    try
                    {
                        if (await ReadAsync(server, timeout.Token).ConfigureAwait(false) is { } args) Dispatch(args);
                    }
                    catch (OperationCanceledException) when (!_stop.IsCancellationRequested) { }
                    server.Disconnect();
                }
            }
            catch (OperationCanceledException) { /* closing */ }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The client went away, or the pipe is not free yet.
                try { await Task.Delay(200, _stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private void Dispatch(string[] args)
    {
        (Action<string[]>, SynchronizationContext?)[] handlers;
        lock (_lock)
        {
            if (_disposed) return;
            if (_handlers.Count == 0)
            {
                _waiting.Add(args);
                return;
            }
            handlers = [.. _handlers];
        }
        foreach (var handler in handlers) Raise(handler, args);
    }

    private static void Raise((Action<string[]> Handler, SynchronizationContext? Context) entry, string[] args)
    {
        // Never on the listening loop: a slow handler would keep other starts waiting.
        if (entry.Context is { } context) context.Post(_ => entry.Handler(args), null);
        else ThreadPool.QueueUserWorkItem(_ => entry.Handler(args));
    }

    // --- Later instance -----------------------------------------------------------------------------

    private bool Notify(string[] args)
    {
        try
        {
            // On this thread, which has nothing else to do: ConnectAsync would keep one of the pool busy waiting.
            using var client = new NamedPipeClientStream(".", _pipe, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            client.Connect(Timeout);
            // Windows lets only the app in use change the foreground window: that is this process, just started
            // by the user, which passes the right on.
            if (OperatingSystem.IsWindows() && GetNamedPipeServerProcessId(client.SafePipeHandle, out var first))
                AllowSetForegroundWindow(first);
            using var timeout = new CancellationTokenSource(Timeout); // the first instance may be stuck
            client.WriteAsync(Encode(args), timeout.Token).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // --- Message: number of arguments, then each one with its length ----------------------------------

    private static byte[] Encode(string[] args)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(args.Length);
            foreach (var arg in args) writer.Write(arg);
        }
        return stream.ToArray();
    }

    private static async Task<string[]?> ReadAsync(Stream source, CancellationToken ct)
    {
        using var message = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            message.Write(buffer, 0, read);
            if (message.Length > MaxMessageBytes) return null;
        }

        try
        {
            message.Position = 0;
            using var reader = new BinaryReader(message);
            var count = reader.ReadInt32();
            if (count < 0 || count > message.Length) return null;
            var args = new string[count];
            for (var i = 0; i < count; i++) args[i] = reader.ReadString();
            return args;
        }
        catch (Exception ex) when (ex is EndOfStreamException or FormatException or IOException)
        {
            return null; // not one of ours
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
