using System.Buffers.Binary;
using System.Text;

namespace Shwack.Core.Versions;

/// <param name="Name">Nom de l'appli (titre, langue 0 du NACP).</param>
/// <param name="DisplayVersion">Version telle qu'affichée par l'appli (ex. "2.1.0", "v1.4"). Chaîne brute, non normalisée.</param>
/// <param name="Publisher">Éditeur / auteur déclaré.</param>
public sealed record NroInfo(string Name, string DisplayVersion, string Publisher);

/// <summary>
/// Lit les métadonnées d'un homebrew .nro.
/// Structure : en-tête "NRO0" (magic à 0x10) dont la taille du code est à 0x18 ; juste après commence
/// la section "ASET" (magic à 0x00) qui contient, en offsets relatifs à elle-même, un en-tête vers le NACP
/// (offset à 0x18, taille à 0x20). Dans le NACP, le nom est à 0x000, l'éditeur à 0x200 et la version
/// d'affichage (texte) à 0x3060.
/// </summary>
public static class NroVersionReader
{
    private const int NroMagicOffset = 0x10;
    private const int NroSizeOffset = 0x18;
    private const int NroHeadLength = NroSizeOffset + 4;

    // En-tête ASET (offsets relatifs à son propre début)
    private const int AsetNacpOffsetField = 0x18;
    private const int AsetNacpSizeField = 0x20;
    private const int AsetHeaderSize = 0x38;

    // NACP (Control.nacp)
    private const int NacpNameLength = 0x200;
    private const int NacpPublisherOffset = 0x200;
    private const int NacpPublisherLength = 0x100;
    private const int NacpVersionOffset = 0x3060;
    private const int NacpVersionLength = 0x10;
    private const int NacpNeeded = NacpVersionOffset + NacpVersionLength; // 0x3070

    public static NroInfo? Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < NroHeadLength) return null;
        if (!data.Slice(NroMagicOffset, 4).SequenceEqual("NRO0"u8)) return null;

        long asetStart = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(NroSizeOffset, 4));
        if (asetStart + AsetHeaderSize > data.Length) return null;

        var aset = data.Slice((int)asetStart, AsetHeaderSize);
        if (!aset[..4].SequenceEqual("ASET"u8)) return null;

        long nacpRel = (long)BinaryPrimitives.ReadUInt64LittleEndian(aset.Slice(AsetNacpOffsetField, 8));
        long nacpSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(aset.Slice(AsetNacpSizeField, 8));
        if (nacpSize < NacpNeeded) return null;

        long nacpStart = asetStart + nacpRel;
        if (nacpStart < 0 || nacpStart + NacpNeeded > data.Length) return null;

        return Parse(data.Slice((int)nacpStart, NacpNeeded));
    }

    public static NroInfo? ReadFile(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var fs = File.OpenRead(path);

            Span<byte> head = stackalloc byte[NroHeadLength];
            if (fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length) return null;
            if (!head.Slice(NroMagicOffset, 4).SequenceEqual("NRO0"u8)) return null;

            long asetStart = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(NroSizeOffset, 4));
            if (asetStart + AsetHeaderSize > fs.Length) return null;

            fs.Position = asetStart;
            Span<byte> aset = stackalloc byte[AsetHeaderSize];
            if (fs.ReadAtLeast(aset, aset.Length, throwOnEndOfStream: false) < aset.Length) return null;
            if (!aset[..4].SequenceEqual("ASET"u8)) return null;

            long nacpRel = (long)BinaryPrimitives.ReadUInt64LittleEndian(aset.Slice(AsetNacpOffsetField, 8));
            long nacpSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(aset.Slice(AsetNacpSizeField, 8));
            if (nacpSize < NacpNeeded) return null;

            long nacpStart = asetStart + nacpRel;
            if (nacpStart < 0 || nacpStart + NacpNeeded > fs.Length) return null;

            fs.Position = nacpStart;
            var nacp = new byte[NacpNeeded];
            if (fs.ReadAtLeast(nacp, nacp.Length, throwOnEndOfStream: false) < nacp.Length) return null;

            return Parse(nacp);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static NroInfo Parse(ReadOnlySpan<byte> nacp)
    {
        var name = ReadUtf8(nacp[..NacpNameLength]);
        var publisher = ReadUtf8(nacp.Slice(NacpPublisherOffset, NacpPublisherLength));
        var version = ReadUtf8(nacp.Slice(NacpVersionOffset, NacpVersionLength));
        return new NroInfo(name, version, publisher);
    }

    /// <summary>Décode une chaîne UTF-8 à taille fixe, coupée au premier octet nul.</summary>
    private static string ReadUtf8(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        if (end >= 0) bytes = bytes[..end];
        return Encoding.UTF8.GetString(bytes).Trim();
    }
}
