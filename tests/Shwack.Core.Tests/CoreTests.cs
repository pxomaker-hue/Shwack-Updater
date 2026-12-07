using System.IO.Compression;
using System.Text;
using Shwack.Core.Apps;
using Shwack.Core.Deploy;
using Shwack.Core.Firmware;
using Shwack.Core.Packages;
using Shwack.Core.Releases;
using Shwack.Core.Sd;
using Shwack.Core.Versions;

namespace Shwack.Core.Tests;

public class VersionReaderTests
{
    internal static byte[] FakeHekate(string digits)
    {
        var data = new byte[0x200];
        "ICTC"u8.CopyTo(data.AsSpan(0x118));
        Encoding.ASCII.GetBytes(digits).CopyTo(data, 0x11C);
        return data;
    }

    internal static byte[] FakePackage3(uint hos, uint ams)
    {
        var data = new byte[0x100];
        "PK31"u8.CopyTo(data);
        "FSS0"u8.CopyTo(data.AsSpan(0x20));
        BitConverter.GetBytes(hos).CopyTo(data, 0x34);
        BitConverter.GetBytes(ams).CopyTo(data, 0x38);
        BitConverter.GetBytes(0xDE9B0200u).CopyTo(data, 0x3C);
        return data;
    }

    [Theory]
    [InlineData("6551", "6.5.5")] // le 4e caractère n'est pas la version
    [InlineData("6310", "6.3.1")]
    [InlineData("6220", "6.2.2")]
    public void Hekate_version_is_read_from_ICTC_header(string raw, string expected) =>
        Assert.Equal(Version.Parse(expected), HekateVersionReader.Read(FakeHekate(raw)));

    [Fact]
    public void Hekate_reader_rejects_other_files()
    {
        Assert.Null(HekateVersionReader.Read(new byte[0x200]));
        Assert.Null(HekateVersionReader.Read(new byte[10]));
        Assert.Null(HekateVersionReader.Read(FakeHekate("6x5")));
    }

    [Fact]
    public void Package3_header_gives_atmosphere_version_and_max_firmware()
    {
        // Valeurs réelles lues dans le package3 d'Atmosphère 1.9.5.
        var info = AtmosphereVersionReader.Read(FakePackage3(0x14050000, 0x01090500));
        Assert.NotNull(info);
        Assert.Equal(new Version(1, 9, 5), info.Version);
        Assert.Equal(new Version(20, 5, 0), info.MaxSupportedFirmware);
        Assert.Equal("de9b0200", info.GitRevision);
    }

    [Fact]
    public void Package3_reader_rejects_wrong_magic() =>
        Assert.Null(AtmosphereVersionReader.Read(new byte[0x100]));

    [Theory]
    [InlineData("20.1", "20.1.0")]
    [InlineData("20", null)]
    [InlineData("20.5.0", "20.5.0")]
    public void Firmware_setting_is_normalized(string input, string? expected)
    {
        var s = new Settings { EmuMmcFirmware = input };
        Assert.Equal(expected is null ? null : Version.Parse(expected), s.ParsedFirmware);
    }

    /// <summary>Fabrique un .nro minimal mais valide : en-tête NRO0 + section ASET + NACP.</summary>
    internal static byte[] FakeNro(string name, string version, string publisher = "Homebrew")
    {
        const int nroSize = 0x100;     // taille du « code » : l'ASET commence juste après
        const int asetHeader = 0x38;
        const int nacpNeeded = 0x3070; // il faut couvrir jusqu'à la version à 0x3060 (+0x10)
        const int nacpRel = asetHeader; // NACP placé immédiatement après l'en-tête ASET

        var data = new byte[nroSize + asetHeader + nacpNeeded];

        "NRO0"u8.CopyTo(data.AsSpan(0x10));
        BitConverter.GetBytes((uint)nroSize).CopyTo(data, 0x18);

        var aset = data.AsSpan(nroSize);
        "ASET"u8.CopyTo(aset);
        BitConverter.GetBytes((ulong)nacpRel).CopyTo(aset[0x18..]);
        BitConverter.GetBytes((ulong)nacpNeeded).CopyTo(aset[0x20..]);

        var nacp = nroSize + nacpRel;
        Encoding.UTF8.GetBytes(name).CopyTo(data, nacp + 0x000);
        Encoding.UTF8.GetBytes(publisher).CopyTo(data, nacp + 0x200);
        Encoding.UTF8.GetBytes(version).CopyTo(data, nacp + 0x3060);
        return data;
    }

    [Theory]
    [InlineData("Tinfoil", "16.10", "Blawar")]
    [InlineData("DBI", "658", "rameen")]
    [InlineData("hb-appstore", "2.4.0", "fortheusers")]
    public void Nro_metadata_is_read_from_nacp(string name, string version, string publisher)
    {
        var info = NroVersionReader.Read(FakeNro(name, version, publisher));
        Assert.NotNull(info);
        Assert.Equal(name, info.Name);
        Assert.Equal(version, info.DisplayVersion);
        Assert.Equal(publisher, info.Publisher);
    }

