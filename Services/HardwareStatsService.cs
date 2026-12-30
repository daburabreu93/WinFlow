using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MacBar.Services;

public sealed class HardwareStatsSnapshot
{
    public int CpuPercent { get; init; }
    public int RamPercent { get; init; }
    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; }
    public int GpuPercent { get; init; }
    public bool HasGpuData { get; init; }
    public double NetDownBytesPerSec { get; init; }
    public double NetUpBytesPerSec { get; init; }
    public string CpuName { get; init; } = "";
    public string GpuName { get; init; } = "";
    public int LogicalCores { get; init; }
    public double[] CpuHistory { get; init; } = [];
    public double[] RamHistory { get; init; } = [];
    public double[] GpuHistory { get; init; } = [];
}

/// <summary>
/// Ultra-lightweight (~0% CPU, 0 NuGet) hardware telemetry monitor using pure Win32 APIs:
/// GetSystemTimes (CPU), GlobalMemoryStatusEx (RAM), pdh.dll GPU Engine 3D (GPU),
/// and NetworkInterface IPv4 byte counters (Network throughput).
/// </summary>
public sealed class HardwareStatsService : IDisposable
{
    private const int HistoryCapacity = 30;
    private const uint PDH_FMT_DOUBLE = 0x00000200;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr szName;
        public uint CStatus;
        public double doubleValue;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhOpenQuery(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);

    private readonly AppConfigService _configService;
    private readonly DispatcherTimer _timer;
    private readonly Queue<double> _cpuHistory = new(HistoryCapacity);
    private readonly Queue<double> _ramHistory = new(HistoryCapacity);
    private readonly Queue<double> _gpuHistory = new(HistoryCapacity);
    private readonly string _cpuName;
    private readonly string _gpuName;
    private readonly int _logicalCores = Environment.ProcessorCount;

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasPrevCpu;

    private long _prevNetDown;
    private long _prevNetUp;
    private DateTime _prevNetTime;
    private bool _hasPrevNet;

    private IntPtr _pdhQuery;
    private IntPtr _pdhGpuCounter;
    private bool _pdhInitialized;
    private bool _pdhHasFirstSample;
    private bool _isPolling;
    private bool _disposed;

    public bool ForceActive { get; set; }
    public HardwareStatsSnapshot Current { get; private set; } = new();
    public event Action<HardwareStatsSnapshot>? StatsUpdated;

    public HardwareStatsService(AppConfigService configService, Dispatcher dispatcher)
    {
        _configService = configService;
        _cpuName = ReadCpuNameFromRegistry();
        _gpuName = ReadGpuNameFromRegistry();

        // Prime initial CPU & Network baselines
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            _prevIdle = idle.ToUInt64();
            _prevKernel = kernel.ToUInt64();
            _prevUser = user.ToUInt64();
            _hasPrevCpu = true;
        }
        ReadNetworkTotals(out _prevNetDown, out _prevNetUp);
        _prevNetTime = DateTime.UtcNow;
        _hasPrevNet = true;

        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _timer.Tick += (_, _) => _ = PollAsync();
        _timer.Start();

