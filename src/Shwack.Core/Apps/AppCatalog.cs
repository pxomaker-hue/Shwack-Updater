using System.Text.Json;
using System.Text.Json.Serialization;
using Shwack.Core.Releases;

namespace Shwack.Core.Apps;

/// <summary>
/// Décrit un homebrew connu et comment l'installer depuis ses releases GitHub.
/// </summary>
/// <param name="Id">Identifiant stable (minuscules), sert de clé et de nom de cache.</param>
/// <param name="Name">Nom affiché.</param>
/// <param name="Owner">Propriétaire du dépôt GitHub.</param>
/// <param name="Repo">Nom du dépôt GitHub.</param>
/// <param name="AssetPattern">Regex (insensible à la casse) choisissant l'asset à télécharger dans la release.</param>
/// <param name="InstallPath">Chemin par défaut du .nro sur la carte SD si l'appli n'y est pas encore (ex. "switch/NX-Shell/NX-Shell.nro").</param>
/// <param name="ZipEntryPattern">Si l'asset est un .zip : regex de l'entrée .nro à en extraire. Null si l'asset est déjà un .nro.</param>
/// <param name="DateVersioned">Vrai si le dépôt tague par date (ex. "12/02/2025") : la comparaison numérique est trompeuse, on signale « à vérifier ».</param>
/// <param name="AllowPrerelease">Vrai si le dépôt ne publie que des pré-releases (ex. un outil en bêta) : on les accepte pour ce dépôt.</param>
/// <param name="CompanionAssetPattern">Regex d'un second asset de la même release à installer à côté du .nro (ex. fichier de traduction), ou null.</param>
/// <param name="CompanionFileName">Nom à donner à ce second fichier dans le dossier du .nro (ex. « translation.bin »).</param>
public sealed record AppCatalogEntry(
    string Id,
    string Name,
    string Owner,
    string Repo,
    string AssetPattern,
    string InstallPath,
    string? ZipEntryPattern = null,
    bool DateVersioned = false,
    bool AllowPrerelease = false,
    string? CompanionAssetPattern = null,
    string? CompanionFileName = null)
{
    /// <summary>Nom de fichier attendu du .nro (dernier segment du chemin d'installation). Sert à relier une appli découverte à sa source.</summary>
    [JsonIgnore]
    public string NroFileName => Path.GetFileName(InstallPath.Replace('\\', '/'));

    public Repo ToRepo() => new(Owner, Repo);
}

/// <summary>
/// Catalogue des sources de mise à jour. Stocké en JSON éditable dans %AppData%\ShwackUpdater\apps.json.
/// Il ne définit PAS la liste des applis affichées (celle-ci vient du scan de la carte SD) : il sert à
/// relier une appli trouvée à son dépôt GitHub. Semé au premier lancement, puis complété par migration.
/// </summary>
public sealed class AppCatalog
{
    public int Version { get; set; } = CurrentVersion;
    public List<AppCatalogEntry> Apps { get; set; } = [];

    private const int CurrentVersion = 9;

    /// <summary>
    /// Sources ajoutées par erreur puis retirées : supprimées des catalogues enregistrés à la migration.
    /// sigpatches-updater : abandonné depuis 2020, ne fournit plus de sigpatches pour les firmwares actuels.
    /// </summary>
    internal static readonly IReadOnlySet<string> RetiredIds =
        new HashSet<string>(["sigpatches-updater"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Sources dont la définition a changé : à la migration depuis une version antérieure à celle indiquée,
    /// l'entrée enregistrée est remplacée par celle par défaut.
    /// dbi (v9) : DBI n'est plus qu'en russe depuis la v6xx ; on prend la version traduite de DBIPatcher, en français.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, int> ReplacedIds =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["dbi"] = 9 };

    /// <summary>Chemin du fichier catalogue éditable (%AppData%\ShwackUpdater\apps.json).</summary>
    public static string FilePath => Path.Combine(Settings.AppDataDir, "apps.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppCatalog Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<AppCatalog>(File.ReadAllText(FilePath), Json);
                if (loaded is { Apps.Count: > 0 }) return Migrate(loaded);
            }
        }
        catch (JsonException) { }

        var def = Default();
        def.Save();
        return def;
    }

    /// <summary>
    /// Met à niveau un catalogue plus ancien : retire les sources abandonnées et ajoute les nouvelles sources par défaut.
    /// Les autres entrées de l'utilisateur ne sont pas touchées.
    /// </summary>
    internal static AppCatalog Migrate(AppCatalog loaded, bool save = true)
    {
        if (loaded.Version >= CurrentVersion) return loaded;

        var defaults = Default().Apps;
        loaded.Apps.RemoveAll(a => RetiredIds.Contains(a.Id));
        for (var i = 0; i < loaded.Apps.Count; i++)
            if (ReplacedIds.TryGetValue(loaded.Apps[i].Id, out var since) && loaded.Version < since &&
                defaults.FirstOrDefault(d => d.Id.Equals(loaded.Apps[i].Id, StringComparison.OrdinalIgnoreCase)) is { } replacement)
                loaded.Apps[i] = replacement;

        var ids = loaded.Apps.Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var e in defaults)
            if (ids.Add(e.Id)) loaded.Apps.Add(e);

