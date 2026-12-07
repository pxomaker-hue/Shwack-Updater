using System.Text.Json;

namespace Shwack.Core;

public sealed class Settings
{
    /// <summary>Où déposer le payload Hekate à injecter (celui que TegraRcmGUI doit utiliser).</summary>
    public string PayloadDir { get; set; } = @"V:\HACK SWITCH";

    /// <summary>Où ranger les sauvegardes faites avant chaque mise à jour.</summary>
    public string BackupDir { get; set; } = @"V:\HACK SWITCH\Sauvegardes";

    /// <summary>
    /// Firmware de l'emuMMC, saisi à la main : il n'est écrit nulle part en clair sur la carte SD.
    /// (Paramètres > Système sur la console, en ayant démarré l'emuMMC.)
    /// </summary>
    public string? EmuMmcFirmware { get; set; }

    public string? LastSdRoot { get; set; }

    /// <summary>Chemin de TegraRcmSmash.exe (le moteur d'injection de TegraRcmGUI). Détecté automatiquement s'il est vide.</summary>
    public string? TegraRcmSmashPath { get; set; }

    /// <summary>Fichier prod.keys de l'utilisateur (extrait de sa console avec Lockpick_RCM). Cherché automatiquement s'il est vide.</summary>
    public string? ProdKeysPath { get; set; }

    public static string AppDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ShwackUpdater");

    public static string CacheDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShwackUpdater", "cache");

    private static string FilePath => Path.Combine(AppDataDir, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new Settings();
        }
        catch (JsonException) { }
        return new Settings();
    }

    public void Save()
    {
        Directory.CreateDirectory(AppDataDir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    public Version? ParsedFirmware =>
        Version.TryParse(EmuMmcFirmware?.Trim(), out var v) ? Normalize(v) : null;

    /// <summary>"20.5" devient 20.5.0, pour pouvoir comparer avec les versions à trois nombres.</summary>
    public static Version Normalize(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));
}
