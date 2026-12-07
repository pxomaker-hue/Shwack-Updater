using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Shwack.Core;
using Shwack.Core.Apps;
using Shwack.Core.Deploy;
using Shwack.Core.Games;
using Shwack.Core.Packages;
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

/// <summary>Une ligne du tableau des applis homebrew.</summary>
public sealed record AppRowView(AppStatus Status)
{
    public string Name => Status.Name;
    public string Installed => Status.InstalledVersion ?? "—";
    public string Latest => Status.LatestTag ?? "—";
    public string Location => Status.RelativePath ?? "—";
    public string Detail => Status.Duplicate ? Status.Detail + "  · doublon" : Status.Detail;

    public string Icon => Status.State switch
    {
        AppState.UpToDate => "✔",
        AppState.UpdateAvailable => "⬆",
        AppState.NotInstalled => "＋",
        AppState.Unknown => "？",
        AppState.NoSource => "•",
        _ => "✖",
    };

    public Brush Brush => Status.State switch
    {
        AppState.UpToDate => Brushes.SeaGreen,
        AppState.UpdateAvailable => Brushes.DarkOrange,
        AppState.NotInstalled => Brushes.SteelBlue,
        AppState.Unknown => Brushes.Goldenrod,
        AppState.NoSource => Brushes.Gray,
        _ => Brushes.Firebrick,
    };

    public bool CanInstall => Status is { Entry: not null, Asset: not null } &&
        Status.State is AppState.UpdateAvailable or AppState.NotInstalled or AppState.Unknown;
    public Visibility ActionVisibility => CanInstall ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Toute appli présente sur la carte peut être désinstallée, qu'elle ait une source connue ou non.</summary>
    public bool CanUninstall => Status.RelativePath is not null;
    public Visibility UninstallVisibility => CanUninstall ? Visibility.Visible : Visibility.Collapsed;
    public string ActionLabel => Status.State switch
    {
        AppState.NotInstalled => "Installer",
        AppState.Unknown => "Réinstaller",
        _ => "Mettre à jour",
    };
}

/// <summary>Une ligne du tableau des modules système.</summary>
public sealed record PackageRowView(PackageStatus Status)
{
    public string Name => Status.Entry.Name;
    public string Description => Status.Entry.Description;
    public string Installed => Status.InstalledVersion ?? (Status.State == PackageState.NotInstalled ? "—" : "?");
    public string Latest => Status.LatestTag ?? "—";
    public string Detail => Status.Detail;

    public string Icon => Status.State switch
    {
        PackageState.UpToDate => "✔",
        PackageState.UpdateAvailable => "⬆",
        PackageState.NotInstalled => "＋",
        PackageState.Unknown => "？",
        _ => "✖",
    };

    public Brush Brush => Status.State switch
    {
        PackageState.UpToDate => Brushes.SeaGreen,
        PackageState.UpdateAvailable => Brushes.DarkOrange,
        PackageState.NotInstalled => Brushes.SteelBlue,
        PackageState.Unknown => Brushes.Goldenrod,
        _ => Brushes.Firebrick,
    };

    public bool CanInstall => Status.Asset is not null &&
        Status.State is PackageState.UpdateAvailable or PackageState.NotInstalled or PackageState.Unknown;
    public Visibility ActionVisibility => CanInstall ? Visibility.Visible : Visibility.Collapsed;
    public string ActionLabel => Status.State switch
    {
        PackageState.NotInstalled => "Installer",
        PackageState.Unknown => "Réinstaller",
        _ => "Mettre à jour",
    };
}

/// <summary>Une ligne du tableau des jeux (.nsp) : le français est-il présent ?</summary>
public sealed record GameRowView(GameInfo Game, string Advice)
{
    public string Name => Game.Name;
    public string FileName => Game.FileName;
    public string Path => Game.Path;
    public string Kind => Game.KindText;
    public string TitleId => Game.TitleIdText;
    public string Version => Game.VersionText;
    public string Languages => Game.LanguagesText;

    public string Icon => Game.HasFrench switch { true => "✔", false => "✖", null => Game.Error is null ? "•" : "⚠" };

    public Brush Brush => Game.HasFrench switch
    {
        true => Brushes.SeaGreen,
        false => Brushes.Firebrick,
        null => Game.Error is null ? Brushes.Gray : Brushes.DarkOrange,
    };
}

public partial class MainWindow : Window
{
    private readonly Settings _settings = Settings.Load();
    private readonly ShwackService _service;
    private readonly IProgress<string> _log;
    private readonly DispatcherTimer _rcmTimer;
    private Analysis? _analysis;
    private IReadOnlyList<AppStatus> _appStatuses = [];
    private IReadOnlyList<PackageStatus> _packageStatuses = [];
    private List<GameInfo> _games = [];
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
        ShowKeys();

