using System.IO.Compression;

namespace Shwack.Core.Deploy;

public static class Backup
{
    /// <summary>Crée une archive datée contenant les fichiers donnés (chemins relatifs à la carte SD).</summary>
    public static string Create(string sdRoot, IEnumerable<string> relativePaths, string backupDir, string label)
    {
        Directory.CreateDirectory(backupDir);
        var path = Path.Combine(backupDir, $"{label}_{DateTime.Now:yyyy-MM-dd_HHmmss}.zip");

        var count = 0;
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var rel in relativePaths)
            {
                var full = Deployer.ResolveInside(sdRoot, rel);
                if (!File.Exists(full)) continue;
                zip.CreateEntryFromFile(full, Deployer.Normalize(rel), CompressionLevel.Optimal);
                count++;
            }
        }

        // Relecture : une sauvegarde qu'on ne peut pas rouvrir ne sert à rien.
        using var verify = ZipFile.OpenRead(path);
        if (verify.Entries.Count != count)
            throw new IOException($"La sauvegarde {path} est incomplète ({verify.Entries.Count}/{count}).");
        return path;
    }
}
