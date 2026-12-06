using Shwack.Core.Rcm;

namespace Shwack.Core.Tests;

public class RcmTests
{
    [Theory]
    [InlineData(@"USB\VID_0955&PID_7321\6&C1A2E2F&0&3", true)]
    [InlineData(@"USB\VID_0955&PID_7321", true)]
    [InlineData(@"USB\VID_057E&PID_2000\abc", false)]   // une vraie Switch allumée, pas en RCM
    [InlineData(@"BTHENUM\DEV_A05A5F3B348F", false)]    // la manette Bluetooth
    [InlineData(null, false)]
    public void Apx_hardware_id_is_recognised(string? id, bool expected) =>
        Assert.Equal(expected, RcmDetector.MatchesApx(id));

    [Fact]
    public void Locate_prefers_the_bundled_copy()
    {
        // La copie intégrée (tools\injector à côté de l'exe) doit l'emporter sur toute installation système,
        // pour que l'application reste autonome.
        var bundled = PayloadInjector.BundledInjectorPath;
        Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
        var created = !File.Exists(bundled);
        if (created) File.WriteAllText(bundled, "faux exe pour le test");
        try
        {
            Assert.Equal(bundled, PayloadInjector.Locate([@"C:\un\dossier\quelconque"]));
        }
        finally
        {
            if (created) File.Delete(bundled);
        }
    }

    [Fact]
    public async Task Injector_fails_cleanly_when_executable_missing()
    {
        var injector = new PayloadInjector(Path.Combine(Path.GetTempPath(), "pas_la.exe"));
        var result = await injector.InjectAsync(Path.Combine(Path.GetTempPath(), "x.bin"));
        Assert.False(result.Success);
        Assert.Contains("introuvable", result.Message);
    }

    // Sortie réelle d'une injection RÉUSSIE (TegraRcmSmash 1.2.1-3). Le code de sortie était non nul,
    // d'où l'ancien faux « échec » : le succès se lit sur la ligne « Smashed the stack with… ».
    private const string SuccessOutput = """
        TegraRcmSmash (32bit) 1.2.1-3 by rajkosto
        Opened USB device path \\?\usb#vid_0955&pid_7321#...
        RCM Device with id 40010514... initialized successfully!
        Uploading payload (mezzo size: 92, user size: 110208, total size: 176424, total padded size: 180224)...
        Switched to high buffer
        Smashing the stack!
        Smashed the stack with a 0x7000 byte SETUP request!
        """;

    [Fact]
    public void Success_is_read_from_the_smash_confirmation_not_the_exit_code() =>
        Assert.True(PayloadInjector.IsInjectionSuccess(SuccessOutput));

    [Theory]
    [InlineData("")]
    [InlineData("Smashing the stack!")]                       // commencé mais pas confirmé
    [InlineData("Error: could not open USB device")]          // console absente / pilote manquant
    public void Non_confirmed_output_is_a_failure(string output) =>
        Assert.False(PayloadInjector.IsInjectionSuccess(output));

    [Fact]
    public void Wide_text_output_is_cleaned_of_null_bytes()
    {
        // TegraRcmSmash écrit "S\0m\0a\0s\0h…" ; sans nettoyage, la détection de succès échoue (le vrai bug).
        var wide = string.Join("\0", "Smashed the stack with a 0x7000 byte SETUP request!".ToCharArray()) + "\r";
        var cleaned = PayloadInjector.CleanOutputLine(wide);
        Assert.Equal("Smashed the stack with a 0x7000 byte SETUP request!", cleaned);
        Assert.True(PayloadInjector.IsInjectionSuccess(cleaned));
    }
}