        // Surveille en continu l'arrivée/le départ d'une console en RCM.
        _rcmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _rcmTimer.Tick += (_, _) => PollRcm();
        _rcmTimer.Start();
        PollRcm();
    }

    // Barre de titre sombre (DWM) pour rester cohérent avec le thème.
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int on = 1;
        // DWMWA_USE_IMMERSIVE_DARK_MODE = 20 (Windows 10 2004+). Ignoré ailleurs.
        DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));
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

    // ---- Applis (homebrews) ----

    private async void OnScanApps(object sender, RoutedEventArgs e) => await ScanAppsAsync();

    private async Task ScanAppsAsync()
    {
        if (SelectedSd is not { } sd) { Log("Choisis d'abord une carte SD."); return; }
        _settings.LastSdRoot = sd;
        _settings.Save();

        // Rechargé à chaque analyse : prend en compte les modifications faites dans apps.json.
        var catalog = AppCatalog.Load();

        await RunBusy(async () =>
        {
            _appStatuses = await _service.ScanAppsAsync(sd, catalog, _log);
            // Les applis installées d'abord, les mises à jour en tête ; les non installées à la fin.
            AppsGrid.ItemsSource = _appStatuses
                .OrderBy(s => s.State == AppState.NotInstalled ? 1 : 0)
                .ThenByDescending(s => s.State == AppState.UpdateAvailable)
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .Select(s => new AppRowView(s)).ToList();

            var updates = _appStatuses.Count(s => s.State == AppState.UpdateAvailable);
            var installed = _appStatuses.Count(s => s.State != AppState.NotInstalled);
            var noSource = _appStatuses.Count(s => s.State == AppState.NoSource);
            var dup = _appStatuses.Count(s => s.Duplicate);
            AppsSummary.Text = $"{installed} installée(s) · {updates} à mettre à jour · {noSource} sans source"
                + (dup > 0 ? $" · {dup} doublon(s)" : "");
            Log("Analyse des applis terminée.");
        });
    }

    private async void OnUpdateApp(object sender, RoutedEventArgs e)
    {
        if (SelectedSd is not { } sd) { Log("Choisis d'abord une carte SD."); return; }
        if ((sender as FrameworkElement)?.DataContext is not AppRowView row) return;
        var s = row.Status;

        var verb = s.State == AppState.NotInstalled ? "Installer" : "Mettre à jour";
        var target = s.RelativePath ?? s.Entry?.InstallPath ?? "?";
        if (!Confirm($"{verb} {s.Name} ({s.LatestTag}) sur {sd} ?\n\n" +
                     $"Destination : {target}\n" +
                     $"Le fichier remplacé sera d'abord sauvegardé dans :\n{_settings.BackupDir}")) return;

        await RunBusy(async () => Report(await _service.UpdateAppAsync(sd, s, _log)));
        await ScanAppsAsync();
    }

    private async void OnUninstallApp(object sender, RoutedEventArgs e)
    {
        if (SelectedSd is not { } sd) { Log("Choisis d'abord une carte SD."); return; }
        if ((sender as FrameworkElement)?.DataContext is not AppRowView row || row.Status.RelativePath is not { } rel) return;
        var s = row.Status;

        var dupNote = s.Duplicate ? "\n\nCette appli existe en plusieurs exemplaires : seul celui-ci sera supprimé." : "";
        if (!Confirm($"Désinstaller {s.Name} ?\n\n" +
                     $"Fichier supprimé : {rel}\n" +
                     $"Il sera d'abord sauvegardé (récupérable) dans :\n{_settings.BackupDir}\n\n" +
                     "Les dossiers de données ou de configuration de l'appli ne sont pas touchés." + dupNote)) return;

        await RunBusy(async () =>
        {
            var r = await _service.UninstallAppAsync(sd, s, _log);
            Log($"Sauvegarde : {r.BackupPath}");
            if (r.RemovedFolder is { } folder) Log($"Dossier vide retiré : {folder}");
            Log($"✔ {r.Name} désinstallée ({r.RemovedPath}).");
        });
        await ScanAppsAsync();
    }

    private async void OnUpdateAllApps(object sender, RoutedEventArgs e)
    {
        if (SelectedSd is not { } sd) { Log("Choisis d'abord une carte SD."); return; }
        var todo = _appStatuses.Where(s => s.State == AppState.UpdateAvailable && s.Asset is not null).ToList();
        if (todo.Count == 0) { Log("Aucune mise à jour d'appli en attente."); return; }

        if (!Confirm($"Mettre à jour {todo.Count} appli(s) sur {sd} ?\n\n" +
                     $"Chaque fichier remplacé sera sauvegardé dans :\n{_settings.BackupDir}")) return;

        await RunBusy(async () =>
        {
            foreach (var s in todo)
            {
                Log($"— {s.Name} —");
                Report(await _service.UpdateAppAsync(sd, s, _log));
            }
        });
        await ScanAppsAsync();
    }

    private void OnOpenCatalog(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(AppCatalog.FilePath)) AppCatalog.Load(); // sème le fichier au besoin
        Process.Start(new ProcessStartInfo(AppCatalog.FilePath) { UseShellExecute = true });
        Log($"Catalogue : {AppCatalog.FilePath}. Relance « Analyser les applis » après modification.");
    }

    // ---- Modules système ----

    private async void OnScanPackages(object sender, RoutedEventArgs e) => await ScanPackagesAsync();

    private async Task ScanPackagesAsync()
    {
        if (SelectedSd is not { } sd) { Log("Choisis d'abord une carte SD."); return; }
        await RunBusy(async () =>
        {
            _packageStatuses = await _service.ScanPackagesAsync(sd, _log);
            PackagesGrid.ItemsSource = _packageStatuses.Select(s => new PackageRowView(s)).ToList();

            var installed = _packageStatuses.Count(s => s.State is not (PackageState.NotInstalled or PackageState.Error));
            var updates = _packageStatuses.Count(s => s.State == PackageState.UpdateAvailable);
            PackagesSummary.Text = $"{installed} installé(s) · {updates} à mettre à jour";
            Log("Analyse des modules terminée.");
        });
    }

    private async void OnInstallPackage(object sender, RoutedEventArgs e)
    {
        if (SelectedSd is not { } sd) { Log("Choisis d'abord une carte SD."); return; }
        if ((sender as FrameworkElement)?.DataContext is not PackageRowView row) return;
        var s = row.Status;
        var en = s.Entry;

        var recovery = en.TitleId is { } id
            ? $"\n\nEn cas de problème au démarrage : supprime depuis le PC le dossier atmosphere/contents/{id}."
            : "";
        var warning = en.Warning is { } w ? $"\n\n⚠ {w}" : "";
        if (!Confirm($"{row.ActionLabel} {en.Name} {s.LatestTag} sur {sd} ?\n\n{en.Description}{warning}{recovery}\n\n" +
                     $"Les fichiers remplacés seront d'abord sauvegardés dans :\n{_settings.BackupDir}\n" +
                     "Tes réglages existants dans config/ sont conservés.")) return;

        await RunBusy(async () =>
        {
            Report(await _service.InstallPackageAsync(sd, s, _log));
            Log($"➜ Redémarre la console sous CFW pour charger {en.Name}.");
        });
        await ScanPackagesAsync();
    }

    // ---- Firmware (préparation pour Daybreak) ----

    private async void OnPrepareFirmwareFromUrl(object sender, RoutedEventArgs e)
    {
        var url = FwUrlBox.Text.Trim();
        if (url.Length == 0) { Log("Colle d'abord un lien de téléchargement dans le champ."); return; }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            Log("Lien invalide : attendu une URL http(s).");
            return;
        }
        if (!Confirm($"Télécharger le firmware depuis ce lien ?\n\n{url}\n\n" +
                     "Le fichier (un .zip attendu) sera téléchargé dans un dossier temporaire, contrôlé, " +
                     "puis déposé sur la carte SD pour Daybreak. Le choix de la source est le tien.")) return;
        await PrepareFirmwareAsync(url, isUrl: true);
    }

    private async void OnPrepareFirmwareFromFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Dossier contenant les fichiers du firmware (.nca)" };
        if (dialog.ShowDialog(this) != true) return;
        await PrepareFirmwareAsync(dialog.FolderName, isUrl: false);
    }

    private async void OnPrepareFirmwareFromZip(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Archive .zip du firmware", Filter = "Archive ZIP (*.zip)|*.zip" };
        if (dialog.ShowDialog(this) != true) return;
        await PrepareFirmwareAsync(dialog.FileName, isUrl: false);
    }

    private async Task PrepareFirmwareAsync(string source, bool isUrl)
    {
        if (SelectedSd is not { } sd) { Log("Choisis d'abord une carte SD (onglet partagé en haut)."); return; }
        var version = FwVersionBox.Text.Trim();

        await RunBusy(async () =>
        {
            var r = await _service.PrepareFirmwareAsync(source, isUrl, sd, version.Length == 0 ? null : version, _log);
            foreach (var w in r.Warnings) Log("⚠ " + w);
            Log($"✔ Firmware {r.Version} prêt : {r.FilesCopied} fichier(s) ({r.NcaCount} .nca) dans {r.TargetPath}");
            FwVersionBox.Text = r.Version;
            MessageBox.Show(this,
                $"Firmware {r.Version} déposé sur la carte SD :\n{r.TargetPath}\n\n" +
                $"{r.NcaCount} fichiers .nca.\n\n" +
                "Sur la console : Hekate → emuMMC sous CFW → Daybreak → Install → ce dossier.\n" +
                "Shwack n'installe rien lui-même sur la console.",
                "Firmware prêt pour Daybreak", MessageBoxButton.OK,
                r.Warnings.Count == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        });
    }

    // ---- Jeux : langues des .nsp ----

    private void ShowKeys()
    {
        var found = KeySet.Find(_settings.ProdKeysPath, SelectedSd);
        KeysText.Text = found ?? "prod.keys introuvable";
        KeysText.ToolTip = found ?? "Extrais les clés de ta console avec Lockpick_RCM (sd:/switch/prod.keys), puis choisis le fichier.";
    }

    private void OnPickKeys(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Fichier prod.keys (extrait de ta console avec Lockpick_RCM)",
            Filter = "Clés (*.keys)|*.keys|Tous les fichiers (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true) return;
        _settings.ProdKeysPath = dialog.FileName;
        _settings.Save();
        ShowKeys();
        Log($"Clés : {dialog.FileName}");
    }

    private async void OnPickGames(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Jeux et mises à jour (.nsp, .nsz, .xci, .xcz)",
            Filter = "Jeux Switch (*.nsp;*.nsz;*.xci;*.xcz)|*.nsp;*.nsz;*.xci;*.xcz|Tous les fichiers (*.*)|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        await InspectGamesAsync(dialog.FileNames);
    }

    private async void OnPickGamesFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Dossier contenant des jeux (sous-dossiers compris)" };
        if (dialog.ShowDialog(this) != true) return;
        var files = ShwackService.FindGameFiles(dialog.FolderName);
        if (files.Count == 0) { Log($"Aucun fichier de jeu (.nsp, .nsz, .xci, .xcz) dans {dialog.FolderName}."); return; }
        await InspectGamesAsync(files);
    }

    private async Task InspectGamesAsync(IReadOnlyList<string> files)
    {
        await RunBusy(async () =>
        {
            var result = await _service.InspectGamesAsync(files, SelectedSd, _log);
            // On ajoute à la liste (en remplaçant un fichier déjà lu) pour pouvoir croiser jeu de base et mise à jour.
            var paths = result.Games.Select(g => g.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _games.RemoveAll(x => x.Kind == GameKind.Installed || paths.Contains(x.Path));
            _games.AddRange(result.Games);
            ShowGames(result.Games);
        });
        ShowKeys();
    }

    private async void OnInstalledGames(object sender, RoutedEventArgs e)
    {
        if (SelectedSd is not { } sd) { Log("Choisis d'abord une carte SD."); return; }
        await RunBusy(() =>
        {
            var scan = ShwackService.LoadInstalledGames(sd);
            Log($"Export de la console : {scan.Path} (écrit le {scan.WrittenAt:dd/MM/yyyy à HH:mm}).");
            if (DateTime.Now - scan.WrittenAt > TimeSpan.FromDays(7))
                Log("⚠ Cet export a plus d'une semaine : relance Shwack Export sur la console pour le mettre à jour.");
            _games = scan.Games.ToList(); // la liste de la console remplace celle des fichiers
            ShowGames(scan.Games);
            return Task.CompletedTask;
        });
    }

    private void ShowGames(IReadOnlyList<GameInfo> added)
    {
        _games = _games.OrderBy(g => g.Kind == GameKind.Installed ? 0UL : g.BaseTitleId ?? ulong.MaxValue)
            .ThenBy(g => g.Kind == GameKind.Installed ? g.Name : "", StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(g => g.Kind).ThenBy(g => g.FileName).ToList();
        GamesGrid.ItemsSource = _games.Select(g => new GameRowView(g, NspInspector.Advice(g, _games))).ToList();

        var withFrench = _games.Count(g => g.HasFrench == true);
        var errors = _games.Count(g => g.Error is not null);
        GamesSummary.Text = $"{_games.Count} titre(s) · {withFrench} avec le français" + (errors > 0 ? $" · {errors} illisible(s)" : "");
        foreach (var g in added.Where(g => g.Error is not null)) Log($"⚠ {g.Name} : {g.Error}");
        Log("Lecture des jeux terminée.");
    }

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

        ScanAppsButton.IsEnabled = !b;
        AppsGrid.IsEnabled = !b;
        UpdateAllAppsButton.IsEnabled = !b && _appStatuses.Any(x => x.State == AppState.UpdateAvailable && x.Asset is not null);

        ScanPackagesButton.IsEnabled = !b;
        PackagesGrid.IsEnabled = !b;

        PrepFwUrlButton.IsEnabled = !b;
        PrepFwFolderButton.IsEnabled = !b;
        PrepFwZipButton.IsEnabled = !b;

        PickGamesButton.IsEnabled = !b;
        PickGamesFolderButton.IsEnabled = !b;
        InstalledGamesButton.IsEnabled = !b;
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
