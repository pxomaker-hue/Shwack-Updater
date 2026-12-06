namespace Shwack.Core.Sd;

/// <summary>
/// Journal écrit par sys-patch à chaque démarrage (config/sys-patch/log.ini) : pour chaque patch,
/// "Patched", "Skipped" (inutile pour ce firmware), "Disabled" (désactivé) ou "Unpatched" (motif introuvable).
/// </summary>
public sealed class SysPatchLog(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> sections)
{
    /// <summary>Sections dont un "Unpatched" empêche les jeux installés de démarrer (signatures, tickets, lanceur).</summary>
    public static readonly string[] CriticalSections = ["fs", "es", "ldr"];

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Sections { get; } = sections;

    public string? Get(string section, string key) =>
        Sections.TryGetValue(section, out var s) && s.TryGetValue(key, out var v) ? v : null;

    public string? Version => Get("stats", "version");
    public string? FirmwareVersion => Get("stats", "fw_version");
    public string? AtmosphereVersion => Get("stats", "ams_version");
    public bool? IsEmuMmc => Get("stats", "is_emummc") is { } v ? v == "1" : null;

    /// <summary>Patches critiques non appliqués, sous la forme "fs.noncasigchk_new".</summary>
    public IReadOnlyList<string> CriticalUnpatched =>
        CriticalSections
            .Where(Sections.ContainsKey)
            .SelectMany(sec => Sections[sec]
                .Where(kv => kv.Value.StartsWith("Unpatched", StringComparison.OrdinalIgnoreCase))
                .Select(kv => $"{sec}.{kv.Key}"))
            .ToList();

    /// <summary>Lecture INI tolérante : [section], clé=valeur, commentaires ';' ou '#'.</summary>
    public static SysPatchLog Parse(string text)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? current = null;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;

            if (line[0] == '[' && line[^1] == ']')
            {
                current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                result[line[1..^1].Trim()] = current;
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0 || current is null) continue;
            current[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return new SysPatchLog(result);
    }
}

/// <param name="Installed">Le module est présent (atmosphere/contents/420000000000000B/exefs.nsp).</param>
/// <param name="Boot2Flag">Le drapeau qui demande à Atmosphère de le lancer au démarrage est présent.</param>
/// <param name="Log">Journal du dernier démarrage, ou null s'il n'existe pas (journalisation désactivée, jamais démarré).</param>
/// <param name="LogDate">Date d'écriture du journal.</param>
public sealed record SysPatchInfo(bool Installed, bool Boot2Flag, SysPatchLog? Log, DateTime? LogDate);

/// <summary>Repère sys-patch sur la carte SD et lit son journal.</summary>
public static class SysPatch
{
    public const string TitleId = "420000000000000B";

    public static SysPatchInfo Inspect(string sdRoot)
    {
        var module = Path.Combine(sdRoot, "atmosphere", "contents", TitleId);
        var installed = File.Exists(Path.Combine(module, "exefs.nsp"));
        var boot2 = File.Exists(Path.Combine(module, "flags", "boot2.flag"));

        var logPath = Path.Combine(sdRoot, "config", "sys-patch", "log.ini");
        SysPatchLog? log = null;
        DateTime? date = null;
        if (File.Exists(logPath))
        {
            try
            {
                log = SysPatchLog.Parse(File.ReadAllText(logPath));
                date = File.GetLastWriteTime(logPath);
            }
            catch (IOException) { /* journal illisible : traité comme absent */ }
        }
        return new SysPatchInfo(installed, boot2, log, date);
    }
}
