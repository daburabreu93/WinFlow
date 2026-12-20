using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MacBar.Services;

public class BluetoothDeviceItem
{
    public ulong Address { get; set; }
    public string Name { get; set; } = "";
    public bool IsConnected { get; set; }
    public bool IsRemembered { get; set; }
    public uint ClassOfDevice { get; set; }
    public string CategoryIcon { get; set; } = "🔵";
    public string CategoryLabel { get; set; } = "Dispositivo";
}

public class BluetoothSnapshot
{
    public bool IsAvailable { get; set; }
    public bool IsRadioOn { get; set; }
    public List<BluetoothDeviceItem> Devices { get; set; } = [];
}

public static class BluetoothService
{
    private const uint BLUETOOTH_SERVICE_DISABLE = 0x00;
    private const uint BLUETOOTH_SERVICE_ENABLE = 0x01;

    private static readonly Guid AudioSinkServiceGuid = new("0000110B-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HandsfreeServiceGuid = new("0000111E-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HeadsetServiceGuid = new("00001108-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HidServiceGuid = new("00001124-0000-1000-8000-00805F9B34FB");

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_FIND_RADIO_PARAMS
    {
        public uint dwSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
    {
        public uint dwSize;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnAuthenticated;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnUnknown;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fIssueInquiry;
        public byte cTimeoutMultiplier;
        public IntPtr hRadio;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_DEVICE_INFO
    {
        public uint dwSize;
        public ulong Address;
        public uint ulClassofDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
        public SYSTEMTIME stLastSeen;
        public SYSTEMTIME stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
        public string szName;
    }

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS pbtfrp, out IntPtr phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindRadioClose(IntPtr hFind);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothIsConnectable(IntPtr hRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS pbtsp, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextDevice(IntPtr hFind, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindDeviceClose(IntPtr hFind);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern uint BluetoothSetServiceState(
        IntPtr hRadio,
        ref BLUETOOTH_DEVICE_INFO pbtdi,
        ref Guid pGuidService,
        uint dwServiceFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public static Task<BluetoothSnapshot> ScanAsync()
    {
        return Task.Run(() =>
        {
            var snap = new BluetoothSnapshot();

            // Check Bluetooth radio presence & state
            var radioParams = new BLUETOOTH_FIND_RADIO_PARAMS
            {
                dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>()
            };

            IntPtr hRadio = IntPtr.Zero;
            IntPtr hRadioFind = IntPtr.Zero;
            try
            {
                hRadioFind = BluetoothFindFirstRadio(ref radioParams, out hRadio);
                if (hRadioFind != IntPtr.Zero && hRadio != IntPtr.Zero)
                {
                    snap.IsAvailable = true;
                    snap.IsRadioOn = BluetoothIsConnectable(hRadio);
                }
                else
                {
                    // Radio may be turned off via Windows toggle; check via WinRT if adapter exists
                    var winRtState = QueryRadioStateViaWinRt();
                    snap.IsAvailable = winRtState is not null;
                    snap.IsRadioOn = winRtState == true;
                }
            }
            catch { }
            finally
            {
                if (hRadioFind != IntPtr.Zero) BluetoothFindRadioClose(hRadioFind);
                if (hRadio != IntPtr.Zero) CloseHandle(hRadio);
            }

            // Enumerate paired & connected devices (instant, non-blocking)
            try
            {
                var search = new BLUETOOTH_DEVICE_SEARCH_PARAMS
                {
                    dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
                    fReturnAuthenticated = true,
                    fReturnRemembered = true,
                    fReturnConnected = true,
                    fReturnUnknown = false,
                    fIssueInquiry = false,
                    cTimeoutMultiplier = 1,
                    hRadio = IntPtr.Zero
                };

                var info = new BLUETOOTH_DEVICE_INFO
                {
                    dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(),
                    szName = ""
                };

                IntPtr hDevFind = BluetoothFindFirstDevice(ref search, ref info);
                if (hDevFind != IntPtr.Zero)
                {
                    try
                    {
                        var seen = new HashSet<ulong>();
                        do
                        {
                            if (seen.Add(info.Address) && !string.IsNullOrWhiteSpace(info.szName))
                            {
                                var (icon, label) = ClassifyDevice(info.ulClassofDevice, info.szName);
                                snap.Devices.Add(new BluetoothDeviceItem
                                {
                                    Address = info.Address,
                                    Name = info.szName.Trim(),
                                    IsConnected = info.fConnected,
                                    IsRemembered = info.fRemembered,
                                    ClassOfDevice = info.ulClassofDevice,
                                    CategoryIcon = icon,
                                    CategoryLabel = label
                                });
                            }
                            info.dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>();
                        }
                        while (BluetoothFindNextDevice(hDevFind, ref info));
                    }
                    finally
                    {
                        BluetoothFindDeviceClose(hDevFind);
                    }
                }
            }
            catch { }

            snap.Devices = snap.Devices
                .OrderByDescending(d => d.IsConnected)
                .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            return snap;
        });
    }

    public static Task<bool> SetDeviceConnectedAsync(BluetoothDeviceItem device, bool connect)
    {
        return Task.Run(() =>
        {
            var radioParams = new BLUETOOTH_FIND_RADIO_PARAMS
            {
                dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>()
            };

            IntPtr hRadio = IntPtr.Zero;
            IntPtr hFind = IntPtr.Zero;
            try
            {
                hFind = BluetoothFindFirstRadio(ref radioParams, out hRadio);
                if (hFind == IntPtr.Zero || hRadio == IntPtr.Zero) return false;

                var info = new BLUETOOTH_DEVICE_INFO
                {
                    dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(),
                    Address = device.Address,
                    ulClassofDevice = device.ClassOfDevice,
                    szName = device.Name
                };

                uint flag = connect ? BLUETOOTH_SERVICE_ENABLE : BLUETOOTH_SERVICE_DISABLE;
                bool anyOk = false;

                foreach (var svc in new[] { AudioSinkServiceGuid, HandsfreeServiceGuid, HeadsetServiceGuid, HidServiceGuid })
                {
                    var guid = svc;
                    uint res = BluetoothSetServiceState(hRadio, ref info, ref guid, flag);
                    if (res == 0) anyOk = true;
                }

                return anyOk;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (hFind != IntPtr.Zero) BluetoothFindRadioClose(hFind);
                if (hRadio != IntPtr.Zero) CloseHandle(hRadio);
            }
        });
    }

    public static Task<bool> SetRadioPowerAsync(bool turnOn)
    {
        return Task.Run(() =>
        {
            try
            {
                string state = turnOn ? "On" : "Off";
                string script =
                    "$ErrorActionPreference='SilentlyContinue';" +
                    "Add-Type -AssemblyName System.Runtime.WindowsRuntime;" +
                    "$asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0];" +
                    "Function Await($op, $type) { $m = $asTaskGeneric.MakeGenericMethod($type); $t = $m.Invoke($null, @($op)); $t.Wait(3000) | Out-Null; $t.Result };" +
                    "[Windows.Devices.Radios.Radio,Windows.System.Devices,ContentType=WindowsRuntime] | Out-Null;" +
                    "[Windows.Devices.Radios.RadioState,Windows.System.Devices,ContentType=WindowsRuntime] | Out-Null;" +
                    "$radios = Await ([Windows.Devices.Radios.Radio]::GetRadiosAsync()) ([System.Collections.Generic.IReadOnlyList[Windows.Devices.Radios.Radio]]);" +
                    "$bt = $radios | Where-Object { $_.Kind -eq 'Bluetooth' } | Select-Object -First 1;" +
                    $"if ($bt) {{ Await ($bt.SetStateAsync([Windows.Devices.Radios.RadioState]::{state})) ([Windows.Devices.Radios.RadioAccessStatus]) | Out-Null; Write-Output 'OK' }}";

                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -WindowStyle Hidden -Command \"{script}\"",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                if (proc is null) return false;
                string outTxt = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(4000);
                return outTxt.Contains("OK", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        });
    }

    private static bool? QueryRadioStateViaWinRt()
    {
        try
        {
            string script =
                "$ErrorActionPreference='SilentlyContinue';" +
                "Add-Type -AssemblyName System.Runtime.WindowsRuntime;" +
                "$asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0];" +
                "Function Await($op, $type) { $m = $asTaskGeneric.MakeGenericMethod($type); $t = $m.Invoke($null, @($op)); $t.Wait(2500) | Out-Null; $t.Result };" +
                "[Windows.Devices.Radios.Radio,Windows.System.Devices,ContentType=WindowsRuntime] | Out-Null;" +
                "$radios = Await ([Windows.Devices.Radios.Radio]::GetRadiosAsync()) ([System.Collections.Generic.IReadOnlyList[Windows.Devices.Radios.Radio]]);" +
                "$bt = $radios | Where-Object { $_.Kind -eq 'Bluetooth' } | Select-Object -First 1;" +
                "if ($bt) { Write-Output $bt.State }";

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -WindowStyle Hidden -Command \"{script}\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null) return null;
            string outTxt = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(3000);
            if (outTxt.Equals("On", StringComparison.OrdinalIgnoreCase)) return true;
            if (outTxt.Equals("Off", StringComparison.OrdinalIgnoreCase)) return false;
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static (string Icon, string Label) ClassifyDevice(uint cod, string name)
    {
        uint major = (cod >> 8) & 0x1F;
        if (major == 4 || name.Contains("AirPods", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Buds", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Head", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("JBL", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Sony", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Speaker", StringComparison.OrdinalIgnoreCase))
            return ("🎧", "Audio");

        if (major == 5)
        {
            uint minor = (cod >> 2) & 0x3F;
            if ((minor & 0x20) != 0) return ("🖱️", "Mouse");
            if ((minor & 0x10) != 0) return ("⌨️", "Teclado");
            return ("🎮", "Periférico");
        }

        if (major == 2) return ("📱", "Teléfono");
        if (major == 1) return ("💻", "Equipo");
        return ("🔵", "Bluetooth");
    }
}
