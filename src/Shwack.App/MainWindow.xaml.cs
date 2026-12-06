using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Shwack.Core;
using Shwack.Core.Deploy;
using Shwack.Core.Rcm;
using Shwack.Core.Sd;

namespace Shwack.App;

/// <summary>Une ligne du tableau, avec son icône et sa couleur.</summary>
public sealed record RowView(StatusRow Row)
{
    public string Icon => Row.Level switch
    {
        Level.Ok => "✔", Level.Info => "ℹ", Level.Warning => "⚠", _ => "✖",
    };

    public Brush Brush => Row.Level switch
    {
        Level.Ok => Brushes.SeaGreen,
        Level.Info => Brushes.SteelBlue,
        Level.Warning => Brushes.DarkOrange,
        _ => Brushes.Firebrick,
    };
}

public partial class MainWindow : Window
{
    private readonly Settings _settings = Settings.Load();
    private readonly ShwackService _service;
    private readonly IProgress<string> _log;
    private readonly DispatcherTimer _rcmTimer;
    private Analysis? _analysis;
    private RcmState _rcmState = RcmState.Absent;
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();
        _service = ShwackService.CreateDefault(_settings);
        _log = new Progress<string>(Log); // Progress<T> repasse sur le thread de l'interface tout seul

        FirmwareBox.Text = _settings.EmuMmcFirmware ?? "";
        ShowDirs();
        RefreshDrives();