        _ = PollAsync();
    }

    public async Task PollAsync()
    {
        if (_disposed || _isPolling) return;
        if (!ForceActive && !_configService.Config.ShowBottomStatsWidget) return;

        _isPolling = true;
        try
        {
            var snap = await Task.Run(CollectSnapshot);
            if (_disposed) return;
            Current = snap;
            StatsUpdated?.Invoke(snap);
        }
        catch { }
        finally
        {
            _isPolling = false;
        }
    }

    private HardwareStatsSnapshot CollectSnapshot()
    {
        int cpuPct = ReadCpuPercent();
        var (ramPct, ramUsedGb, ramTotalGb) = ReadMemory();
        var (gpuPct, hasGpu) = ReadGpuPercent();
        var (downBps, upBps) = ReadNetworkThroughput();

        PushHistory(_cpuHistory, cpuPct);
        PushHistory(_ramHistory, ramPct);
        PushHistory(_gpuHistory, gpuPct);

        return new HardwareStatsSnapshot
        {
            CpuPercent = cpuPct,
            RamPercent = ramPct,
            RamUsedGb = ramUsedGb,
            RamTotalGb = ramTotalGb,
            GpuPercent = gpuPct,
            HasGpuData = hasGpu,
            NetDownBytesPerSec = downBps,
            NetUpBytesPerSec = upBps,
            CpuName = _cpuName,
            GpuName = _gpuName,
            LogicalCores = _logicalCores,
            CpuHistory = _cpuHistory.ToArray(),
            RamHistory = _ramHistory.ToArray(),
            GpuHistory = _gpuHistory.ToArray()
        };
    }

    private static void PushHistory(Queue<double> q, double val)
    {
        if (q.Count >= HistoryCapacity) q.Dequeue();
        q.Enqueue(Math.Clamp(val, 0, 100));
    }

    private int ReadCpuPercent()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            return Current.CpuPercent;

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        if (!_hasPrevCpu)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasPrevCpu = true;
            return 0;
        }

        ulong idleDelta = idle >= _prevIdle ? idle - _prevIdle : 0;
        ulong kernelDelta = kernel >= _prevKernel ? kernel - _prevKernel : 0;
        ulong userDelta = user >= _prevUser ? user - _prevUser : 0;

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        // Note: kernel time includes idle time in Win32 GetSystemTimes!
        ulong total = kernelDelta + userDelta;
        if (total == 0) return Current.CpuPercent;

        double busy = (double)(total > idleDelta ? total - idleDelta : 0) / total * 100.0;
        return (int)Math.Clamp(Math.Round(busy), 0, 100);
    }

    private static (int Percent, double UsedGb, double TotalGb) ReadMemory()
    {
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref ms) || ms.ullTotalPhys == 0)
            return (0, 0, 0);

        double totalGb = ms.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
        double availGb = ms.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
        double usedGb = Math.Max(0, totalGb - availGb);
        int pct = (int)Math.Clamp(ms.dwMemoryLoad, 0, 100);
        return (pct, usedGb, totalGb);
    }

    private (int Percent, bool HasData) ReadGpuPercent()
    {
        try
        {
            if (!_pdhInitialized)
            {
                _pdhInitialized = true;
                if (PdhOpenQuery(null, IntPtr.Zero, out _pdhQuery) == 0 && _pdhQuery != IntPtr.Zero)
                {
                    if (PdhAddEnglishCounterW(_pdhQuery, @"\GPU Engine(*engtype_3D)\Utilization Percentage", IntPtr.Zero, out _pdhGpuCounter) != 0)
                    {
                        PdhCloseQuery(_pdhQuery);
                        _pdhQuery = IntPtr.Zero;
                        _pdhGpuCounter = IntPtr.Zero;
                    }
                }
            }

            if (_pdhQuery == IntPtr.Zero || _pdhGpuCounter == IntPtr.Zero)
                return (0, false);

            if (PdhCollectQueryData(_pdhQuery) != 0)
                return (Current.GpuPercent, _pdhHasFirstSample);

            if (!_pdhHasFirstSample)
            {
                _pdhHasFirstSample = true;
                return (0, true);
            }

            uint bufSz = 0;
            uint count = 0;
            PdhGetFormattedCounterArrayW(_pdhGpuCounter, PDH_FMT_DOUBLE, ref bufSz, ref count, IntPtr.Zero);
            if (bufSz == 0 || count == 0)
                return (0, true);

            IntPtr buf = Marshal.AllocHGlobal((int)bufSz);
            try
            {
                if (PdhGetFormattedCounterArrayW(_pdhGpuCounter, PDH_FMT_DOUBLE, ref bufSz, ref count, buf) != 0)
                    return (Current.GpuPercent, true);

                int itemSz = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                double total = 0;
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(IntPtr.Add(buf, i * itemSz));
                    if (item.CStatus == 0 && !double.IsNaN(item.doubleValue) && item.doubleValue > 0)
                        total += item.doubleValue;
                }
                return ((int)Math.Clamp(Math.Round(total), 0, 100), true);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch
        {
            return (0, false);
        }
    }

    private (double DownBps, double UpBps) ReadNetworkThroughput()
    {
        try
        {
            ReadNetworkTotals(out long down, out long up);
            var now = DateTime.UtcNow;
            double secs = (now - _prevNetTime).TotalSeconds;
            if (!_hasPrevNet || secs < 0.2)
            {
                _prevNetDown = down;
                _prevNetUp = up;
                _prevNetTime = now;
                _hasPrevNet = true;
                return (0, 0);
            }

            double downBps = down >= _prevNetDown ? (down - _prevNetDown) / secs : 0;
            double upBps = up >= _prevNetUp ? (up - _prevNetUp) / secs : 0;

            _prevNetDown = down;
            _prevNetUp = up;
            _prevNetTime = now;
            return (downBps, upBps);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static void ReadNetworkTotals(out long bytesRecv, out long bytesSent)
    {
        bytesRecv = 0;
        bytesSent = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var stats = nic.GetIPv4Statistics();
                bytesRecv += stats.BytesReceived;
                bytesSent += stats.BytesSent;
            }
        }
        catch { }
    }

    public static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1024 * 1024)
            return $"{bytesPerSec / (1024 * 1024):0.0} MB/s";
        if (bytesPerSec >= 1024)
            return $"{bytesPerSec / 1024:0} KB/s";
        return $"{bytesPerSec:0} B/s";
    }

    private static string ReadCpuNameFromRegistry()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (k?.GetValue("ProcessorNameString") is string name && !string.IsNullOrWhiteSpace(name))
                return string.Join(" ", name.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
        catch { }
        return "Procesador";
    }

    private static string ReadGpuNameFromRegistry()
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (root is null) return "GPU";

            string? fallback = null;
            foreach (string sub in root.GetSubKeyNames())
            {
                if (sub.Length != 4) continue;
                try
                {
                    using var k = root.OpenSubKey(sub);
                    if (k?.GetValue("DriverDesc") is string desc && !string.IsNullOrWhiteSpace(desc))
                    {
                        if (desc.Contains("Basic", StringComparison.OrdinalIgnoreCase)) continue;
                        // Prefer dedicated NVIDIA / AMD GPU name if present
                        if (desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("RTX", StringComparison.OrdinalIgnoreCase))
                            return desc.Trim();
                        fallback ??= desc.Trim();
                    }
                }
                catch { }
            }
            if (!string.IsNullOrEmpty(fallback)) return fallback;
        }
        catch { }
        return "GPU";
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        if (_pdhQuery != IntPtr.Zero)
        {
            try { PdhCloseQuery(_pdhQuery); } catch { }
            _pdhQuery = IntPtr.Zero;
            _pdhGpuCounter = IntPtr.Zero;
        }
    }
}
