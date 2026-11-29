using System.Runtime.InteropServices;
using BatteryTray.Core;
using Microsoft.Win32;

namespace BatteryTray.Interop;

/// <summary>
/// Switches the Windows default audio playback endpoint between the ATK Mercury
/// 2.4 GHz USB dongle and the internal speakers using CoreAudio COM.
/// </summary>
internal static class AudioOutputSwitcher
{
    private const string RenderRegPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render";
    private const string EndpointPrefix = "{0.0.0.00000000}.";
    private static readonly object Sync = new();

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private sealed class MMDeviceEnumeratorComObject { }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, out IntPtr ppInterface);

        [PreserveSig]
        int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

        [PreserveSig]
        int GetState(out int pdwState);
    }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private sealed class PolicyConfigClientComObject { }

    [Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bVisible);
    }

    public static void EnsureLaptopSpeakerIfOnDongle(string reason)
    {
        lock (Sync)
        {
            try
            {
                var (dongleId, laptopId) = DiscoverEndpoints();
                if (dongleId is null || laptopId is null) return;

                string? current = GetDefaultMultimediaEndpointId();
                if (!string.Equals(current, dongleId, StringComparison.OrdinalIgnoreCase)) return;

                if (SetDefaultEndpointAllRoles(laptopId))
                    Log.Write($"AudioSwitch: {reason} -> Speakers ({laptopId})");
            }
            catch (Exception ex)
            {
                Log.Error("AudioSwitch.ToSpeakers", ex);
            }
        }
    }

    public static void SwitchToDongleIfAvailable(string reason)
    {
        lock (Sync)
        {
            try
            {
                var (dongleId, _) = DiscoverEndpoints();
                if (dongleId is null) return;

                string? current = GetDefaultMultimediaEndpointId();
                if (string.Equals(current, dongleId, StringComparison.OrdinalIgnoreCase)) return;

                if (SetDefaultEndpointAllRoles(dongleId))
                    Log.Write($"AudioSwitch: {reason} -> ATK Mercury ({dongleId})");
            }
            catch (Exception ex)
            {
                Log.Error("AudioSwitch.ToDongle", ex);
            }
        }
    }

    private static string? GetDefaultMultimediaEndpointId()
    {
        var enumerator = (IMMDeviceEnumerator)(object)new MMDeviceEnumeratorComObject();
        try
        {
            int hr = enumerator.GetDefaultAudioEndpoint(0, 1, out var device);
            if (hr != 0 || device is null) return null;
            try
            {
                return device.GetId(out string id) == 0 ? id : null;
            }
            finally
            {
                Marshal.ReleaseComObject(device);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    private static bool SetDefaultEndpointAllRoles(string endpointId)
    {
        var policy = (IPolicyConfig)(object)new PolicyConfigClientComObject();
        try
        {
            for (int role = 0; role <= 2; role++)
            {
                int hr = policy.SetDefaultEndpoint(endpointId, role);
                if (hr != 0)
                {
                    Log.Write($"AudioSwitch: SetDefaultEndpoint({endpointId}, role={role}) returned 0x{hr:X8}");
                    return false;
                }
            }
            return true;
        }
        finally
        {
            Marshal.ReleaseComObject(policy);
        }
    }

    private static (string? DongleId, string? LaptopId) DiscoverEndpoints()
    {
        string? dongleId = null;
        string? preferredLaptopId = null;
        string? fallbackLaptopId = null;

        using var renderKey = Registry.LocalMachine.OpenSubKey(RenderRegPath, writable: false);
        if (renderKey is null) return (null, null);

        foreach (string subName in renderKey.GetSubKeyNames())
        {
            using var devKey = renderKey.OpenSubKey(subName, writable: false);
            if (devKey?.GetValue("DeviceState") is not int state || state != 1) continue;

            using var propsKey = devKey.OpenSubKey("Properties", writable: false);
            if (propsKey is null) continue;

            bool hasVidPid = false, hasMercury = false, hasUsb = false;
            bool isExternalOrBt = false, isPreferredInternal = false;

            foreach (string valueName in propsKey.GetValueNames())
            {
                if (propsKey.GetValue(valueName) is not string s || s.Length == 0) continue;

                if (s.Contains("VID_373B&PID_107C", StringComparison.OrdinalIgnoreCase)) hasVidPid = true;
                if (s.Contains("ATK Mercury", StringComparison.OrdinalIgnoreCase)) hasMercury = true;
                if (s.Contains("USB", StringComparison.OrdinalIgnoreCase)) hasUsb = true;

                if (s.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase)
                    || s.Contains("BTHLE", StringComparison.OrdinalIgnoreCase)
                    || s.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase)
                    || s.Contains(@"USB\", StringComparison.OrdinalIgnoreCase))
                    isExternalOrBt = true;

                if (s.Contains(@"INTELAUDIO\", StringComparison.OrdinalIgnoreCase)
                    || s.Contains(@"HDAUDIO\", StringComparison.OrdinalIgnoreCase)
                    || s.Contains("Realtek", StringComparison.OrdinalIgnoreCase)
                    || s.Contains(",-3010", StringComparison.OrdinalIgnoreCase))
                    isPreferredInternal = true;
            }

            string endpointId = EndpointPrefix + subName;
            if (hasVidPid || (hasMercury && hasUsb))
            {
                dongleId ??= endpointId;
                continue;
            }

            if (isExternalOrBt) continue;

            if (isPreferredInternal)
                preferredLaptopId ??= endpointId;
            else
                fallbackLaptopId ??= endpointId;
        }

        return (dongleId, preferredLaptopId ?? fallbackLaptopId);
    }
}
