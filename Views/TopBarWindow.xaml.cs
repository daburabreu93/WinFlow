using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MacBar.Models;
using MacBar.Native;
using MacBar.Services;
using WpfBrushes = System.Windows.Media.Brushes;

namespace MacBar.Views;

public partial class TopBarWindow : Window
{
    private const int HOTKEY_TOGGLE_TASKBAR = 9001;
    private const int HOTKEY_SPOTLIGHT = 9002;

    private readonly AppConfigService _configService;
    private readonly ThemeService _themeService;
    private readonly TaskbarService _taskbarService;
    private readonly WindowTrackerService _windowTracker;
    private readonly SystemInfoService _systemInfo;
    private readonly System.Windows.Forms.Screen _targetScreen;
    private readonly int _monitorIndex;

    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private bool _appBarRegistered;
    private uint _appBarCallbackMsg;
    private Window? _activeFlyout;
    private int _desktopPollTick;
    private bool _fullscreenSuppressed;

    public System.Windows.Forms.Screen TargetScreen => _targetScreen;

    public event Action? SpotlightRequested;
    public event Action<System.Windows.Forms.Screen, int, int, bool>? ControlCenterRequested;
    public event Action? SettingsRequested;
    public event Action? QuitRequested;

    public TopBarWindow(
        AppConfigService configService,
        ThemeService themeService,
        TaskbarService taskbarService,
        WindowTrackerService windowTracker,
        SystemInfoService systemInfo,
        System.Windows.Forms.Screen? targetScreen = null,
        int monitorIndex = 0)
    {
        InitializeComponent();

        _configService = configService;
        _themeService = themeService;
        _taskbarService = taskbarService;
        _windowTracker = windowTracker;
        _systemInfo = systemInfo;
        _targetScreen = targetScreen ?? System.Windows.Forms.Screen.PrimaryScreen!;
        _monitorIndex = monitorIndex;

        var (sx, sy) = Win32.GetScreenDpiScale(_targetScreen);
        Height = 38;
        Left = _targetScreen.Bounds.Left / sx;
        Top = _targetScreen.Bounds.Top / sy;
        Width = _targetScreen.Bounds.Width / sx;

        _windowTracker.ActiveWindowChanged += OnActiveWindowChanged;
        _systemInfo.StatusUpdated += OnSystemStatusUpdated;
        _themeService.ThemeChanged += OnThemeChanged;
        _configService.ConfigChanged += OnConfigChanged;

        SourceInitialized += TopBarWindow_SourceInitialized;
        Loaded += TopBarWindow_Loaded;
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(ApplyPhysicalBounds);
        Closing += TopBarWindow_Closing;

        ApplyIslandCornerRadius();
        OnActiveWindowChanged(_windowTracker.CurrentActiveWindow);
        OnSystemStatusUpdated(_systemInfo.Current);
    }

