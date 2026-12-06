using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Shwack.Core.Apps;
using Shwack.Core.Deploy;
using Shwack.Core.Releases;
using Shwack.Core.Versions;

namespace Shwack.Core.Packages;

/// <summary>
/// Un module système (ou un overlay) publié sous forme d'archive à décompresser à la racine de la carte SD.
/// </summary>
/// <param name="MarkerPath">Fichier dont la présence indique que le module est installé.</param>
/// <param name="VersionFile">.ovl ou .nro dont le NACP donne la version installée, ou null.</param>
/// <param name="TitleId">Dossier atmosphere/contents/&lt;id&gt; du module, pour le dépannage ; null pour un simple overlay.</param>
/// <param name="Warning">Mise en garde affichée avant l'installation, ou null.</param>
public sealed record PackageEntry(
    string Id, string Name, string Owner, string Repo, string AssetPattern,
    string MarkerPath, string Description,
    string? VersionFile = null, string? TitleId = null, string? Warning = null)
{
    public Repo ToRepo() => new(Owner, Repo);
}

public enum PackageState { UpToDate, UpdateAvailable, NotInstalled, Unknown, Error }

public sealed record PackageStatus(
    PackageEntry Entry, string? InstalledVersion, string? LatestTag,
    RawRelease? Release, ReleaseAsset? Asset, PackageState State, string Detail);

/// <summary>Modules vérifiés : dépôt maintenu, contenu de l'archive contrôlé, compatibles Atmosphère 1.12.x.</summary>
public static class PackageCatalog
{
    private const string RecoveryHint =
        "Un module système incompatible peut empêcher la console de démarrer sous CFW.";

    public static IReadOnlyList<PackageEntry> Default { get; } =
    [
        new("sys-patch", "sys-patch", "impeeza", "sys-patch", @"^sys-patch-v?[\d.]+\.zip$",
            "atmosphere/contents/420000000000000B/exefs.nsp",
            "Patches de signature appliqués au démarrage : nécessaire aux jeux installés et aux forwarders.",
            VersionFile: "switch/.overlays/sys-patch-overlay.ovl", TitleId: "420000000000000B",
            Warning: "Après une mise à jour du firmware, vérifie sa ligne dans l'analyse CFW."),
        new("ultrahand", "Menu overlays (Ultrahand)", "ppkantorski", "Ultrahand-Overlay", @"^sdout\.zip$",
            "switch/.overlays/ovlmenu.ovl",
            "Menu des overlays en jeu (successeur de Tesla), avec nx-ovlloader. Requis par les overlays.",
            VersionFile: "switch/.overlays/ovlmenu.ovl", TitleId: "420000000007E51A", Warning: RecoveryHint),
        new("sys-clk", "sys-clk", "retronx-team", "sys-clk", @"^sys-clk-[\d.]+\.zip$",
            "atmosphere/contents/00FF0000636C6BFF/exefs.nsp",
            "Fréquences processeur, graphique et mémoire, réglables jeu par jeu (overlay inclus).",
            VersionFile: "switch/.overlays/sys-clk-overlay.ovl", TitleId: "00FF0000636C6BFF",
            Warning: RecoveryHint + " Monte les fréquences avec modération : chaleur et batterie."),
        new("missioncontrol", "MissionControl", "ndeadly", "MissionControl", @"^MissionControl-.*\.zip$",
            "atmosphere/contents/010000000000bd00/exefs.nsp",
            "Manettes Bluetooth d'autres consoles (PS4, PS5, Xbox…) reconnues comme des manettes Switch.",
            TitleId: "010000000000bd00",
            Warning: RecoveryHint + " MissionControl doit correspondre à ta version d'Atmosphère : " +
                     "remets-le à jour à chaque mise à jour d'Atmosphère."),
        new("status-monitor", "Status Monitor", "masagrator", "Status-Monitor-Overlay",
            @"^Status-Monitor-Overlay\.zip$",
            "switch/.overlays/Status-Monitor-Overlay.ovl",
            "Overlay : températures, fréquences, FPS. Nécessite le menu overlays (Ultrahand).",
            VersionFile: "switch/.overlays/Status-Monitor-Overlay.ovl"),
    ];
}

/// <summary>Analyse et installe les modules système du catalogue, avec sauvegarde et vérification.</summary>
public sealed class PackageManager(GitHubReleaseClient github, ReleaseCache cache, Settings settings)
{
    internal const string ManifestPath = "config/shwack-updater/packages.json";

    /// <summary>Seuls dossiers qu'une archive de module a le droit d'écrire.</summary>
    internal static readonly string[] AllowedRoots =
        ["atmosphere/contents/", "atmosphere/exefs_patches/", "switch/", "config/"];

    private const StringComparison OIC = StringComparison.OrdinalIgnoreCase;

    public async Task<IReadOnlyList<PackageStatus>> ScanAsync(string sdRoot,
        IReadOnlyList<PackageEntry>? catalog = null, IProgress<string>? log = null, CancellationToken ct = default)
    {
        var manifest = ReadManifest(sdRoot);
        var results = new List<PackageStatus>();
        foreach (var e in catalog ?? PackageCatalog.Default)
        {
            ct.ThrowIfCancellationRequested();
            var present = File.Exists(Deployer.ResolveInside(sdRoot, e.MarkerPath));
            var installed = present ? InstalledVersion(sdRoot, e, manifest) : null;

            RawRelease? release = null;
            try
            {
                log?.Report($"{e.Name} : recherche de la dernière version…");
                release = await github.GetLatestReleaseAsync(e.ToRepo(), ct: ct);
            }
            catch (HttpRequestException) { /* signalé comme erreur */ }

            results.Add(Classify(e, present, installed, release, release is null ? null : PickAsset(e, release)));
        }
        return results;
    }

