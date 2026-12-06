using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Shwack.Core.Rcm;

public enum RcmState
{
    /// <summary>Aucune console en RCM branchée.</summary>
    Absent,
    /// <summary>Console en RCM détectée, avec le pilote libusbK : prête à être injectée.</summary>
    Ready,
    /// <summary>Console en RCM détectée, mais sans le bon pilote (Windows affiche une erreur).</summary>
    DriverMissing,
}

public sealed record RcmStatus(RcmState State, string? InstanceId, string? Detail);

/// <summary>
/// Repère la console en mode RCM sur le bus USB via l'API de gestion de configuration de Windows (cfgmgr32),
/// qui ne renvoie que les périphériques réellement présents (contrairement au registre, qui garde les anciens).
/// La puce Tegra en RCM se présente avec le Vendor ID 0x0955 (NVIDIA) et le Product ID 0x7321 (APX / Tegra X1).
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class RcmDetector
{
    public const string VendorId = "0955";
    public const string ProductId = "7321";
    private const string HardwareFilter = "VID_0955&PID_7321";

    public static RcmStatus Detect()
    {
        try
        {
            var instanceId = PresentDeviceIds().FirstOrDefault(MatchesApx);
            if (instanceId is null)
                return new RcmStatus(RcmState.Absent, null, "Aucune console en mode RCM détectée.");

            // Le "Service" du périphérique est "libusbK" quand le pilote que TegraRcmSmash utilise est installé.
            var service = GetService(instanceId);
            var hasDriver = service?.Contains("libusb", StringComparison.OrdinalIgnoreCase) == true;

            return hasDriver
                ? new RcmStatus(RcmState.Ready, instanceId, "Console en RCM prête à être injectée.")
                : new RcmStatus(RcmState.DriverMissing, instanceId,
                    "Console en RCM détectée, mais le pilote libusbK n'est pas installé. " +
                    "Lance une fois l'installateur du pilote fourni avec l'application (droits administrateur).");
        }
        catch (DllNotFoundException)
        {
            return new RcmStatus(RcmState.Absent, null, "API de détection USB indisponible sur ce système.");
        }
    }

    internal static bool MatchesApx(string? hardwareId) =>
        hardwareId?.Contains(HardwareFilter, StringComparison.OrdinalIgnoreCase) == true;

    // ---- cfgmgr32 ----

    private const int CR_SUCCESS = 0;
    private const int CR_BUFFER_SMALL = 0x1A;
    private const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
    private const uint CM_LOCATE_DEVNODE_NORMAL = 0;
    private const uint CM_DRP_SERVICE = 0x05;

    private static IEnumerable<string> PresentDeviceIds()
    {
        if (CM_Get_Device_ID_List_Size(out var len, null, CM_GETIDLIST_FILTER_PRESENT) != CR_SUCCESS || len == 0)
            yield break;

        var buffer = new char[len];
        if (CM_Get_Device_ID_List(null, buffer, len, CM_GETIDLIST_FILTER_PRESENT) != CR_SUCCESS)
            yield break;

        // Liste multi-chaînes : des chaînes terminées par \0, le tout clos par un \0 supplémentaire.
        var start = 0;
        for (var i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != '\0') continue;
            if (i > start) yield return new string(buffer, start, i - start);
            start = i + 1;
        }
    }

    private static string? GetService(string instanceId)
    {
        if (CM_Locate_DevNode(out var devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
            return null;

        uint size = 0;
        var cr = CM_Get_DevNode_Registry_Property(devInst, CM_DRP_SERVICE, out _, null, ref size, 0);
        if (cr is not (CR_SUCCESS or CR_BUFFER_SMALL) || size == 0) return null;

        var buffer = new byte[size];
        if (CM_Get_DevNode_Registry_Property(devInst, CM_DRP_SERVICE, out _, buffer, ref size, 0) != CR_SUCCESS)
            return null;

        return System.Text.Encoding.Unicode.GetString(buffer).TrimEnd('\0');
    }

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_List_SizeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Get_Device_ID_List_Size(out uint pulLen, string? pszFilter, uint ulFlags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_ListW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Get_Device_ID_List(string? pszFilter, [Out] char[] buffer, uint bufferLen, uint ulFlags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Locate_DevNodeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Locate_DevNode(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_Registry_PropertyW")]
    private static partial int CM_Get_DevNode_Registry_Property(
        uint dnDevInst, uint ulProperty, out uint pulRegDataType,
        [Out] byte[]? buffer, ref uint pulLength, uint ulFlags);
}
