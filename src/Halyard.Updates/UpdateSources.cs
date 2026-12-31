using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Halyard.Updates;

/// <summary>Where the latest version is announced.</summary>
public interface IUpdateSource
{
    /// <summary>The latest version published (null = none).</summary>
    /// <exception cref="HttpRequestException">The source cannot be read.</exception>
    /// <exception cref="FormatException">What it says is not valid.</exception>
    Task<UpdateRelease?> LatestAsync(HttpClient http, CancellationToken ct);
}

public static class UpdateSource
{
    /// <summary>
    /// From a setting: "github:owner/repo" (or "github:owner/repo/App.exe" to name the file) for the
    /// GitHub releases, or the address of an update.json manifest. Null if empty or not valid.
    /// </summary>
    public static IUpdateSource? Parse(string? text) => Parse(text, includePrereleases: false);

    /// <inheritdoc cref="Parse(string?)"/>
    /// <param name="text">The setting.</param>
    /// <param name="includePrereleases">Take GitHub pre-releases too: needed if all the releases are marked so.</param>
    public static IUpdateSource? Parse(string? text, bool includePrereleases)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (text.StartsWith("github:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = text["github:".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return parts.Length is 2 or 3 ? new GitHubReleasesSource(parts[0], parts[1], parts.Length == 3 ? parts[2] : null, includePrereleases) : null;
        }
        return Uri.TryCreate(text, UriKind.Absolute, out var url) && IsSafe(url) ? new ManifestSource(url) : null;
    }

    /// <summary>https only: over plain http anyone on the network could replace both exe and checksum. http is accepted on this machine, for tests.</summary>
    internal static bool IsSafe(Uri url) => url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback);
}

/// <summary>
/// The releases of a GitHub repository (public: no token needed). The newest one wins;
/// pre-releases are skipped unless asked for. Its version is read from the title ("0.3.9827.18770"), otherwise
/// from the tag ("v0.3"); the exe is the asset with the given name (default: the first .exe); its
/// SHA-256 is the "digest" GitHub computes for every uploaded asset; the notes are the release text.
/// </summary>
public sealed class GitHubReleasesSource(string owner, string repo, string? assetName = null, bool includePrereleases = false) : IUpdateSource
{
    public string Owner { get; } = owner;
    public string Repo { get; } = repo;

    /// <summary>The releases page, for "download it by hand".</summary>
    public Uri ReleasesPage => new($"https://github.com/{Owner}/{Repo}/releases");

    public async Task<UpdateRelease?> LatestAsync(HttpClient http, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Owner}/{Repo}/releases?per_page=20");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (http.DefaultRequestHeaders.UserAgent.Count == 0) request.Headers.UserAgent.ParseAdd("Halyard/1.0"); // required by GitHub
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), assetName, includePrereleases);
    }

    /// <summary>The newest usable release in the JSON of the GitHub API (list of releases).</summary>
    public static UpdateRelease? Parse(string json, string? assetName = null, bool includePrereleases = false)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new FormatException("Not a list of releases.");

            UpdateRelease? best = null;
            foreach (var release in doc.RootElement.EnumerateArray())
            {
                if (Bool(release, "draft") || (!includePrereleases && Bool(release, "prerelease"))) continue;
                var version = VersionOf(Text(release, "name")) ?? VersionOf(Text(release, "tag_name"));
                if (version is null || (best is not null && version <= best.Version)) continue;
                if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;

                foreach (var asset in assets.EnumerateArray())
                {
                    var name = Text(asset, "name") ?? "";
                    var wanted = assetName is null
                        ? name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        : string.Equals(name, assetName, StringComparison.OrdinalIgnoreCase);
                    if (!wanted || !Uri.TryCreate(Text(asset, "browser_download_url"), UriKind.Absolute, out var url)) continue;

                    var digest = Text(asset, "digest");
                    var sha = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                        ? digest["sha256:".Length..].ToLowerInvariant()
                        : null;
                    DateOnly? date = DateTimeOffset.TryParse(Text(release, "published_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                        ? DateOnly.FromDateTime(at.UtcDateTime)
                        : null;
                    best = new UpdateRelease(version, url, sha, Text(release, "body"), date);
                    break;
                }
            }
            return best;
        }
        catch (JsonException ex)
        {
            throw new FormatException("The GitHub answer is not valid JSON.", ex);
        }
    }

    /// <summary>"0.3.9827.18770", "v0.3", "App 0.3.1" → a version; anything else → null.</summary>
    private static Version? VersionOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = System.Text.RegularExpressions.Regex.Match(text, @"\d+(\.\d+){1,3}");
        return match.Success && Version.TryParse(match.Value, out var version) ? version : null;
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}

/// <summary>An update.json manifest on a website (see <see cref="UpdateManifest"/>).</summary>
public sealed class ManifestSource(Uri url) : IUpdateSource
{
    public Uri Url { get; } = url;

    public async Task<UpdateRelease?> LatestAsync(HttpClient http, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true }; // small, and must be fresh
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return UpdateManifest.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), Url);
    }
}