    internal static string? InstalledVersion(string sdRoot, PackageEntry e, IReadOnlyDictionary<string, string> manifest)
    {
        if (e.VersionFile is { } vf)
        {
            var path = Deployer.ResolveInside(sdRoot, vf);
            if (File.Exists(path) && NroVersionReader.ReadFile(path)?.DisplayVersion is { Length: > 0 } v) return v;
        }
        return manifest.TryGetValue(e.Id, out var tag) ? tag : null;
    }

    internal static PackageStatus Classify(PackageEntry e, bool present, string? installed,
        RawRelease? release, ReleaseAsset? asset)
    {
        if (release is null)
            return new(e, installed, null, null, null, PackageState.Error, "GitHub injoignable ou aucune release publiée.");
        if (asset is null)
            return new(e, installed, release.Tag, release, null, PackageState.Error,
                $"Release {release.Tag} trouvée, mais aucun fichier ne correspond au motif attendu.");
        if (!present)
            return new(e, null, release.Tag, release, asset, PackageState.NotInstalled, $"Non installé. Dernière version : {release.Tag}.");
        if (installed is null)
            return new(e, null, release.Tag, release, asset, PackageState.Unknown,
                $"Installé, version inconnue. Dernière : {release.Tag} (réinstaller pour la suivre).");

        return AppVersions.Compare(installed, release.Tag) switch
        {
            null => new(e, installed, release.Tag, release, asset, PackageState.Unknown,
                $"Installé : {installed}, dernière : {release.Tag}. Comparaison impossible."),
            < 0 => new(e, installed, release.Tag, release, asset, PackageState.UpdateAvailable,
                $"Mise à jour : {installed} → {release.Tag}."),
            _ => new(e, installed, release.Tag, release, asset, PackageState.UpToDate, $"À jour ({installed})."),
        };
    }

    internal static ReleaseAsset? PickAsset(PackageEntry e, RawRelease release)
    {
        var rx = new Regex(e.AssetPattern, RegexOptions.IgnoreCase);
        return release.Assets.FirstOrDefault(a => rx.IsMatch(a.Name));
    }

    public async Task<DeployResult> InstallAsync(string sdRoot, PackageStatus status,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        if (status.Release is null || status.Asset is null)
            throw new InvalidOperationException($"{status.Entry.Name} : aucune version téléchargeable.");

        var zipPath = await cache.GetAsync(status.Entry.ToRepo(), status.Release.Tag, status.Asset, log, ct);
        log?.Report($"Installation de {status.Entry.Name} {status.Release.Tag}…");
        var result = await Task.Run(() => Deploy(sdRoot, zipPath, settings.BackupDir, status.Entry.Id), ct);
        if (result.Success) WriteManifest(sdRoot, status.Entry.Id, status.Release.Tag);
        return result;
    }

    internal static DeployResult Deploy(string sdRoot, string zipPath, string backupDir, string id)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var files = Deployer.FromZip(zip, name => MapEntry(sdRoot, name));
        if (files.Count == 0)
            throw new InvalidDataException("L'archive ne contient aucun fichier à poser sur la carte.");
        return Deployer.Deploy(sdRoot, files, backupDir, "module-" + id);
    }

    /// <summary>
    /// Chemin sur la carte pour une entrée d'archive, ou null pour l'ignorer : hors des dossiers autorisés
    /// (README, bootloader/…), ou réglage config/… déjà présent (on garde celui de l'utilisateur).
    /// </summary>
    internal static string? MapEntry(string sdRoot, string entryName)
    {
        // On filtre sur le chemin RÉSOLU : "switch/../bootloader/x" ne doit pas passer pour du switch/.
        // ResolveInside rejette (exception) tout ce qui sortirait de la carte.
        var full = Deployer.ResolveInside(sdRoot, Deployer.Normalize(entryName));
        var p = Deployer.Normalize(Path.GetRelativePath(sdRoot, full));
        if (!AllowedRoots.Any(r => p.StartsWith(r, OIC))) return null;
        if (p.StartsWith("config/", OIC) && File.Exists(full)) return null;
        return p;
    }

    internal static IReadOnlyDictionary<string, string> ReadManifest(string sdRoot)
    {
        var path = Deployer.ResolveInside(sdRoot, ManifestPath);
        try
        {
            if (File.Exists(path) &&
                JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) is { } d)
                return new Dictionary<string, string>(d, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException) { }
        catch (IOException) { }
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    internal static void WriteManifest(string sdRoot, string id, string tag)
    {
        var current = new Dictionary<string, string>(ReadManifest(sdRoot), StringComparer.OrdinalIgnoreCase) { [id] = tag };
        var path = Deployer.ResolveInside(sdRoot, ManifestPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(current, new JsonSerializerOptions { WriteIndented = true }));
    }
}
