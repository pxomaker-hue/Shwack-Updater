using System.IO.Compression;
using System.Text.RegularExpressions;
using Shwack.Core.Deploy;
using Shwack.Core.Releases;
using Shwack.Core.Versions;

namespace Shwack.Core.Apps;

public enum AppState { UpToDate, UpdateAvailable, NotInstalled, Unknown, NoSource, Error }

/// <param name="Name">Nom affiché (NACP si trouvée sur la carte, sinon nom du catalogue).</param>
/// <param name="Entry">Source de mise à jour si connue, sinon null.</param>
/// <param name="InstalledPath">Chemin absolu du .nro sur la carte, ou null si non installée.</param>
/// <param name="RelativePath">Chemin relatif à la racine SD (avec des '/'), ou null.</param>
/// <param name="InstalledVersion">Version lue dans le NACP (brute), ou null.</param>
/// <param name="LatestTag">Tag de la dernière release GitHub, ou null.</param>
/// <param name="Release">La dernière release (pour installer), ou null.</param>
/// <param name="Asset">L'asset retenu, ou null.</param>
/// <param name="Duplicate">Vrai si un .nro du même nom existe à plusieurs endroits sur la carte.</param>
public sealed record AppStatus(
    string Name,
    AppCatalogEntry? Entry,
    string? InstalledPath,
    string? RelativePath,
    string? InstalledVersion,
    string? LatestTag,
    RawRelease? Release,
    ReleaseAsset? Asset,
    AppState State,
    string Detail,
    bool Duplicate = false);

/// <summary>Un .nro trouvé sur la carte SD.</summary>
internal sealed record DiscoveredNro(string Path, string RelativePath, NroInfo? Nacp);

/// <param name="Name">Nom de l'appli désinstallée.</param>
/// <param name="RemovedPath">Chemin relatif du .nro supprimé (avec des '/').</param>
/// <param name="BackupPath">Archive contenant le .nro, pour le récupérer au besoin.</param>
/// <param name="RemovedFolder">Dossier de l'appli supprimé parce qu'il était devenu vide, ou null.</param>
public sealed record AppUninstallResult(string Name, string RemovedPath, string BackupPath, string? RemovedFolder);

/// <summary>
/// Découvre les homebrews .nro réellement présents sur la carte SD, leur rattache une source de
/// mise à jour (catalogue) quand elle existe, et installe/met à jour à leur emplacement réel.
/// </summary>
public sealed class AppUpdater(GitHubReleaseClient github, ReleaseCache cache, Settings settings)
{
    public async Task<IReadOnlyList<AppStatus>> ScanAsync(string sdRoot, AppCatalog catalog,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        var discovered = DiscoverNros(sdRoot);
        log?.Report($"{discovered.Count} homebrew(s) .nro trouvé(s) sur la carte.");

        // Source par nom de fichier ; doublons par nom de fichier.
        var byFile = new Dictionary<string, AppCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in catalog.Apps) byFile[e.NroFileName] = e;
        var fileCounts = discovered.GroupBy(d => Path.GetFileName(d.Path), StringComparer.OrdinalIgnoreCase)
                                   .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var releaseByRepo = new Dictionary<string, RawRelease?>();
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<AppStatus>();

        foreach (var d in discovered)
        {
            ct.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(d.Path);
            var dup = fileCounts[fileName] > 1;
            var name = d.Nacp?.Name is { Length: > 0 } nm ? nm : Path.GetFileNameWithoutExtension(fileName);
            var installed = d.Nacp?.DisplayVersion;

            if (!byFile.TryGetValue(fileName, out var entry))
            {
                results.Add(new AppStatus(name, null, d.Path, d.RelativePath, installed, null, null, null,
                    AppState.NoSource, "Trouvée sur la carte. Source de mise à jour inconnue.", dup));
                continue;
            }

            matched.Add(entry.Id);
            var release = await LatestAsync(entry, releaseByRepo, log, ct);
            var asset = release is null ? null : PickAsset(entry, release);
            results.Add(ClassifyInstalled(entry, name, d.Path, d.RelativePath, installed, release, asset, dup));
        }

        // Applis connues du catalogue mais absentes de la carte : proposées à l'installation.
        foreach (var entry in catalog.Apps.Where(e => !matched.Contains(e.Id)))
        {
            ct.ThrowIfCancellationRequested();
            var release = await LatestAsync(entry, releaseByRepo, log, ct);
            var asset = release is null ? null : PickAsset(entry, release);
            results.Add(ClassifyNotInstalled(entry, release, asset));
        }

