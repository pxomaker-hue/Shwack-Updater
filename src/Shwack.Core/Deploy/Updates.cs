using System.IO.Compression;
using System.Security.Cryptography;

namespace Shwack.Core.Deploy;

public sealed record HekateUpdateResult(DeployResult Deploy, string? ExportedPayload);

/// <summary>Les règles propres à chaque composant : quels fichiers de l'archive vont où sur la carte SD.</summary>
public static class Updates
{
    /// <summary>
    /// Hekate : copie bootloader/** sur la carte SD, aligne atmosphere/reboot_payload.bin sur la même version,
    /// et place le payload à injecter dans <paramref name="payloadDir"/> pour que le .bin injecté corresponde toujours à la carte SD.
    /// </summary>
    public static HekateUpdateResult ApplyHekate(string zipPath, string sdRoot, string backupDir, string? payloadDir)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var payload = FindHekatePayload(zip)
            ?? throw new InvalidDataException("L'archive Hekate ne contient pas de hekate_ctcaer_*.bin à la racine.");

        var files = Deployer.FromZip(zip, name =>
            name.StartsWith("bootloader/", StringComparison.OrdinalIgnoreCase) ? name : null);
        if (Directory.Exists(Path.Combine(sdRoot, "atmosphere")))
            files.Add(new DeployFile("atmosphere/reboot_payload.bin", payload.Open));

        var result = Deployer.Deploy(sdRoot, files, backupDir, "hekate");

        string? exported = null;
        if (payloadDir is not null && result.Success)
        {
            Directory.CreateDirectory(payloadDir);
            exported = Path.Combine(payloadDir, payload.Name);
            payload.ExtractToFile(exported, overwrite: true);
        }
        return new HekateUpdateResult(result, exported);
    }

    /// <summary>
    /// Atmosphère : copie tout le contenu de l'archive à la racine de la carte SD (atmosphere/, switch/, hbmenu.nro),
    /// plus fusee.bin dans bootloader/payloads/ s'il est fourni.
    /// </summary>
    public static DeployResult ApplyAtmosphere(string zipPath, string? fuseePath, string sdRoot, string backupDir)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var files = Deployer.FromZip(zip, name => name);
        if (fuseePath is not null)
            files.Add(new DeployFile("bootloader/payloads/fusee.bin", () => File.OpenRead(fuseePath)));
        return Deployer.Deploy(sdRoot, files, backupDir, "atmosphere");
    }

    /// <summary>
    /// Compare le dossier bootloader/ de la carte SD avec l'archive officielle de la même version.
    /// Renvoie les fichiers absents ou différents : c'est ce qui révèle un mélange de versions.
    /// </summary>
    public static IReadOnlyList<string> CheckBootloaderIntegrity(string zipPath, string sdRoot)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var problems = new List<string>();
        foreach (var entry in zip.Entries)
        {
            if (entry.Name.Length == 0) continue;
            if (!entry.FullName.StartsWith("bootloader/", StringComparison.OrdinalIgnoreCase)) continue;
            if (Deployer.IsProtected(entry.FullName)) continue;

            var full = Deployer.ResolveInside(sdRoot, entry.FullName);
            if (!File.Exists(full)) { problems.Add($"{entry.FullName} (absent)"); continue; }

            using var a = entry.Open();
            using var b = File.OpenRead(full);
            if (!SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b)))
                problems.Add($"{entry.FullName} (différent)");
        }
        return problems;
    }

    internal static ZipArchiveEntry? FindHekatePayload(ZipArchive zip) =>
        zip.Entries.FirstOrDefault(e =>
            !e.FullName.Contains('/') &&
            e.Name.StartsWith("hekate_ctcaer_", StringComparison.OrdinalIgnoreCase) &&
            e.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) &&
            !e.Name.Contains("ram8GB", StringComparison.OrdinalIgnoreCase));
}
