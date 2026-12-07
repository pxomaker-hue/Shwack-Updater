using System.Globalization;

namespace Shwack.Core.Games;

/// <summary>
/// Clés lues dans le fichier prod.keys de l'utilisateur (extrait de SA console avec Lockpick_RCM).
/// Shwack n'embarque et ne télécharge aucune clé.
/// </summary>
public sealed class KeySet
{
    private readonly Dictionary<string, byte[]> _keys;

    private KeySet(Dictionary<string, byte[]> keys) => _keys = keys;

    public int Count => _keys.Count;

    /// <summary>Lit un fichier au format « nom = hexadécimal » (format de Lockpick_RCM / hactool).</summary>
    public static KeySet Load(string path) => Parse(File.ReadAllLines(path));

    public static KeySet Parse(IEnumerable<string> lines)
    {
        var keys = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#' || line.StartsWith("//")) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var name = line[..eq].Trim();
            var hex = line[(eq + 1)..].Trim().Replace(" ", "");
            if (hex.Length == 0 || hex.Length % 2 != 0) continue;
            try { keys[name] = Convert.FromHexString(hex); }
            catch (FormatException) { }
        }
        return new KeySet(keys);
    }

    public byte[]? Get(string name) => _keys.GetValueOrDefault(name);

    public byte[] Require(string name, int length) =>
        Get(name) is { } k && k.Length == length
            ? k
            : throw new MissingKeyException(name);

    public byte[] HeaderKey => Require("header_key", 32);

    /// <summary>Index de clé à partir de la génération lue dans l'en-tête NCA (0 et 1 → 00, puis génération − 1).</summary>
    public static int KeyIndex(int generation) => generation == 0 ? 0 : generation - 1;

    public static string IndexSuffix(int index) => index.ToString("x2", CultureInfo.InvariantCulture);

    public byte[] KeyAreaKey(int kaekIndex, int generation)
    {
        var kind = kaekIndex switch { 0 => "application", 1 => "ocean", 2 => "system", _ => throw new InvalidDataException($"Index de clé de zone inconnu : {kaekIndex}.") };
        return Require($"key_area_key_{kind}_{IndexSuffix(KeyIndex(generation))}", 16);
    }

    public byte[] TitleKek(int generation) => Require($"titlekek_{IndexSuffix(KeyIndex(generation))}", 16);

    /// <summary>
    /// Emplacements habituels de prod.keys, dans l'ordre : réglage, carte SD (sd:/switch/prod.keys, là où Lockpick_RCM
    /// l'écrit), %USERPROFILE%\.switch\prod.keys (convention hactool), dossier des réglages Shwack.
    /// </summary>
    public static IEnumerable<string> Candidates(string? configured, string? sdRoot)
    {
        if (!string.IsNullOrWhiteSpace(configured)) yield return configured;
        if (!string.IsNullOrWhiteSpace(sdRoot)) yield return Path.Combine(sdRoot, "switch", "prod.keys");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0) yield return Path.Combine(home, ".switch", "prod.keys");
        yield return Path.Combine(Settings.AppDataDir, "prod.keys");
    }

    public static string? Find(string? configured, string? sdRoot) =>
        Candidates(configured, sdRoot).FirstOrDefault(File.Exists);
}

public sealed class MissingKeyException(string keyName)
    : Exception($"Clé « {keyName} » absente de prod.keys. Refais l'extraction des clés avec Lockpick_RCM (après la dernière mise à jour du firmware).")
{
    public string KeyName { get; } = keyName;
}
