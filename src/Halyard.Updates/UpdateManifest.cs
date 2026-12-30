using System.Globalization;
using System.Text.Json;

namespace Halyard.Updates;

/// <summary>A version that can be installed: what the manifest on the website says.</summary>
/// <param name="Version">Version of the new exe (its file version).</param>
/// <param name="Download">Where to download the exe (absolute: a relative "url" is resolved against the manifest).</param>
/// <param name="Sha256">SHA-256 of the exe, hex (null = unknown, see <see cref="AppUpdater.RequireChecksum"/>).</param>
/// <param name="Notes">What changed, Markdown (may be null).</param>
/// <param name="Date">Release date (may be null).</param>
public sealed record UpdateRelease(Version Version, Uri Download, string? Sha256, string? Notes, DateOnly? Date);

/// <summary>
/// The manifest, a small JSON file next to the exe on the website:
/// <code>
/// {
///   "version": "0.2.9832.27000",
///   "url": "App.exe",
///   "sha256": "3f1c…",
///   "date": "2026-11-27",
///   "notes": "- New: …"
/// }
/// </code>
/// Read by hand (JsonDocument), with no reflection: it survives obfuscation and trimming.
/// </summary>
public static class UpdateManifest
{
    /// <exception cref="FormatException">The JSON is not a valid manifest.</exception>
    public static UpdateRelease Parse(string json, Uri manifestUrl)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new FormatException("The manifest is not a JSON object.");

            var versionText = Text(root, "version") ?? throw new FormatException("The manifest has no \"version\".");
            if (!Version.TryParse(versionText.TrimStart('v', 'V'), out var version)) throw new FormatException($"Invalid version: {versionText}");

            var url = Text(root, "url") ?? throw new FormatException("The manifest has no \"url\".");
            if (!Uri.TryCreate(manifestUrl, url, out var download) || !UpdateSource.IsSafe(download))
                throw new FormatException($"Invalid url: {url}");

            var sha = Text(root, "sha256")?.Trim().ToLowerInvariant();
            if (sha is not null && (sha.Length != 64 || !sha.All(Uri.IsHexDigit))) throw new FormatException("Invalid sha256.");

            DateOnly? date = DateOnly.TryParseExact(Text(root, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
            return new UpdateRelease(version, download, sha, Text(root, "notes"), date);
        }
        catch (JsonException ex)
        {
            throw new FormatException("The manifest is not valid JSON.", ex);
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}
