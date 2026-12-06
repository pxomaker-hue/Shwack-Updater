using System.Security.Cryptography;

namespace Shwack.Core.Releases;

/// <summary>
/// Télécharge les fichiers d'une version une seule fois, dans un cache local,
/// et vérifie la taille (et l'empreinte SHA-256 quand GitHub la fournit) avant de les utiliser.
/// </summary>
public sealed class ReleaseCache(HttpClient http, string root)
{
    public string Root { get; } = root;

    public Task<string> GetAsync(Repo repo, ReleaseInfo release, ReleaseAsset asset,
        IProgress<string>? log = null, CancellationToken ct = default) =>
        GetAsync(repo, release.Tag, asset, log, ct);

    public async Task<string> GetAsync(Repo repo, string tag, ReleaseAsset asset,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        var dir = Path.Combine(Root, repo.Key, Sanitize(tag));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, Sanitize(asset.Name));

        if (File.Exists(path) && Verify(path, asset)) return path;

        log?.Report($"Téléchargement de {asset.Name} ({asset.Size:N0} octets)…");
        var tmp = path + ".part";
        using (var response = await http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            await using var fs = File.Create(tmp);
            await response.Content.CopyToAsync(fs, ct);
        }

        if (!Verify(tmp, asset))
        {
            File.Delete(tmp);
            throw new InvalidDataException($"{asset.Name} : le fichier téléchargé ne correspond pas à celui publié sur GitHub.");
        }

        File.Move(tmp, path, overwrite: true);
        log?.Report(asset.Sha256 is null
            ? $"{asset.Name} : taille vérifiée."
            : $"{asset.Name} : taille et empreinte SHA-256 vérifiées.");
        return path;
    }

    internal static bool Verify(string path, ReleaseAsset asset)
    {
        if (new FileInfo(path).Length != asset.Size) return false;
        if (asset.Sha256 is null) return true;
        using var s = File.OpenRead(path);
        return string.Equals(Convert.ToHexString(SHA256.HashData(s)), asset.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static string Sanitize(string name)
    {
        var clean = Path.GetFileName(name);
        foreach (var c in Path.GetInvalidFileNameChars()) clean = clean.Replace(c, '_');
        return string.IsNullOrWhiteSpace(clean) || clean is "." or ".." ? "_" : clean;
    }
}
