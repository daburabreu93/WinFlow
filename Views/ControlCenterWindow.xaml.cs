using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using MacBar.Native;
using MacBar.Services;

namespace MacBar.Views;

public partial class ControlCenterWindow : Window
{
    private readonly AppConfigService _configService;
    private readonly ThemeService _themeService;
    private readonly TaskbarService _taskbarService;
    private readonly SystemInfoService _systemInfo;

    private bool _isInitializing = true;
    private bool _isClosing;
    private readonly System.Windows.Forms.Screen _screen;
    private readonly int _anchorPhysX;
    private readonly int _anchorPhysY;
    private readonly bool _anchorAbove;
    private IntPtr _hwnd;

    public event Action? SettingsRequested;

    public ControlCenterWindow(
        AppConfigService configService,
        ThemeService themeService,
        TaskbarService taskbarService,
        SystemInfoService systemInfo,
        System.Windows.Forms.Screen screen,
        int anchorPhysX,
        int anchorPhysY,
        bool anchorAbove = false)
    {
        InitializeComponent();

        _configService = configService;
        _themeService = themeService;
        _taskbarService = taskbarService;
        _systemInfo = systemInfo;
        _screen = screen;
        _anchorPhysX = anchorPhysX;
        _anchorPhysY = anchorPhysY;
        _anchorAbove = anchorAbove;

        Opacity = 0;
        var (_, sy) = Win32.GetScreenDpiScale(_screen);
        double maxUsableHeight = Math.Max(420, _screen.Bounds.Height / sy - 135);
        MaxHeight = maxUsableHeight;
        ContentScroll.MaxHeight = Math.Max(360, maxUsableHeight - 44);

        MultiMonitorPopupPositioner.PrePlaceOnScreen(this, _screen, _anchorPhysX, _anchorPhysY, 356, alignCenterX: false, anchorAbove: _anchorAbove);

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32.MakeToolWindow(_hwnd);
            Win32.DisableDwmTransitions(_hwnd);
        };

