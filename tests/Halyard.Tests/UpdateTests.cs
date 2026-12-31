using System.Net;
using System.Security.Cryptography;
using System.Text;
using Halyard.Updates;

namespace Halyard.Tests;

public class UpdateTests
{
    private const string New = "new version";
    private static readonly string NewSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(New)));
    private static readonly Uri Manifest = new("https://example.com/releases/update.json");

    /// <summary>Answers from memory: the manifest at its address, the "exe" everywhere else.</summary>
    private sealed class FakeServer(string? sha, string version = "2.0") : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var shaField = sha is null ? "" : $", \"sha256\": \"{sha}\"";
            var body = request.RequestUri == Manifest ? $"{{ \"version\": \"{version}\", \"url\": \"App.exe\"{shaField} }}" : New;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(body) });
        }
    }

    private static AppUpdater Updater(TempFolder folder, FakeServer server, Action<string, Exception?>? log = null) =>
        new(new ManifestSource(Manifest), new Version(1, 0), folder.File("App.exe", "old version"), new HttpClient(server)) { Log = log };

    /// <summary>Without xUnit's synchronization context, events are raised at once instead of being posted.</summary>
    private static UpdateMonitor Monitor(AppUpdater updater, UpdateMonitorOptions? options = null)
    {
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { return new UpdateMonitor(updater, options); }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
    }

    [Fact]
    public async Task Full_update_swaps_the_files_and_cleans_up()
    {
        using var folder = new TempFolder();
        var updater = Updater(folder, new FakeServer(NewSha));
        var release = await updater.CheckAsync();
        Assert.NotNull(release);
        await updater.DownloadAsync(release!);
        Assert.Equal("old version", File.ReadAllText(updater.ExePath));

        updater.Apply();
        Assert.Equal(New, File.ReadAllText(updater.ExePath));
        Assert.Equal("old version", File.ReadAllText(updater.OldPath));

        AppUpdater.CleanUp(updater.ExePath);
        Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public async Task Same_or_older_version_is_not_an_update()
    {
        using var folder = new TempFolder();
        Assert.Null(await Updater(folder, new FakeServer(NewSha, "1.0")).CheckAsync());
        Assert.Null(await Updater(folder, new FakeServer(NewSha, "0.9")).CheckAsync());
    }

    [Fact]
    public async Task Wrong_checksum_is_thrown_away()
    {
        using var folder = new TempFolder();
        var updater = Updater(folder, new FakeServer(new string('0', 64)));
        var release = await updater.CheckAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(release!));
        Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public async Task Missing_checksum_is_refused()
    {
        using var folder = new TempFolder();
        var updater = Updater(folder, new FakeServer(sha: null));
        var release = await updater.CheckAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(release!));
    }

    [Fact]
    public void Nothing_changes_without_a_downloaded_version()
    {
        using var folder = new TempFolder();
        var updater = Updater(folder, new FakeServer(NewSha));
        Assert.Throws<FileNotFoundException>(() => updater.Apply());
        Assert.Equal("old version", File.ReadAllText(updater.ExePath));
    }

    [Fact]
    public async Task Automatic_mode_downloads_and_installs_on_exit()
    {
        using var folder = new TempFolder();
        using var monitor = Monitor(Updater(folder, new FakeServer(NewSha)));
        var ready = 0;
        monitor.Ready += _ => ready++;
        await monitor.CheckAsync();
        await monitor.CheckAsync();
        Assert.Equal(1, ready);
        Assert.Equal(UpdateState.Ready, monitor.State);
        Assert.True(monitor.ApplyOnExit());
        Assert.False(monitor.ApplyOnExit());
        Assert.Equal(New, File.ReadAllText(monitor.Updater.ExePath));
    }

    [Fact]
    public async Task Notify_only_does_not_download()
    {
        using var folder = new TempFolder();
        using var monitor = Monitor(Updater(folder, new FakeServer(NewSha)), new() { Mode = UpdateMode.NotifyOnly });
        var found = 0;
        monitor.Found += _ => found++;
        await monitor.CheckAsync();
        Assert.Equal(1, found);
        Assert.Equal(UpdateState.Available, monitor.State);
        Assert.False(File.Exists(monitor.Updater.NewPath));
        await monitor.DownloadAsync();
        Assert.Equal(UpdateState.Ready, monitor.State);
    }

    [Fact]
    public async Task Failures_are_logged_and_do_not_stop_later_checks()
    {
        using var folder = new TempFolder();
        var errors = new List<Exception>();
        var server = new FakeServer(NewSha) { Status = HttpStatusCode.Forbidden };
        using var monitor = Monitor(Updater(folder, server, (_, ex) => { if (ex is not null) errors.Add(ex); }));
        await Assert.ThrowsAsync<HttpRequestException>(() => monitor.CheckAsync());
        Assert.NotNull(monitor.LastError);
        Assert.Single(errors);

        server.Status = HttpStatusCode.OK;
        await monitor.CheckAsync();
        Assert.Null(monitor.LastError);
        Assert.Equal(UpdateState.Ready, monitor.State);
    }

    [Fact]
    public async Task Scheduled_checks_run_by_themselves()
    {
        using var folder = new TempFolder();
        using var monitor = Monitor(Updater(folder, new FakeServer(NewSha)),
            new() { FirstCheck = TimeSpan.Zero, OnlyWhenPublished = false });
        var ready = new TaskCompletionSource();
        monitor.Ready += _ => ready.TrySetResult();
        monitor.Start();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(UpdateState.Ready, monitor.State);
    }

    [Fact]
    public async Task Events_go_through_the_synchronization_context()
    {
        using var folder = new TempFolder();
        var context = new CountingContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        UpdateMonitor monitor;
        try { monitor = new UpdateMonitor(Updater(folder, new FakeServer(NewSha))); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        using (monitor)
        {
            var raised = 0;
            monitor.Changed += () => raised++;
            await monitor.CheckAsync();
            Assert.True(raised > 0);
            Assert.True(context.Posts >= raised);
        }
    }

    private sealed class CountingContext : SynchronizationContext
    {
        public int Posts { get; private set; }
        public override void Post(SendOrPostCallback d, object? state) { Posts++; d(state); }
    }

    [Fact]
    public void GitHub_takes_the_newest_stable_release()
    {
        const string json = """
            [
              { "name": "3.0", "draft": true, "assets": [{ "name": "App.exe", "browser_download_url": "https://x/3" }] },
              { "name": "2.5", "prerelease": true, "assets": [{ "name": "App.exe", "browser_download_url": "https://x/25" }] },
              { "name": "First", "tag_name": "v1.0", "assets": [{ "name": "App.exe", "browser_download_url": "https://x/1" }] },
              { "name": "App 2.0.1", "body": "News", "published_at": "2026-12-30T10:00:00Z", "assets": [
                { "name": "notes.txt", "browser_download_url": "https://x/n" },
                { "name": "App.exe", "browser_download_url": "https://x/2", "digest": "sha256:ABCD" }] }
            ]
            """;
        var release = GitHubReleasesSource.Parse(json, "App.exe")!;
        Assert.Equal(new Version(2, 0, 1), release.Version);
        Assert.Equal("abcd", release.Sha256);
        Assert.Equal("News", release.Notes);
        Assert.Equal(new Version(2, 5), GitHubReleasesSource.Parse(json, "App.exe", includePrereleases: true)!.Version);
    }

    [Fact]
    public async Task A_setting_can_ask_for_prereleases()
    {
        const string json = """[{ "name": "2.0", "prerelease": true, "assets": [{ "name": "App.exe", "browser_download_url": "https://x/2" }] }]""";
        using var http = new HttpClient(new FixedAnswer(json));
        Assert.Null(await UpdateSource.Parse("github:owner/repo/App.exe")!.LatestAsync(http, default));
        var release = await UpdateSource.Parse("github:owner/repo/App.exe", includePrereleases: true)!.LatestAsync(http, default);
        Assert.Equal(new Version(2, 0), release!.Version);
    }

    private sealed class FixedAnswer(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(body) });
    }

    [Fact]
    public void GitHub_asset_by_name()
    {
        const string json = """[{ "name": "1.0", "assets": [{ "name": "App.zip", "browser_download_url": "https://x/zip" }, { "name": "App.exe", "browser_download_url": "https://x/exe" }] }]""";
        Assert.Equal("https://x/exe", GitHubReleasesSource.Parse(json)!.Download.ToString()); // default: the first exe
        Assert.Equal("https://x/zip", GitHubReleasesSource.Parse(json, "app.ZIP")!.Download.ToString());
        Assert.Null(GitHubReleasesSource.Parse(json, "Other.exe"));
        Assert.Null(GitHubReleasesSource.Parse("[]"));
    }

    [Fact]
    public void Manifest_with_a_relative_url_points_next_to_it()
    {
        var release = UpdateManifest.Parse($$"""
            { "version": "v0.2.9832.100", "url": "App.exe", "sha256": "{{NewSha.ToUpperInvariant()}}", "date": "2026-11-27", "notes": "- New thing" }
            """, Manifest);
        Assert.Equal(new Version(0, 2, 9832, 100), release.Version);
        Assert.Equal("https://example.com/releases/App.exe", release.Download.ToString());
        Assert.Equal(NewSha, release.Sha256);
        Assert.Equal("- New thing", release.Notes);
        Assert.Equal(new DateOnly(2026, 11, 27), release.Date!.Value);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{ "url": "App.exe" }""")]
    [InlineData("""{ "version": "next", "url": "App.exe" }""")]
    [InlineData("""{ "version": "1.0" }""")]
    [InlineData("""{ "version": "1.0", "url": "App.exe", "sha256": "123" }""")]
    public void Invalid_manifests_are_refused(string json) =>
        Assert.Throws<FormatException>(() => { UpdateManifest.Parse(json, Manifest); });

    [Theory]
    [InlineData("")]
    [InlineData("github:only-owner")]
    [InlineData("ftp://example.com/update.json")]
    public void Invalid_source_settings(string text) => Assert.Null(UpdateSource.Parse(text));

    [Fact]
    public void Clean_up_removes_only_the_leftovers_of_this_app()
    {
        using var folder = new TempFolder();
        foreach (var name in new[] { "App.exe", "App.old.exe", "App.old-20261127120000.exe", "App.new.exe.part", "Other.old.exe" }) folder.File(name, "x");
        AppUpdater.CleanUp(folder.File("App.exe"));
        Assert.Equal("App.exe,Other.old.exe", string.Join(',', Directory.GetFiles(folder.Path).Select(Path.GetFileName).Order()));
    }

    [Fact]
    public void Plain_http_is_refused()
    {
        Assert.Null(UpdateSource.Parse("http://example.com/update.json"));
        Assert.NotNull(UpdateSource.Parse("http://localhost:5000/update.json"));
        Assert.NotNull(UpdateSource.Parse("https://example.com/update.json"));
        Assert.NotNull(UpdateSource.Parse("github:owner/repo/App.exe"));
        Assert.Throws<FormatException>(() => UpdateManifest.Parse("""{ "version": "2.0", "url": "http://example.com/App.exe" }""", Manifest));
    }
}