        // Surveille en continu l'arrivée/le départ d'une console en RCM.
        _rcmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _rcmTimer.Tick += (_, _) => PollRcm();
        _rcmTimer.Start();
        PollRcm();
    }

    private void PollRcm()
    {
        var status = RcmDetector.Detect();
        if (status.State != _rcmState)
            Log("RCM : " + status.Detail);
        _rcmState = status.State;

        (RcmDot.Foreground, RcmText.Text) = status.State switch
        {
            RcmState.Ready => (Brushes.SeaGreen, "Console en RCM détectée, prête à être injectée."),
            RcmState.DriverMissing => (Brushes.DarkOrange, status.Detail ?? "Pilote RCM manquant."),
            _ => ((Brush)Brushes.Gray, "Aucune console en RCM. Branche-la en RCM pour l'injecter."),
        };
        UpdateButtons();
    }

    // ---- Carte SD ----

    private void RefreshDrives()
    {
        var drives = SdCard.FindCandidates().ToList();
        if (_settings.LastSdRoot is { } last && SdCard.LooksLikeSwitchSd(last) && !drives.Contains(last))
            drives.Add(last);

        SdCombo.ItemsSource = drives;
        SdCombo.SelectedItem = drives.Contains(_settings.LastSdRoot ?? "") ? _settings.LastSdRoot : drives.FirstOrDefault();
        Log(drives.Count == 0
            ? "Aucune carte SD Switch détectée (il faut bootloader\\ et atmosphere\\ à la racine)."
            : $"Carte(s) SD détectée(s) : {string.Join(", ", drives)}");
    }

    private void OnRefreshDrives(object sender, RoutedEventArgs e) => RefreshDrives();

    private void OnBrowseSd(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Racine de la carte SD (ou d'une copie pour tester)" };
        if (dialog.ShowDialog(this) != true) return;
        if (!SdCard.LooksLikeSwitchSd(dialog.FolderName))
        {
            MessageBox.Show(this, "Ce dossier ne contient pas bootloader\\ et atmosphere\\.", "Shwack Updater",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var items = (SdCombo.ItemsSource as IEnumerable<string> ?? []).ToList();
        if (!items.Contains(dialog.FolderName)) items.Add(dialog.FolderName);
        SdCombo.ItemsSource = items;
        SdCombo.SelectedItem = dialog.FolderName;
    }

    private string? SelectedSd => SdCombo.SelectedItem as string;

    // ---- Réglages ----

    private void ShowDirs()
    {
        PayloadDirText.Text = _settings.PayloadDir;
        BackupDirText.Text = _settings.BackupDir;
    }

    private void OnSettingsChanged(object sender, RoutedEventArgs e)
    {
        var text = FirmwareBox.Text.Trim();
        _settings.EmuMmcFirmware = text.Length == 0 ? null : text;
        if (text.Length > 0 && _settings.ParsedFirmware is null)
            Log($"« {text} » n'est pas une version valide (attendu : 20.1.1).");
        _settings.Save();
    }

    private void OnChangePayloadDir(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Dossier où déposer le payload à injecter", InitialDirectory = _settings.PayloadDir };
        if (dialog.ShowDialog(this) != true) return;
        _settings.PayloadDir = dialog.FolderName;
        _settings.Save();
        ShowDirs();
    }

    private void OnChangeBackupDir(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Dossier des sauvegardes", InitialDirectory = _settings.BackupDir };
        if (dialog.ShowDialog(this) != true) return;
        _settings.BackupDir = dialog.FolderName;
        _settings.Save();
        ShowDirs();
    }

    // ---- Analyse ----

    private async void OnAnalyze(object sender, RoutedEventArgs e) => await AnalyzeAsync();

    private async Task AnalyzeAsync()
    {
        if (SelectedSd is not { } sd) { Log("Choisis d'abord une carte SD."); return; }
        OnSettingsChanged(this, new RoutedEventArgs());
        _settings.LastSdRoot = sd;
        _settings.Save();

        await RunBusy(async () =>
        {
            _analysis = await _service.AnalyzeAsync(sd, _log);
            StatusGrid.ItemsSource = _analysis.Rows.Select(r => new RowView(r)).ToList();

            var worst = _analysis.Rows.Max(r => r.Level);
            SummaryText.Text = worst switch
            {
                Level.Ok or Level.Info => "✔ Tout est cohérent.",
                Level.Warning => "⚠ Des mises à jour ou des réglages sont à prévoir.",
                _ => "✖ Problème détecté : voir le détail.",
            };
            SummaryText.Foreground = new RowView(new StatusRow("", "", "", worst, "")).Brush;
            Log("Analyse terminée.");
        });
    }

    // ---- Actions ----

    private async void OnUpdateHekate(object sender, RoutedEventArgs e)
    {
        if (_analysis?.LatestHekate is not { } release || SelectedSd is not { } sd) return;
        var current = _analysis.Sd.Hekate?.ToString() ?? "inconnue";
        if (!Confirm($"Installer Hekate {release.Version} sur {sd} ?\n\n" +
                     $"Version actuelle : {current}\n" +
                     $"Les fichiers remplacés et tes réglages (.ini) seront d'abord sauvegardés dans :\n{_settings.BackupDir}\n\n" +
                     $"hekate_ipl.ini et nyx.ini ne seront pas modifiés.")) return;

        await RunBusy(async () =>
        {
            var result = await _service.UpdateHekateAsync(sd, release, _log);
            Report(result.Deploy);
            if (result.ExportedPayload is { } p)
                Log($"➜ Payload à injecter désormais : {p}");
        });
        await AnalyzeAsync();
    }

    private async void OnUpdateAtmosphere(object sender, RoutedEventArgs e)
    {
        if (_analysis?.LatestAtmosphere is not { } release || SelectedSd is not { } sd) return;
        if (_settings.ParsedFirmware is null &&
            !Confirm("Le firmware de l'emuMMC n'est pas renseigné : impossible de vérifier la compatibilité.\n\nContinuer quand même ?"))
            return;
        var current = _analysis.Sd.Atmosphere?.Version.ToString() ?? "inconnue";
        if (!Confirm($"Installer Atmosphère {release.Version} sur {sd} ?\n\n" +
                     $"Version actuelle : {current}\n" +
                     $"Les fichiers remplacés et tes réglages seront d'abord sauvegardés dans :\n{_settings.BackupDir}")) return;

        await RunBusy(async () => Report(await _service.UpdateAtmosphereAsync(sd, release, _log)));
        await AnalyzeAsync();
    }

    private async void OnExportPayload(object sender, RoutedEventArgs e)
    {
        if (_analysis?.Sd.Hekate is not { } version) { Log("Version de Hekate inconnue : analyse d'abord la carte."); return; }
        await RunBusy(async () =>
        {
            var path = await _service.ExportPayloadAsync(version, _log);
            Log($"➜ Payload correspondant à la carte SD : {path}");
        });
        await AnalyzeAsync();
    }

    private async void OnInject(object sender, RoutedEventArgs e)
    {
        // Cas 1 : la carte SD est sur le PC → on injecte la version exacte lue sur la carte.
        // Cas 2 (le cas réel du test) : la carte est dans la console → on injecte le payload déjà préparé.
        var sdMounted = SelectedSd is { } s && SdCard.LooksLikeSwitchSd(s);

        if (sdMounted)
        {
            if (!Confirm($"Injecter Hekate dans la console en RCM ?\n\n" +
                         "Le payload correspondant à la carte SD montée sera envoyé. La console démarrera sur le menu Hekate.")) return;
            await RunBusy(async () => ReportInjection(await _service.InjectForSdAsync(SelectedSd!, _log)));
            return;
        }

        if (_service.FindPreparedPayload() is not { } prepared)
        {
            Log("Aucun payload prêt. Branche la carte SD au PC et utilise « Préparer le payload », ou règle le dossier des payloads.");
            MessageBox.Show(this, "Aucun payload Hekate prêt à injecter n'a été trouvé dans le dossier des payloads.",
                "Shwack Updater", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!Confirm($"Injecter Hekate {prepared.Version} dans la console en RCM ?\n\n" +
                     $"Payload : {prepared.Path}\n\n" +
                     $"Vérifie que la carte SD dans la console est bien en Hekate {prepared.Version} " +
                     "(sinon Hekate affichera une erreur de version, sans dommage).")) return;
        await RunBusy(async () => ReportInjection(await _service.InjectPayloadAsync(prepared.Path, _log)));
    }

    private void ReportInjection(Shwack.Core.Rcm.InjectionResult result)
    {
        Log(result.Success ? "✔ " + result.Message : "✖ " + result.Message);
        if (!result.Success)
            MessageBox.Show(this, result.Message, "Shwack Updater", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OnOpenBackups(object sender, RoutedEventArgs e) => OpenFolder(_settings.BackupDir);
    private void OnOpenPayloads(object sender, RoutedEventArgs e) => OpenFolder(_settings.PayloadDir);

    // ---- Utilitaires ----

    private void Report(DeployResult r)
    {
        if (r.BackupPath is not null) Log($"Sauvegarde : {r.BackupPath}");
        Log($"{r.Written.Count} fichier(s) écrit(s).");
        foreach (var s in r.SkippedProtected) Log($"Conservé (réglage personnel) : {s}");
        if (r.Success) Log("✔ Vérification : tous les fichiers écrits sont identiques aux originaux.");
        else foreach (var f in r.VerificationFailures) Log($"✖ Vérification échouée : {f}");
    }

    private async Task RunBusy(Func<Task> action)
    {
        _busy = true;
        UpdateButtons();
        Cursor = System.Windows.Input.Cursors.Wait;
        try { await action(); }
        catch (Exception ex)
        {
            Log($"✖ {ex.Message}");
            MessageBox.Show(this, ex.Message, "Shwack Updater", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _busy = false; Cursor = null; UpdateButtons(); }
    }

    private void UpdateButtons()
    {
        var b = _busy;
        AnalyzeButton.IsEnabled = !b;
        UpdateHekateButton.IsEnabled = !b && (_analysis?.LatestHekate is { } h && h.Version != _analysis.Sd.Hekate
                                              || HasIntegrityProblem());
        UpdateAmsButton.IsEnabled = !b && _analysis?.LatestAtmosphere is { } a && a.Version != _analysis.Sd.Atmosphere?.Version;
        ExportPayloadButton.IsEnabled = !b && _analysis?.Sd.Hekate is not null;
        // Injectable dès qu'une console est en RCM et qu'on a de quoi envoyer : une carte SD montée, ou un payload prêt.
        var haveSomething = (SelectedSd is { } s && SdCard.LooksLikeSwitchSd(s)) || _service.FindPreparedPayload() is not null;
        InjectButton.IsEnabled = !b && _rcmState == RcmState.Ready && haveSomething;
    }

    private bool HasIntegrityProblem() =>
        _analysis?.Rows.Any(r => r.Component.StartsWith("Cohérence") && r.Level == Level.Error) == true;

    private bool Confirm(string message) =>
        MessageBox.Show(this, message, "Shwack Updater", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;

    private void Log(string message)
    {
        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }

    private void OpenFolder(string path)
    {
        if (!Directory.Exists(path)) { Log($"Dossier introuvable : {path}"); return; }
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }
}