    [Fact]
    public void Nro_reader_rejects_non_nro()
    {
        Assert.Null(NroVersionReader.Read(new byte[10]));
        Assert.Null(NroVersionReader.Read(new byte[0x4000])); // pas de magic NRO0
    }

    [Fact]
    public void Nro_reader_rejects_nro_without_aset_section()
    {
        // En-tête NRO0 valide mais la taille pointe au-delà du fichier : pas d'ASET lisible.
        var data = new byte[0x80];
        "NRO0"u8.CopyTo(data.AsSpan(0x10));
        BitConverter.GetBytes(0x1000u).CopyTo(data, 0x18);
        Assert.Null(NroVersionReader.Read(data));
    }

    [Fact]
    public void Nro_reader_reads_from_file()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shwack-{Guid.NewGuid():N}.nro");
        try
        {
            File.WriteAllBytes(path, FakeNro("NX-Shell", "4.09", "joel16"));
            var info = NroVersionReader.ReadFile(path);
            Assert.NotNull(info);
            Assert.Equal("NX-Shell", info.Name);
            Assert.Equal("4.09", info.DisplayVersion);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class AppTests
{
    [Theory]
    [InlineData("2.4.0", "2.4.0", 0)]
    [InlineData("2.4.0", "v2.4.1", -1)]   // préfixe "v" ignoré
    [InlineData("4.09", "4.9", 0)]        // zéro non significatif
    [InlineData("v1.4", "1.3.0", 1)]
    [InlineData("16.10", "16.9", 1)]      // comparaison numérique, pas lexicographique
    [InlineData("3.9", "3.9.0", 0)]       // composant manquant = 0
    public void App_versions_compare_numerically(string installed, string latest, int expected) =>
        Assert.Equal(expected, AppVersions.Compare(installed, latest));

    [Theory]
    [InlineData(null, "1.0.0")]
    [InlineData("1.0.0", "inconnu")]
    [InlineData("nightly", "1.0.0")]
    public void App_versions_return_null_when_incomparable(string? installed, string? latest) =>
        Assert.Null(AppVersions.Compare(installed, latest));

    private static readonly AppCatalogEntry SampleEntry =
        new("nx-shell", "NX-Shell", "joel16", "NX-Shell", @"^NX-Shell\.nro$", "switch/NX-Shell/NX-Shell.nro");

    private static readonly ReleaseAsset NroAsset = new("NX-Shell.nro", 1, "u", null);

    private static RawRelease Release(string tag, params string[] assetNames) =>
        new(tag, DateTimeOffset.UtcNow, "https://example/release", "",
            assetNames.Select(n => new ReleaseAsset(n, 1, "https://example/" + n, null)).ToList());

    private static AppStatus Installed(string? installed, RawRelease? release, ReleaseAsset? asset, bool dup = false) =>
        AppUpdater.ClassifyInstalled(SampleEntry, "NX-Shell", "/sd/switch/NX-Shell/NX-Shell.nro",
            "switch/NX-Shell/NX-Shell.nro", installed, release, asset, dup);

    [Fact]
    public void Classify_flags_update_when_installed_is_older() =>
        Assert.Equal(AppState.UpdateAvailable, Installed("4.08", Release("4.09", "NX-Shell.nro"), NroAsset).State);

    [Fact]
    public void Classify_reports_up_to_date_when_versions_match() =>
        Assert.Equal(AppState.UpToDate, Installed("4.09", Release("4.09", "NX-Shell.nro"), NroAsset).State);

    [Fact]
    public void Classify_is_unknown_when_installed_version_is_unparseable() =>
        Assert.Equal(AppState.Unknown, Installed("build-xyz", Release("4.09", "NX-Shell.nro"), NroAsset).State);

    [Fact]
    public void Classify_is_unknown_when_nacp_is_unreadable() =>
        Assert.Equal(AppState.Unknown, Installed(null, Release("4.09", "NX-Shell.nro"), NroAsset).State);

    [Fact]
    public void Classify_errors_when_no_asset_matches() =>
        Assert.Equal(AppState.Error, Installed("4.08", Release("4.09", "autre-chose.zip"), asset: null).State);

    [Fact]
    public void Classify_keeps_the_duplicate_flag()
    {
        var s = Installed("4.08", Release("4.09", "NX-Shell.nro"), NroAsset, dup: true);
        Assert.True(s.Duplicate);
    }

    [Fact]
    public void Classify_date_versioned_app_is_unknown_even_with_numeric_tag()
    {
        var jksv = SampleEntry with { Id = "jksv", Name = "JKSV", DateVersioned = true };
        var s = AppUpdater.ClassifyInstalled(jksv, "JKSV", "/sd/JKSV.nro", "switch/JKSV.nro", "11",
            Release("12/02/2025", "NX-Shell.nro"), NroAsset, dup: false);
        Assert.Equal(AppState.Unknown, s.State);
    }

    [Fact]
    public void Classify_not_installed_when_absent_from_card() =>
        Assert.Equal(AppState.NotInstalled,
            AppUpdater.ClassifyNotInstalled(SampleEntry, Release("4.09", "NX-Shell.nro"), NroAsset).State);

    [Fact]
    public void Pick_asset_matches_catalog_pattern()
    {
        var asset = AppUpdater.PickAsset(SampleEntry, Release("4.09", "NX-Shell.zip", "NX-Shell.nro", "source.tar.gz"));
        Assert.NotNull(asset);
        Assert.Equal("NX-Shell.nro", asset.Name);
    }

    [Fact]
    public void Discovery_finds_every_nro_and_reads_its_nacp()
    {
        var root = Directory.CreateTempSubdirectory("shwack-disc-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "switch", "NX-Shell"));
            Directory.CreateDirectory(Path.Combine(root, "switch", "JKSV"));
            File.WriteAllBytes(Path.Combine(root, "switch", "NX-Shell", "NX-Shell.nro"),
                VersionReaderTests.FakeNro("NX-Shell", "4.09"));
            File.WriteAllBytes(Path.Combine(root, "switch", "JKSV.nro"),
                VersionReaderTests.FakeNro("JKSV", "09.13.2025"));

            var found = AppUpdater.DiscoverNros(root);
            Assert.Equal(2, found.Count);
            Assert.Contains(found, d => d.Nacp?.Name == "NX-Shell" && d.RelativePath.Contains('/'));
            Assert.All(found, d => Assert.DoesNotContain('\\', d.RelativePath)); // chemins normalisés en '/'
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Default_catalog_entries_are_well_formed()
    {
        var apps = AppCatalog.Default().Apps;
        Assert.True(apps.Count >= 15);
        Assert.Equal(apps.Count, apps.Select(e => e.Id).Distinct().Count()); // ids uniques
        foreach (var e in apps)
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Id));
            Assert.EndsWith(".nro", e.InstallPath);
            Assert.Equal(e.NroFileName, Path.GetFileName(e.InstallPath));
            Assert.Equal(e.Owner, e.ToRepo().Owner);
        }
    }

    [Fact]
    public void Migration_removes_retired_sources_and_keeps_user_entries()
    {
        var mine = new AppCatalogEntry("mon-appli", "Mon appli", "moi", "mon-depot", @"^x\.nro$", "switch/x.nro");
        var retired = new AppCatalogEntry("sigpatches-updater", "Sigpatches Updater", "HamletDuFromage",
            "sigpatches-updater", @"^sigpatches-updater\.zip$", "switch/sigpatches-updater/sigpatches-updater.nro");
        var old = new AppCatalog { Version = 3, Apps = [mine, retired] };

        var migrated = AppCatalog.Migrate(old, save: false);

        Assert.DoesNotContain(migrated.Apps, a => a.Id == "sigpatches-updater");
        Assert.Contains(migrated.Apps, a => a.Id == "mon-appli");       // entrée perso conservée
        Assert.Contains(migrated.Apps, a => a.Id == "aio-switch-updater"); // défauts ajoutés
        Assert.Contains(migrated.Apps, a => a.Id == "nx-locale-switcher"); // ajouté en version 7
        Assert.Contains(migrated.Apps, a => a.Id == "shwack-export");      // ajouté en version 8
        Assert.True(migrated.Version > 3);
        Assert.DoesNotContain(AppCatalog.Default().Apps, a => AppCatalog.RetiredIds.Contains(a.Id));
    }

    [Fact]
    public void Migration_replaces_russian_dbi_by_the_french_build()
    {
        var oldDbi = new AppCatalogEntry("dbi", "DBI", "rashevskyv", "dbi", @"^DBI\.nro$", "switch/DBI.nro");
        var migrated = AppCatalog.Migrate(new AppCatalog { Version = 8, Apps = [oldDbi] }, save: false);

        var dbi = Assert.Single(migrated.Apps, a => a.Id == "dbi");
        Assert.Equal("DBIPatcher", dbi.Repo);
        Assert.Equal("DBI.nro", dbi.NroFileName); // toujours relié au DBI.nro déjà présent sur la carte
        Assert.Matches(dbi.CompanionAssetPattern!, "translation_fr.bin");
        Assert.DoesNotMatch(dbi.CompanionAssetPattern!, "translation_frca.bin");
        Assert.Equal("translation.bin", dbi.CompanionFileName);

        // Un catalogue déjà en v9 garde la personnalisation de l'utilisateur.
        var custom = oldDbi with { CompanionAssetPattern = "^translation_en\\.bin$" };
        var kept = AppCatalog.Migrate(new AppCatalog { Version = 9, Apps = [custom] }, save: false);
        Assert.Equal("dbi", Assert.Single(kept.Apps).Repo);
    }

    [Theory]
    [InlineData("switch/DBI/DBI.nro", "switch/DBI/translation.bin")]
    [InlineData("switch/DBI.nro", "switch/translation.bin")]
    [InlineData("switch\\DBI\\DBI.nro", "switch/DBI/translation.bin")]
    public void Companion_file_goes_next_to_the_nro(string nro, string expected) =>
        Assert.Equal(expected, AppUpdater.CompanionTarget(nro, "translation.bin"));

    private static (string Root, string Sd, string Backups) UninstallFixture()
    {
        var root = Directory.CreateTempSubdirectory("shwack-uninstall-").FullName;
        var sd = Path.Combine(root, "sd");
        Directory.CreateDirectory(Path.Combine(sd, "switch"));
        return (root, sd, Path.Combine(root, "backups"));
    }

    private static void Put(string sd, string rel, string content = "nro")
    {
        var p = Path.Combine(sd, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
    }

    [Fact]
    public void Uninstall_backs_up_then_deletes_and_removes_the_emptied_folder()
    {
        var (root, sd, backups) = UninstallFixture();
        try
        {
            Put(sd, "switch/NX-Shell/NX-Shell.nro", "contenu original");

            var r = AppUpdater.Uninstall(sd, "NX-Shell", "switch/NX-Shell/NX-Shell.nro", backups);

            Assert.False(File.Exists(Path.Combine(sd, "switch/NX-Shell/NX-Shell.nro")));
            Assert.False(Directory.Exists(Path.Combine(sd, "switch/NX-Shell")));
            Assert.Equal("switch/NX-Shell", r.RemovedFolder);
            Assert.True(Directory.Exists(Path.Combine(sd, "switch"))); // switch/ lui-même jamais supprimé

            // La sauvegarde contient le fichier, avec son contenu : la suppression est récupérable.
            using var zip = ZipFile.OpenRead(r.BackupPath);
            using var reader = new StreamReader(zip.GetEntry("switch/NX-Shell/NX-Shell.nro")!.Open());
            Assert.Equal("contenu original", reader.ReadToEnd());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Uninstall_keeps_app_data_and_the_switch_folder()
    {
        var (root, sd, backups) = UninstallFixture();
        try
        {
            Put(sd, "switch/JKSV/JKSV.nro");
            Put(sd, "switch/JKSV/config.json", "{}"); // données de l'appli : ne pas toucher
            Put(sd, "switch/hbmenu-like.nro");        // .nro posé directement dans switch/

            var a = AppUpdater.Uninstall(sd, "JKSV", "switch/JKSV/JKSV.nro", backups);
            var b = AppUpdater.Uninstall(sd, "Loose", "switch/hbmenu-like.nro", backups);

            Assert.True(File.Exists(Path.Combine(sd, "switch/JKSV/config.json")));
            Assert.Null(a.RemovedFolder); // dossier non vide : conservé
            Assert.Null(b.RemovedFolder); // switch/ vide mais jamais retiré
            Assert.True(Directory.Exists(Path.Combine(sd, "switch")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("atmosphere/package3")]          // hors de switch/
    [InlineData("switch/../bootloader/x.nro")]   // tente de sortir de switch/
    [InlineData("switch/NX-Shell/config.json")]  // pas un .nro
    public void Uninstall_refuses_anything_but_a_nro_under_switch(string rel)
    {
        var (root, sd, backups) = UninstallFixture();
        try
        {
            Put(sd, "atmosphere/package3");
            Put(sd, "bootloader/x.nro");
            Put(sd, "switch/NX-Shell/config.json");

            Assert.ThrowsAny<Exception>(() => AppUpdater.Uninstall(sd, "x", rel, backups));
            Assert.True(File.Exists(Path.Combine(sd, "atmosphere/package3")));
            Assert.True(File.Exists(Path.Combine(sd, "bootloader/x.nro")));
            Assert.True(File.Exists(Path.Combine(sd, "switch/NX-Shell/config.json")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}

public sealed class DeployerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("shwack-test-").FullName;
    private string Sd => Path.Combine(_root, "sd");
    private string Backups => Path.Combine(_root, "backups");

    public DeployerTests()
    {
        Write("bootloader/hekate_ipl.ini", "[config]\nautoboot=0");
        Write("bootloader/update.bin", "ancien");
        Write("bootloader/sys/nyx.bin", "ancien nyx");
        Write("atmosphere/reboot_payload.bin", "ancien reboot");
        Write("atmosphere/config/system_settings.ini", "mes reglages");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string rel, string content)
    {
        var p = Path.Combine(Sd, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
    }

    private string Read(string rel) => File.ReadAllText(Path.Combine(Sd, rel));

    private string MakeHekateZip()
    {
        var path = Path.Combine(_root, "hekate.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, byte[] data) { using var s = zip.CreateEntry(name).Open(); s.Write(data); }
        Add("hekate_ctcaer_6.5.5.bin", VersionReaderTests.FakeHekate("6551"));
        Add("bootloader/update.bin", VersionReaderTests.FakeHekate("6551"));
        Add("bootloader/sys/nyx.bin", "nouveau nyx"u8.ToArray());
        Add("bootloader/hekate_ipl.ini", "[config]\nautoboot=1"u8.ToArray()); // ne doit jamais écraser celui de l'utilisateur
        zip.CreateEntry("bootloader/ini/");
        return path;
    }

    [Fact]
    public void Hekate_update_replaces_files_keeps_ini_and_aligns_everything()
    {
        var payloadDir = Path.Combine(_root, "payloads");
        var result = Updates.ApplyHekate(MakeHekateZip(), Sd, Backups, payloadDir);

        Assert.True(result.Deploy.Success);
        Assert.Equal("nouveau nyx", Read("bootloader/sys/nyx.bin"));
        Assert.Equal("[config]\nautoboot=0", Read("bootloader/hekate_ipl.ini"));
        Assert.Contains("bootloader/hekate_ipl.ini", result.Deploy.SkippedProtected);

        // Les trois Hekate (carte SD, redémarrage, payload injecté) ont la même version.
        var v = new Version(6, 5, 5);
        Assert.Equal(v, HekateVersionReader.ReadFile(Path.Combine(Sd, "bootloader/update.bin")));
        Assert.Equal(v, HekateVersionReader.ReadFile(Path.Combine(Sd, "atmosphere/reboot_payload.bin")));
        Assert.Equal(v, HekateVersionReader.ReadFile(result.ExportedPayload!));
        Assert.False(File.Exists(Path.Combine(Sd, "hekate_ctcaer_6.5.5.bin"))); // pas de payload laissé à la racine
    }

    [Fact]
    public void Backup_contains_old_files_and_settings()
    {
        var result = Updates.ApplyHekate(MakeHekateZip(), Sd, Backups, null);

        using var zip = ZipFile.OpenRead(result.Deploy.BackupPath!);
        var names = zip.Entries.Select(e => e.FullName).ToHashSet();
        Assert.Contains("bootloader/sys/nyx.bin", names);
        Assert.Contains("bootloader/update.bin", names);
        Assert.Contains("atmosphere/reboot_payload.bin", names);
        Assert.Contains("bootloader/hekate_ipl.ini", names);
        Assert.Contains("atmosphere/config/system_settings.ini", names);

        using var old = new StreamReader(zip.GetEntry("bootloader/sys/nyx.bin")!.Open());
        Assert.Equal("ancien nyx", old.ReadToEnd());
    }

    [Fact]
    public void Integrity_check_detects_mixed_versions()
    {
        var zip = MakeHekateZip();
        Assert.Equal(2, Updates.CheckBootloaderIntegrity(zip, Sd).Count); // update.bin + nyx.bin anciens

        Updates.ApplyHekate(zip, Sd, Backups, null);
        Assert.Empty(Updates.CheckBootloaderIntegrity(zip, Sd));
    }

    [Fact]
    public void Paths_escaping_the_sd_card_are_refused() =>
        Assert.Throws<InvalidDataException>(() => Deployer.ResolveInside(Sd, "../evil.bin"));

    [Theory]
    [InlineData("bootloader/hekate_ipl.ini", true)]
    [InlineData("bootloader/ini/mes_entrees.ini", true)]
    [InlineData("atmosphere/config/override_config.ini", true)]
    [InlineData("atmosphere/config_templates/override_config.ini", false)]
    [InlineData("bootloader/sys/nyx.bin", false)]
    public void Protected_paths(string path, bool expected) =>
        Assert.Equal(expected, Deployer.IsProtected(path));
}

public sealed class PackageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("shwack-pkg-").FullName;
    private string Sd => Path.Combine(_root, "sd");
    private string Backups => Path.Combine(_root, "backups");

    public PackageTests() => Directory.CreateDirectory(Sd);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Put(string rel, string content)
    {
        var p = Path.Combine(Sd, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
    }

    private static readonly PackageEntry Entry = new("demo", "Démo", "moi", "demo", @"^demo\.zip$",
        "atmosphere/contents/0100000000000ABC/exefs.nsp", "Module de test",
        VersionFile: "switch/.overlays/demo.ovl", TitleId: "0100000000000ABC");

    private static RawRelease Release(string tag) =>
        new(tag, DateTimeOffset.UnixEpoch, "https://exemple.test", "",
            [new ReleaseAsset("demo.zip", 1, "https://exemple.test/demo.zip", null)]);

    [Theory]
    [InlineData("atmosphere/contents/0100000000000ABC/exefs.nsp", "atmosphere/contents/0100000000000ABC/exefs.nsp")]
    [InlineData("atmosphere/exefs_patches/hid/abc.ips", "atmosphere/exefs_patches/hid/abc.ips")]
    [InlineData("switch/.overlays/demo.ovl", "switch/.overlays/demo.ovl")]
    [InlineData("config/demo/config.ini", "config/demo/config.ini")]  // absent de la carte : posé
    [InlineData("README.md", null)]                                    // fichier parasite
    [InlineData("bootloader/hekate_ipl.ini", null)]                   // jamais Hekate
    [InlineData("atmosphere/config/system_settings.ini", null)]       // jamais les réglages d'Atmosphère
    [InlineData("switch/../bootloader/payload.bin", null)]            // le chemin résolu est vérifié
    public void MapEntry_only_allows_module_folders(string entry, string? expected) =>
        Assert.Equal(expected, PackageManager.MapEntry(Sd, entry));

    [Fact]
    public void MapEntry_keeps_existing_user_settings_and_refuses_escapes()
    {
        Put("config/demo/config.ini", "mes réglages");
        Assert.Null(PackageManager.MapEntry(Sd, "config/demo/config.ini"));
        Assert.Throws<InvalidDataException>(() => PackageManager.MapEntry(Sd, "../evil.bin"));
    }

    [Fact]
    public void Deploy_writes_module_files_backs_up_and_preserves_settings()
    {
        Put("switch/.overlays/demo.ovl", "ancien overlay");
        Put("config/demo/config.ini", "mes réglages");
        var zipPath = Path.Combine(_root, "demo.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            void Add(string name, string data) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(data); }
            Add("atmosphere/contents/0100000000000ABC/exefs.nsp", "module");
            Add("atmosphere/contents/0100000000000ABC/flags/boot2.flag", "");
            Add("switch/.overlays/demo.ovl", "nouvel overlay");
            Add("config/demo/config.ini", "réglages par défaut");
            Add("README.md", "doc");
        }

        var r = PackageManager.Deploy(Sd, zipPath, Backups, "demo");

        Assert.True(r.Success);
        Assert.Equal("module", File.ReadAllText(Path.Combine(Sd, "atmosphere/contents/0100000000000ABC/exefs.nsp")));
        Assert.Equal("nouvel overlay", File.ReadAllText(Path.Combine(Sd, "switch/.overlays/demo.ovl")));
        Assert.Equal("mes réglages", File.ReadAllText(Path.Combine(Sd, "config/demo/config.ini")));
        Assert.False(File.Exists(Path.Combine(Sd, "README.md")));

        using var backup = ZipFile.OpenRead(r.BackupPath!);
        Assert.Contains(backup.Entries, e => e.FullName == "switch/.overlays/demo.ovl");
    }

    [Fact]
    public void Installed_version_comes_from_the_overlay_nacp_then_the_manifest()
    {
        var empty = PackageManager.ReadManifest(Sd);
        Assert.Null(PackageManager.InstalledVersion(Sd, Entry, empty));

        PackageManager.WriteManifest(Sd, "demo", "v1.0.0");
        Assert.Equal("v1.0.0", PackageManager.InstalledVersion(Sd, Entry, PackageManager.ReadManifest(Sd)));

        var ovl = Path.Combine(Sd, "switch/.overlays/demo.ovl");
        Directory.CreateDirectory(Path.GetDirectoryName(ovl)!);
        File.WriteAllBytes(ovl, VersionReaderTests.FakeNro("Démo", "1.2.0"));
        Assert.Equal("1.2.0", PackageManager.InstalledVersion(Sd, Entry, PackageManager.ReadManifest(Sd)));
    }

    [Fact]
    public void Classify_covers_each_state()
    {
        var rel = Release("v1.2.0");
        var asset = rel.Assets[0];
        Assert.Equal(PackageState.NotInstalled, PackageManager.Classify(Entry, false, null, rel, asset).State);
        Assert.Equal(PackageState.Unknown, PackageManager.Classify(Entry, true, null, rel, asset).State);
        Assert.Equal(PackageState.UpdateAvailable, PackageManager.Classify(Entry, true, "1.1.0", rel, asset).State);
        Assert.Equal(PackageState.UpToDate, PackageManager.Classify(Entry, true, "1.2.0", rel, asset).State);
        Assert.Equal(PackageState.Error, PackageManager.Classify(Entry, true, "1.2.0", null, null).State);
        Assert.Equal(PackageState.Error, PackageManager.Classify(Entry, true, "1.2.0", rel, null).State);
    }

    [Fact]
    public void Default_catalog_is_well_formed()
    {
        var all = PackageCatalog.Default;
        Assert.Equal(all.Count, all.Select(e => e.Id).Distinct().Count());
        foreach (var e in all)
        {
            Assert.Equal(e.MarkerPath, PackageManager.MapEntry(Sd, e.MarkerPath)); // le témoin est bien dans un dossier autorisé
            Assert.False(string.IsNullOrWhiteSpace(e.Description));
        }
        Assert.DoesNotContain(all, e => e.Id.Contains("ldn", StringComparison.OrdinalIgnoreCase)); // incompatible AMS 1.12
    }
}

public class SysPatchTests
{
    // Journal réel relevé sur la carte après la mise à jour en 23.0.1, avec sys-patch 1.5.6 trop ancien.
    internal const string BrokenLog = """
        [fs]
        noacidsigchk1=Skipped
        noacidsigchk2=Skipped
        noncasigchk_old=Skipped
        noncasigchk_new=Unpatched
        nocntchk=Skipped
        nocntchk2=Patched (sys-patch)
        [ldr]
        noacidsigchk=Patched (sys-patch)
        [es]
        es1=Skipped
        es2=Skipped
        es3=Unpatched
        [nifm]
        ctest=Skipped
        ctest2=Patched (sys-patch)
        [nim]
        nim=Unpatched
        [ssl]
        disablecaverification1=Disabled
        [stats]
        version=1.5.6-2ca9ba8
        fw_version=23.0.1
        ams_version=1.12.2
        is_emummc=1
        """;

    private static string Healthy => BrokenLog
        .Replace("noncasigchk_new=Unpatched", "noncasigchk_new=Patched (sys-patch)")
        .Replace("es3=Unpatched", "es3=Patched (sys-patch)")
        .Replace("version=1.5.6-2ca9ba8", "version=1.6.3.0-abcdef0");

    private static SysPatchInfo Info(string? log, bool boot2 = true) =>
        new(true, boot2, log is null ? null : SysPatchLog.Parse(log), new DateTime(2026, 12, 6, 18, 52, 0));

    [Fact]
    public void Log_is_parsed_and_only_fs_es_ldr_count_as_critical()
    {
        var log = SysPatchLog.Parse(BrokenLog);
        Assert.Equal("1.5.6-2ca9ba8", log.Version);
        Assert.Equal("23.0.1", log.FirmwareVersion);
        Assert.True(log.IsEmuMmc);
        // nim=Unpatched n'empêche pas les jeux de démarrer : pas critique.
        Assert.Equal(["fs.noncasigchk_new", "es.es3"], log.CriticalUnpatched);
    }

    [Fact]
    public void Unpatched_critical_patches_are_an_error_suggesting_the_update()
    {
        var row = ShwackService.SysPatchRow(Info(BrokenLog), "v1.6.3.0", new Version(23, 0, 1));
        Assert.Equal(Level.Error, row.Level);
        Assert.Equal("1.5.6", row.OnSd);
        Assert.Contains("fs.noncasigchk_new", row.Detail);
        Assert.Contains("v1.6.3.0", row.Detail);
    }

    [Fact]
    public void Healthy_and_up_to_date_is_ok()
    {
        var row = ShwackService.SysPatchRow(Info(Healthy), "v1.6.3.0", new Version(23, 0, 1));
        Assert.Equal(Level.Ok, row.Level);
        Assert.Equal("1.6.3.0", row.OnSd);
    }

    [Fact]
    public void Newer_release_is_a_warning() =>
        Assert.Equal(Level.Warning, ShwackService.SysPatchRow(Info(Healthy), "v1.7.0", null).Level);

    [Fact]
    public void Log_older_than_current_firmware_is_flagged()
    {
        var row = ShwackService.SysPatchRow(Info(Healthy), "v1.6.3.0", new Version(23, 5, 0));
        Assert.Contains("antérieur", row.Detail);
    }

    [Fact]
    public void Outdated_firmware_setting_is_blamed_not_the_log()
    {
        // Cas réel : réglages restés en 20.5.0 alors que la console a démarré en 23.0.1.
        var row = ShwackService.SysPatchRow(Info(Healthy), "v1.6.3.0", new Version(20, 5, 0));
        Assert.Contains("réglages (20.5.0) est dépassé", row.Detail);
        Assert.DoesNotContain("antérieur", row.Detail);
    }

    [Fact]
    public void Missing_module_log_or_flag_are_reported()
    {
        Assert.Equal(Level.Info, ShwackService.SysPatchRow(new SysPatchInfo(false, false, null, null), null, null).Level);
        Assert.Equal(Level.Warning, ShwackService.SysPatchRow(Info(null), null, null).Level);
        var noFlag = ShwackService.SysPatchRow(Info(Healthy, boot2: false), "v1.6.3.0", null);
        Assert.Equal(Level.Warning, noFlag.Level);
        Assert.Contains("boot2.flag", noFlag.Detail);
    }

    [Fact]
    public void Inspect_reads_module_flag_and_log_from_the_card()
    {
        var sd = Directory.CreateTempSubdirectory("shwack-syspatch-").FullName;
        try
        {
            var module = Path.Combine(sd, "atmosphere", "contents", SysPatch.TitleId);
            Directory.CreateDirectory(Path.Combine(module, "flags"));
            File.WriteAllBytes(Path.Combine(module, "exefs.nsp"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(module, "flags", "boot2.flag"), []);
            Directory.CreateDirectory(Path.Combine(sd, "config", "sys-patch"));
            File.WriteAllText(Path.Combine(sd, "config", "sys-patch", "log.ini"), BrokenLog.Replace("\n", "\r\n"));

            var info = SysPatch.Inspect(sd);
            Assert.True(info.Installed);
            Assert.True(info.Boot2Flag);
            Assert.Equal(["fs.noncasigchk_new", "es.es3"], info.Log!.CriticalUnpatched); // fins de ligne CRLF tolérées
        }
        finally { Directory.Delete(sd, recursive: true); }
    }
}

public sealed class FirmwareTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("shwack-fw-test-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Dir(string rel)
    {
        var p = Path.Combine(_root, rel);
        Directory.CreateDirectory(p);
        return p;
    }

    private static void FakeNca(string dir, string name) =>
        File.WriteAllBytes(Path.Combine(dir, name), new byte[16]);

    [Theory]
    [InlineData("Firmware 20.1.1.zip", "20.1.1")]
    [InlineData("https://exemple.test/HOS-19.0.0-fichiers.zip", "19.0.0")]
    [InlineData("nightly.zip", null)]            // aucun X.Y.Z
    [InlineData("firmware_v20.zip", null)]       // pas trois composants
    public void DetectVersion_reads_three_part_version_from_name(string source, string? expected) =>
        Assert.Equal(expected, FirmwarePrep.DetectVersion(source));

    [Fact]
    public void FindFirmwareDir_picks_the_folder_holding_the_most_nca()
    {
        var sub = Dir(Path.Combine("archive", "Firmware 20.1.1"));
        FakeNca(sub, "a.nca");
        FakeNca(sub, "b.nca");
        FakeNca(Dir("archive"), "lonely.nca"); // un .nca isolé à côté ne doit pas gagner

        var found = FirmwarePrep.FindFirmwareDir(Path.Combine(_root, "archive"));
        Assert.Equal(Path.GetFullPath(sub), Path.GetFullPath(found!));
    }

    [Fact]
    public void FindFirmwareDir_returns_null_without_nca() =>
        Assert.Null(FirmwarePrep.FindFirmwareDir(Dir("vide")));

    [Fact]
    public async Task PrepareAsync_copies_nca_from_a_local_folder_to_firmware_version()
    {
        var src = Dir("src/Firmware 20.1.1");
        for (var i = 0; i < 3; i++) FakeNca(src, $"{i:x2}.nca");
        File.WriteAllText(Path.Combine(src, "readme.txt"), "info"); // fichier annexe copié aussi
        var sd = Dir("sd");

        var prep = new FirmwarePrep(new HttpClient());
        var r = await prep.PrepareAsync(src, sourceIsUrl: false, sd, versionLabel: null);

        Assert.Equal("20.1.1", r.Version); // déduite du nom du dossier
        Assert.Equal(3, r.NcaCount);
        Assert.Equal(4, r.FilesCopied);
        var target = Path.Combine(sd, "firmware", "20.1.1");
        Assert.Equal(r.TargetPath, target);
        Assert.True(File.Exists(Path.Combine(target, "00.nca")));
        Assert.Single(r.Warnings); // moins de 20 .nca → avertissement
    }

    [Fact]
    public async Task PrepareAsync_uses_explicit_version_label_and_sanitizes_it()
    {
        var src = Dir("src2");
        FakeNca(src, "x.nca");
        var sd = Dir("sd2");

        var prep = new FirmwarePrep(new HttpClient());
        var r = await prep.PrepareAsync(src, sourceIsUrl: false, sd, versionLabel: "20.1.1");

        Assert.Equal("20.1.1", r.Version);
        Assert.True(Directory.Exists(Path.Combine(sd, "firmware", "20.1.1")));
    }

    [Fact]
    public async Task PrepareAsync_rejects_a_folder_without_nca()
    {
        var src = Dir("notfw");
        File.WriteAllText(Path.Combine(src, "random.bin"), "x");
        var sd = Dir("sd3");

        var prep = new FirmwarePrep(new HttpClient());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            prep.PrepareAsync(src, sourceIsUrl: false, sd, versionLabel: null));
    }
}
