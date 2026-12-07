namespace Shwack.Core.Games;

public enum GameKind { Base, Update, Dlc, Unknown }

/// <summary>Ce qu'on a pu lire d'un fichier .nsp : identité, version, langues déclarées.</summary>
public sealed record GameInfo(string Path, ulong? TitleId, GameKind Kind, uint? Version, Nacp? Nacp, string? Error)
{
    public string FileName => System.IO.Path.GetFileName(Path);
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

/// <summary>Lit les langues d'un jeu depuis ses fichiers .nsp, sur le PC, avec le prod.keys de l'utilisateur.</summary>
public static class NspInspector
{
    public static readonly string[] Extensions = [".nsp", ".nsz"];

    public static GameInfo Inspect(string path, KeySet keys)
    {
        try
        {
            using var file = File.OpenRead(path);
            return Inspect(path, ReaderFor(file), keys);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or MissingKeyException or System.Security.Cryptography.CryptographicException)
        {
            return new GameInfo(path, null, GameKind.Unknown, null, null, ex.Message);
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

    internal static GameInfo Inspect(string path, ReadAt read, KeySet keys)
    {
        var entries = Pfs0.Read(read);

        var tickets = entries
            .Where(e => e.Name.EndsWith(".tik", StringComparison.OrdinalIgnoreCase) && e.Size is > 0 and <= 0x10000)
            .Select(e => Ticket.Parse(read(e.Offset, (int)e.Size)))
            .ToList();
        Ticket? TicketFor(byte[] rightsId) => tickets.FirstOrDefault(t => t.RightsId.AsSpan().SequenceEqual(rightsId));

        ContentMeta? meta = null;
        Nacp? nacp = null;
        ulong? controlId = null;

        // Le .cnmt.nca d'abord : il dit exactement ce que contient le fichier (jeu, mise à jour, DLC).
        var ncas = entries
            .Where(e => e.Name.EndsWith(".nca", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.Name.EndsWith(".cnmt.nca", StringComparison.OrdinalIgnoreCase));

        foreach (var entry in ncas)
        {
            var nca = Nca.Open((o, l) => read(entry.Offset + o, l), keys, TicketFor);
            if (nca.ContentType == NcaContentType.Meta && meta is null)
            {
                var pfs = nca.Pfs0Section(0);
                var cnmt = Pfs0.Read(pfs).FirstOrDefault(f => f.Name.EndsWith(".cnmt", StringComparison.OrdinalIgnoreCase));
                if (cnmt is { Size: > 0 and <= 0x100000 }) meta = ContentMeta.Parse(pfs(cnmt.Offset, (int)cnmt.Size));
            }
            else if (nca.ContentType == NcaContentType.Control && nacp is null)
            {
                var data = RomFs.ReadFile(nca.RomFsSection(0), "control.nacp", Nacp.Size)
                           ?? throw new InvalidDataException("control.nacp introuvable dans la NCA de contrôle.");
                nacp = Nacp.Parse(data);
                controlId = nca.ProgramId;
            }
            if (meta is not null && nacp is not null) break;
        }

        var titleId = meta?.TitleId ?? controlId;
        var kind = meta?.Type switch
        {
            ContentMetaType.Application => GameKind.Base,
            ContentMetaType.Patch => GameKind.Update,
            ContentMetaType.AddOnContent => GameKind.Dlc,
            _ => KindFromId(titleId),
        };

        string? error = null;
        if (nacp is null && kind != GameKind.Dlc)
            error = entries.Any(e => e.Name.EndsWith(".ncz", StringComparison.OrdinalIgnoreCase))
                ? "Fichier compressé (NSZ) : décompresse-le en .nsp pour lire ses langues."
                : "Aucune donnée de contrôle (control.nacp) dans ce fichier.";

        return new GameInfo(path, titleId, kind, meta?.Version, nacp, error);
    }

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
