using System.Buffers.Binary;
using System.Text;

namespace Shwack.Core.Games;

/// <summary>Lecture à une position donnée (fichier, section déchiffrée, tampon en mémoire).</summary>
public delegate byte[] ReadAt(long offset, int length);

public sealed record Pfs0Entry(string Name, long Offset, long Size);

/// <summary>Conteneur PFS0 : c'est le format d'un .nsp (et de la section « meta » d'une NCA).</summary>
public static class Pfs0
{
    private const int MaxEntries = 4096;

    /// <summary>Liste les fichiers ; les positions renvoyées sont relatives au début du conteneur.</summary>
    public static IReadOnlyList<Pfs0Entry> Read(ReadAt read)
    {
        var head = read(0, 0x10);
        if (head.Length < 0x10 || Encoding.ASCII.GetString(head, 0, 4) != "PFS0")
            throw new InvalidDataException("Ce n'est pas un conteneur PFS0 (fichier .nsp attendu).");
        var count = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4));
        var stringsSize = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(8));
        if (count is < 0 or > MaxEntries || stringsSize is < 0 or > 0x100000)
            throw new InvalidDataException("En-tête PFS0 incohérent.");

        var table = read(0x10, count * 0x18 + stringsSize);
        var strings = table.AsSpan(count * 0x18);
        var dataStart = 0x10L + count * 0x18 + stringsSize;

        var entries = new List<Pfs0Entry>(count);
        for (var i = 0; i < count; i++)
        {
            var e = table.AsSpan(i * 0x18, 0x18);
            var offset = BinaryPrimitives.ReadInt64LittleEndian(e);
            var size = BinaryPrimitives.ReadInt64LittleEndian(e[8..]);
            var nameOffset = BinaryPrimitives.ReadInt32LittleEndian(e[16..]);
            if (nameOffset < 0 || nameOffset >= strings.Length) throw new InvalidDataException("Nom de fichier PFS0 hors limites.");
            var nameBytes = strings[nameOffset..];
            var end = nameBytes.IndexOf((byte)0);
            var name = Encoding.UTF8.GetString(end < 0 ? nameBytes : nameBytes[..end]);
            entries.Add(new Pfs0Entry(name, dataStart + offset, size));
        }
        return entries;
    }
}

/// <summary>Conteneur HFS0 : partitions d'une cartouche (.xci).</summary>
public static class Hfs0
{
    /// <summary>Liste les fichiers ; positions relatives au début du conteneur.</summary>
    public static IReadOnlyList<Pfs0Entry> Read(ReadAt read)
    {
        var head = read(0, 0x10);
        if (Encoding.ASCII.GetString(head, 0, 4) != "HFS0") throw new InvalidDataException("Partition HFS0 attendue.");
        var count = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4));
        var stringsSize = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(8));
        if (count is < 0 or > 4096 || stringsSize is < 0 or > 0x100000) throw new InvalidDataException("En-tête HFS0 incohérent.");

        var table = read(0x10, count * 0x40 + stringsSize);
        var strings = table.AsSpan(count * 0x40);
        var dataStart = 0x10L + count * 0x40 + stringsSize;
        var entries = new List<Pfs0Entry>(count);
        for (var i = 0; i < count; i++)
        {
            var e = table.AsSpan(i * 0x40, 0x40);
            var nameOffset = BinaryPrimitives.ReadInt32LittleEndian(e[16..]);
            if (nameOffset < 0 || nameOffset >= strings.Length) throw new InvalidDataException("Nom de fichier HFS0 hors limites.");
            var nameBytes = strings[nameOffset..];
            var end = nameBytes.IndexOf((byte)0);
            entries.Add(new Pfs0Entry(Encoding.UTF8.GetString(end < 0 ? nameBytes : nameBytes[..end]),
                dataStart + BinaryPrimitives.ReadInt64LittleEndian(e), BinaryPrimitives.ReadInt64LittleEndian(e[8..])));
        }
        return entries;
    }
}

/// <summary>Cartouche (.xci / .xcz) : les jeux sont dans la partition « secure ».</summary>
public static class Xci
{
    /// <summary>Vrai si l'en-tête « HEAD » est présent (avec ou sans zone de clé de 0x1000 octets en tête).</summary>
    public static long? HeaderOffset(ReadAt read, long fileLength)
    {
        foreach (var start in new long[] { 0, 0x1000 })
            if (fileLength >= start + 0x200 && Encoding.ASCII.GetString(read(start + 0x100, 4)) == "HEAD") return start;
        return null;
    }

    /// <summary>Fichiers de la partition secure, positions absolues dans le fichier.</summary>
    public static IReadOnlyList<Pfs0Entry> SecureEntries(ReadAt read, long start)
    {
        var rootOffset = start + BinaryPrimitives.ReadInt64LittleEndian(read(start + 0x130, 8));
        var root = Hfs0.Read((o, l) => read(rootOffset + o, l));
        var secure = root.FirstOrDefault(p => p.Name == "secure")
            ?? throw new InvalidDataException("Partition « secure » absente de la cartouche.");
        var secureOffset = rootOffset + secure.Offset;
        return Hfs0.Read((o, l) => read(secureOffset + o, l))
            .Select(e => e with { Offset = secureOffset + e.Offset })
            .ToList();
    }
}

