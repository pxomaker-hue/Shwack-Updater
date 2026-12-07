namespace Shwack.Core.Games;

public enum GameKind { Base, Update, Dlc, Installed, Unknown }

/// <summary>Ce qu'on a pu lire d'un fichier .nsp : identité, version, langues déclarées.</summary>
public sealed record GameInfo(string Path, ulong? TitleId, GameKind Kind, uint? Version, Nacp? Nacp, string? Error)
{
    /// <summary>Texte affiché à la place du nom de fichier (jeux installés : état sur la console).</summary>
    public string? Label { get; init; }

    /// <summary>Version de la mise à jour installée sur la console (jeux installés seulement).</summary>
    public uint? InstalledUpdate { get; init; }

    public string FileName => Label ?? System.IO.Path.GetFileName(Path);
    public string Name => Nacp?.Name is { Length: > 0 } n ? n : System.IO.Path.GetFileNameWithoutExtension(Path);
    public string TitleIdText => TitleId is { } id ? id.ToString("X16") : "—";

    /// <summary>Identifiant du jeu de base (mise à jour = base + 0x800, DLC = base + 0x1000 + n).</summary>
    public ulong? BaseTitleId => TitleId is { } id ? id & ~0x1FFFUL : null;
    public bool? HasFrench => Nacp?.HasFrench;

    public string KindText => Kind switch
    {
        GameKind.Base => "Jeu",
        GameKind.Update => "Mise à jour",
        GameKind.Dlc => "DLC",
        GameKind.Installed => "Sur la console",
        _ => "?",
    };

    public string VersionText => (Nacp?.DisplayVersion, Version) switch
    {
        ({ Length: > 0 } d, { } v and > 0) => $"{d} (v{v})",
        ({ Length: > 0 } d, _) => d,
        (_, { } v) => $"v{v}",
        _ => "—",
    };

    public string LanguagesText => Nacp is null ? "—" : string.Join(", ", Nacp.Languages.Select(Nacp.FrenchName));
}

/// <summary>Lit les langues des jeux depuis leurs fichiers (.nsp, .nsz, .xci, .xcz), sur le PC, avec le prod.keys de l'utilisateur.</summary>
public static class NspInspector
{
    public static readonly string[] Extensions = [".nsp", ".nsz", ".xci", ".xcz"];

    /// <summary>Un fichier peut contenir plusieurs titres (une cartouche embarque souvent jeu + mise à jour + DLC).</summary>
    public static IReadOnlyList<GameInfo> Inspect(string path, KeySet keys)
    {
        try
        {
            using var file = File.OpenRead(path);
            return Inspect(path, ReaderFor(file), file.Length, keys);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or MissingKeyException or System.Security.Cryptography.CryptographicException
                                       or ZstdSharp.ZstdException)
        {
            return [new GameInfo(path, null, GameKind.Unknown, null, null, ex.Message)];
        }
    }

    internal static ReadAt ReaderFor(Stream stream) => (offset, length) =>
    {
        if (offset < 0 || offset + length > stream.Length) throw new InvalidDataException("Lecture au-delà de la fin du fichier (fichier tronqué ?).");
        stream.Position = offset;
        var buffer = new byte[length];
        stream.ReadExactly(buffer);
        return buffer;
    };

    /// <summary>Fichiers du conteneur : un .nsp/.nsz est un PFS0, un .xci/.xcz une cartouche (partition secure).</summary>
    internal static IReadOnlyList<Pfs0Entry> Entries(ReadAt read, long length)
    {
        if (length >= 4 && System.Text.Encoding.ASCII.GetString(read(0, 4)) == "PFS0") return Pfs0.Read(read);
        if (Xci.HeaderOffset(read, length) is { } start) return Xci.SecureEntries(read, start);
        throw new InvalidDataException("Format non reconnu : ni .nsp (PFS0) ni .xci (cartouche).");
    }

