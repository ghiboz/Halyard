using System.Diagnostics;
using System.Security.Cryptography;

namespace Halyard.Updates;

/// <summary>
/// Updates a single-file app in place:
/// <list type="number">
/// <item><see cref="CheckAsync"/> asks the source (GitHub releases or an update.json manifest) whether
/// there is a newer version;</item>
/// <item><see cref="DownloadAsync"/> downloads it next to the exe ("App.new.exe") and checks its SHA-256;</item>
/// <item><see cref="Apply"/> swaps the files: the running exe is renamed "App.old.exe" (Windows allows
/// renaming a running exe, not overwriting it) and the new one takes its name. Then either the app
/// restarts (<see cref="ApplyAndRestart"/>) or the new version simply starts next time;</item>
/// <item>at the next start <see cref="FinishUpdate"/> waits for the old process to close and deletes
/// the old exe.</item>
/// </list>
/// The exe keeps its name and folder, so shortcuts and "start with Windows" keep working.
/// Thread-safe as long as one operation runs at a time (<see cref="UpdateMonitor"/> takes care of that).
/// </summary>
public sealed class AppUpdater
{
    /// <summary>Argument given to the new process: the id of the old one, to wait for it to close.</summary>
    public const string UpdatedFromArgument = "--updated-from-pid";

    private readonly HttpClient _http;

    /// <param name="source">Where new versions are announced (<see cref="GitHubReleasesSource"/>, <see cref="ManifestSource"/>).</param>
    /// <param name="currentVersion">Version of the running app (null = the entry assembly's file version).</param>
    /// <param name="exePath">The exe to replace (null = the running one).</param>
    /// <param name="http">Client to use (null = its own, with a long timeout for the download).</param>
    public AppUpdater(IUpdateSource source, Version? currentVersion = null, string? exePath = null, HttpClient? http = null)
    {
        Source = source;
        ExePath = Path.GetFullPath(exePath ?? Environment.ProcessPath ?? throw new InvalidOperationException("The exe path is unknown."));
        CurrentVersion = currentVersion ?? FileVersionOf(ExePath) ?? new Version(0, 0);
        _http = http ?? CreateClient();
    }

    public IUpdateSource Source { get; }

    /// <summary>
    /// Refuse a release that announces no SHA-256 (default). GitHub computes one for every uploaded asset;
    /// a manifest must contain it. Set to false only if the source really cannot provide it.
    /// </summary>
    public bool RequireChecksum { get; init; } = true;

    /// <summary>Receives what the updater does, and the exception when something fails. May be called on any thread.</summary>
    public Action<string, Exception?>? Log { get; init; }

    public string ExePath { get; }

    public Version CurrentVersion { get; }

    /// <summary>"App.new.exe": the downloaded version, ready to take the place of the exe.</summary>
    public string NewPath => SiblingPath(ExePath, ".new");

    /// <summary>"App.old.exe": the previous version, deleted at the next start.</summary>
    public string OldPath => SiblingPath(ExePath, ".old");

