using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Shwack.Core.Games;

/// <summary>
/// Primitives AES utilisées par les conteneurs Switch : XTS « Nintendo » (tweak en grand-boutiste) pour l'en-tête
/// des NCA, CTR pour les sections, ECB pour les clés. Lecture seule de fichiers de l'utilisateur, avec ses propres clés.
/// </summary>
internal static class SwitchCrypto
{
    public const int SectorSize = 0x200;

    public static byte[] DecryptEcb(byte[] key, ReadOnlySpan<byte> data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptEcb(data, PaddingMode.None);
    }

    public static byte[] EncryptEcb(byte[] key, ReadOnlySpan<byte> data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptEcb(data, PaddingMode.None);
    }

    /// <summary>Tweak XTS de Nintendo : numéro de secteur écrit en grand-boutiste sur 16 octets (l'inverse du XTS standard).</summary>
    public static byte[] NintendoTweak(ulong sector)
    {
        var tweak = new byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(tweak.AsSpan(8), sector);
        return tweak;
    }

    /// <summary>Déchiffre (ou chiffre) des secteurs consécutifs en AES-128-XTS, à partir du secteur <paramref name="firstSector"/>.</summary>
    public static void XtsNintendo(byte[] key32, Span<byte> data, ulong firstSector, bool encrypt)
    {
        if (data.Length % SectorSize != 0) throw new ArgumentException("Longueur non multiple d'un secteur.", nameof(data));
        for (var i = 0; i < data.Length / SectorSize; i++)
            XtsUnit(key32, data.Slice(i * SectorSize, SectorSize), NintendoTweak(firstSector + (ulong)i), encrypt);
    }

    /// <summary>Une unité XTS (IEEE 1619) avec un tweak brut de 16 octets. Clé = 16 octets de données + 16 octets de tweak.</summary>
    public static void XtsUnit(byte[] key32, Span<byte> unit, ReadOnlySpan<byte> tweak, bool encrypt)
    {
        if (key32.Length != 32) throw new ArgumentException("Clé XTS de 32 octets attendue.", nameof(key32));
        if (unit.Length % 16 != 0) throw new ArgumentException("Longueur non multiple de 16.", nameof(unit));

        using var dataAes = Aes.Create();
        dataAes.Key = key32[..16];
        using var tweakAes = Aes.Create();
        tweakAes.Key = key32[16..];

        Span<byte> t = stackalloc byte[16];
        tweakAes.EncryptEcb(tweak, t, PaddingMode.None);
        Span<byte> block = stackalloc byte[16];

        for (var off = 0; off < unit.Length; off += 16)
        {
            var b = unit.Slice(off, 16);
            for (var j = 0; j < 16; j++) block[j] = (byte)(b[j] ^ t[j]);
            if (encrypt) dataAes.EncryptEcb(block, b, PaddingMode.None);
            else dataAes.DecryptEcb(block, b, PaddingMode.None);
            for (var j = 0; j < 16; j++) b[j] ^= t[j];
            MultiplyByAlpha(t);
        }
    }

    /// <summary>Multiplie le tweak par α dans GF(2^128), représentation petit-boutiste (IEEE 1619).</summary>
    private static void MultiplyByAlpha(Span<byte> t)
    {
        var carry = 0;
        for (var j = 0; j < 16; j++)
        {
            var next = t[j] >> 7;
            t[j] = (byte)((t[j] << 1) | carry);
            carry = next;
        }
        if (carry != 0) t[0] ^= 0x87;
    }

    /// <summary>
    /// AES-CTR à une position donnée d'une section : les 8 octets hauts du compteur viennent de l'en-tête de section,
    /// les 8 octets bas valent (position / 16) en grand-boutiste. <paramref name="offset"/> doit être aligné sur 16.
    /// </summary>
    public static void Ctr(byte[] key, ReadOnlySpan<byte> upperIv, long offset, Span<byte> data)
    {
        if (offset % 16 != 0) throw new ArgumentException("Position non alignée sur 16.", nameof(offset));
        var blocks = (data.Length + 15) / 16;
        var counters = new byte[blocks * 16];
        var start = (ulong)offset / 16;
        for (var i = 0; i < blocks; i++)
        {
            upperIv[..8].CopyTo(counters.AsSpan(i * 16));
            BinaryPrimitives.WriteUInt64BigEndian(counters.AsSpan(i * 16 + 8), start + (ulong)i);
        }
        var stream = EncryptEcb(key, counters);
        for (var i = 0; i < data.Length; i++) data[i] ^= stream[i];
    }
}
