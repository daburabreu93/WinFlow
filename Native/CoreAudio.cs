using System.Runtime.InteropServices;

namespace MacBar.Native;

public class AudioOutputDeviceInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsDefault { get; set; }
}

/// <summary>
/// Pure COM interop for Windows Core Audio master volume AND default playback device switching
/// with strict COM object cleanup (zero leaks, zero NuGet dependencies).
/// </summary>
public static class CoreAudio
{
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid CLSID_PolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");

    private const int eRender = 0;
    private const int eConsole = 0;
    private const int eMultimedia = 1;
    private const int eCommunications = 2;
    private const uint DEVICE_STATE_ACTIVE = 0x00000001;
    private const uint STGM_READ = 0x00000000;
    private const uint CLSCTX_ALL = 23;

    private static PROPERTYKEY PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr p;
        public IntPtr p2;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint pcDevices);
        [PreserveSig]
        int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig]
        int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint cProps);
        [PreserveSig]
        int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig]
        int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr pNotify);
        int UnregisterControlChangeNotify(IntPtr pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat(string pszDeviceName, int bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat(string pszDeviceName);
        [PreserveSig] int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string pszDeviceName, int bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode(string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode(string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string pszDeviceName, ref PROPERTYKEY key, IntPtr pv);
        [PreserveSig] int SetPropertyValue(string pszDeviceName, ref PROPERTYKEY key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int bVisible);
    }

    private static T WithEndpointVolume<T>(Func<IAudioEndpointVolume, T> action, T fallback)
    {
        object? enumeratorObj = null;
        IMMDevice? device = null;
        object? volObj = null;
        try
        {
            var type = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (type is null) return fallback;
            enumeratorObj = Activator.CreateInstance(type);
            if (enumeratorObj is not IMMDeviceEnumerator enumerator) return fallback;

            int hr = enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out device);
            if (hr != 0 || device is null) return fallback;

            var iid = IID_IAudioEndpointVolume;
            hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out volObj);
            if (hr != 0 || volObj is not IAudioEndpointVolume ep) return fallback;

            return action(ep);
        }
        catch
        {
            return fallback;
        }
        finally
        {
            ReleaseCom(volObj);
            ReleaseCom(device);
            ReleaseCom(enumeratorObj);
        }
    }

    public static (int VolumePercent, bool IsMuted) GetVolumeState()
    {
        return WithEndpointVolume(ep =>
        {
            ep.GetMasterVolumeLevelScalar(out float scalar);
            ep.GetMute(out bool muted);
            return ((int)Math.Round(Math.Clamp(scalar, 0f, 1f) * 100f), muted);
        }, (50, false));
    }

    public static void SetVolumePercent(int percent)
    {
        WithEndpointVolume(ep =>
        {
            float scalar = Math.Clamp(percent, 0, 100) / 100f;
            var ctx = Guid.Empty;
            ep.SetMasterVolumeLevelScalar(scalar, ref ctx);
            if (percent > 0)
                ep.SetMute(false, ref ctx);
            return true;
        }, false);
    }

    public static bool ToggleMute()
    {
        return WithEndpointVolume(ep =>
        {
            ep.GetMute(out bool muted);
            var ctx = Guid.Empty;
            ep.SetMute(!muted, ref ctx);
            return !muted;
        }, false);
    }

    public static List<AudioOutputDeviceInfo> GetOutputDevices()
    {
        var result = new List<AudioOutputDeviceInfo>();
        object? enumeratorObj = null;
        IMMDevice? defaultDev = null;
        IMMDeviceCollection? collection = null;

        try
        {
            var type = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (type is null) return result;
            enumeratorObj = Activator.CreateInstance(type);
            if (enumeratorObj is not IMMDeviceEnumerator enumerator) return result;

            string defaultId = "";
            if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out defaultDev) == 0 && defaultDev is not null)
            {
                defaultDev.GetId(out defaultId);
            }

            if (enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out collection) != 0 || collection is null)
                return result;

            collection.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? dev = null;
                IPropertyStore? store = null;
                try
                {
                    if (collection.Item(i, out dev) != 0 || dev is null) continue;
                    if (dev.GetId(out string id) != 0 || string.IsNullOrEmpty(id)) continue;

                    string name = "Dispositivo de audio";
                    if (dev.OpenPropertyStore(STGM_READ, out store) == 0 && store is not null)
                    {
                        var key = PKEY_Device_FriendlyName;
                        if (store.GetValue(ref key, out var pv) == 0)
                        {
                            try
                            {
                                if (pv.vt == 31 && pv.p != IntPtr.Zero) // VT_LPWSTR
                                    name = Marshal.PtrToStringUni(pv.p) ?? name;
                            }
                            finally
                            {
                                PropVariantClear(ref pv);
                            }
                        }
                    }

                    result.Add(new AudioOutputDeviceInfo
                    {
                        Id = id,
                        Name = name,
                        IsDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)
                    });
                }
                finally
                {
                    ReleaseCom(store);
                    ReleaseCom(dev);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(defaultDev);
            ReleaseCom(enumeratorObj);
        }

        return result
            .OrderByDescending(d => d.IsDefault)
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static bool SetDefaultOutputDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        object? policyObj = null;
        try
        {
            var type = Type.GetTypeFromCLSID(CLSID_PolicyConfigClient);
            if (type is null) return false;
            policyObj = Activator.CreateInstance(type);
            if (policyObj is not IPolicyConfig policy) return false;

            int hr1 = policy.SetDefaultEndpoint(deviceId, eConsole);
            policy.SetDefaultEndpoint(deviceId, eMultimedia);
            policy.SetDefaultEndpoint(deviceId, eCommunications);
            return hr1 == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseCom(policyObj);
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }
}
