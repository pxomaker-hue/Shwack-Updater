using Shwack.Core.Versions;

namespace Shwack.Core.Sd;

/// <summary>État de la carte SD tel qu'on peut le lire dans ses fichiers.</summary>
/// <param name="Hekate">Version de bootloader/update.bin (ce que Hekate considère comme sa version sur la carte).</param>
/// <param name="RebootPayload">Version de atmosphere/reboot_payload.bin (Hekate relancé lors d'un redémarrage depuis Atmosphère).</param>
/// <param name="StrayPayloads">Payloads Hekate posés à la racine : Hekate ne les lit pas, ce sont des restes qui sèment le doute.</param>
public sealed record SdReport(
    string Root,
    Version? Hekate,
    Version? RebootPayload,
    AtmospherePackageInfo? Atmosphere,
    bool HasHekateIni,
    IReadOnlyList<string> StrayPayloads);

public static class SdCard
{
    /// <summary>Une carte SD Switch se reconnaît à ses dossiers bootloader/ et atmosphere/ à la racine.</summary>
    public static bool LooksLikeSwitchSd(string root) =>
        Directory.Exists(Path.Combine(root, "bootloader")) &&
        Directory.Exists(Path.Combine(root, "atmosphere"));

    public static IReadOnlyList<string> FindCandidates()
    {
        var result = new List<string>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            // Les lecteurs réseau peuvent être lents ou déconnectés : une carte SD est amovible ou fixe (lecteur USB).
            if (drive.DriveType is not (DriveType.Removable or DriveType.Fixed)) continue;
            try
            {
                if (drive.IsReady && LooksLikeSwitchSd(drive.RootDirectory.FullName))
                    result.Add(drive.RootDirectory.FullName);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return result;
    }

    public static SdReport Inspect(string root)
    {
        var stray = Directory.EnumerateFiles(root, "*.bin", SearchOption.TopDirectoryOnly)
            .Where(f => HekateVersionReader.ReadFile(f) is not null)
            .Select(Path.GetFileName)
            .OfType<string>()
            .ToList();

        return new SdReport(
            root,
            HekateVersionReader.ReadFile(Path.Combine(root, "bootloader", "update.bin")),
            HekateVersionReader.ReadFile(Path.Combine(root, "atmosphere", "reboot_payload.bin")),
            AtmosphereVersionReader.ReadFile(Path.Combine(root, "atmosphere", "package3")),
            File.Exists(Path.Combine(root, "bootloader", "hekate_ipl.ini")),
            stray);
    }
}
