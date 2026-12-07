using System.Text.Json;

namespace Shwack.Core.Games;

/// <summary>
/// Jeux installés sur la console, d'après le fichier écrit par le homebrew Shwack Export
/// (sd:/switch/shwack/installed-games.json). Les jeux installés sont chiffrés avec des clés propres à la console
/// et leurs tickets restent dans la NAND : seul un homebrew lancé sur la console peut lire leurs langues.
/// </summary>
public static class InstalledGames
{
    public const string RelativePath = "switch/shwack/installed-games.json";

    public static string PathOn(string sdRoot) => Path.Combine(sdRoot, "switch", "shwack", "installed-games.json");

    public sealed record Scan(string Path, DateTime WrittenAt, IReadOnlyList<GameInfo> Games);

    public static Scan Load(string sdRoot)
    {
        var path = PathOn(sdRoot);
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"{RelativePath} introuvable sur la carte. Installe « Shwack Export » depuis l'onglet Applis, " +
                "lance-le sur la console (menu homebrew), puis remets la carte dans le PC.");
        return new Scan(path, File.GetLastWriteTime(path), Parse(File.ReadAllText(path)));
    }

    public static IReadOnlyList<GameInfo> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("games", out var games) || games.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Fichier d'export invalide (liste « games » absente).");

        var list = new List<GameInfo>();
        foreach (var g in games.EnumerateArray())
        {
            var idText = g.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            ulong? id = ulong.TryParse(idText, System.Globalization.NumberStyles.HexNumber, null, out var v) ? v : null;

            var contents = g.TryGetProperty("contents", out var c) && c.ValueKind == JsonValueKind.Array
                ? c.EnumerateArray().Select(x => (Type: x.GetProperty("type").GetInt32(), Version: x.GetProperty("version").GetUInt32(),
                                                  Storage: x.GetProperty("storage").GetInt32())).ToList()
                : [];
            var patch = contents.Where(x => x.Type == (int)ContentMetaType.Patch).Select(x => (uint?)x.Version).Max();
            var dlcCount = contents.Count(x => x.Type == (int)ContentMetaType.AddOnContent);
            var onCard = contents.Any(x => x.Type == (int)ContentMetaType.Application && x.Storage == 2);

            Nacp? nacp = null;
            string? error = null;
            if (g.TryGetProperty("nacp", out var n) && n.GetString() is { Length: > 0 } b64)
            {
                try { nacp = Nacp.Parse(Convert.FromBase64String(b64)); }
                catch (Exception ex) when (ex is FormatException or InvalidDataException) { error = "Données du jeu illisibles : " + ex.Message; }
            }
            else
                error = onCard
                    ? "Jeu sur cartouche : insère-la puis relance Shwack Export."
                    : "La console n'a pas fourni les données de ce jeu (archivé ou incomplet ?).";

            list.Add(new GameInfo("console", id, GameKind.Installed, patch ?? 0, nacp, error)
            {
                Label = Describe(patch, dlcCount, onCard),
                InstalledUpdate = patch,
            });
        }
        return list.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static string Describe(uint? patch, int dlcCount, bool onCard)
    {
        var parts = new List<string> { onCard ? "Cartouche" : "Installé" };
        parts.Add(patch is { } p ? $"mise à jour v{p}" : "sans mise à jour");
        if (dlcCount > 0) parts.Add($"{dlcCount} DLC");
        return string.Join(" · ", parts);
    }
}
