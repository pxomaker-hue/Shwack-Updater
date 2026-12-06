using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Shwack.Core.Firmware;

/// <param name="Version">Version déduite (du nom de la source) ou saisie ; "inconnu" sinon.</param>
/// <param name="NcaCount">Nombre de fichiers .nca trouvés.</param>
/// <param name="FilesCopied">Nombre de fichiers copiés vers la carte.</param>
/// <param name="TargetPath">Dossier créé sur la carte (sd:/firmware/&lt;version&gt;/).</param>
/// <param name="Warnings">Avertissements non bloquants (archive peut-être incomplète…).</param>
public sealed record FirmwarePrepResult(
    string Version, int NcaCount, int FilesCopied, string TargetPath, IReadOnlyList<string> Warnings);

/// <summary>
/// Prépare un firmware pour Daybreak à partir d'une source fournie par l'utilisateur (dossier, .zip ou URL).
/// Ne télécharge jamais depuis une source codée en dur : l'URL vient entièrement de l'utilisateur.
/// N'écrit jamais dans l'emuMMC : se contente de déposer les fichiers dans sd:/firmware/ pour Daybreak.
/// </summary>
public sealed partial class FirmwarePrep(HttpClient http)
{
    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex VersionPattern();

    private const StringComparison OIC = StringComparison.OrdinalIgnoreCase;

    public async Task<FirmwarePrepResult> PrepareAsync(string source, bool sourceIsUrl, string sdRoot,
        string? versionLabel, IProgress<string>? log = null, CancellationToken ct = default)
    {
        if (!Directory.Exists(sdRoot))
            throw new DirectoryNotFoundException($"Carte SD introuvable : {sdRoot}");

        var temp = Path.Combine(Path.GetTempPath(), "ShwackUpdater", "fw", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            // 1. Ramener la source à un dossier contenant les fichiers de firmware.
            string firmwareDir;
            if (sourceIsUrl)
            {
                var file = await DownloadAsync(source, temp, log, ct);
                firmwareDir = ExtractZip(file, Path.Combine(temp, "extract"), log);
            }
            else if (Directory.Exists(source))
            {
                firmwareDir = source;
            }
            else if (File.Exists(source) && source.EndsWith(".zip", OIC))
            {
                firmwareDir = ExtractZip(source, Path.Combine(temp, "extract"), log);
            }
            else if (File.Exists(source))
            {
                throw new NotSupportedException(
                    "Seuls un dossier ou un .zip sont pris en charge. Extrais d'abord une archive .7z/.rar, puis indique le dossier.");
            }
            else
            {
                throw new FileNotFoundException($"Source introuvable : {source}");
            }

            // 2. Localiser le dossier qui contient réellement les .nca (l'archive a souvent un sous-dossier).
            var ncaDir = FindFirmwareDir(firmwareDir)
                ?? throw new InvalidDataException("Aucun fichier .nca trouvé : la source n'est pas un firmware.");

            var files = Directory.GetFiles(ncaDir);
            var ncaCount = files.Count(f => f.EndsWith(".nca", OIC));
            if (ncaCount == 0)
                throw new InvalidDataException("Aucun .nca dans la source : ce n'est pas un firmware.");

            var warnings = new List<string>();
            if (ncaCount < 20)
                warnings.Add($"Seulement {ncaCount} fichier(s) .nca : un firmware complet en compte bien plus. " +
                             "Vérifie que l'archive est complète avant de lancer Daybreak.");

            // 3. Version : saisie, sinon déduite du nom de la source.
            var version = !string.IsNullOrWhiteSpace(versionLabel)
                ? versionLabel.Trim()
                : DetectVersion(source) ?? "inconnu";

            // 4. Copie vers sd:/firmware/<version>/ (vérif par taille après copie).
            var target = Path.Combine(sdRoot, "firmware", SanitizeName(version));
            Directory.CreateDirectory(target);

            var copied = 0;
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                var dest = Path.Combine(target, Path.GetFileName(f));
                log?.Report($"Copie de {Path.GetFileName(f)}…");
                File.Copy(f, dest, overwrite: true);
                if (new FileInfo(dest).Length != new FileInfo(f).Length)
                    throw new IOException($"Copie incomplète : {Path.GetFileName(f)}");
                copied++;
            }

            return new FirmwarePrepResult(version, ncaCount, copied, target, warnings);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* nettoyage best-effort */ }
        }
    }

    private async Task<string> DownloadAsync(string url, string temp, IProgress<string>? log, CancellationToken ct)
    {
        log?.Report($"Téléchargement depuis {url}…");
        var dest = Path.Combine(temp, "firmware.zip");
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using (var fs = File.Create(dest))
            await response.Content.CopyToAsync(fs, ct);
        log?.Report($"Téléchargé : {new FileInfo(dest).Length:N0} octets.");
        return dest;
    }

    /// <summary>Extrait un .zip dans un dossier neuf ; .NET refuse les entrées sortant du dossier (zip-slip).</summary>
    internal static string ExtractZip(string zipPath, string destDir, IProgress<string>? log)
    {
        log?.Report("Extraction de l'archive…");
        Directory.CreateDirectory(destDir);
        ZipFile.ExtractToDirectory(zipPath, destDir, overwriteFiles: true);
        return destDir;
    }

    /// <summary>Dossier contenant le plus de .nca (les archives de firmware ont souvent un sous-dossier).</summary>
    internal static string? FindFirmwareDir(string root)
    {
        if (!Directory.Exists(root)) return null;
        return Directory.EnumerateFiles(root, "*.nca", SearchOption.AllDirectories)
            .GroupBy(f => Path.GetDirectoryName(f)!)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault()?.Key;
    }

    /// <summary>Déduit "X.Y.Z" du nom de la source (nom de fichier, de dossier ou d'URL).</summary>
    internal static string? DetectVersion(string source)
    {
        var m = VersionPattern().Match(source);
        return m.Success ? m.Value : null;
    }

    private static string SanitizeName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "inconnu" : name;
    }
}
