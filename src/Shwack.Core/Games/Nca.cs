using System.Buffers.Binary;
using System.Text;

namespace Shwack.Core.Games;

public enum NcaContentType : byte { Program = 0, Meta = 1, Control = 2, Manual = 3, Data = 4, PublicData = 5 }

/// <summary>
/// Lecture d'une NCA (format NCA3) : en-tête en AES-XTS avec header_key, sections en AES-CTR avec la clé de zone
/// (key_area_key_*) ou la clé de titre du ticket. Seul ce qu'il faut pour lire control.nacp et le .cnmt est géré.
/// </summary>
public sealed class Nca
{
    public const int HeaderSize = 0xC00;

    private readonly ReadAt _read;
    private readonly byte[] _header;
    private byte[]? _ctrKey;
    private readonly KeySet _keys;
    private readonly Func<byte[], Ticket?> _ticketFor;
    private readonly long _plainFrom;

    public NcaContentType ContentType => (NcaContentType)_header[0x205];
    public ulong ProgramId => BinaryPrimitives.ReadUInt64LittleEndian(_header.AsSpan(0x210));
    public int KeyGeneration => Math.Max(_header[0x206], _header[0x220]);
    public byte[] RightsId => _header.AsSpan(0x230, 16).ToArray();
    public bool HasRightsId => _header.AsSpan(0x230, 16).IndexOfAnyExcept((byte)0) >= 0;

    private Nca(ReadAt read, byte[] header, KeySet keys, Func<byte[], Ticket?> ticketFor, long plainFrom)
    {
        _plainFrom = plainFrom;
        _read = read;
        _header = header;
        _keys = keys;
        _ticketFor = ticketFor;
    }

    /// <param name="read">Lecture relative au début de la NCA.</param>
    /// <param name="ticketFor">Renvoie le ticket correspondant à un rights ID (pris dans le .nsp), ou null.</param>
    /// <param name="plainFrom">Position à partir de laquelle les données sont déjà en clair (NCZ : 0x4000), sinon jamais.</param>
    public static Nca Open(ReadAt read, KeySet keys, Func<byte[], Ticket?> ticketFor, long plainFrom = long.MaxValue)
    {
        var header = read(0, HeaderSize);
        if (header.Length < HeaderSize) throw new InvalidDataException("NCA tronquée.");
        SwitchCrypto.XtsNintendo(keys.HeaderKey, header, 0, encrypt: false);
        var magic = Encoding.ASCII.GetString(header, 0x200, 4);
        if (magic != "NCA3")
            throw new InvalidDataException(magic is "NCA2" or "NCA0"
                ? $"Format {magic} trop ancien, non pris en charge."
                : "En-tête NCA illisible : prod.keys ne correspond pas (header_key) ou le fichier est abîmé.");
        return new Nca(read, header, keys, ticketFor, plainFrom);
    }

    private Span<byte> FsHeader(int index) => _header.AsSpan(0x400 + index * 0x200, 0x200);

    private (long Start, long End) SectionBounds(int index)
    {
        var e = _header.AsSpan(0x240 + index * 0x10);
        return (BinaryPrimitives.ReadUInt32LittleEndian(e) * (long)SwitchCrypto.SectorSize,
                BinaryPrimitives.ReadUInt32LittleEndian(e[4..]) * (long)SwitchCrypto.SectorSize);
    }

    public bool HasSection(int index) => index is >= 0 and < 4 && SectionBounds(index).End > SectionBounds(index).Start;

    private byte[] CtrKey()
    {
        if (_ctrKey is not null) return _ctrKey;
        if (HasRightsId)
        {
            var ticket = _ticketFor(RightsId)
                ?? throw new InvalidDataException("Ticket (.tik) absent du fichier : impossible de lire ce contenu protégé.");
            if (ticket.Personalized)
                throw new InvalidDataException("Ticket personnalisé (lié à une console) : non pris en charge.");
            _ctrKey = SwitchCrypto.DecryptEcb(_keys.TitleKek(KeyGeneration), ticket.EncryptedTitleKey);
        }
        else
        {
            var area = SwitchCrypto.DecryptEcb(_keys.KeyAreaKey(_header[0x207], KeyGeneration), _header.AsSpan(0x300, 0x40));
            _ctrKey = area[0x20..0x30];
        }
        return _ctrKey;
    }

    /// <summary>Lecture déchiffrée dans une section, position relative au début de la section.</summary>
    public ReadAt Section(int index)
    {
        if (!HasSection(index)) throw new InvalidDataException($"Section {index} absente.");
        var fs = FsHeader(index).ToArray();
        var (start, end) = SectionBounds(index);
        var encryption = fs[4];

        // 8 octets hauts du compteur : stockés en petit-boutiste à 0x140 de l'en-tête de section.
        var upperIv = fs.AsSpan(0x140, 8).ToArray();
        Array.Reverse(upperIv);

        return (offset, length) =>
        {
            if (offset < 0 || length < 0 || start + offset + length > end)
                throw new InvalidDataException("Lecture hors de la section.");
            switch (encryption)
            {
                case 1: // aucun chiffrement
                    return _read(start + offset, length);
                case 3: // AES-CTR
                    var abs = start + offset;
                    var aligned = abs & ~15L;
                    var pad = (int)(abs - aligned);
                    var buffer = _read(aligned, pad + length);
                    // Une NCZ fournit déjà en clair tout ce qui suit 0x4000 : on ne déchiffre que la partie avant.
                    var encrypted = (int)Math.Clamp(_plainFrom - aligned, 0, buffer.Length);
                    if (encrypted > 0) SwitchCrypto.Ctr(CtrKey(), upperIv, aligned, buffer.AsSpan(0, encrypted));
                    return buffer.AsSpan(pad, length).ToArray();
                default:
                    throw new InvalidDataException($"Chiffrement de section {encryption} non pris en charge.");
            }
        };
    }

    /// <summary>Section RomFS : lecture relative au niveau de données IVFC (là où commence le RomFS lui-même).</summary>
    public ReadAt RomFsSection(int index)
    {
        var fs = FsHeader(index);
        if (fs[2] != 0 || fs[3] != 3) throw new InvalidDataException("La section n'est pas un RomFS.");
        var hashData = fs[8..];
        if (Encoding.ASCII.GetString(hashData[..4]) != "IVFC") throw new InvalidDataException("En-tête IVFC absent.");
        var dataLevel = BinaryPrimitives.ReadInt64LittleEndian(hashData[(0x10 + 5 * 0x18)..]);
        var section = Section(index);
        return (offset, length) => section(dataLevel + offset, length);
    }

    /// <summary>Section PFS0 : lecture relative au début du PFS0.</summary>
    public ReadAt Pfs0Section(int index)
    {
        var fs = FsHeader(index);
        if (fs[2] != 1 || fs[3] != 2) throw new InvalidDataException("La section n'est pas un PFS0.");
        var pfsOffset = BinaryPrimitives.ReadInt64LittleEndian(fs[0x40..]);
        var section = Section(index);
        return (offset, length) => section(pfsOffset + offset, length);
    }
}
