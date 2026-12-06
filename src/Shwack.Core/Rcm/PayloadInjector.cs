using System.Diagnostics;
using System.Runtime.Versioning;

namespace Shwack.Core.Rcm;

public sealed record InjectionResult(bool Success, string Message, string RawOutput);

/// <summary>
/// Pilote TegraRcmSmash, le moteur d'injection en ligne de commande inclus dans TegraRcmGUI.
/// Shwack Updater ne réimplémente pas l'exploit : il lance l'outil éprouvé avec le bon payload,
/// en ciblant explicitement l'APX (VID 0x0955 / PID 0x7321).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PayloadInjector(string tegraRcmSmashPath)
{
    public string ExecutablePath { get; } = tegraRcmSmashPath;

    /// <summary>Copie intégrée du moteur d'injection, livrée à côté de l'application (tools\injector\).</summary>
    public static string BundledInjectorPath =>
        Path.Combine(AppContext.BaseDirectory, "tools", "injector", "TegraRcmSmash.exe");

    /// <summary>Installateur du pilote APX (libusbK) intégré, pour l'installation ponctuelle.</summary>
    public static string BundledDriverInstaller =>
        Path.Combine(AppContext.BaseDirectory, "tools", "driver", "InstallDriver.exe");

    /// <summary>
    /// Cherche TegraRcmSmash.exe. La copie intégrée à l'application est toujours essayée d'abord,
    /// pour qu'aucune installation séparée ne soit nécessaire ; ensuite un chemin fourni (réglages),
    /// puis les emplacements d'installation standard de TegraRcmGUI.
    /// </summary>
    public static string? Locate(IEnumerable<string>? extraDirs = null)
    {
        const string exe = "TegraRcmSmash.exe";
        var candidates = new List<string> { BundledInjectorPath };

        foreach (var dir in extraDirs ?? [])
            candidates.Add(Path.Combine(dir, exe));

        var programFiles = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        };
        foreach (var pf in programFiles.Where(p => !string.IsNullOrEmpty(p)))
            candidates.Add(Path.Combine(pf, "TegraRcmGUI", exe));

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <param name="wait">Attendre que la console en RCM apparaisse (option -w de l'outil).</param>
    public async Task<InjectionResult> InjectAsync(string payloadPath, bool wait = true,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        if (!File.Exists(ExecutablePath))
            return new InjectionResult(false, $"TegraRcmSmash introuvable : {ExecutablePath}", "");
        if (!File.Exists(payloadPath))
            return new InjectionResult(false, $"Payload introuvable : {payloadPath}", "");

        var psi = new ProcessStartInfo(ExecutablePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(ExecutablePath)!,
        };
        psi.ArgumentList.Add("-V"); psi.ArgumentList.Add("0x" + RcmDetector.VendorId);
        psi.ArgumentList.Add("-P"); psi.ArgumentList.Add("0x" + RcmDetector.ProductId);
        if (wait) psi.ArgumentList.Add("-w");
        psi.ArgumentList.Add(payloadPath);

        log?.Report($"Injection de {Path.GetFileName(payloadPath)}…");
        using var process = new Process { StartInfo = psi };
        process.Start();

        // On lit les deux flux ligne à ligne et on ATTEND leur fin (Task.WhenAll) avant de conclure.
        // BeginOutputReadLine + WaitForExitAsync laissait parfois la dernière ligne (« Smashed the stack… »)
        // arriver après le calcul du verdict, d'où un faux échec alors que l'injection avait réussi.
        var output = new List<string>();
        var sync = new object();
        async Task Pump(StreamReader reader)
        {
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) is not null)
            {
                line = CleanOutputLine(line);
                lock (sync) output.Add(line);
                if (line.Length > 0) log?.Report(line);
            }
        }
        await Task.WhenAll(Pump(process.StandardOutput), Pump(process.StandardError));
        await process.WaitForExitAsync(ct);

        var raw = string.Join('\n', output).Trim();
        var ok = IsInjectionSuccess(raw);
        return new InjectionResult(ok,
            ok ? "Payload injecté (stack smashée). La console démarre sur Hekate."
               : $"L'injection a échoué (code {process.ExitCode}, voir le journal).",
            raw);
    }

    /// <summary>
    /// Décide du succès à partir de la SORTIE de TegraRcmSmash, pas de son code de sortie.
    /// L'outil renvoie un code non nul même quand ça marche (la console se déconnecte juste après le smash,
    /// faisant « échouer » sa dernière opération USB). Le signal fiable est la ligne de confirmation :
    /// « Smashed the stack with a 0x7000 byte SETUP request! ».
    /// </summary>
    internal static bool IsInjectionSuccess(string output) =>
        output.Contains("Smashed the stack with", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Nettoie une ligne de la sortie de TegraRcmSmash, qui l'écrit en texte « large » (un octet nul
    /// après chaque caractère). Sans ça la chaîne devient "S\0m\0a\0s\0h…" : illisible et non recherchable.
    /// </summary>
    internal static string CleanOutputLine(string line) => line.Replace("\0", "").TrimEnd('\r');
}