        Loaded += (_, _) =>
        {
            UpdateLayout();
            RepositionPhysical();
            Opacity = 1;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () =>
            {
                if (!_isClosing) RepositionPhysical();
            });
        };
        SizeChanged += (_, _) => { if (IsLoaded && !_isClosing) RepositionPhysical(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { if (!_isClosing) RepositionPhysical(); });

        Deactivated += (_, _) => SafeClose();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) SafeClose();
        };

        RefreshState();
        RefreshAudioOutputs();
        _ = RefreshBluetoothTileAsync();
        _isInitializing = false;
    }

    private void RepositionPhysical()
    {
        if (_isClosing) return;
        MultiMonitorPopupPositioner.Place(this, _hwnd, _screen, _anchorPhysX, _anchorPhysY, alignCenterX: false, anchorAbove: _anchorAbove);
    }

    private async Task RefreshBluetoothTileAsync()
    {
        var snap = await BluetoothService.ScanAsync();
        if (_isClosing) return;
        Dispatcher.Invoke(() =>
        {
            int connected = snap.Devices.Count(d => d.IsConnected);
            BluetoothBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
                snap.IsRadioOn ? "AccentBrush" : "HoverPillBrush");
            BluetoothStatusText.Text = !snap.IsAvailable
                ? "No disponible"
                : (!snap.IsRadioOn
                    ? "Desactivado"
                    : (connected > 0 ? $"{connected} conectado{(connected > 1 ? "s" : "")}" : "Activado"));
        });
    }

    private void RefreshAudioOutputs()
    {
        var devices = CoreAudio.GetOutputDevices();
        var active = devices.FirstOrDefault(d => d.IsDefault) ?? devices.FirstOrDefault();
        ActiveAudioOutputText.Text = active is not null
            ? $"{AudioFlyoutWindow.GetAudioDeviceGlyph(active.Name)}  {active.Name}"
            : "🔊 Sin dispositivo de salida";

        AudioOutputsListPanel.Children.Clear();
        foreach (var dev in devices)
        {
            var row = new System.Windows.Controls.Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(0, 1.5, 0, 1.5),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            row.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, dev.IsDefault ? "AccentSoftBrush" : "CardBackgroundBrush");
            row.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, dev.IsDefault ? "AccentBrush" : "PopupBorderBrush");

            var dock = new System.Windows.Controls.DockPanel();
            var statusTb = new System.Windows.Controls.TextBlock
            {
                Text = dev.IsDefault ? "✓" : "",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            statusTb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "AccentBrush");
            System.Windows.Controls.DockPanel.SetDock(statusTb, System.Windows.Controls.Dock.Right);
            dock.Children.Add(statusTb);

            var nameTb = new System.Windows.Controls.TextBlock
            {
                Text = $"{AudioFlyoutWindow.GetAudioDeviceGlyph(dev.Name)}  {dev.Name}",
                FontSize = 11,
                FontWeight = dev.IsDefault ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = dev.Name
            };
            nameTb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "PrimaryTextBrush");
            dock.Children.Add(nameTb);

            row.Child = dock;
            row.MouseLeftButtonUp += (_, _) =>
            {
                if (dev.IsDefault) return;
                if (CoreAudio.SetDefaultOutputDevice(dev.Id))
                {
                    _isInitializing = true;
                    _systemInfo.Poll(forceAll: true);
                    RefreshState();
                    _isInitializing = false;
                    RefreshAudioOutputs();
                }
            };
            AudioOutputsListPanel.Children.Add(row);
        }
    }

    private void AudioOutputSelectorHeader_Click(object sender, MouseButtonEventArgs e)
    {
        bool show = AudioOutputsListPanel.Visibility != Visibility.Visible;
        if (show) RefreshAudioOutputs();
        AudioOutputsListPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        AudioOutputChevron.Text = show ? "▴" : "▾";
    }

    private void RefreshState()
    {
        var snap = _systemInfo.Current;

        // Network
        WifiStatusText.Text = snap.IsNetworkConnected ? snap.NetworkName : "Sin red";
        WifiBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
            snap.IsNetworkConnected ? "AccentBrush" : "HoverPillBrush");

        // Theme
        bool isDark = _themeService.IsDark;
        ThemeModeText.Text = isDark ? "Modo Oscuro" : "Modo Claro";
        ThemeIconText.Text = isDark ? "☾" : "☀";
        ThemeBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
            isDark ? "AccentBrush" : "HoverPillBrush");

        // Windows Taskbar
        bool hidden = _taskbarService.IsTaskbarHidden;
        TaskbarStateText.Text = hidden ? "Oculta" : "Visible";
        TaskbarBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
            hidden ? "AccentBrush" : "HoverPillBrush");

        // Dock Magnification
        bool mag = _configService.Config.DockMagnification;
        MagStateText.Text = mag ? "Activado" : "Desactivado";
        MagBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
            mag ? "AccentBrush" : "HoverPillBrush");

        // Dock Auto-Hide
        bool autoHide = _configService.Config.DockAutoHide;
        AutoHideStateText.Text = autoHide ? "Activado" : "Desactivado";
        AutoHideBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
            autoHide ? "AccentBrush" : "HoverPillBrush");

        // TopBar & Bottom-Right Status Island
        bool showTop = _configService.Config.ShowTopBar;
        TopBarStateText.Text = showTop ? "Visible" : "Oculta";
        TopBarBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
            showTop ? "AccentBrush" : "HoverPillBrush");

        bool showIsland = _configService.Config.ShowBottomStatusIsland;
        BottomIslandStateText.Text = showIsland ? "Visible" : "Oculto";
        BottomIslandBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
            showIsland ? "AccentBrush" : "HoverPillBrush");

        bool allMons = _configService.Config.ShowOnAllMonitors;
        int screenCount = System.Windows.Forms.Screen.AllScreens.Length;
        AllMonitorsStateText.Text = allMons ? $"Activado ({screenCount})" : "Solo principal";
        AllMonitorsBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
            allMons ? "AccentBrush" : "HoverPillBrush");

        // Sound
        VolumeSlider.Value = snap.VolumePercent;
        VolumeValueText.Text = snap.IsMuted ? "Silencio" : $"{snap.VolumePercent}%";
        MuteButton.Content = snap.IsMuted || snap.VolumePercent == 0 ? "🔇" : "🔊";
    }

    private void ThemeTile_Click(object sender, MouseButtonEventArgs e)
    {
        bool nextDark = !_themeService.IsDark;
        _configService.Config.IsDarkTheme = nextDark;
        _themeService.ApplyTheme(nextDark);
        _configService.Save();
        RefreshState();
    }

    private void TaskbarTile_Click(object sender, MouseButtonEventArgs e)
    {
        _taskbarService.ToggleTaskbar();
        _configService.Config.HideWindowsTaskbar = _taskbarService.IsTaskbarHidden;
        _configService.Save();
        RefreshState();
    }

    private void MagnificationTile_Click(object sender, MouseButtonEventArgs e)
    {
        _configService.Config.DockMagnification = !_configService.Config.DockMagnification;
        _configService.Save();
        RefreshState();
    }

    private void AutoHideTile_Click(object sender, MouseButtonEventArgs e)
    {
        _configService.Config.DockAutoHide = !_configService.Config.DockAutoHide;
        _configService.Save();
        RefreshState();
    }

    private void TopBarTile_Click(object sender, MouseButtonEventArgs e)
    {
        _configService.Config.ShowTopBar = !_configService.Config.ShowTopBar;
        _configService.Save();
        RefreshState();
    }

    private void BottomIslandTile_Click(object sender, MouseButtonEventArgs e)
    {
        _configService.Config.ShowBottomStatusIsland = !_configService.Config.ShowBottomStatusIsland;
        _configService.Save();
        RefreshState();
    }

    private void AllMonitorsTile_Click(object sender, MouseButtonEventArgs e)
    {
        _configService.Config.ShowOnAllMonitors = !_configService.Config.ShowOnAllMonitors;
        _configService.Save();
        RefreshState();
    }

    private void WifiTile_Click(object sender, MouseButtonEventArgs e)
    {
        var sc = _screen; int ax = _anchorPhysX; int ay = _anchorPhysY; bool above = _anchorAbove;
        SafeClose();
        var flyout = new NetworkFlyoutWindow(_systemInfo, sc, ax, ay, above);
        flyout.Show();
        flyout.Activate();
    }

    private void BluetoothTile_Click(object sender, MouseButtonEventArgs e)
    {
        var sc = _screen; int ax = _anchorPhysX; int ay = _anchorPhysY; bool above = _anchorAbove;
        SafeClose();
        var flyout = new BluetoothFlyoutWindow(sc, ax, ay, above);
        flyout.Show();
        flyout.Activate();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;
        int pct = (int)Math.Round(e.NewValue);
        CoreAudio.SetVolumePercent(pct);
        VolumeValueText.Text = $"{pct}%";
        MuteButton.Content = pct == 0 ? "🔇" : "🔊";
        _systemInfo.Poll();
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        bool muted = CoreAudio.ToggleMute();
        _systemInfo.Poll();
        VolumeValueText.Text = muted ? "Silencio" : $"{(int)VolumeSlider.Value}%";
        MuteButton.Content = muted ? "🔇" : "🔊";
    }

    private void BrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BrightnessValueText is not null)
            BrightnessValueText.Text = $"{(int)Math.Round(e.NewValue)}%";
    }

    private void BrightnessSlider_Commit(object sender, MouseButtonEventArgs e)
    {
        SystemInfoService.SetBrightnessAsync((int)Math.Round(BrightnessSlider.Value));
    }

    private void ScreenshotButton_Click(object sender, RoutedEventArgs e)
    {
        SafeClose();
        Win32.TriggerShortcutWinShiftS();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        SafeClose();
        SettingsRequested?.Invoke();
    }

    private void LockButton_Click(object sender, RoutedEventArgs e)
    {
        SafeClose();
        Win32.LockWorkStation();
    }

    private static void OpenSettingsUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = uri, UseShellExecute = true });
        }
        catch { }
    }

    private void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        try { Opacity = 0; Hide(); Close(); } catch { }
    }
}