        return results;
    }

    private async Task<RawRelease?> LatestAsync(AppCatalogEntry entry,
        Dictionary<string, RawRelease?> cacheByRepo, IProgress<string>? log, CancellationToken ct)
    {
        var key = entry.ToRepo().Key + (entry.AllowPrerelease ? ":pre" : "");
        if (cacheByRepo.TryGetValue(key, out var cached)) return cached;

        RawRelease? release = null;
        try
        {
            log?.Report($"{entry.Name} : recherche de la dernière version…");
            release = await github.GetLatestReleaseAsync(entry.ToRepo(), entry.AllowPrerelease, ct);
        }
        catch (HttpRequestException) { /* laissé à null : signalé comme erreur à la classification */ }

        cacheByRepo[key] = release;
        return release;
    }

    internal static AppStatus ClassifyInstalled(AppCatalogEntry entry, string name, string? path, string? rel,
        string? installed, RawRelease? release, ReleaseAsset? asset, bool dup)
    {
        if (release is null)
            return new(name, entry, path, rel, installed, null, null, null, AppState.Error,
                "GitHub injoignable ou aucune release publiée.", dup);
        if (asset is null)
            return new(name, entry, path, rel, installed, release.Tag, release, null, AppState.Error,
                $"Release {release.Tag} trouvée, mais aucun fichier ne correspond au motif attendu.", dup);
        if (installed is null)
            return new(name, entry, path, rel, installed, release.Tag, release, asset, AppState.Unknown,
                $"Version installée illisible. Dernière : {release.Tag}.", dup);
        if (entry.DateVersioned)
            return new(name, entry, path, rel, installed, release.Tag, release, asset, AppState.Unknown,
                $"Installée : {installed}. Versionnée par date (dernière : {release.Tag}), réinstalle si besoin.", dup);

        return AppVersions.Compare(installed, release.Tag) switch
        {
            null => new(name, entry, path, rel, installed, release.Tag, release, asset, AppState.Unknown,
                $"Installée : {installed}, dernière : {release.Tag}. Comparaison impossible, à vérifier.", dup),
            < 0 => new(name, entry, path, rel, installed, release.Tag, release, asset, AppState.UpdateAvailable,
                $"Mise à jour : {installed} → {release.Tag}.", dup),
            _ => new(name, entry, path, rel, installed, release.Tag, release, asset, AppState.UpToDate,
                $"À jour ({installed}).", dup),
        };
    }

    internal static AppStatus ClassifyNotInstalled(AppCatalogEntry entry, RawRelease? release, ReleaseAsset? asset)
    {
        if (release is null)
            return new(entry.Name, entry, null, null, null, null, null, null, AppState.Error,
                "GitHub injoignable ou aucune release publiée.");
        if (asset is null)
            return new(entry.Name, entry, null, null, null, release.Tag, release, null, AppState.Error,
                $"Release {release.Tag} trouvée, mais aucun fichier ne correspond au motif attendu.");

        return new(entry.Name, entry, null, null, null, release.Tag, release, asset, AppState.NotInstalled,
            $"Non installée. Dernière version : {release.Tag}.");
    }

    public async Task<DeployResult> InstallAsync(string sdRoot, AppStatus status,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        if (status.Entry is null || status.Release is null || status.Asset is null)
            throw new InvalidOperationException($"{status.Name} : aucune source de mise à jour utilisable.");

        var repo = status.Entry.ToRepo();
        var downloaded = await cache.GetAsync(repo, status.Release.Tag, status.Asset, log, ct);

        var nroPath = status.Entry.ZipEntryPattern is { } pattern
            ? ExtractNro(downloaded, pattern)
            : downloaded;

        // Mise à jour en place (à l'emplacement réel sur la carte) ou, si absente, au chemin par défaut du catalogue.
        var target = status.RelativePath ?? status.Entry.InstallPath;
        log?.Report($"Installation de {status.Name} {status.Release.Tag} → {target}…");

        var files = new List<DeployFile> { new(target, () => File.OpenRead(nroPath)) };

        // Fichier compagnon de la même release (ex. traduction de DBI), posé dans le dossier du .nro.
        if (status.Entry.CompanionAssetPattern is { } companionPattern && status.Entry.CompanionFileName is { } companionName)
        {
            var rx = new Regex(companionPattern, RegexOptions.IgnoreCase);
            var companion = status.Release.Assets.FirstOrDefault(a => rx.IsMatch(a.Name))
                ?? throw new InvalidDataException($"{status.Name} : la release {status.Release.Tag} ne contient pas de fichier « {companionPattern} ».");
            var companionPath = await cache.GetAsync(repo, status.Release.Tag, companion, log, ct);
            var companionTarget = CompanionTarget(target, companionName);
            log?.Report($"+ {companion.Name} → {companionTarget}");
            files.Add(new DeployFile(companionTarget, () => File.OpenRead(companionPath)));
        }
        return await Task.Run(() => Deployer.Deploy(sdRoot, files, settings.BackupDir, $"appli-{status.Entry.Id}"), ct);
    }

    /// <summary>Chemin du fichier compagnon : même dossier que le .nro.</summary>
    internal static string CompanionTarget(string nroTarget, string fileName)
    {
        var folder = Path.GetDirectoryName(Deployer.Normalize(nroTarget))?.Replace('\\', '/');
        return string.IsNullOrEmpty(folder) ? fileName : $"{folder}/{fileName}";
    }

    /// <summary>
    /// Désinstalle une appli trouvée sur la carte : sauvegarde le .nro dans une archive datée, puis le supprime.
    /// Seul le .nro est retiré ; les dossiers de données ou de configuration de l'appli ne sont pas touchés.
    /// </summary>
    public Task<AppUninstallResult> UninstallAsync(string sdRoot, AppStatus status,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        if (status.RelativePath is null)
            throw new InvalidOperationException($"{status.Name} : aucune appli installée à supprimer.");

        log?.Report($"Sauvegarde puis suppression de {status.RelativePath}…");
        return Task.Run(() => Uninstall(sdRoot, status.Name, status.RelativePath, settings.BackupDir), ct);
    }

    internal static AppUninstallResult Uninstall(string sdRoot, string name, string relativePath, string backupDir)
    {
        var rel = Deployer.Normalize(relativePath);

        // Garde-fous : seulement un .nro, et dont le chemin RÉSOLU est sous switch/
        // (un test sur le texte laisserait passer "switch/../bootloader/x.nro").
        var full = Deployer.ResolveInside(sdRoot, rel);
        var switchDir = Path.GetFullPath(Path.Combine(sdRoot, "switch")).TrimEnd(Path.DirectorySeparatorChar);
        if (!full.StartsWith(switchDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !full.EndsWith(".nro", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Refusé : seuls les fichiers .nro sous switch/ peuvent être désinstallés ({rel}).");
        if (!File.Exists(full))
            throw new FileNotFoundException($"Introuvable sur la carte : {rel}");
        rel = Deployer.Normalize(Path.GetRelativePath(sdRoot, full));

        // 1. Sauvegarde (relue par Backup.Create) ; 2. suppression seulement si elle a réussi.
        var backup = Backup.Create(sdRoot, [rel], backupDir, "desinstall-" + SafeLabel(name));
        File.Delete(full);

        // 3. Dossier propre à l'appli devenu vide : on le retire. Jamais switch/ lui-même.
        string? removedFolder = null;
        var parent = Path.GetDirectoryName(full)!;
        if (!string.Equals(Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar), switchDir,
                StringComparison.OrdinalIgnoreCase)
            && !Directory.EnumerateFileSystemEntries(parent).Any())
        {
            Directory.Delete(parent);
            removedFolder = Deployer.Normalize(Path.GetRelativePath(sdRoot, parent));
        }

        return new AppUninstallResult(name, rel, backup, removedFolder);
    }

    private static string SafeLabel(string name)
    {
        var s = new string(name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return s.Length == 0 ? "appli" : s;
    }

    internal static List<DiscoveredNro> DiscoverNros(string sdRoot)
    {
        var switchDir = Path.Combine(sdRoot, "switch");
        var list = new List<DiscoveredNro>();
        if (!Directory.Exists(switchDir)) return list;

        foreach (var f in Directory.EnumerateFiles(switchDir, "*.nro", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sdRoot, f).Replace('\\', '/');
            list.Add(new DiscoveredNro(f, rel, NroVersionReader.ReadFile(f)));
        }
        return list.OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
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

        var dest = zipPath + ".extracted.nro";
        entry.ExtractToFile(dest, overwrite: true);
        return dest;
    }
}
