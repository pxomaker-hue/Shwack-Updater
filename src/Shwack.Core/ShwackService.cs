using System.IO.Compression;
using System.Runtime.Versioning;
using Shwack.Core.Apps;
using Shwack.Core.Deploy;
using Shwack.Core.Firmware;
using Shwack.Core.Games;
using Shwack.Core.Packages;
using Shwack.Core.Rcm;
using Shwack.Core.Releases;
using Shwack.Core.Sd;
using Shwack.Core.Versions;

namespace Shwack.Core;

public enum Level { Ok, Info, Warning, Error }

public sealed record StatusRow(string Component, string OnSd, string Latest, Level Level, string Detail);

public sealed record Analysis(
    SdReport Sd,
    ReleaseInfo? LatestHekate,
    ReleaseInfo? LatestAtmosphere,
    IReadOnlyList<StatusRow> Rows);

/// <summary>Assemble les briques : lecture de la carte SD, GitHub, cache, mises à jour.</summary>
public sealed class ShwackService(GitHubReleaseClient github, ReleaseCache cache, Settings settings, FirmwarePrep firmware)
{
    private readonly AppUpdater _apps = new(github, cache, settings);
    private readonly PackageManager _packages = new(github, cache, settings);

    public static ShwackService CreateDefault(Settings settings)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ShwackUpdater/0.1");
        return new ShwackService(
            new GitHubReleaseClient(http),
            new ReleaseCache(http, Settings.CacheDir),
            settings,
            new FirmwarePrep(http));
    }

    public async Task<Analysis> AnalyzeAsync(string sdRoot, IProgress<string>? log = null, CancellationToken ct = default)
    {
        log?.Report($"Lecture de la carte SD {sdRoot}…");
        var sd = SdCard.Inspect(sdRoot);

        log?.Report("Recherche des dernières versions sur GitHub…");
        var hekateReleases = await github.GetReleasesAsync(Repo.Hekate, ct);
        var amsReleases = await github.GetReleasesAsync(Repo.Atmosphere, ct);
        var latestHekate = hekateReleases.MaxBy(r => r.Version);
        var latestAms = amsReleases.MaxBy(r => r.Version);

        // Facultatif : sans réseau (ou quota GitHub épuisé), on analyse quand même le journal de sys-patch.
        string? latestSysPatch = null;
        try { latestSysPatch = (await github.GetLatestReleaseAsync(Repo.SysPatch, ct: ct))?.Tag; }
        catch (HttpRequestException) { }

        var rows = new List<StatusRow>
        {
            HekateRow(sd, latestHekate),
            await IntegrityRowAsync(sd, hekateReleases, log, ct),
            RebootPayloadRow(sd),
            PayloadRow(sd),
            AtmosphereRow(sd, latestAms),
            FirmwareRow(sd),
            SysPatchRow(SysPatch.Inspect(sdRoot), latestSysPatch, settings.ParsedFirmware),
        };
        if (sd.StrayPayloads.Count > 0)
            rows.Add(new StatusRow("Payloads à la racine", string.Join(", ", sd.StrayPayloads), "–", Level.Info,
                "Hekate ne les lit pas. Ce sont des restes : à supprimer pour éviter de se tromper de fichier."));
        if (!sd.HasHekateIni)
            rows.Add(new StatusRow("hekate_ipl.ini", "absent", "–", Level.Warning,
                "Pas de menu de démarrage configuré : Hekate n'affichera aucune entrée emuMMC/sysMMC/Stock."));

        return new Analysis(sd, latestHekate, latestAms, rows);
    }

    // ---- Homebrews (.nro) ----

    public Task<IReadOnlyList<AppStatus>> ScanAppsAsync(string sdRoot, AppCatalog catalog,
        IProgress<string>? log = null, CancellationToken ct = default) =>
        _apps.ScanAsync(sdRoot, catalog, log, ct);

    public Task<DeployResult> UpdateAppAsync(string sdRoot, AppStatus status,
        IProgress<string>? log = null, CancellationToken ct = default) =>
        _apps.InstallAsync(sdRoot, status, log, ct);

    public Task<AppUninstallResult> UninstallAppAsync(string sdRoot, AppStatus status,
        IProgress<string>? log = null, CancellationToken ct = default) =>
        _apps.UninstallAsync(sdRoot, status, log, ct);

    // ---- Modules système ----

    public Task<IReadOnlyList<PackageStatus>> ScanPackagesAsync(string sdRoot,
        IProgress<string>? log = null, CancellationToken ct = default) =>
        _packages.ScanAsync(sdRoot, null, log, ct);

    public Task<DeployResult> InstallPackageAsync(string sdRoot, PackageStatus status,
        IProgress<string>? log = null, CancellationToken ct = default) =>
        _packages.InstallAsync(sdRoot, status, log, ct);

    // ---- Firmware (préparation pour Daybreak) ----

    /// <summary>
    /// Prépare un firmware pour Daybreak à partir d'une source fournie par l'utilisateur (dossier, .zip ou URL).
    /// Dépose les .nca dans sd:/firmware/&lt;version&gt;/ ; l'installation réelle se fait ensuite sur la console via Daybreak.
    /// </summary>
    public Task<FirmwarePrepResult> PrepareFirmwareAsync(string source, bool sourceIsUrl, string sdRoot,
        string? versionLabel, IProgress<string>? log = null, CancellationToken ct = default) =>
        firmware.PrepareAsync(source, sourceIsUrl, sdRoot, versionLabel, log, ct);

    // ---- Jeux (.nsp) : langues ----

    /// <summary>
    /// Lit les langues de fichiers .nsp sur le PC. Les clés viennent du prod.keys de l'utilisateur
    /// (réglage, sinon sd:/switch/prod.keys, sinon %USERPROFILE%\.switch\prod.keys).
    /// </summary>
    public async Task<GameScanResult> InspectGamesAsync(IReadOnlyList<string> paths, string? sdRoot,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        var keysPath = KeySet.Find(settings.ProdKeysPath, sdRoot)
            ?? throw new FileNotFoundException(
                "prod.keys introuvable. Extrais les clés de ta console avec Lockpick_RCM (il écrit sd:/switch/prod.keys), " +
                "puis choisis le fichier avec « prod.keys… » dans l'onglet Jeux.");
        var keys = KeySet.Load(keysPath);
        log?.Report($"Clés : {keysPath} ({keys.Count} clés).");

        var games = new List<GameInfo>();
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            log?.Report($"Lecture de {Path.GetFileName(path)}…");
            games.AddRange(await Task.Run(() => NspInspector.Inspect(path, keys), ct));
        }
        return new GameScanResult(keysPath, games);
    }

    /// <summary>Jeux installés sur la console, d'après l'export de Shwack Export sur la carte SD.</summary>
    public static InstalledGames.Scan LoadInstalledGames(string sdRoot) => InstalledGames.Load(sdRoot);

    /// <summary>Fichiers de jeux (.nsp, .nsz, .xci, .xcz) d'un dossier (sous-dossiers compris), triés par nom.</summary>
    public static IReadOnlyList<string> FindGameFiles(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => NspInspector.Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public async Task<HekateUpdateResult> UpdateHekateAsync(string sdRoot, ReleaseInfo release,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        var zip = await DownloadHekateZipAsync(release, log, ct);
        log?.Report($"Installation de Hekate {release.Version} sur {sdRoot}…");
        return await Task.Run(() => Updates.ApplyHekate(zip, sdRoot, settings.BackupDir, settings.PayloadDir), ct);
    }

    /// <summary>Remet dans le dossier des payloads le .bin qui correspond à la carte SD, sans toucher à la carte.</summary>
    public async Task<string> ExportPayloadAsync(Version version, IProgress<string>? log = null, CancellationToken ct = default)
    {
        var release = await github.GetVersionAsync(Repo.Hekate, version, ct)
            ?? throw new InvalidOperationException($"Hekate {version} introuvable sur GitHub.");
        var zipPath = await DownloadHekateZipAsync(release, log, ct);
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = Updates.FindHekatePayload(zip) ?? throw new InvalidDataException("Payload absent de l'archive.");
        Directory.CreateDirectory(settings.PayloadDir);
        var dest = Path.Combine(settings.PayloadDir, entry.Name);
        entry.ExtractToFile(dest, overwrite: true);
        return dest;
    }

    /// <summary>
    /// Injecte dans la console en RCM le payload Hekate qui correspond à la carte SD.
    /// Prépare le payload d'abord s'il n'est pas déjà dans le dossier des payloads.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public async Task<InjectionResult> InjectForSdAsync(string sdRoot, IProgress<string>? log = null, CancellationToken ct = default)
    {
        var version = HekateVersionReader.ReadFile(Path.Combine(sdRoot, "bootloader", "update.bin"))
            ?? throw new InvalidOperationException("Version de Hekate illisible sur la carte SD : analyse-la d'abord.");

        // On injecte exactement la version présente sur la carte, jamais une autre.
        var payload = Path.Combine(settings.PayloadDir, $"hekate_ctcaer_{version}.bin");
        if (HekateVersionReader.ReadFile(payload) != version)
        {
            log?.Report($"Préparation du payload Hekate {version}…");
            payload = await ExportPayloadAsync(version, log, ct);
        }

        return await InjectPayloadAsync(payload, log, ct);
    }

    /// <summary>
    /// Injecte un payload déjà prêt dans la console en RCM. Ne nécessite PAS que la carte SD soit sur le PC :
    /// au moment d'injecter, elle est dans la console (c'est elle qui fournit /bootloader à Hekate ensuite).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public async Task<InjectionResult> InjectPayloadAsync(string payloadPath, IProgress<string>? log = null, CancellationToken ct = default)
    {
        var rcm = RcmDetector.Detect();
        if (rcm.State != RcmState.Ready)
            return new InjectionResult(false, rcm.Detail ?? "Console en RCM non prête.", "");

        var smash = settings.TegraRcmSmashPath ?? PayloadInjector.Locate()
            ?? throw new InvalidOperationException(
                "Moteur d'injection introuvable. La copie intégrée (tools\\injector) est absente ; " +
                "indique un chemin vers TegraRcmSmash.exe dans les réglages.");

        return await new PayloadInjector(smash).InjectAsync(payloadPath, wait: true, log, ct);
    }

    /// <summary>Payload Hekate prêt le plus récent dans le dossier des payloads (pour injecter sans carte SD montée).</summary>
    public (string Path, Version Version)? FindPreparedPayload()
    {
        if (!Directory.Exists(settings.PayloadDir)) return null;
        return Directory.EnumerateFiles(settings.PayloadDir, "hekate_ctcaer_*.bin")
            .Select(p => (Path: p, Version: HekateVersionReader.ReadFile(p)))
            .Where(x => x.Version is not null)
            .OrderByDescending(x => x.Version)
            .Select(x => ((string, Version)?)(x.Path, x.Version!))
            .FirstOrDefault();
    }

    public async Task<DeployResult> UpdateAtmosphereAsync(string sdRoot, ReleaseInfo release,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        var zipAsset = release.Assets.FirstOrDefault(a =>
                a.Name.StartsWith("atmosphere-", StringComparison.OrdinalIgnoreCase) &&
                a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"Pas d'archive atmosphere-*.zip dans la version {release.Tag}.");
        var fuseeAsset = release.Assets.FirstOrDefault(a => a.Name.Equals("fusee.bin", StringComparison.OrdinalIgnoreCase));

        var zip = await cache.GetAsync(Repo.Atmosphere, release, zipAsset, log, ct);
        var fusee = fuseeAsset is null ? null : await cache.GetAsync(Repo.Atmosphere, release, fuseeAsset, log, ct);

        // Garde-fou : le nouveau package3 doit savoir démarrer le firmware de l'emuMMC.
        var newInfo = ReadPackage3FromZip(zip)
            ?? throw new InvalidDataException("Impossible de lire atmosphere/package3 dans l'archive.");
        if (settings.ParsedFirmware is { } fw && fw > newInfo.MaxSupportedFirmware)
            throw new InvalidOperationException(
                $"Atmosphère {newInfo.Version} ne prend en charge que jusqu'au firmware {newInfo.MaxSupportedFirmware}, " +
                $"or ton emuMMC est en {fw}. Mise à jour annulée.");

        log?.Report($"Installation d'Atmosphère {newInfo.Version} (firmwares jusqu'au {newInfo.MaxSupportedFirmware})…");
        return await Task.Run(() => Updates.ApplyAtmosphere(zip, fusee, sdRoot, settings.BackupDir), ct);
    }

    private async Task<string> DownloadHekateZipAsync(ReleaseInfo release, IProgress<string>? log, CancellationToken ct)
    {
        var asset = release.Assets.FirstOrDefault(a =>
                a.Name.StartsWith("hekate_ctcaer_", StringComparison.OrdinalIgnoreCase) &&
                a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"Pas d'archive hekate_ctcaer_*.zip dans la version {release.Tag}.");
        return await cache.GetAsync(Repo.Hekate, release, asset, log, ct);
    }

    private static AtmospherePackageInfo? ReadPackage3FromZip(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.GetEntry("atmosphere/package3");
        if (entry is null) return null;
        using var s = entry.Open();
        var buffer = new byte[0x40];
        var read = s.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return AtmosphereVersionReader.Read(buffer.AsSpan(0, read));
    }

    // ---- Lignes du tableau d'état ----

    private static string V(Version? v) => v?.ToString() ?? "inconnue";

    private static StatusRow HekateRow(SdReport sd, ReleaseInfo? latest)
    {
        if (sd.Hekate is null)
            return new("Hekate", "inconnue", V(latest?.Version), Level.Error,
                "bootloader/update.bin absent ou illisible.");
        if (latest is not null && sd.Hekate < latest.Version)
            return new("Hekate", V(sd.Hekate), V(latest.Version), Level.Warning, "Mise à jour disponible.");
        return new("Hekate", V(sd.Hekate), V(latest?.Version), Level.Ok, "À jour.");
    }

    private async Task<StatusRow> IntegrityRowAsync(SdReport sd, IReadOnlyList<ReleaseInfo> releases,
        IProgress<string>? log, CancellationToken ct)
    {
        const string name = "Cohérence de /bootloader";
        if (sd.Hekate is null) return new(name, "–", "–", Level.Info, "Version de Hekate inconnue : vérification impossible.");

        var release = releases.FirstOrDefault(r => r.Version == sd.Hekate);
        if (release is null)
            return new(name, "–", "–", Level.Info, $"La version {sd.Hekate} n'est pas dans les versions récentes de GitHub.");

        log?.Report($"Comparaison de /bootloader avec Hekate {sd.Hekate} officiel…");
        var zip = await DownloadHekateZipAsync(release, log, ct);
        var problems = await Task.Run(() => Updates.CheckBootloaderIntegrity(zip, sd.Root), ct);
        return problems.Count == 0
            ? new(name, "conforme", V(sd.Hekate), Level.Ok, $"Identique à Hekate {sd.Hekate} officiel.")
            : new(name, $"{problems.Count} écart(s)", V(sd.Hekate), Level.Error,
                "Versions mélangées : " + string.Join(", ", problems) + ". Réinstaller Hekate corrige ça.");
    }

    private static StatusRow RebootPayloadRow(SdReport sd)
    {
        const string name = "reboot_payload.bin";
        if (sd.RebootPayload is null)
            return new(name, "absent", V(sd.Hekate), Level.Info, "Redémarrer depuis Atmosphère n'ira pas dans Hekate.");
        return sd.RebootPayload == sd.Hekate
            ? new(name, V(sd.RebootPayload), V(sd.Hekate), Level.Ok, "Même version que Hekate.")
            : new(name, V(sd.RebootPayload), V(sd.Hekate), Level.Warning,
                "Différent de Hekate : sera aligné à la prochaine installation de Hekate.");
    }

    private StatusRow PayloadRow(SdReport sd)
    {
        const string name = "Payload à injecter";
        if (sd.Hekate is null) return new(name, "–", "–", Level.Info, "Version de Hekate inconnue.");
        var path = Path.Combine(settings.PayloadDir, $"hekate_ctcaer_{sd.Hekate}.bin");
        return HekateVersionReader.ReadFile(path) == sd.Hekate
            ? new(name, Path.GetFileName(path), V(sd.Hekate), Level.Ok, path)
            : new(name, "absent", V(sd.Hekate), Level.Warning,
                $"Aucun hekate_ctcaer_{sd.Hekate}.bin dans {settings.PayloadDir} : utilise « Préparer le payload ».");
    }

    private static StatusRow AtmosphereRow(SdReport sd, ReleaseInfo? latest)
    {
        if (sd.Atmosphere is null)
            return new("Atmosphère", "inconnue", V(latest?.Version), Level.Error, "atmosphere/package3 absent ou illisible.");
        var detail = $"Démarre les firmwares jusqu'au {sd.Atmosphere.MaxSupportedFirmware}.";
        return latest is not null && sd.Atmosphere.Version < latest.Version
            ? new("Atmosphère", V(sd.Atmosphere.Version), V(latest.Version), Level.Warning, "Mise à jour disponible. " + detail)
            : new("Atmosphère", V(sd.Atmosphere.Version), V(latest?.Version), Level.Ok, "À jour. " + detail);
    }

    /// <summary>
    /// État de sys-patch d'après son journal du dernier démarrage. Un "Unpatched" en [fs], [es] ou [ldr]
    /// signifie que les jeux installés et les forwarders ne démarreront pas : il faut mettre sys-patch à jour.
    /// </summary>
    internal static StatusRow SysPatchRow(SysPatchInfo info, string? latestTag, Version? emuMmcFirmware)
    {
        const string name = "sys-patch";
        var latest = latestTag ?? "inconnue";

        if (!info.Installed)
            return new(name, "absent", latest, Level.Info,
                "Pas de sys-patch : les jeux installés et les forwarders ne démarreront pas, " +
                "sauf si tu utilises des sigpatches classiques.");

        var log = info.Log;
        var onSd = log?.Version is { } v ? v.Split('-')[0] : "installé";
        var update = latestTag is not null && Apps.AppVersions.Compare(log?.Version, latestTag) < 0;
        var notes = new List<string>();
        if (!info.Boot2Flag)
            notes.Add("flags/boot2.flag absent : Atmosphère risque de ne pas le lancer au démarrage.");

        if (log is null)
        {
            notes.Insert(0, "Pas de journal : démarre une fois la console sous CFW (journalisation activée dans config/sys-patch/config.ini).");
            return new(name, onSd, latest, Level.Warning, string.Join(" ", notes));
        }

        // Le journal décrit le DERNIER démarrage : il peut dater d'avant une mise à jour du firmware.
        var when = info.LogDate is { } d ? $" du {d:dd/MM/yyyy HH:mm}" : "";
        var logFw = log.FirmwareVersion;
        var context = $"Dernier démarrage{when} : FW {logFw ?? "?"}, Atmosphère {log.AtmosphereVersion ?? "?"}.";
        if (emuMmcFirmware is not null && Version.TryParse(logFw, out var fw) && fw != emuMmcFirmware)
            notes.Add(fw > emuMmcFirmware
                // La console a démarré sur un firmware plus récent que celui indiqué : ce sont les réglages qui sont en retard.
                ? $"Le firmware indiqué dans les réglages ({emuMmcFirmware}) est dépassé : la console a démarré en {fw}. Mets-le à jour en haut de la fenêtre."
                : $"Journal antérieur à ton firmware actuel ({emuMmcFirmware}) : démarre la console une fois pour le mettre à jour.");

        var unpatched = log.CriticalUnpatched;
        if (unpatched.Count > 0)
            return new(name, onSd, latest, Level.Error,
                $"Patches NON appliqués : {string.Join(", ", unpatched)}. Les jeux installés et les forwarders " +
                $"ne démarreront pas : mets sys-patch à jour{(update ? $" (→ {latestTag})" : "")}. " +
                context + (notes.Count > 0 ? " " + string.Join(" ", notes) : ""));

        if (update || !info.Boot2Flag)
            return new(name, onSd, latest, Level.Warning,
                (update ? "Mise à jour disponible. " : "") + context + (notes.Count > 0 ? " " + string.Join(" ", notes) : ""));

        return new(name, onSd, latest, Level.Ok,
            "Patches appliqués. " + context + (notes.Count > 0 ? " " + string.Join(" ", notes) : ""));
    }

    private StatusRow FirmwareRow(SdReport sd)
    {
        const string name = "Firmware emuMMC";
        var fw = settings.ParsedFirmware;
        if (fw is null)
            return new(name, "non renseigné", "–", Level.Info,
                "Indique-le (Paramètres > Système, sous emuMMC) pour vérifier la compatibilité avec Atmosphère.");
        if (sd.Atmosphere is null) return new(name, fw.ToString(), "–", Level.Info, "Atmosphère illisible.");
        return fw <= sd.Atmosphere.MaxSupportedFirmware
            ? new(name, fw.ToString(), $"≤ {sd.Atmosphere.MaxSupportedFirmware}", Level.Ok,
                $"Pris en charge par Atmosphère {sd.Atmosphere.Version}.")
            : new(name, fw.ToString(), $"≤ {sd.Atmosphere.MaxSupportedFirmware}", Level.Error,
                $"Atmosphère {sd.Atmosphere.Version} ne sait pas démarrer ce firmware : mets Atmosphère à jour.");
    }
}

public sealed record GameScanResult(string KeysPath, IReadOnlyList<GameInfo> Games);
