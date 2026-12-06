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
public sealed record AppCatalogEntry(
    string Id,
    string Name,
    string Owner,
    string Repo,
    string AssetPattern,
    string InstallPath,
    string? ZipEntryPattern = null,
    bool DateVersioned = false,
    bool AllowPrerelease = false)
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

    private const int CurrentVersion = 3;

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

    /// <summary>Ajoute les nouvelles sources par défaut à un catalogue plus ancien, sans toucher aux entrées de l'utilisateur.</summary>
    private static AppCatalog Migrate(AppCatalog loaded)
    {
        if (loaded.Version >= CurrentVersion) return loaded;

        var ids = loaded.Apps.Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var e in Default().Apps)
            if (ids.Add(e.Id)) loaded.Apps.Add(e);

        loaded.Version = CurrentVersion;
        loaded.Save();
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
            new("dbi", "DBI", "rashevskyv", "dbi",
                @"^DBI\.nro$", "switch/DBI.nro"),
            new("sphaira", "sphaira", "ITotalJustice", "sphaira",
                @"^sphaira\.zip$", "switch/sphaira/sphaira.nro", ZipEntryPattern: @"(^|/)sphaira\.nro$"),
            new("moonlight", "Moonlight", "XITRIX", "Moonlight-Switch",
                @"^Moonlight-Switch\.nro$", "switch/Moonlight-Switch/Moonlight-Switch.nro"),
            new("aio-switch-updater", "All-in-One Switch Updater", "HamletDuFromage", "aio-switch-updater",
                @"^aio-switch-updater\.zip$", "switch/aio-switch-updater/aio-switch-updater.nro",
                ZipEntryPattern: @"(^|/)aio-switch-updater\.nro$"),
            new("sigpatches-updater", "Sigpatches Updater", "HamletDuFromage", "sigpatches-updater",
                @"^sigpatches-updater\.zip$", "switch/sigpatches-updater/sigpatches-updater.nro",
                ZipEntryPattern: @"(^|/)sigpatches-updater\.nro$"),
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
        ],
    };
}
