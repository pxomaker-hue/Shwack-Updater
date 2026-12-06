using System.Text.Json;
using System.Text.RegularExpressions;

namespace Shwack.Core.Releases;

public sealed record ReleaseAsset(string Name, long Size, string DownloadUrl, string? Sha256);

public sealed record ReleaseInfo(
    string Tag,
    Version Version,
    DateTimeOffset Published,
    string HtmlUrl,
    string Body,
    IReadOnlyList<ReleaseAsset> Assets);

public sealed record Repo(string Owner, string Name)
{
    public static readonly Repo Hekate = new("CTCaer", "hekate");
    public static readonly Repo Atmosphere = new("Atmosphere-NX", "Atmosphere");
    public string Key => $"{Owner}_{Name}";
}

/// <summary>Interroge l'API publique de GitHub (sans compte : 60 requêtes / heure, largement suffisant).</summary>
public sealed partial class GitHubReleaseClient(HttpClient http)
{
    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex VersionPattern();

    public async Task<IReadOnlyList<ReleaseInfo>> GetReleasesAsync(Repo repo, CancellationToken ct = default)
    {
        var url = $"https://api.github.com/repos/{repo.Owner}/{repo.Name}/releases?per_page=30";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return Parse(doc.RootElement);
    }

    public async Task<ReleaseInfo?> GetLatestAsync(Repo repo, CancellationToken ct = default) =>
        (await GetReleasesAsync(repo, ct)).MaxBy(r => r.Version);

    public async Task<ReleaseInfo?> GetVersionAsync(Repo repo, Version version, CancellationToken ct = default) =>
        (await GetReleasesAsync(repo, ct)).FirstOrDefault(r => r.Version == version);

    internal static IReadOnlyList<ReleaseInfo> Parse(JsonElement releases)
    {
        var list = new List<ReleaseInfo>();
        foreach (var r in releases.EnumerateArray())
        {
            if (r.GetProperty("draft").GetBoolean() || r.GetProperty("prerelease").GetBoolean()) continue;

            var tag = r.GetProperty("tag_name").GetString() ?? "";
            var match = VersionPattern().Match(tag);
            if (!match.Success) continue;

            var assets = r.GetProperty("assets").EnumerateArray().Select(a =>
            {
                // GitHub fournit une empreinte "sha256:..." pour les fichiers publiés depuis 2025.
                string? sha = null;
                if (a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String &&
                    d.GetString() is { } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    sha = digest["sha256:".Length..];

                return new ReleaseAsset(
                    a.GetProperty("name").GetString() ?? "",
                    a.GetProperty("size").GetInt64(),
                    a.GetProperty("browser_download_url").GetString() ?? "",
                    sha);
            }).ToList();

            list.Add(new ReleaseInfo(
                tag,
                Version.Parse(match.Value),
                r.GetProperty("published_at").GetDateTimeOffset(),
                r.GetProperty("html_url").GetString() ?? "",
                r.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
                assets));
        }
        return list;
    }
}
