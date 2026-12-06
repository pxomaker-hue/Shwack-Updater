using System.IO.Compression;
using System.Text;
using Shwack.Core.Deploy;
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
