using System.Text.Json;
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
/// <param name="InstallPath">Chemin du .nro sur la carte SD, relatif à la racine (ex. "switch/NX-Shell/NX-Shell.nro").</param>
/// <param name="ZipEntryPattern">Si l'asset est un .zip : regex de l'entrée .nro à en extraire. Null si l'asset est déjà un .nro.</param>
/// <param name="DateVersioned">Vrai si le dépôt tague ses releases par date (ex. "12/02/2025") : la comparaison numérique de versions est alors trompeuse, on signale « à vérifier ».</param>
public sealed record AppCatalogEntry(
    string Id,
    string Name,
    string Owner,
    string Repo,
    string AssetPattern,
    string InstallPath,
    string? ZipEntryPattern = null,
    bool DateVersioned = false)
{
    /// <summary>Nom de fichier attendu du .nro (dernier segment du chemin d'installation).</summary>
    public string NroFileName => Path.GetFileName(InstallPath.Replace('\\', '/'));

    public Repo ToRepo() => new(Owner, Repo);
}

/// <summary>
/// Catalogue des homebrews gérés par l'appli. Stocké en JSON éditable dans %AppData%\ShwackUpdater\apps.json ;
/// un catalogue par défaut est écrit au premier lancement, puis jamais écrasé automatiquement.
/// </summary>
public sealed class AppCatalog
{
    public int Version { get; set; } = 1;
    public List<AppCatalogEntry> Apps { get; set; } = [];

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
                if (loaded is { Apps.Count: > 0 }) return loaded;
            }
        }
        catch (JsonException) { }

        var def = Default();
        def.Save(); // sème le fichier éditable au premier lancement
        return def;
    }

    public void Save()
    {
        Directory.CreateDirectory(Settings.AppDataDir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>
    /// Homebrews courants livrés en .nro direct dans leurs releases. Les apps livrées en archive
    /// (overlays Tesla, sysmodules…) viendront plus tard avec leur ZipEntryPattern.
    /// </summary>
    public static AppCatalog Default() => new()
    {
        Version = 1,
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
        ],
    };
}
