using System.IO.Compression;
using System.Security.Cryptography;

namespace Shwack.Core.Deploy;

/// <summary>Un fichier à écrire sur la carte SD. <paramref name="RelativePath"/> utilise des '/'.</summary>
public sealed record DeployFile(string RelativePath, Func<Stream> Open);

public sealed record DeployResult(
    IReadOnlyList<string> Written,
    IReadOnlyList<string> SkippedProtected,
    string? BackupPath,
    IReadOnlyList<string> VerificationFailures)
{
    public bool Success => VerificationFailures.Count == 0;
}

/// <summary>
/// Écrit un ensemble de fichiers sur la carte SD en trois temps :
/// 1. sauvegarde de tout ce qui va être écrasé (et des réglages), 2. écriture, 3. vérification par SHA-256.
/// Les fichiers de configuration de l'utilisateur ne sont jamais écrasés.
/// </summary>
public static class Deployer
{
    /// <summary>Réglages personnels : sauvegardés à chaque fois, jamais écrasés s'ils existent déjà.</summary>
    public static bool IsProtected(string relativePath)
    {
        var p = Normalize(relativePath);
        return p.Equals("bootloader/hekate_ipl.ini", StringComparison.OrdinalIgnoreCase)
            || p.Equals("bootloader/nyx.ini", StringComparison.OrdinalIgnoreCase)
            || p.Equals("exosphere.ini", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("bootloader/ini/", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("atmosphere/config/", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("atmosphere/hosts/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Transforme les entrées d'une archive en fichiers à déployer.
    /// <paramref name="map"/> renvoie le chemin sur la carte SD, ou null pour ignorer l'entrée.
    /// </summary>
    public static List<DeployFile> FromZip(ZipArchive zip, Func<string, string?> map) =>
        zip.Entries
            .Where(e => e.Name.Length > 0) // les entrées de dossier n'ont pas de nom
            .Select(e => (entry: e, target: map(e.FullName)))
            .Where(x => x.target is not null)
            .Select(x => new DeployFile(x.target!, x.entry.Open))
            .ToList();

    public static DeployResult Deploy(string sdRoot, IReadOnlyList<DeployFile> files, string backupDir, string label)
    {
        var plan = files.Select(f => (file: f, full: ResolveInside(sdRoot, f.RelativePath))).ToList();

        var skipped = plan.Where(x => IsProtected(x.file.RelativePath) && File.Exists(x.full))
                          .Select(x => Normalize(x.file.RelativePath)).ToList();
        var toWrite = plan.Where(x => !skipped.Contains(Normalize(x.file.RelativePath))).ToList();

        // 1. Sauvegarde : les fichiers qui vont être remplacés + tous les réglages présents.
        var toBackup = toWrite.Where(x => File.Exists(x.full)).Select(x => Normalize(x.file.RelativePath))
            .Concat(ExistingProtectedFiles(sdRoot))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var backupPath = toBackup.Count > 0 ? Backup.Create(sdRoot, toBackup, backupDir, label) : null;

        // 2. Écriture (via un fichier temporaire pour ne jamais laisser un fichier à moitié écrit).
        // 3. Vérification : ce qu'on relit sur la carte doit avoir la même empreinte que la source.
        var written = new List<string>();
        var failures = new List<string>();
        foreach (var (file, full) in toWrite)
        {
            byte[] data;
            using (var src = file.Open())
            using (var ms = new MemoryStream())
            {
                src.CopyTo(ms);
                data = ms.ToArray();
            }

            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var tmp = full + ".shwack-tmp";
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, full, overwrite: true);

            var rel = Normalize(file.RelativePath);
            written.Add(rel);
            using var check = File.OpenRead(full);
            if (!SHA256.HashData(check).AsSpan().SequenceEqual(SHA256.HashData(data)))
                failures.Add(rel);
        }

        return new DeployResult(written, skipped, backupPath, failures);
    }

    internal static IEnumerable<string> ExistingProtectedFiles(string sdRoot)
    {
        foreach (var dir in new[] { "bootloader", "atmosphere/config", "atmosphere/hosts" })
        {
            var full = Path.Combine(sdRoot, dir);
            if (!Directory.Exists(full)) continue;
            var option = dir == "bootloader" ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            foreach (var f in Directory.EnumerateFiles(full, "*", option))
            {
                var rel = Normalize(Path.GetRelativePath(sdRoot, f));
                if (IsProtected(rel)) yield return rel;
            }
        }
        if (File.Exists(Path.Combine(sdRoot, "exosphere.ini"))) yield return "exosphere.ini";
    }

    /// <summary>Refuse tout chemin qui sortirait de la carte SD (archive piégée avec des "../").</summary>
    internal static string ResolveInside(string root, string relativePath)
    {
        var rootFull = Path.GetFullPath(root);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar)) rootFull += Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(rootFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Chemin refusé (hors de la carte SD) : {relativePath}");
        return full;
    }

    internal static string Normalize(string p) => p.Replace('\\', '/').TrimStart('/');
}