    /// <summary>
    /// True when the app runs as a published single file (not from Visual Studio or "dotnet run"):
    /// only then does updating make sense.
    /// </summary>
    /// <remarks>
    /// Two kinds of single file: the assemblies are loaded from inside the exe (no Location), or, with
    /// IncludeAllContentForSelfExtract, they are extracted to a temp folder and run from there (a Location
    /// that is not the exe's folder). From Visual Studio the dll sits next to the exe.
    /// </remarks>
    public static bool IsPublishedSingleFile
    {
        get
        {
#pragma warning disable IL3000 // empty in a single file: exactly what is being checked
            var location = System.Reflection.Assembly.GetEntryAssembly()?.Location;
#pragma warning restore IL3000
            if (string.IsNullOrEmpty(location)) return true;
            var exe = Environment.ProcessPath;
            if (exe is null || Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return false;
            return !string.Equals(Path.GetDirectoryName(Path.GetFullPath(location)), Path.GetDirectoryName(Path.GetFullPath(exe)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
    }

    /// <summary>Whether the exe's folder can be written (not e.g. Program Files without admin rights).</summary>
    public bool CanReplace
    {
        get
        {
            var probe = Path.Combine(Path.GetDirectoryName(ExePath)!, $".update-probe-{Guid.NewGuid():N}");
            try
            {
                using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    // --- Check / download ---------------------------------------------------------------------------

    /// <summary>The newer version, or null if the app is up to date.</summary>
    /// <exception cref="HttpRequestException">The source cannot be read.</exception>
    /// <exception cref="FormatException">What the source says is not valid.</exception>
    public async Task<UpdateRelease?> CheckAsync(CancellationToken ct = default)
    {
        var release = await Source.LatestAsync(_http, ct).ConfigureAwait(false);
        var newer = release is not null && release.Version > CurrentVersion;
        Log?.Invoke($"Update check: running {CurrentVersion}, latest {release?.Version.ToString() ?? "none"}{(newer ? ", update available" : "")}.", null);
        return newer ? release : null;
    }

    /// <summary>Whether <paramref name="release"/> is already downloaded and verified (<see cref="NewPath"/>).</summary>
    public async Task<bool> IsDownloadedAsync(UpdateRelease release, CancellationToken ct = default) =>
        File.Exists(NewPath) && await MatchesAsync(NewPath, release, ct).ConfigureAwait(false);

    /// <summary>
    /// Downloads the new exe into <see cref="NewPath"/> (through a ".part" file) and checks it:
    /// SHA-256 as in the manifest and, if it has one, the same file version. Returns <see cref="NewPath"/>.
    /// </summary>
    /// <param name="progress">0–1 (nothing if the size is unknown).</param>
    /// <exception cref="InvalidDataException">The file downloaded is not the one announced, or no SHA-256 was announced.</exception>
    public async Task<string> DownloadAsync(UpdateRelease release, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (release.Sha256 is null && RequireChecksum)
            throw new InvalidDataException("The release has no SHA-256: it cannot be verified.");
        if (await IsDownloadedAsync(release, ct).ConfigureAwait(false)) return NewPath;

        Log?.Invoke($"Downloading {release.Version} from {release.Download}.", null);
        var part = NewPath + ".part";
        try
        {
            using (var response = await _http.GetAsync(release.Download, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength;
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                var buffer = new byte[1 << 16];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    if (total is > 0) progress?.Report((double)done / total.Value);
                }
            }

            if (!await MatchesAsync(part, release, ct).ConfigureAwait(false))
                throw new InvalidDataException("The downloaded file does not match the update (checksum or version).");
            File.Move(part, NewPath, overwrite: true);
            Log?.Invoke($"Version {release.Version} downloaded and verified.", null);
            return NewPath;
        }
        finally
        {
            TryDelete(part);
        }
    }

    // --- Swap ---------------------------------------------------------------------------------------

    /// <summary>
    /// Puts the downloaded exe in place of the running one (which becomes <see cref="OldPath"/>).
    /// The running process goes on with the old code until it closes. On failure everything is put back.
    /// </summary>
    /// <exception cref="IOException">The files cannot be swapped.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder cannot be written.</exception>
    public void Apply(string? newExe = null)
    {
        newExe ??= NewPath;
        if (!File.Exists(newExe)) throw new FileNotFoundException("The new version is not there.", newExe);

        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(newExe, File.GetUnixFileMode(ExePath)); // still executable

        // An "old" left by a previous update that could not be deleted: use another name.
        var old = OldPath;
        if (File.Exists(old) && !TryDelete(old))
            old = SiblingPath(ExePath, $".old-{DateTime.UtcNow:yyyyMMddHHmmss}");

        File.Move(ExePath, old);
        try
        {
            File.Move(newExe, ExePath);
        }
        catch (Exception ex)
        {
            File.Move(old, ExePath); // back as it was
            Log?.Invoke("The files could not be swapped: the previous version was put back.", ex);
            throw;
        }
        Log?.Invoke($"New version in place: {ExePath}.", null);
    }

    /// <summary>
    /// <see cref="Apply"/>, then starts the new version (which waits for this process to close).
    /// The caller must then close the app.
    /// </summary>
    public Process? ApplyAndRestart(string? newExe = null, string? extraArguments = null)
    {
        Apply(newExe);
        var arguments = $"{UpdatedFromArgument} {Environment.ProcessId}" + (string.IsNullOrWhiteSpace(extraArguments) ? "" : " " + extraArguments);
        return Process.Start(new ProcessStartInfo(ExePath, arguments)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(ExePath)!,
        });
    }

    /// <summary>
    /// To call first thing at startup (before the single-instance check): if this start comes from
    /// <see cref="ApplyAndRestart"/> it waits for the old process to close (at most <paramref name="wait"/>),
    /// then deletes the old exe and the leftovers of interrupted downloads, in the background.
    /// Returns true when this start follows an update.
    /// </summary>
    public static bool FinishUpdate(string[] args, string? exePath = null, TimeSpan? wait = null)
    {
        var updated = false;
        var index = Array.IndexOf(args, UpdatedFromArgument);
        if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out var pid))
        {
            updated = true;
            try
            {
                using var previous = Process.GetProcessById(pid);
                previous.WaitForExit(wait ?? TimeSpan.FromSeconds(20));
            }
            catch (ArgumentException) { /* already closed */ }
            catch (InvalidOperationException) { }
        }

        exePath ??= Environment.ProcessPath;
        if (exePath is not null) _ = Task.Run(() => CleanUp(exePath));
        return updated;
    }

    /// <summary>Deletes "App.old*.exe" and "App.new.exe.part" next to the exe (with a few retries).</summary>
    public static void CleanUp(string exePath)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(exePath))!;
        var name = Path.GetFileNameWithoutExtension(exePath);
        var extension = Path.GetExtension(exePath);
        for (var attempt = 0; attempt < 10; attempt++)
        {
            string[] leftovers;
            try
            {
                leftovers = Directory.GetFiles(folder, $"{name}.old*{extension}")
                    .Append(SiblingPath(exePath, ".new") + ".part")
                    .Where(File.Exists)
                    .ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }
            if (leftovers.Count(f => !TryDelete(f)) == 0) return;
            Thread.Sleep(500); // the old process may still be closing
        }
    }

    // --- Helpers ------------------------------------------------------------------------------------

    /// <summary>"C:\x\App.exe" + ".new" → "C:\x\App.new.exe".</summary>
    public static string SiblingPath(string exePath, string tag) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(exePath))!,
            Path.GetFileNameWithoutExtension(exePath) + tag + Path.GetExtension(exePath));

    /// <summary>The file version of an exe (null if it has none).</summary>
    public static Version? FileVersionOf(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return info.FileMajorPart + info.FileMinorPart + info.FileBuildPart + info.FilePrivatePart == 0
                ? null
                : new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public static async Task<string> Sha256Async(string path, CancellationToken ct = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    private static async Task<bool> MatchesAsync(string path, UpdateRelease release, CancellationToken ct)
    {
        if (release.Sha256 is { } sha && await Sha256Async(path, ct).ConfigureAwait(false) != sha) return false;
        // A Windows exe carries its version: it must be the one announced (a 2-part "0.2" matches 0.2.x.y).
        if (OperatingSystem.IsWindows() && FileVersionOf(path) is { } version && !SameVersion(version, release.Version)) return false;
        return true;
    }

    private static bool SameVersion(Version file, Version announced) =>
        file.Major == announced.Major && file.Minor == announced.Minor &&
        (announced.Build < 0 || file.Build == announced.Build) &&
        (announced.Revision < 0 || file.Revision == announced.Revision);

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        var name = Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "App";
        client.DefaultRequestHeaders.UserAgent.TryParseAdd($"{name.Replace(' ', '-')}-Halyard/1.0");
        return client;
    }
}