/// <summary>RomFS : système de fichiers des sections de données (la NCA « control » y range control.nacp).</summary>
public static class RomFs
{
    /// <summary>Cherche un fichier par son nom (n'importe quel dossier) et renvoie son contenu, ou null.</summary>
    public static byte[]? ReadFile(ReadAt read, string name, int maxSize = 0x100000)
    {
        var h = read(0, 0x50);
        if (BinaryPrimitives.ReadInt64LittleEndian(h) != 0x50) throw new InvalidDataException("En-tête RomFS inattendu.");
        var fileMetaOffset = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(0x38));
        var fileMetaSize = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(0x40));
        var dataOffset = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(0x48));
        if (fileMetaSize is <= 0 or > 0x1000000) throw new InvalidDataException("Table des fichiers RomFS incohérente.");

        var meta = read(fileMetaOffset, (int)fileMetaSize);
        var pos = 0;
        while (pos + 0x20 <= meta.Length)
        {
            var e = meta.AsSpan(pos);
            var fileOffset = BinaryPrimitives.ReadInt64LittleEndian(e[8..]);
            var fileSize = BinaryPrimitives.ReadInt64LittleEndian(e[16..]);
            var nameSize = BinaryPrimitives.ReadInt32LittleEndian(e[28..]);
            if (nameSize < 0 || pos + 0x20 + nameSize > meta.Length) break;
            var entryName = Encoding.UTF8.GetString(e.Slice(0x20, nameSize));
            if (string.Equals(entryName, name, StringComparison.OrdinalIgnoreCase))
            {
                if (fileSize is < 0 || fileSize > maxSize) throw new InvalidDataException($"{name} : taille inattendue.");
                return read(dataOffset + fileOffset, (int)fileSize);
            }
            pos += 0x20 + ((nameSize + 3) & ~3);
        }
        return null;
    }
}

/// <summary>Ticket (.tik) : contient la clé de titre chiffrée des NCA protégées par « rights ID ».</summary>
public sealed record Ticket(byte[] RightsId, byte[] EncryptedTitleKey, bool Personalized)
{
    public static Ticket Parse(byte[] tik)
    {
        if (tik.Length < 4) throw new InvalidDataException("Ticket trop court.");
        var sigType = BinaryPrimitives.ReadUInt32LittleEndian(tik);
        var sigSize = sigType switch
        {
            0x10000 or 0x10003 => 0x200,
            0x10001 or 0x10004 => 0x100,
            0x10002 or 0x10005 => 0x3C,
            _ => throw new InvalidDataException($"Type de signature de ticket inconnu : 0x{sigType:X}."),
        };
        var data = (4 + sigSize + 0x3F) & ~0x3F;
        if (tik.Length < data + 0x170) throw new InvalidDataException("Ticket tronqué.");
        return new Ticket(
            RightsId: tik.AsSpan(data + 0x160, 16).ToArray(),
            EncryptedTitleKey: tik.AsSpan(data + 0x40, 16).ToArray(),
            Personalized: tik[data + 0x141] != 0);
    }
}

public enum ContentMetaType : byte { Application = 0x80, Patch = 0x81, AddOnContent = 0x82, Delta = 0x83, Unknown = 0 }

public enum CnmtContentType : byte { Meta = 0, Program = 1, Data = 2, Control = 3, HtmlDocument = 4, LegalInformation = 5, DeltaFragment = 6 }

public sealed record CnmtContent(string NcaId, CnmtContentType Type);

/// <summary>Fichier .cnmt : identité exacte du contenu (jeu, mise à jour, DLC), version et liste des NCA.</summary>
public sealed record ContentMeta(ulong TitleId, uint Version, ContentMetaType Type, IReadOnlyList<CnmtContent> Contents)
{
    public string? ControlNcaId => Contents.FirstOrDefault(c => c.Type == CnmtContentType.Control)?.NcaId;

    public static ContentMeta Parse(byte[] cnmt)
    {
        if (cnmt.Length < 0x20) throw new InvalidDataException("Fichier cnmt tronqué.");
        var type = (ContentMetaType)cnmt[0x0C];
        if (!Enum.IsDefined(type)) type = ContentMetaType.Unknown;
        var extendedHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(cnmt.AsSpan(0x0E));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(cnmt.AsSpan(0x10));

        var contents = new List<CnmtContent>(count);
        for (var i = 0; i < count; i++)
        {
            var at = 0x20 + extendedHeaderSize + i * 0x38;
            if (at + 0x38 > cnmt.Length) break;
            contents.Add(new CnmtContent(
                Convert.ToHexString(cnmt.AsSpan(at + 0x20, 16)).ToLowerInvariant(),
                (CnmtContentType)cnmt[at + 0x36]));
        }
        return new ContentMeta(
            BinaryPrimitives.ReadUInt64LittleEndian(cnmt),
            BinaryPrimitives.ReadUInt32LittleEndian(cnmt.AsSpan(8)),
            type, contents);
    }
}