    private void TopBarWindow_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyPhysicalBounds();
        if (_targetScreen.Primary)
            UpdateAppBarPosition();
    }

    private void ApplyPhysicalBounds()
    {
        if (_hwnd == IntPtr.Zero || _fullscreenSuppressed) return;
        var (_, sy) = Win32.GetScreenDpiScale(_targetScreen);
        int barHeightPx = (int)Math.Round(38 * sy);
        Win32.SetWindowPos(
            _hwnd,
            Win32.HWND_TOPMOST,
            _targetScreen.Bounds.Left,
            _targetScreen.Bounds.Top,
            _targetScreen.Bounds.Width,
            barHeightPx,
            Win32.SWP_NOACTIVATE);
    }

    public void SetFullscreenSuppressed(bool suppressed)
    {
        if (_fullscreenSuppressed == suppressed) return;
        _fullscreenSuppressed = suppressed;
        if (_hwnd == IntPtr.Zero) return;

        if (suppressed)
        {
            CloseActiveFlyout();
            Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
        }
        else
        {
            Win32.ShowWindow(_hwnd, Win32.SW_SHOWNOACTIVATE);
            ApplyPhysicalBounds();
        }
    }

    private void OnConfigChanged()
    {
        Dispatcher.BeginInvoke(ApplyIslandCornerRadius);
    }

    private void ApplyIslandCornerRadius()
    {
        double r = Math.Clamp(_configService.Config.DockCornerRadius - 1, 5, 13);
        var outer = new CornerRadius(r);
        var inner = new CornerRadius(Math.Max(2, r - 1));
        LeftIslandOuter.CornerRadius = outer;
        LeftIslandInner.CornerRadius = inner;
        CenterIslandOuter.CornerRadius = outer;
        CenterIslandInner.CornerRadius = inner;
        RightIslandOuter.CornerRadius = outer;
        RightIslandInner.CornerRadius = inner;
    }

    private void TopBarWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Win32.MakeToolWindow(_hwnd);

        ApplyPhysicalBounds();

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        // Windows SHAppBarMessage ONLY supports the primary monitor; calling it on secondary monitors
        // forces Windows to relocate secondary bars onto the primary monitor!
        if (_targetScreen.Primary)
        {
            RegisterAppBar();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_appBarRegistered && msg == (int)_appBarCallbackMsg)
        {
            if (wParam.ToInt32() == Win32.ABN_POSCHANGED)
            {
                UpdateAppBarPosition();
            }
        }
        return IntPtr.Zero;
    }

    private void RegisterAppBar()
    {
        if (_appBarRegistered || _hwnd == IntPtr.Zero) return;

        _appBarCallbackMsg = Win32.WM_APP + 101 + (uint)_monitorIndex;
        var abd = new Win32.APPBARDATA
        {
            cbSize = Marshal.SizeOf<Win32.APPBARDATA>(),
            hWnd = _hwnd,
            uCallbackMessage = _appBarCallbackMsg
        };

        if (Win32.SHAppBarMessage(Win32.ABM_NEW, ref abd) != 0)
        {
            _appBarRegistered = true;
            UpdateAppBarPosition();
        }
    }

    public void UpdateAppBarPosition()
    {
        if (!_appBarRegistered || _hwnd == IntPtr.Zero) return;

        var (sx, sy) = Win32.GetScreenDpiScale(_targetScreen);
        int barHeightPx = (int)Math.Round(Height * sy);

        var abd = new Win32.APPBARDATA
        {
            cbSize = Marshal.SizeOf<Win32.APPBARDATA>(),
            hWnd = _hwnd,
            uEdge = Win32.ABE_TOP,
            rc = new Win32.RECT
            {
                Left = _targetScreen.Bounds.Left,
                Top = _targetScreen.Bounds.Top,
                Right = _targetScreen.Bounds.Right,
                Bottom = _targetScreen.Bounds.Top + barHeightPx
            }
        };

        Win32.SHAppBarMessage(Win32.ABM_QUERYPOS, ref abd);
        abd.rc.Bottom = abd.rc.Top + barHeightPx;
        Win32.SHAppBarMessage(Win32.ABM_SETPOS, ref abd);

        Win32.SetWindowPos(
            _hwnd,
            Win32.HWND_TOPMOST,
            abd.rc.Left,
            abd.rc.Top,
            abd.rc.Right - abd.rc.Left,
            abd.rc.Bottom - abd.rc.Top,
            Win32.SWP_NOACTIVATE);
    }

    private void UnregisterAppBar()
    {
        if (!_appBarRegistered || _hwnd == IntPtr.Zero) return;
        var abd = new Win32.APPBARDATA
        {
            cbSize = Marshal.SizeOf<Win32.APPBARDATA>(),
            hWnd = _hwnd
        };
        Win32.SHAppBarMessage(Win32.ABM_REMOVE, ref abd);
        _appBarRegistered = false;
    }

    private void OnThemeChanged(bool isDark)
    {
        // DynamicResource brushes on the 3 Fluent islands update instantaneously!
    }

    private void OnActiveWindowChanged(ActiveWindowInfo info)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ActiveAppText.Text = string.IsNullOrWhiteSpace(info.AppName) ? "Escritorio" : info.AppName;
            if (info.Icon is not null)
            {
                ActiveAppIcon.Source = info.Icon;
                ActiveAppIcon.Visibility = Visibility.Visible;
            }
            else
            {
                ActiveAppIcon.Source = null;
                ActiveAppIcon.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void OnSystemStatusUpdated(SystemStatusSnapshot snap)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ClockText.Text = snap.FormattedDateTime.Replace("  ", "  ·  ");

            // Update active virtual desktop badge every 3 seconds (avoids per-second registry reads)
            if (_desktopPollTick++ % 3 == 0)
            {
                var desktops = VirtualDesktopService.GetDesktops(captureCurrentScreen: false);
                var currentDesktop = desktops.FirstOrDefault(d => d.IsCurrent);
                if (currentDesktop is not null)
                {
                    DesktopBadgeText.Text = $"E{currentDesktop.Index + 1}";
                    DesktopBadgeButton.ToolTip = $"{currentDesktop.Name} ({desktops.Count} {(desktops.Count == 1 ? "escritorio" : "escritorios")}) · rueda para cambiar";
                }
            }

            // Active Keyboard Input Language
            InputLangText.Text = snap.InputLangCode;
            if (!string.IsNullOrEmpty(snap.InputLangSubCode))
            {
                InputLangSubText.Text = snap.InputLangSubCode;
                InputLangSubText.Visibility = Visibility.Visible;
            }
            else
            {
                InputLangSubText.Visibility = Visibility.Collapsed;
            }
            InputLanguageButton.ToolTip = snap.InputLangTooltip;

            // Network
            NetworkButton.ToolTip = snap.IsNetworkConnected
                ? $"{(snap.IsWifi ? "Wi-Fi" : "Ethernet")}: {snap.NetworkName}"
                : "Sin conexión a Internet";
            double netOp = snap.IsNetworkConnected ? 1.0 : 0.35;
            WifiArc1.Opacity = netOp;
            WifiArc2.Opacity = netOp;
            WifiArc3.Opacity = netOp;
            WifiDot.Opacity = netOp;

            // Volume
            VolumeButton.ToolTip = snap.IsMuted
                ? "Volumen: Silenciado (clic para activar)"
                : $"Volumen: {snap.VolumePercent}% (rueda para ajustar)";
            VolMuteSlash.Visibility = snap.IsMuted || snap.VolumePercent == 0 ? Visibility.Visible : Visibility.Collapsed;
            VolWave1.Visibility = !snap.IsMuted && snap.VolumePercent > 0 ? Visibility.Visible : Visibility.Collapsed;
            VolWave2.Visibility = !snap.IsMuted && snap.VolumePercent >= 50 ? Visibility.Visible : Visibility.Collapsed;

            // Battery
            BatteryButton.Visibility = snap.HasBattery ? Visibility.Visible : Visibility.Collapsed;
            if (snap.HasBattery)
            {
                BatteryPercentText.Text = $"{snap.BatteryPercent}%";
                BatteryFillBar.Width = Math.Max(2, 15.0 * snap.BatteryPercent / 100.0);
                ChargingBolt.Visibility = snap.IsCharging ? Visibility.Visible : Visibility.Collapsed;

                if (snap.BatteryPercent <= 20 && !snap.IsCharging)
                    BatteryFillBar.SetResourceReference(Border.BackgroundProperty, "DangerBrush");
                else if (snap.IsCharging)
                    BatteryFillBar.SetResourceReference(Border.BackgroundProperty, "SuccessBrush");
                else
                    BatteryFillBar.SetResourceReference(Border.BackgroundProperty, "PrimaryTextBrush");

                BatteryButton.ToolTip = snap.IsCharging
                    ? $"Batería: {snap.BatteryPercent}% (Cargando)"
                    : $"Batería: {snap.BatteryPercent}%";
            }
        });
    }

    // --- MENU BUTTON HANDLERS ---

    private void SystemMenuButton_Click(object sender, RoutedEventArgs e)
    {
        var items = new List<PopupMenuEntry>
        {
            new("Abrir Menú Inicio de Windows", () => DockWindow.TriggerStartMenuOnScreen(_targetScreen, _hwnd), "Win"),
            new("Acerca de WinFlow...", () =>
            {
                var about = new AboutWindow(_themeService, _targetScreen);
                about.Show();
            }),
            new("Acerca de este PC", () => OpenShell("ms-settings:about")),
            PopupMenuEntry.Separator,
            new("Configuración de WinFlow...", () => SettingsRequested?.Invoke(), "Ctrl+,"),
            new("Configuración de Windows...", () => OpenShell("ms-settings:")),
            new("Administrador de tareas", () => OpenShell("taskmgr.exe")),
            PopupMenuEntry.Separator,
            new(_taskbarService.IsTaskbarHidden ? "Mostrar barra de Windows" : "Ocultar barra de Windows", () =>
            {
                _taskbarService.ToggleTaskbar();
                _configService.Config.HideWindowsTaskbar = _taskbarService.IsTaskbarHidden;
                _configService.Save();
            }, "Ctrl+Alt+T"),
            new(_themeService.IsDark ? "Cambiar a Modo Claro" : "Cambiar a Modo Oscuro", () =>
            {
                _configService.Config.IsDarkTheme = !_themeService.IsDark;
                _themeService.ApplyTheme(_configService.Config.IsDarkTheme);
                _configService.Save();
            }),
            PopupMenuEntry.Separator,
            new("Bloquear pantalla", () => Win32.LockWorkStation()),
            new("Suspender", () => Win32.SetSuspendState(false, false, false)),
            new("Reiniciar...", () => ConfirmPowerAction("¿Reiniciar el equipo ahora?", "/r /t 0")),
            new("Apagar equipo...", () => ConfirmPowerAction("¿Apagar el equipo ahora?", "/s /t 0")),
            PopupMenuEntry.Separator,
            new("Salir de WinFlow (restaurar barra)", () => QuitRequested?.Invoke(), isDanger: true)
        };

        ShowAnchoredMenu(SystemMenuButton, items);
    }

    private void WindowMenuButton_Click(object sender, RoutedEventArgs e)
    {
        var active = _windowTracker.CurrentActiveWindow;
        bool hasValid = active.Handle != IntPtr.Zero && Win32.IsWindow(active.Handle);

        var items = new List<PopupMenuEntry>
        {
            new($"Minimizar {active.AppName}", () =>
            {
                if (hasValid) Win32.ShowWindow(active.Handle, Win32.SW_MINIMIZE);
            }),
            new(hasValid && Win32.IsZoomed(active.Handle) ? "Restaurar tamaño" : "Maximizar ventana", () =>
            {
                if (!hasValid) return;
                Win32.ShowWindow(active.Handle, Win32.IsZoomed(active.Handle) ? Win32.SW_RESTORE : Win32.SW_SHOWMAXIMIZED);
            }),
            PopupMenuEntry.Separator,
            new("Mostrar escritorio", Win32.TriggerShowDesktop, "Win+D"),
            PopupMenuEntry.Separator,
            new($"Cerrar {active.AppName}", () =>
            {
                if (hasValid) Win32.PostMessage(active.Handle, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }, "Alt+F4", isDanger: true)
        };

        ShowAnchoredMenu((FrameworkElement)sender, items);
    }

    private void GoMenuButton_Click(object sender, RoutedEventArgs e)
    {
        var items = new List<PopupMenuEntry>
        {
            new("Escritorio", () => OpenShell(Environment.GetFolderPath(Environment.SpecialFolder.Desktop))),
            new("Descargas", () => OpenShell(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"))),
            new("Documentos", () => OpenShell(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))),
            new("Imágenes", () => OpenShell(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures))),
            PopupMenuEntry.Separator,
            new("Este equipo", () => OpenShell("explorer.exe", "shell:MyComputerFolder")),
            new("Papelera", () => OpenShell("explorer.exe", "shell:RecycleBinFolder"))
        };

        ShowAnchoredMenu(GoMenuButton, items);
    }

    private void ToolsMenuButton_Click(object sender, RoutedEventArgs e)
    {
        var items = new List<PopupMenuEntry>
        {
            new("Buscar con Spotlight", () => SpotlightRequested?.Invoke(), "Alt+Espacio"),
            new("Captura de pantalla", Win32.TriggerShortcutWinShiftS, "Win+Shift+S"),
            PopupMenuEntry.Separator,
            new("Abrir Terminal", () => OpenShell("wt.exe")),
            new("Configuración de WinFlow...", () => SettingsRequested?.Invoke())
        };

        ShowAnchoredMenu(ToolsMenuButton, items);
    }

    private int GetTopBarBottomPhysY()
    {
        var (_, sy) = Win32.GetScreenDpiScale(_targetScreen);
        return _targetScreen.Bounds.Top + (int)Math.Round(38 * sy);
    }

    private void ShowAnchoredMenu(FrameworkElement anchor, List<PopupMenuEntry> entries)
    {
        var pt = anchor.PointToScreen(new System.Windows.Point(0, anchor.ActualHeight));
        var menu = new MacPopupMenuWindow(entries, _themeService, _targetScreen, (int)Math.Round(pt.X), GetTopBarBottomPhysY());
        menu.Show();
        menu.Activate();
    }

    private void SpotlightButton_Click(object sender, RoutedEventArgs e) => SpotlightRequested?.Invoke();

    private void TopBarBlankArea_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseActiveFlyout();

        var ptScreen = PointToScreen(e.GetPosition(this));

        var entries = new List<PopupMenuEntry>
        {
            new("Administrador de tareas", () => OpenShell("taskmgr.exe"), "Ctrl+Shift+Esc"),
            new("Configuración de la barra de tareas", () => OpenShell("ms-settings:taskbar")),
            PopupMenuEntry.Separator,
            new("Mostrar escritorio", Win32.TriggerShowDesktop, "Win+D"),
            new("Ejecutar...", Win32.TriggerRunDialog, "Win+R"),
            PopupMenuEntry.Separator,
            new(_taskbarService.IsTaskbarHidden ? "Mostrar barra de Windows" : "Ocultar barra de Windows", () =>
            {
                _taskbarService.ToggleTaskbar();
                _configService.Config.HideWindowsTaskbar = _taskbarService.IsTaskbarHidden;
                _configService.Save();
            }, "Ctrl+Alt+T"),
            new("Configuración de WinFlow...", () => SettingsRequested?.Invoke())
        };

        var menu = new MacPopupMenuWindow(entries, _themeService, _targetScreen, (int)Math.Round(ptScreen.X), GetTopBarBottomPhysY());
        menu.Show();
        menu.Activate();
    }

    private void ControlCenterButton_Click(object sender, RoutedEventArgs e)
    {
        CloseActiveFlyout();
        var (sx, _) = Win32.GetScreenDpiScale(_targetScreen);
        int rightEdgePhys = _targetScreen.Bounds.Right - (int)Math.Round(10 * sx);
        ControlCenterRequested?.Invoke(_targetScreen, rightEdgePhys, GetTopBarBottomPhysY(), false);
    }

    private void NetworkButton_Click(object sender, RoutedEventArgs e) =>
        ToggleFlyout<NetworkFlyoutWindow>(NetworkButton, (x, y) => new NetworkFlyoutWindow(_systemInfo, _targetScreen, x, y));

    private void BluetoothButton_Click(object sender, RoutedEventArgs e) =>
        ToggleFlyout<BluetoothFlyoutWindow>(BluetoothButton, (x, y) => new BluetoothFlyoutWindow(_targetScreen, x, y));

    private void VolumeButton_Click(object sender, RoutedEventArgs e) =>
        ToggleFlyout<AudioFlyoutWindow>(VolumeButton, (x, y) => new AudioFlyoutWindow(_systemInfo, _targetScreen, x, y));

    private void BatteryButton_Click(object sender, RoutedEventArgs e) =>
        ToggleFlyout<BatteryFlyoutWindow>(BatteryButton, (x, y) => new BatteryFlyoutWindow(_systemInfo, _targetScreen, x, y));

    private void DesktopBadgeButton_Click(object sender, RoutedEventArgs e)
    {
        bool wasSame = _activeFlyout is DesktopsFlyoutWindow && _activeFlyout.IsLoaded;
        CloseActiveFlyout();
        if (wasSame) return;

        var pt = DesktopBadgeButton.PointToScreen(new System.Windows.Point(DesktopBadgeButton.ActualWidth / 2.0, 0));

        var flyout = new DesktopsFlyoutWindow(_targetScreen, (int)Math.Round(pt.X), GetTopBarBottomPhysY(), anchorAbove: false);
        flyout.Closed += (_, _) =>
        {
            if (_activeFlyout == flyout) _activeFlyout = null;
        };
        _activeFlyout = flyout;
        flyout.Show();
        flyout.Activate();
    }

    private void DesktopBadgeButton_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        Win32.TriggerSwitchVirtualDesktop(next: e.Delta < 0);
    }

    private void InputLanguageButton_Click(object sender, RoutedEventArgs e) =>
        ToggleFlyout<InputLanguageFlyoutWindow>(InputLanguageButton, (x, y) => new InputLanguageFlyoutWindow(_systemInfo, _targetScreen, x, y));

    private void InputLanguageButton_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        InputLanguageService.CycleLayout(next: e.Delta < 0);
        _ = Task.Delay(120).ContinueWith(_ => _systemInfo.Poll(forceAll: false));
    }

    private void TrayAppsButton_Click(object sender, RoutedEventArgs e)
    {
        bool wasSame = _activeFlyout is BackgroundAppsFlyoutWindow && _activeFlyout.IsLoaded;
        CloseActiveFlyout();
        if (wasSame) return;

        var pt = TrayAppsButton.PointToScreen(new System.Windows.Point(TrayAppsButton.ActualWidth / 2.0, 0));

        var flyout = new BackgroundAppsFlyoutWindow(_themeService, _targetScreen, (int)Math.Round(pt.X), GetTopBarBottomPhysY(), anchorAbove: false);
        flyout.Closed += (_, _) =>
        {
            if (_activeFlyout == flyout) _activeFlyout = null;
        };
        _activeFlyout = flyout;
        flyout.Show();
        flyout.Activate();
    }

    private void ClockButton_Click(object sender, RoutedEventArgs e)
    {
        bool wasSame = _activeFlyout is CalendarFlyoutWindow && _activeFlyout.IsLoaded;
        CloseActiveFlyout();
        if (wasSame) return;

        var pt = ClockButton.PointToScreen(new System.Windows.Point(ClockButton.ActualWidth / 2.0, 0));

        // Center calendar cleanly right under the Center Clock island on this monitor!
        var flyout = new CalendarFlyoutWindow(_targetScreen, (int)Math.Round(pt.X), GetTopBarBottomPhysY(), anchorAbove: false, alignCenterX: true);
        flyout.Closed += (_, _) =>
        {
            if (_activeFlyout == flyout) _activeFlyout = null;
        };
        _activeFlyout = flyout;
        flyout.Show();
        flyout.Activate();
    }

    private void ToggleFlyout<T>(FrameworkElement anchor, Func<int, int, T> factory) where T : Window
    {
        bool wasSame = _activeFlyout is T && _activeFlyout.IsLoaded;
        CloseActiveFlyout();
        if (wasSame) return;

        var pt = anchor.PointToScreen(new System.Windows.Point(anchor.ActualWidth, anchor.ActualHeight));

        var flyout = factory((int)Math.Round(pt.X), GetTopBarBottomPhysY());
        flyout.Closed += (_, _) =>
        {
            if (_activeFlyout == flyout) _activeFlyout = null;
        };
        _activeFlyout = flyout;
        flyout.Show();
        flyout.Activate();
    }

    private void CloseActiveFlyout()
    {
        if (_activeFlyout is not null && _activeFlyout.IsLoaded)
        {
            try
            {
                _activeFlyout.Opacity = 0;
                _activeFlyout.Hide();
                _activeFlyout.Close();
            }
            catch { }
        }
        _activeFlyout = null;
    }

    private void VolumeButton_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var (vol, _) = CoreAudio.GetVolumeState();
        int delta = e.Delta > 0 ? 5 : -5;
        CoreAudio.SetVolumePercent(vol + delta);
        _systemInfo.Poll();
    }

    private static void OpenShell(string fileName, string args = "")
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = fileName, Arguments = args, UseShellExecute = true });
        }
        catch { }
    }

    private static void ConfirmPowerAction(string message, string shutdownArgs)
    {
        var res = System.Windows.MessageBox.Show(
            message,
            "WinFlow",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (res == MessageBoxResult.Yes)
        {
            OpenShell("shutdown.exe", shutdownArgs);
        }
    }

    private void TopBarWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _windowTracker.ActiveWindowChanged -= OnActiveWindowChanged;
        _systemInfo.StatusUpdated -= OnSystemStatusUpdated;
        _themeService.ThemeChanged -= OnThemeChanged;
        _configService.ConfigChanged -= OnConfigChanged;

        UnregisterAppBar();
        _hwndSource?.RemoveHook(WndProc);
    }
}
