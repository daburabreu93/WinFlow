using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Windows.Threading;
using MacBar.Native;

namespace MacBar.Services;

public class SystemStatusSnapshot
{
    public string FormattedDateTime { get; set; } = "";
    public string ShortTime { get; set; } = "";
    public string ShortDate { get; set; } = "";
    public bool HasBattery { get; set; }
    public int BatteryPercent { get; set; } = 100;
    public bool IsCharging { get; set; }
    public int VolumePercent { get; set; } = 50;
    public bool IsMuted { get; set; }
    public bool IsNetworkConnected { get; set; }
    public bool IsWifi { get; set; }
    public string NetworkName { get; set; } = "Sin conexión";
    public string InputLangCode { get; set; } = "ESP";
    public string InputLangSubCode { get; set; } = "";
    public string InputLangTooltip { get; set; } = "Idioma de teclado (Win + Espacio)";
}

public class SystemInfoService : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly CultureInfo _esCulture = new("es-ES");
    private int _tickCounter = 0;

    public SystemStatusSnapshot Current { get; private set; } = new();

    public event Action<SystemStatusSnapshot>? StatusUpdated;

    public SystemInfoService(Dispatcher dispatcher)
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += (_, _) => Poll(forceAll: false);
        Poll(forceAll: true);
        _timer.Start();
    }

    public void Poll(bool forceAll = true)
    {
        var now = DateTime.Now;
        var snap = new SystemStatusSnapshot
        {
            FormattedDateTime = FormatMacDateTime(now),
            ShortTime = now.ToString("h:mm tt", CultureInfo.InvariantCulture)
                .Replace("AM", "a. m.")
                .Replace("PM", "p. m."),
            ShortDate = now.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            HasBattery = Current.HasBattery,
            BatteryPercent = Current.BatteryPercent,
            IsCharging = Current.IsCharging,
            VolumePercent = Current.VolumePercent,
            IsMuted = Current.IsMuted,
            IsNetworkConnected = Current.IsNetworkConnected,
            IsWifi = Current.IsWifi,
            NetworkName = Current.NetworkName,
            InputLangCode = Current.InputLangCode,
            InputLangSubCode = Current.InputLangSubCode,
            InputLangTooltip = Current.InputLangTooltip
        };

        // Active keyboard layout (ultra-fast Win32 GetKeyboardLayout, refreshes live every 1s!)
        var activeLang = InputLanguageService.GetActiveLayoutInfo();
        if (activeLang is not null)
        {
            snap.InputLangCode = activeLang.ShortCode;
            snap.InputLangSubCode = activeLang.SubCode;
            snap.InputLangTooltip = string.IsNullOrEmpty(activeLang.LayoutName)
                ? $"Idioma: {activeLang.LanguageName} (clic para cambiar · Win + Espacio)"
                : $"Idioma: {activeLang.LanguageName} · {activeLang.LayoutName} (clic para cambiar · rueda para alternar)";
        }

        // Battery & Audio every 3 seconds (or immediately when user adjusts volume)
        if (forceAll || _tickCounter % 3 == 0)
        {
            if (Win32.GetSystemPowerStatus(out var power))
            {
                snap.HasBattery = (power.BatteryFlag & 128) == 0 && power.BatteryLifePercent <= 100;
                snap.BatteryPercent = power.BatteryLifePercent <= 100 ? power.BatteryLifePercent : 100;
                snap.IsCharging = power.ACLineStatus == 1 || (power.BatteryFlag & 8) != 0;
            }

            var (vol, muted) = CoreAudio.GetVolumeState();
            snap.VolumePercent = vol;
            snap.IsMuted = muted;
        }

        // Network every 6 seconds
        if (forceAll || _tickCounter % 6 == 0)
        {
            var (connected, isWifi, netName) = QueryNetwork();
            snap.IsNetworkConnected = connected;
            snap.IsWifi = isWifi;
            snap.NetworkName = netName;
        }

        _tickCounter++;
        Current = snap;
        StatusUpdated?.Invoke(snap);
    }

    private string FormatMacDateTime(DateTime now)
    {
        // macOS style: "vie 18 dic  8:25 p. m."
        string day = _esCulture.DateTimeFormat.GetAbbreviatedDayName(now.DayOfWeek).TrimEnd('.');
        string month = _esCulture.DateTimeFormat.GetAbbreviatedMonthName(now.Month).TrimEnd('.');
        string time = now.ToString("h:mm tt", CultureInfo.InvariantCulture)
            .Replace("AM", "a. m.")
            .Replace("PM", "p. m.");
        return $"{day} {now.Day} {month}  {time}";
    }

    private static (bool Connected, bool IsWifi, string Name) QueryNetwork()
    {
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .ToList();

            var wifi = interfaces.FirstOrDefault(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
            if (wifi is not null)
                return (true, true, wifi.Name);

            var eth = interfaces.FirstOrDefault(n => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet);
            if (eth is not null)
                return (true, false, eth.Name);

            if (interfaces.Count > 0)
                return (true, false, interfaces[0].Name);
        }
        catch { }

        return (false, false, "Sin conexión");
    }

    public static void SetBrightnessAsync(int percent)
    {
        int clamped = Math.Clamp(percent, 5, 100);
        Task.Run(() =>
        {
            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -WindowStyle Hidden -Command \"(Get-WmiObject -Namespace root/WMI -Class WmiMonitorBrightnessMethods).WmiSetBrightness(1,{clamped})\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                proc?.WaitForExit(1500);
            }
            catch { }
        });
    }

    public void Dispose()
    {
        _timer.Stop();
    }
}
