using System.IO.Compression;
using System.Text.RegularExpressions;
using Shwack.Core.Deploy;
using Shwack.Core.Releases;
using Shwack.Core.Versions;

namespace Shwack.Core.Apps;

public enum AppState { UpToDate, UpdateAvailable, NotInstalled, Unknown, Error }

/// <param name="Entry">Entrée du catalogue.</param>
/// <param name="InstalledPath">Chemin du .nro trouvé sur la carte SD, ou null si absent.</param>
/// <param name="InstalledVersion">Version lue dans le NACP (brute), ou null.</param>
/// <param name="LatestTag">Tag de la dernière release GitHub, ou null si injoignable.</param>
/// <param name="Release">La dernière release (pour installer), ou null.</param>
/// <param name="Asset">L'asset retenu dans cette release, ou null si aucun ne correspond.</param>
public sealed record AppStatus(
    AppCatalogEntry Entry,
    string? InstalledPath,
    string? InstalledVersion,
    string? LatestTag,
    RawRelease? Release,
    ReleaseAsset? Asset,
    AppState State,
    string Detail);

/// <summary>Analyse et met à jour les homebrews .nro de la carte SD à partir du catalogue et de GitHub.</summary>
public sealed class AppUpdater(GitHubReleaseClient github, ReleaseCache cache, Settings settings)
{
    public async Task<IReadOnlyList<AppStatus>> ScanAsync(string sdRoot, AppCatalog catalog,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        var list = new List<AppStatus>();
        foreach (var entry in catalog.Apps)
        {
            ct.ThrowIfCancellationRequested();

            var installedPath = FindInstalled(sdRoot, entry);
            var installed = installedPath is null ? null : NroVersionReader.ReadFile(installedPath)?.DisplayVersion;

            try
            {
                log?.Report($"{entry.Name} : recherche de la dernière version…");
                var release = await github.GetLatestReleaseAsync(entry.ToRepo(), ct);
                var asset = release is null ? null : PickAsset(entry, release);
                list.Add(Classify(entry, installedPath, installed, release, asset));
            }
            catch (HttpRequestException ex)
            {
                list.Add(new AppStatus(entry, installedPath, installed, null, null, null,
                    AppState.Error, "GitHub injoignable : " + ex.Message));
            }
        }
        return list;
    }

    internal static AppStatus Classify(AppCatalogEntry entry, string? installedPath, string? installed,
        RawRelease? release, ReleaseAsset? asset)
    {
        if (release is null)
            return new(entry, installedPath, installed, null, null, null, AppState.Error,
                "Aucune release publiée sur GitHub.");
        if (asset is null)
            return new(entry, installedPath, installed, release.Tag, release, null, AppState.Error,
                $"Release {release.Tag} trouvée, mais aucun fichier ne correspond au motif attendu.");

        if (installed is null)
            return new(entry, installedPath, installed, release.Tag, release, asset, AppState.NotInstalled,
                $"Non installée. Dernière version : {release.Tag}.");

        // Dépôt versionné par date : on ne compare pas numériquement, on laisse l'utilisateur décider.
        if (entry.DateVersioned)
            return new(entry, installedPath, installed, release.Tag, release, asset, AppState.Unknown,
                $"Installée : {installed}. Versionnée par date (dernière : {release.Tag}) : réinstalle si besoin.");

        var cmp = AppVersions.Compare(installed, release.Tag);
        return cmp switch
        {
            null => new(entry, installedPath, installed, release.Tag, release, asset, AppState.Unknown,
                $"Installée : {installed}, dernière : {release.Tag}. Comparaison impossible, à vérifier à la main."),
            < 0 => new(entry, installedPath, installed, release.Tag, release, asset, AppState.UpdateAvailable,
                $"Mise à jour : {installed} → {release.Tag}."),
            _ => new(entry, installedPath, installed, release.Tag, release, asset, AppState.UpToDate,
                $"À jour ({installed})."),
        };
    }

    public async Task<DeployResult> InstallAsync(string sdRoot, AppStatus status,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        if (status.Release is null || status.Asset is null)
            throw new InvalidOperationException($"{status.Entry.Name} : aucun fichier à installer.");

        var repo = status.Entry.ToRepo();
        var downloaded = await cache.GetAsync(repo, status.Release.Tag, status.Asset, log, ct);

        // L'asset est soit directement un .nro, soit un .zip dont on extrait le .nro.
        string nroPath = status.Entry.ZipEntryPattern is { } pattern
            ? ExtractNro(downloaded, pattern)
            : downloaded;

        log?.Report($"Installation de {status.Entry.Name} {status.Release.Tag} → {status.Entry.InstallPath}…");
        var files = new List<DeployFile> { new(status.Entry.InstallPath, () => File.OpenRead(nroPath)) };
        return await Task.Run(() => Deployer.Deploy(sdRoot, files, settings.BackupDir, $"appli-{status.Entry.Id}"), ct);
    }

    /// <summary>Cherche le .nro installé : d'abord au chemin attendu, sinon par nom de fichier dans switch/.</summary>
    internal static string? FindInstalled(string sdRoot, AppCatalogEntry entry)
    {
        var primary = Path.Combine(sdRoot, entry.InstallPath.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(primary)) return primary;

        var switchDir = Path.Combine(sdRoot, "switch");
        if (!Directory.Exists(switchDir)) return null;
        return Directory.EnumerateFiles(switchDir, entry.NroFileName, SearchOption.AllDirectories).FirstOrDefault();
    }

    internal static ReleaseAsset? PickAsset(AppCatalogEntry entry, RawRelease release)
    {
        var rx = new Regex(entry.AssetPattern, RegexOptions.IgnoreCase);
        return release.Assets.FirstOrDefault(a => rx.IsMatch(a.Name));
    }

    /// <summary>Extrait du zip la première entrée .nro correspondant au motif, vers un fichier à côté du zip caché.</summary>
    private static string ExtractNro(string zipPath, string entryPattern)
    {
        var rx = new Regex(entryPattern, RegexOptions.IgnoreCase);
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.Entries.FirstOrDefault(e => e.Name.Length > 0 && (rx.IsMatch(e.FullName) || rx.IsMatch(e.Name)))
            ?? throw new InvalidDataException($"Aucune entrée correspondant à « {entryPattern} » dans l'archive.");

        // On écrit vers notre propre chemin de cache : le chemin interne de l'archive n'est jamais utilisé tel quel.
        var dest = zipPath + ".extracted.nro";
        entry.ExtractToFile(dest, overwrite: true);
        return dest;
    }
}
