using System.Buffers.Binary;

namespace Shwack.Core.Versions;

/// <param name="Version">Version d'Atmosphère (ex. 1.9.5).</param>
/// <param name="MaxSupportedFirmware">Firmware le plus récent que cette version sait démarrer (ex. 20.5.0).</param>
/// <param name="GitRevision">Début du hash git du build.</param>
public sealed record AtmospherePackageInfo(Version Version, Version MaxSupportedFirmware, string GitRevision);

/// <summary>
/// Lit l'en-tête de atmosphere/package3 :
/// "PK31" à 0x00, puis un en-tête "FSS0" à 0x20 qui contient (en little-endian)
/// le firmware max pris en charge à 0x34, la version d'Atmosphère à 0x38 et la révision git à 0x3C.
/// Chaque version est empaquetée en octets : major &lt;&lt; 24 | minor &lt;&lt; 16 | micro &lt;&lt; 8.
/// </summary>
public static class AtmosphereVersionReader
{
    private const int HeaderLength = 0x40;

    public static AtmospherePackageInfo? Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderLength) return null;
        if (!data[..4].SequenceEqual("PK31"u8)) return null;
        if (!data.Slice(0x20, 4).SequenceEqual("FSS0"u8)) return null;

        var hos = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0x34, 4));
        var ams = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0x38, 4));
        var git = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0x3C, 4));

        return new AtmospherePackageInfo(Unpack(ams), Unpack(hos), git.ToString("x8"));
    }

    public static AtmospherePackageInfo? ReadFile(string path)
    {
        if (!File.Exists(path)) return null;
        using var fs = File.OpenRead(path);
        var buffer = new byte[HeaderLength];
        var read = fs.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return Read(buffer.AsSpan(0, read));
    }

    private static Version Unpack(uint v) =>
        new((int)(v >> 24), (int)((v >> 16) & 0xFF), (int)((v >> 8) & 0xFF));
}