    internal static IReadOnlyList<GameInfo> Inspect(string path, ReadAt read, long length, KeySet keys)
    {
        var entries = Entries(read, length);

        var tickets = entries
            .Where(e => e.Name.EndsWith(".tik", StringComparison.OrdinalIgnoreCase) && e.Size is > 0 and <= 0x10000)
            .Select(e => Ticket.Parse(read(e.Offset, (int)e.Size)))
            .ToList();
        Ticket? TicketFor(byte[] rightsId) => tickets.FirstOrDefault(t => t.RightsId.AsSpan().SequenceEqual(rightsId));

        // NCA par identifiant (nom sans extension) ; une .ncz est lue comme une NCA dont la fin est déjà en clair.
        var byId = new Dictionary<string, Pfs0Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
            if (IsNca(e.Name)) byId.TryAdd(e.Name[..e.Name.IndexOf('.')], e);

        Nca OpenNca(Pfs0Entry e)
        {
            ReadAt raw = (o, l) => read(e.Offset + o, l);
            return e.Name.EndsWith(".ncz", StringComparison.OrdinalIgnoreCase)
                ? Nca.Open(Ncz.Open(raw, e.Size), keys, TicketFor, Ncz.PlainFrom)
                : Nca.Open(raw, keys, TicketFor);
        }

        Nacp ReadNacp(Nca nca) => Nacp.Parse(RomFs.ReadFile(nca.RomFsSection(0), "control.nacp", Nacp.Size)
                                             ?? throw new InvalidDataException("control.nacp introuvable dans la NCA de contrôle."));

        // 1. Chaque .cnmt décrit un titre (jeu, mise à jour, DLC) et désigne sa NCA de contrôle.
        var results = new List<GameInfo>();
        foreach (var e in entries.Where(e => e.Name.EndsWith(".cnmt.nca", StringComparison.OrdinalIgnoreCase)))
        {
            var metaNca = OpenNca(e);
            if (metaNca.ContentType != NcaContentType.Meta) continue;
            var pfs = metaNca.Pfs0Section(0);
            var cnmtFile = Pfs0.Read(pfs).FirstOrDefault(f => f.Name.EndsWith(".cnmt", StringComparison.OrdinalIgnoreCase));
            if (cnmtFile is not { Size: > 0 and <= 0x100000 }) continue;
            var meta = ContentMeta.Parse(pfs(cnmtFile.Offset, (int)cnmtFile.Size));
            if (meta.Type is not (ContentMetaType.Application or ContentMetaType.Patch or ContentMetaType.AddOnContent)) continue;

            Nacp? nacp = null;
            string? error = null;
            if (meta.ControlNcaId is { } controlId)
            {
                if (byId.TryGetValue(controlId, out var controlEntry)) nacp = ReadNacp(OpenNca(controlEntry));
                else error = "NCA de contrôle absente du fichier.";
            }
            else if (meta.Type != ContentMetaType.AddOnContent) error = "Aucune donnée de contrôle (control.nacp) pour ce titre.";

            results.Add(new GameInfo(path, meta.TitleId, Kind(meta.Type, meta.TitleId), meta.Version, nacp, error));
        }
        if (results.Count > 0) return results.OrderBy(r => r.Kind).ThenBy(r => r.TitleId).ToList();

        // 2. Sans .cnmt lisible : première NCA de contrôle trouvée.
        foreach (var e in entries.Where(e => IsNca(e.Name)))
        {
            var nca = OpenNca(e);
            if (nca.ContentType != NcaContentType.Control) continue;
            return [new GameInfo(path, nca.ProgramId, KindFromId(nca.ProgramId), null, ReadNacp(nca), null)];
        }
        return [new GameInfo(path, null, GameKind.Unknown, null, null, "Aucune donnée de contrôle (control.nacp) dans ce fichier.")];
    }

    private static bool IsNca(string name) =>
        name.EndsWith(".nca", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".ncz", StringComparison.OrdinalIgnoreCase);

    private static GameKind Kind(ContentMetaType type, ulong id) => type switch
    {
        ContentMetaType.Application => GameKind.Base,
        ContentMetaType.Patch => GameKind.Update,
        ContentMetaType.AddOnContent => GameKind.Dlc,
        _ => KindFromId(id),
    };

    public static GameKind KindFromId(ulong? id) => id switch
    {
        null => GameKind.Unknown,
        { } v when (v & 0x1FFF) == 0 => GameKind.Base,
        { } v when (v & 0x1FFF) == 0x800 => GameKind.Update,
        _ => GameKind.Dlc,
    };

    /// <summary>Conseil pour une ligne, en tenant compte des autres fichiers du même jeu (base + mise à jour).</summary>
    public static string Advice(GameInfo item, IReadOnlyList<GameInfo> all)
    {
        if (item.Error is { } e) return e;
        if (item.Kind == GameKind.Dlc) return "DLC : les langues sont celles du jeu et de sa mise à jour.";
        if (item.Kind == GameKind.Installed && item.Nacp is not null)
            return (item.HasFrench == true, item.InstalledUpdate) switch
            {
                (true, _) => "Français inclus : règle la console en français. Si le jeu démarre dans une autre langue, force-la avec NX Locale Switcher.",
                (false, { } v) => $"Pas de français, même avec la mise à jour installée (v{v}). Une mise à jour plus récente peut l'ajouter.",
                (false, null) => "Pas de français dans la version installée, et aucune mise à jour n'est installée : une mise à jour peut l'ajouter.",
            };
        if (item.Nacp is null) return "Langues inconnues.";

        var updateWithFrench = all
            .Where(o => o.Kind == GameKind.Update && o.BaseTitleId == item.BaseTitleId && o.HasFrench == true)
            .MaxBy(o => o.Version ?? 0);
        var baseItem = all.FirstOrDefault(o => o.Kind == GameKind.Base && o.BaseTitleId == item.BaseTitleId);

        return (item.Kind, item.HasFrench == true) switch
        {
            (GameKind.Base, true) => "Français inclus : règle la console en français. Si le jeu démarre dans une autre langue, force-la avec NX Locale Switcher.",
            (GameKind.Base, false) when updateWithFrench is not null =>
                $"Pas de français dans le jeu de base, mais la mise à jour {updateWithFrench.VersionText} l'ajoute : installe-la.",
            (GameKind.Base, false) => "Pas de français dans ce fichier. Une mise à jour peut l'ajouter : vérifie-la ici si tu l'as.",
            (GameKind.Update, true) when baseItem is { HasFrench: false } => "Ajoute le français au jeu : installe cette mise à jour.",
            (GameKind.Update, true) => "Contient le français.",
            (GameKind.Update, false) => "Pas de français, même avec cette mise à jour.",
            (_, true) => "Contient le français.",
            _ => "Pas de français.",
        };
    }
}
