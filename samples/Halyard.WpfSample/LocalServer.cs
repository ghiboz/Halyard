using System.IO;
using System.Net;

namespace Halyard.WpfSample;

/// <summary>A tiny web server for the files of one folder, only reachable from this PC: it plays the part of the website.</summary>
internal sealed class LocalServer : IDisposable
{
    private const string Address = "http://localhost:8099/";
    private readonly HttpListener _listener = new();
    private readonly string _folder;

    /// <exception cref="HttpListenerException">The port is in use.</exception>
    public LocalServer(string folder)
    {
        _folder = folder;
        _listener.Prefixes.Add(Address);
        _listener.Start();
        _ = Task.Run(RunAsync);
    }

    public Uri Manifest { get; } = new(Address + "update.json");

    private async Task RunAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; } // closed

            try
            {
                using var response = context.Response;
                var path = Path.Combine(_folder, Path.GetFileName(context.Request.Url!.LocalPath));
                if (!File.Exists(path))
                {
                    response.StatusCode = (int)HttpStatusCode.NotFound;
                    continue;
                }
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                response.ContentLength64 = file.Length;
                await file.CopyToAsync(response.OutputStream);
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException) { /* the client went away, or the file is being saved */ }
        }
    }

    public void Dispose() => _listener.Close();
}