        loaded.Version = CurrentVersion;
        if (save) loaded.Save();
        return loaded;
    }

    public void Save()
    {
        Directory.CreateDirectory(Settings.AppDataDir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>Sources de mise à jour vérifiées (dépôts et noms d'asset contrôlés sur l'API GitHub).</summary>
    public static AppCatalog Default() => new()
    {
        Version = CurrentVersion,
        Apps =
        [
            new("hb-appstore", "Homebrew App Store", "fortheusers", "hb-appstore",
                @"^appstore\.nro$", "switch/appstore.nro"),
            new("nx-shell", "NX-Shell", "joel16", "NX-Shell",
                @"^NX-Shell\.nro$", "switch/NX-Shell/NX-Shell.nro"),
            new("goldleaf", "Goldleaf", "XorTroll", "Goldleaf",
                @"^Goldleaf.*\.nro$", "switch/Goldleaf.nro"),
            new("jksv", "JKSV", "J-D-K", "JKSV",
                @"^JKSV\.nro$", "switch/JKSV/JKSV.nro", DateVersioned: true),
            new("ftpd", "ftpd", "mtheall", "ftpd",
                @"^ftpd\.nro$", "switch/ftpd.nro"),
            new("checkpoint", "Checkpoint", "BernardoGiordano", "Checkpoint",
                @"^Checkpoint\.nro$", "switch/Checkpoint/Checkpoint.nro"),
            // DBI d'origine (rashevskyv/dbi) : russe seulement depuis la v6xx. DBIPatcher publie le même DBI.nro
            // patché + un fichier de traduction par langue, à poser à côté sous le nom translation.bin.
            new("dbi", "DBI (en français)", "rashevskyv", "DBIPatcher",
                @"^DBI\.nro$", "switch/DBI/DBI.nro",
                CompanionAssetPattern: @"^translation_fr\.bin$", CompanionFileName: "translation.bin"),
            new("sphaira", "sphaira", "ITotalJustice", "sphaira",
                @"^sphaira\.zip$", "switch/sphaira/sphaira.nro", ZipEntryPattern: @"(^|/)sphaira\.nro$"),
            new("moonlight", "Moonlight", "XITRIX", "Moonlight-Switch",
                @"^Moonlight-Switch\.nro$", "switch/Moonlight-Switch/Moonlight-Switch.nro"),
            new("aio-switch-updater", "All-in-One Switch Updater", "HamletDuFromage", "aio-switch-updater",
                @"^aio-switch-updater\.zip$", "switch/aio-switch-updater/aio-switch-updater.nro",
                ZipEntryPattern: @"(^|/)aio-switch-updater\.nro$"),
            new("90dns-tester", "90DNS Tester", "meganukebmp", "Switch_90DNS_tester",
                @"^Switch_90DNS_tester\.nro$", "switch/Switch_90DNS_tester/Switch_90DNS_tester.nro"),
            // La version « stable » date de 2022 ; la réécriture maintenue n'est publiée qu'en préversion.
            new("nxdumptool", "nxdumptool (rewrite)", "DarkMatterCore", "nxdumptool",
                @"^nxdt_rw_poc\.nro$", "switch/nxdumptool/nxdt_rw_poc.nro", AllowPrerelease: true),
            new("cyberfoil", "CyberFoil", "luketanti", "CyberFoil",
                @"^cyberfoil\.zip$", "switch/CyberFoil/cyberfoil.nro",
                ZipEntryPattern: @"(^|/)cyberfoil\.nro$"),
            new("simplemodmanager", "SimpleModManager", "nadrino", "SimpleModManager",
                @"^SimpleModManager\.nro$", "switch/SimpleModManager/SimpleModManager.nro"),
            new("simplemoddownloader", "SimpleModDownloader", "PoloNX", "SimpleModDownloader",
                @"^SimpleModDownloader\.nro$", "switch/SimpleModDownloader.nro"),
            new("breeze", "Breeze", "tomvita", "Breeze-Beta",
                @"^Breeze\.zip$", "switch/breeze/Breeze.nro", ZipEntryPattern: @"(^|/)Breeze\.nro$",
                AllowPrerelease: true),
            new("edizon-se", "EdiZon SE", "tomvita", "EdiZon-SE",
                @"^edizon\.zip$", "switch/EdiZon/EdiZon.nro", ZipEntryPattern: @"(^|/)EdiZon\.nro$"),
            new("linkalho", "Linkalho", "impeeza", "linkalho",
                @"^linkalho.*\.zip$", "switch/linkalho.nro", ZipEntryPattern: @"(^|/)linkalho\.nro$"),
            new("nxthemes-installer", "NXThemes Installer", "exelix11", "SwitchThemeInjector",
                @"^NXThemesInstaller\.nro$", "switch/Switch_themes_Installer/NXThemesInstaller.nro"),
            new("themezer-nx", "Themezer-NX", "ThemezerNX", "Themezer-NX",
                @"^themezer-nx\.nro$", "switch/ThemezerNX/themezer-nx.nro"),
            // Force la langue (et la région) d'un jeu, titre par titre, via la surcharge de réglages d'Atmosphère.
            // Utile quand un jeu contient le français mais démarre dans une autre langue.
            new("nx-locale-switcher", "NX Locale Switcher", "HamletDuFromage", "nx-locale-switcher",
                @"^nx-locale-switcher\.nro$", "switch/nx-locale-switcher.nro"),
            // Homebrew de ce dépôt (compilé par GitHub Actions) : exporte la liste des jeux installés et leurs langues,
            // lue ensuite par l'onglet Jeux. Les jeux installés ne sont pas lisibles depuis le PC (chiffrés par console).
            new("shwack-export", "Shwack Export", "pxomaker-hue", "Shwack-Updater",
                @"^shwack-export\.nro$", "switch/shwack-export/shwack-export.nro"),
        ],
    };
}
