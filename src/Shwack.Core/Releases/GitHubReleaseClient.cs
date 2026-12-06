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

/// <summary>Release sans contrainte de format de version (pour les homebrews aux tags libres).</summary>
public sealed record RawRelease(
    string Tag,
    DateTimeOffset Published,
    string HtmlUrl,
    string Body,
    IReadOnlyList<ReleaseAsset> Assets);

public sealed record Repo(string Owner, string Name)
{
    public static readonly Repo Hekate = new("CTCaer", "hekate");
    public static readonly Repo Atmosphere = new("Atmosphere-NX", "Atmosphere");
    public static readonly Repo SysPatch = new("impeeza", "sys-patch");
    public string Key => $"{Owner}_{Name}";
}

/// <summary>Interroge l'API publique de GitHub (sans compte : 60 requêtes / heure, largement suffisant).</summary>
public sealed partial class GitHubReleaseClient(HttpClient http)
{
    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex VersionPattern();

    public async Task<IReadOnlyList<ReleaseInfo>> GetReleasesAsync(Repo repo, CancellationToken ct = default)
    {
        using var doc = await FetchAsync(repo, ct);
        return Parse(doc.RootElement);
    }

    public async Task<ReleaseInfo?> GetLatestAsync(Repo repo, CancellationToken ct = default) =>
        (await GetReleasesAsync(repo, ct)).MaxBy(r => r.Version);

    public async Task<ReleaseInfo?> GetVersionAsync(Repo repo, Version version, CancellationToken ct = default) =>
        (await GetReleasesAsync(repo, ct)).FirstOrDefault(r => r.Version == version);

    /// <summary>
    /// Dernière release publiée (par date), sans exiger un format de version particulier.
    /// Pour les homebrews, dont les tags ne sont pas toujours en X.Y.Z.
    /// </summary>
    public async Task<RawRelease?> GetLatestReleaseAsync(Repo repo, bool includePrereleases = false, CancellationToken ct = default)
    {
        using var doc = await FetchAsync(repo, ct);
        return ParseRawLatest(doc.RootElement, includePrereleases);
    }

    private async Task<JsonDocument> FetchAsync(Repo repo, CancellationToken ct)
    {
        var url = $"https://api.github.com/repos/{repo.Owner}/{repo.Name}/releases?per_page=30";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    internal static RawRelease? ParseRawLatest(JsonElement releases, bool includePrereleases = false)
    {
        RawRelease? best = null;
        foreach (var r in releases.EnumerateArray())
        {
            if (r.GetProperty("draft").GetBoolean()) continue;
            if (!includePrereleases && r.GetProperty("prerelease").GetBoolean()) continue;
            var published = r.GetProperty("published_at").GetDateTimeOffset();
            if (best is not null && published <= best.Published) continue;

            best = new RawRelease(
                r.GetProperty("tag_name").GetString() ?? "",
                published,
                r.GetProperty("html_url").GetString() ?? "",
                r.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
                ParseAssets(r));
        }
        return best;
    }

    private static IReadOnlyList<ReleaseAsset> ParseAssets(JsonElement release) =>
        release.GetProperty("assets").EnumerateArray().Select(a =>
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

    internal static IReadOnlyList<ReleaseInfo> Parse(JsonElement releases)
    {
        var list = new List<ReleaseInfo>();
        foreach (var r in releases.EnumerateArray())
        {
            if (r.GetProperty("draft").GetBoolean() || r.GetProperty("prerelease").GetBoolean()) continue;

            var tag = r.GetProperty("tag_name").GetString() ?? "";
            var match = VersionPattern().Match(tag);
            if (!match.Success) continue;

            list.Add(new ReleaseInfo(
                tag,
                Version.Parse(match.Value),
                r.GetProperty("published_at").GetDateTimeOffset(),
                r.GetProperty("html_url").GetString() ?? "",
                r.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
                ParseAssets(r)));
        }
        return list;
    }
}
