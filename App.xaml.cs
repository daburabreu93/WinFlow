using System.Drawing;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MacBar.Services;
using MacBar.Views;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace MacBar;

public partial class App : System.Windows.Application
{
    static App()
    {
        // Prevent WPF from loading Intel/NVIDIA DirectX 9 GPU drivers + 80MB+ shader compiler (igc64.dll)
        // for a lightweight 2D desktop bar — keeps RAM ultra-low (~25 MB)!
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
    }

    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "WinFlow.log");
    private static void Log(string msg)
    {
        try { File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}"); } catch { }
    }

    private Mutex? _singleInstanceMutex;
    private AppConfigService? _configService;
    private ThemeService? _themeService;
    private TaskbarService? _taskbarService;
    private WindowTrackerService? _windowTracker;
    private SystemInfoService? _systemInfo;
    private HardwareStatsService? _hardwareStats;
    private SpotlightIndexService? _spotlightIndex;
    private TaskbarPinSyncService? _pinSyncService;

    private readonly List<TopBarWindow> _topBars = [];
    private readonly List<DockWindow> _docks = [];
    private string _lastDisplayLayoutSignature = "";

    private ControlCenterWindow? _controlCenter;
    private SpotlightWindow? _spotlight;
    private AppLauncherWindow? _appLauncher;
    private SettingsWindow? _settings;
    private Forms.NotifyIcon? _trayIcon;
    private DispatcherTimer? _memoryTrimTimer;
    private DispatcherTimer? _displayChangeDebounce;
    private DispatcherTimer? _fullscreenCheckTimer;
    private readonly uint _ownPid = (uint)Environment.ProcessId;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Log("WinFlow starting...");

        _singleInstanceMutex = new Mutex(true, "WinFlow_SingleInstance_Mutex_v1", out bool createdNew);
        if (!createdNew)
        {
            Log("Another instance is already running. Exiting.");
            Shutdown();
            return;
        }

        // Always restore Windows taskbar on unhandled crashes or logoff
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log($"UnhandledException: {args.ExceptionObject}");
            _taskbarService?.RestoreTaskbar();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            Log($"DispatcherUnhandledException: {args.Exception}");
            _taskbarService?.RestoreTaskbar();
            args.Handled = false;
        };
        SessionEnding += (_, _) => _taskbarService?.RestoreTaskbar();

        try
        {
            _configService = new AppConfigService();
            _themeService = new ThemeService();
            _taskbarService = new TaskbarService();
            _windowTracker = new WindowTrackerService(_configService, Dispatcher);
            _systemInfo = new SystemInfoService(Dispatcher);
            _hardwareStats = new HardwareStatsService(_configService, Dispatcher);
            _spotlightIndex = new SpotlightIndexService();
            _spotlightIndex.BuildIndexAsync();
            _pinSyncService = new TaskbarPinSyncService(_configService, Dispatcher);

            // Apply saved theme (Dark or Light Fluent Glass)
            _themeService.ApplyTheme(_configService.Config.IsDarkTheme);

            // Hide native Windows/Windhawk taskbar automatically if enabled
            if (_configService.Config.HideWindowsTaskbar)
            {
                _taskbarService.SetTaskbarHidden(true);
            }

            // Spawn TopBar(s) & Dock(s) across primary or all extended monitors
            SyncMonitorsLayout(forceRebuild: true);

            _configService.ConfigChanged += () => Dispatcher.BeginInvoke(() =>
            {
                SyncMonitorsLayout(forceRebuild: false);
                ApplySecondaryWorkAreas();
            });

            _displayChangeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
            _displayChangeDebounce.Tick += (_, _) =>
            {
                _displayChangeDebounce.Stop();
                SyncMonitorsLayout(forceRebuild: true);
            };
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

            SetupTrayIcon();
            Log($"WinFlow started successfully ({Forms.Screen.AllScreens.Length} monitor(s) detected, ShowOnAllMonitors={_configService.Config.ShowOnAllMonitors}).");

            // Trim initial startup/JIT memory pages once UI has settled, then gently every 60s when idle
            _ = Task.Delay(3000).ContinueWith(_ => Native.Win32.TrimWorkingSet());
            _memoryTrimTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(60)
            };
            _memoryTrimTimer.Tick += (_, _) =>
            {
                if (_appLauncher is null && _controlCenter is null && _spotlight is null && _settings is null)
                    Native.Win32.TrimWorkingSet();
            };
            _memoryTrimTimer.Start();

            // Automatically hide TopBar & Dock per-monitor whenever RDP or any fullscreen app/video/game is active
            _windowTracker.ActiveWindowChanged += _ => Dispatcher.BeginInvoke(UpdateFullscreenSuppression);
            _windowTracker.WindowMinimizeStateAnimating += OnWindowMinimizeAnimating;
            _fullscreenCheckTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            _fullscreenCheckTimer.Tick += (_, _) => UpdateFullscreenSuppression();
            _fullscreenCheckTimer.Start();
            UpdateFullscreenSuppression();
        }
        catch (Exception ex)
        {
            Log($"Startup failed: {ex}");
            _taskbarService?.RestoreTaskbar();
            System.Windows.MessageBox.Show($"Error al iniciar WinFlow:\n{ex.Message}", "WinFlow", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _displayChangeDebounce?.Stop();
            _displayChangeDebounce?.Start();
        });
    }

    private List<Forms.Screen> GetTargetScreens()
    {
        var all = Forms.Screen.AllScreens;
        if (_configService?.Config.ShowOnAllMonitors == true && all.Length > 0)
        {
            return all.OrderByDescending(s => s.Primary).ToList();
        }

        var primary = Forms.Screen.PrimaryScreen ?? all.FirstOrDefault();
        return primary is not null ? [primary] : [];
    }

    private void SyncMonitorsLayout(bool forceRebuild)
    {
        if (_configService is null || _themeService is null || _taskbarService is null || _windowTracker is null || _systemInfo is null || _hardwareStats is null)
            return;

        var screens = GetTargetScreens();
        bool showTop = _configService.Config.ShowTopBar;
        string sig = $"{showTop}|{_configService.Config.ShowOnAllMonitors}|" +
                     string.Join(";", screens.Select(s => $"{s.DeviceName}:{s.Bounds.Left},{s.Bounds.Top},{s.Bounds.Width},{s.Bounds.Height}"));

        if (!forceRebuild && sig == _lastDisplayLayoutSignature)
            return;

        _lastDisplayLayoutSignature = sig;

        // Close existing TopBars & Docks cleanly (releases AppBar reservations first!)
        CloseAllBars();

        for (int i = 0; i < screens.Count; i++)
        {
            var screen = screens[i];

            if (showTop)
            {
                var topBar = new TopBarWindow(_configService, _themeService, _taskbarService, _windowTracker, _systemInfo, screen, monitorIndex: i);
                topBar.SpotlightRequested += ToggleSpotlight;
                topBar.ControlCenterRequested += ToggleControlCenter;
                topBar.SettingsRequested += OpenSettings;
                topBar.QuitRequested += QuitApp;
                _topBars.Add(topBar);
                topBar.Show();
            }

            var dock = new DockWindow(_configService, _themeService, _taskbarService, _windowTracker, _systemInfo, _hardwareStats, screen, monitorIndex: i);
            dock.SettingsRequested += OpenSettings;
            dock.AppLauncherRequested += ToggleAppLauncher;
            dock.SpotlightRequested += ToggleSpotlight;
            dock.ControlCenterRequested += ToggleControlCenter;
            _docks.Add(dock);
            dock.Show();
        }

        // Re-hide Windows secondary monitor taskbars immediately if HideWindowsTaskbar is active
        if (_configService.Config.HideWindowsTaskbar)
            _taskbarService.SetTaskbarHidden(true);

        // Reserve top & bottom WorkArea on secondary monitors so maximized windows never hide under TopBar/Dock
        ApplySecondaryWorkAreas();
        _ = Task.Delay(450).ContinueWith(_ => Dispatcher.BeginInvoke(ApplySecondaryWorkAreas));

        Native.Win32.TrimWorkingSet();
        UpdateFullscreenSuppression();
    }

    private void OnWindowMinimizeAnimating(IntPtr hwnd, bool isMinimizing, Native.Win32.RECT winRect)
    {
        if (_configService is null || !_configService.Config.EnableMinimizeAnimation) return;
        if (hwnd == IntPtr.Zero || _docks.Count == 0) return;

        try
        {
            var screen = (winRect.Right - winRect.Left) > 50
                ? Forms.Screen.FromRectangle(new System.Drawing.Rectangle(
                    winRect.Left,
                    winRect.Top,
                    Math.Max(1, winRect.Right - winRect.Left),
                    Math.Max(1, winRect.Bottom - winRect.Top)))
                : Forms.Screen.PrimaryScreen!;

            var dock = _docks.FirstOrDefault(d => string.Equals(d.TargetScreen.DeviceName, screen.DeviceName, StringComparison.OrdinalIgnoreCase))
                       ?? _docks.FirstOrDefault();
            if (dock is null || dock.IsFullscreenSuppressed) return;

            Native.Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            string? exePath = pid != 0 ? Native.Win32.GetProcessPath(pid) : null;

            dock.AnimateWindowMinimizeState(hwnd, exePath, isMinimizing);
        }
        catch { }
    }

    private void UpdateFullscreenSuppression()
    {
        try
        {
            var fsByDevice = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            foreach (var tb in _topBars)
            {
                string dev = tb.TargetScreen.DeviceName;
                if (!fsByDevice.TryGetValue(dev, out bool isFs))
                {
                    isFs = IsScreenOccupiedByFullscreenApp(tb.TargetScreen, _ownPid);
                    fsByDevice[dev] = isFs;
                }
                tb.SetFullscreenSuppressed(isFs);
            }

            foreach (var dk in _docks)
            {
                string dev = dk.TargetScreen.DeviceName;
                if (!fsByDevice.TryGetValue(dev, out bool isFs))
                {
                    isFs = IsScreenOccupiedByFullscreenApp(dk.TargetScreen, _ownPid);
                    fsByDevice[dev] = isFs;
                }
                dk.SetFullscreenSuppressed(isFs);
            }
        }
        catch { }
    }

    private static bool IsScreenOccupiedByFullscreenApp(Forms.Screen screen, uint ownPid)
    {
        var b = screen.Bounds;
        long monArea = Math.Max(1L, (long)b.Width * b.Height);
        bool foundFullscreen = false;

        Native.Win32.EnumWindows((hwnd, _) =>
        {
            if (!Native.Win32.IsWindowVisible(hwnd) || Native.Win32.IsIconic(hwnd)) return true;

            Native.Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == ownPid) return true;

            if (Native.Win32.DwmGetWindowAttribute(hwnd, Native.Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            long exStyle = Native.Win32.GetWindowLongPtr(hwnd, Native.Win32.GWL_EXSTYLE).ToInt64();
            if ((exStyle & Native.Win32.WS_EX_TOOLWINDOW) != 0 || (exStyle & Native.Win32.WS_EX_TRANSPARENT) != 0)
                return true;

            var clsSb = new StringBuilder(128);
            Native.Win32.GetClassName(hwnd, clsSb, clsSb.Capacity);
            string cls = clsSb.ToString();
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "Windows.UI.Core.CoreWindow" or "Shell_InputSwitchTopLevelWindow"
                or "Shell_InputSwitchTopLevelWorkspace" or "EdgeUiInputTopWndClass"
                or "DummyDWMListenerWindow" or "ApplicationManager_DesktopShellWindow")
                return true;

            if (!Native.Win32.GetWindowRect(hwnd, out var r)) return true;
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w < 200 || h < 200) return true;

            int interL = Math.Max(b.Left, r.Left);
            int interT = Math.Max(b.Top, r.Top);
            int interR = Math.Min(b.Right, r.Right);
            int interB = Math.Min(b.Bottom, r.Bottom);
            if (interR <= interL || interB <= interT) return true;

            long interArea = (long)(interR - interL) * (interB - interT);
            if (interArea < monArea / 4) return true; // Small floating popup/dialog -> check windows beneath

            bool coversFullBounds = r.Left <= b.Left + 2 && r.Top <= b.Top + 2 &&
                                    r.Right >= b.Right - 2 && r.Bottom >= b.Bottom - 2;

            if (coversFullBounds)
            {
                long style = Native.Win32.GetWindowLongPtr(hwnd, Native.Win32.GWL_STYLE).ToInt64();
                bool isRdp = cls.Equals("TscShellContainerClass", StringComparison.OrdinalIgnoreCase) ||
                             cls.Equals("RAIL_WINDOW", StringComparison.OrdinalIgnoreCase);
                bool hasCaption = (style & Native.Win32.WS_CAPTION) == Native.Win32.WS_CAPTION;
                bool isNormalMaximizedWithCaption = Native.Win32.IsZoomed(hwnd) && hasCaption && !isRdp;

                if (!isNormalMaximizedWithCaption)
                {
                    foundFullscreen = true;
                    return false;
                }
            }

            // A normal large app window is on top of this monitor -> not fullscreen
            return false;
        }, IntPtr.Zero);

        return foundFullscreen;
    }

    private void ApplySecondaryWorkAreas()
    {
        if (_configService is null || _taskbarService is null) return;
        _taskbarService.ApplySecondaryMonitorWorkAreas(
            _configService.Config.ShowOnAllMonitors,
            _configService.Config.ShowTopBar,
            _configService.Config.DockAutoHide,
            _configService.Config.DockIconSize);
    }

    private void CloseAllBars()
    {
        foreach (var tb in _topBars)
        {
            try { tb.Close(); } catch { }
        }
        _topBars.Clear();

        foreach (var dk in _docks)
        {
            try { dk.Close(); } catch { }
        }
        _docks.Clear();
    }

    private void SetupTrayIcon()
    {
        System.Drawing.Icon trayIco = SystemIcons.Application;
        try
        {
            var res = GetResourceStream(new Uri("pack://application:,,,/Assets/WinFlow.ico", UriKind.Absolute));
            if (res?.Stream is not null)
                trayIco = new System.Drawing.Icon(res.Stream);
            else if (!string.IsNullOrEmpty(Environment.ProcessPath))
                trayIco = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath) ?? SystemIcons.Application;
        }
        catch { }

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "WinFlow — Ctrl+Alt+T para barra de Windows",
            Icon = trayIco,
            Visible = true
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Mostrar / Ocultar barra de Windows (Ctrl+Alt+T)", null, (_, _) =>
        {
            if (_taskbarService is null || _configService is null) return;
            _taskbarService.ToggleTaskbar();
            _configService.Config.HideWindowsTaskbar = _taskbarService.IsTaskbarHidden;
            _configService.Save();
        });
        menu.Items.Add("Cambiar Modo Claro / Oscuro", null, (_, _) =>
        {
            if (_themeService is null || _configService is null) return;
            _configService.Config.IsDarkTheme = !_themeService.IsDark;
            _themeService.ApplyTheme(_configService.Config.IsDarkTheme);
            _configService.Save();
        });
        menu.Items.Add("Mostrar / Ocultar Barra Superior", null, (_, _) =>
        {
            if (_configService is null) return;
            _configService.Config.ShowTopBar = !_configService.Config.ShowTopBar;
            _configService.Save();
        });
        menu.Items.Add("Mostrar / Ocultar Panel Inferior Derecho", null, (_, _) =>
        {
            if (_configService is null) return;
            _configService.Config.ShowBottomStatusIsland = !_configService.Config.ShowBottomStatusIsland;
            _configService.Save();
        });
        menu.Items.Add("Mostrar / Ocultar Widget CPU / RAM / GPU", null, (_, _) =>
        {
            if (_configService is null) return;
            _configService.Config.ShowBottomStatsWidget = !_configService.Config.ShowBottomStatsWidget;
            _configService.Save();
        });
        menu.Items.Add("Alternar pantallas extendidas (todos los monitores)", null, (_, _) =>
        {
            if (_configService is null) return;
            _configService.Config.ShowOnAllMonitors = !_configService.Config.ShowOnAllMonitors;
            _configService.Save();
        });
        menu.Items.Add("Configuración de WinFlow...", null, (_, _) => OpenSettings());
        menu.Items.Add("Acerca de WinFlow...", null, (_, _) =>
        {
            if (_themeService is null) return;
            var about = new AboutWindow(_themeService);
            about.Show();
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Salir de WinFlow (restaurar barra)", null, (_, _) => QuitApp());

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => OpenSettings();
    }

    private void ToggleControlCenter(Forms.Screen screen, int anchorPhysX, int anchorPhysY, bool anchorAbove)
    {
        if (_configService is null || _themeService is null || _taskbarService is null || _systemInfo is null) return;

        if (_controlCenter is not null && _controlCenter.IsLoaded)
        {
            _controlCenter.Opacity = 0;
            _controlCenter.Hide();
            _controlCenter.Close();
            _controlCenter = null;
            return;
        }

        _controlCenter = new ControlCenterWindow(_configService, _themeService, _taskbarService, _systemInfo, screen, anchorPhysX, anchorPhysY, anchorAbove);
        _controlCenter.SettingsRequested += OpenSettings;
        _controlCenter.Closed += (_, _) => _controlCenter = null;
        _controlCenter.Show();
        _controlCenter.Activate();
    }

    private void ToggleSpotlight()
    {
        if (_spotlightIndex is null || _themeService is null || _configService is null || _taskbarService is null) return;

        if (_spotlight is not null && _spotlight.IsLoaded)
        {
            _spotlight.Close();
            _spotlight = null;
            return;
        }

        _spotlight = new SpotlightWindow(
            _spotlightIndex,
            OpenSettings,
            () =>
            {
                _configService.Config.IsDarkTheme = !_themeService.IsDark;
                _themeService.ApplyTheme(_configService.Config.IsDarkTheme);
                _configService.Save();
            },
            () =>
            {
                _taskbarService.ToggleTaskbar();
                _configService.Config.HideWindowsTaskbar = _taskbarService.IsTaskbarHidden;
                _configService.Save();
            });
        _spotlight.Closed += (_, _) => _spotlight = null;
        _spotlight.Show();
        _spotlight.Activate();
    }

    private void ToggleAppLauncher()
    {
        if (_configService is null || _themeService is null) return;

        if (_appLauncher is not null && _appLauncher.IsLoaded)
        {
            _appLauncher.Close();
            _appLauncher = null;
            return;
        }

        double dockTopY = SystemParameters.PrimaryScreenHeight - (_configService.Config.DockIconSize + 32);
        _appLauncher = new AppLauncherWindow(_configService, _themeService, dockTopY);
        _appLauncher.Closed += (_, _) => _appLauncher = null;
        _appLauncher.Show();
        _appLauncher.Activate();
    }

    private void OpenSettings()
    {
        if (_configService is null || _themeService is null || _taskbarService is null) return;

        if (_settings is null || !_settings.IsLoaded)
        {
            _settings = new SettingsWindow(_configService, _themeService, _taskbarService);
            _settings.Closed += (_, _) => _settings = null;
            _settings.Show();
        }

        if (_settings.WindowState == WindowState.Minimized)
            _settings.WindowState = WindowState.Normal;

        // Guarantee SettingsWindow always rises in front of maximized apps even when opened from a popup menu or tray icon
        _settings.Topmost = true;
        _settings.Activate();
        var hwnd = new System.Windows.Interop.WindowInteropHelper(_settings).Handle;
        if (hwnd != IntPtr.Zero)
        {
            Native.Win32.ShowWindow(hwnd, Native.Win32.SW_RESTORE);
            Native.Win32.BringWindowToTop(hwnd);
            Native.Win32.SetForegroundWindow(hwnd);
        }
        _settings.Topmost = false;
        _settings.Focus();
    }

    private void QuitApp()
    {
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
        try { _displayChangeDebounce?.Stop(); } catch { }
        try { _fullscreenCheckTimer?.Stop(); } catch { }
        try { _memoryTrimTimer?.Stop(); } catch { }
        try { _taskbarService?.RestoreTaskbar(); } catch { }
        try { _trayIcon?.Dispose(); } catch { }
        CloseAllBars();
        try { _windowTracker?.Dispose(); } catch { }
        try { _pinSyncService?.Dispose(); } catch { }
        try { _systemInfo?.Dispose(); } catch { }
        try { _hardwareStats?.Dispose(); } catch { }
        try { _taskbarService?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }

        base.OnExit(e);
    }
}
