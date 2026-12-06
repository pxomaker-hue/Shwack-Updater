namespace Shwack.Core.Versions;

/// <summary>
/// Lit la version d'un binaire Hekate (payload .bin, bootloader/update.bin, atmosphere/reboot_payload.bin).
/// Hekate embarque un en-tête "ICTC" à l'offset 0x118, suivi de la version en ASCII : "655" = 6.5.5.
/// </summary>
public static class HekateVersionReader
{
    private const int MagicOffset = 0x118;
    private const int HeaderLength = MagicOffset + 4 + 3;

    public static Version? Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderLength) return null;
        if (!data.Slice(MagicOffset, 4).SequenceEqual("ICTC"u8)) return null;

        var digits = data.Slice(MagicOffset + 4, 3);
        foreach (var c in digits)
            if (c is < (byte)'0' or > (byte)'9') return null;

        return new Version(digits[0] - '0', digits[1] - '0', digits[2] - '0');
    }

    public static Version? ReadFile(string path)
    {
        if (!File.Exists(path)) return null;
        using var fs = File.OpenRead(path);
        var buffer = new byte[HeaderLength];
        var read = fs.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return Read(buffer.AsSpan(0, read));
    }
}
