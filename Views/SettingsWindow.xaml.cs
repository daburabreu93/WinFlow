using System.IO;
using System.Windows;
using System.Windows.Interop;
using MacBar.Models;
using MacBar.Native;
using MacBar.Services;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace MacBar.Views;

public partial class SettingsWindow : Window
{
    private readonly AppConfigService _configService;
    private readonly ThemeService _themeService;
    private readonly TaskbarService _taskbarService;
    private bool _loading = true;

    public SettingsWindow(
        AppConfigService configService,
        ThemeService themeService,
        TaskbarService taskbarService)
    {
        InitializeComponent();

        _configService = configService;
        _themeService = themeService;
        _taskbarService = taskbarService;
        Icon = IconHelper.GetAppLogoIcon();

        SourceInitialized += (_, _) => UpdateTitleBarTheme();
        _themeService.ThemeChanged += _ => Dispatcher.BeginInvoke(UpdateTitleBarTheme);

        LoadFromConfig();
        _loading = false;
    }

    private void UpdateTitleBarTheme()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            int darkVal = _themeService.IsDark ? 1 : 0;
            Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));
        }
    }

    private void LoadFromConfig()
    {
        var cfg = _configService.Config;
        HideTaskbarCheck.IsChecked = cfg.HideWindowsTaskbar;
        ShowTopBarCheck.IsChecked = cfg.ShowTopBar;
        ShowBottomIslandCheck.IsChecked = cfg.ShowBottomStatusIsland;
        ShowBottomStatsCheck.IsChecked = cfg.ShowBottomStatsWidget;
        ShowOnAllMonitorsCheck.IsChecked = cfg.ShowOnAllMonitors;
        StartWithWindowsCheck.IsChecked = cfg.StartWithWindows;
        MagnificationCheck.IsChecked = cfg.DockMagnification;
        MinimizeAnimCheck.IsChecked = cfg.EnableMinimizeAnimation;
        AutoHideDockCheck.IsChecked = cfg.DockAutoHide;
        ShowDockAppLauncherCheck.IsChecked = cfg.ShowDockAppLauncher;
        ShowDockVirtualDesktopsCheck.IsChecked = cfg.ShowDockVirtualDesktops;
        IconSizeSlider.Value = Math.Clamp(cfg.DockIconSize, 36, 64);
        MaxScaleSlider.Value = Math.Clamp(cfg.DockMaxScale, 1.1, 1.75);
        CornerRadiusSlider.Value = Math.Clamp(cfg.DockCornerRadius, 4, 22);
        IconSizeLabel.Text = $"{(int)IconSizeSlider.Value} px";
        MaxScaleLabel.Text = $"{MaxScaleSlider.Value:0.00}x";
        CornerRadiusLabel.Text = $"{(int)CornerRadiusSlider.Value} px";

        RefreshPinnedList();
        UpdateThemeButtons();
    }

    private void UpdateThemeButtons()
    {
        DarkThemeBtn.SetResourceReference(System.Windows.Controls.Button.BackgroundProperty,
            _themeService.IsDark ? "AccentBrush" : "HoverPillBrush");
        LightThemeBtn.SetResourceReference(System.Windows.Controls.Button.BackgroundProperty,
            !_themeService.IsDark ? "AccentBrush" : "HoverPillBrush");
    }

    private void RefreshPinnedList()
    {
        PinnedAppsList.ItemsSource = null;
        PinnedAppsList.ItemsSource = _configService.Config.PinnedApps;
    }

    private void DarkThemeBtn_Click(object sender, RoutedEventArgs e)
    {
        _configService.Config.IsDarkTheme = true;
        _themeService.ApplyTheme(true);
        _configService.Save();
        UpdateThemeButtons();
    }

    private void LightThemeBtn_Click(object sender, RoutedEventArgs e)
    {
        _configService.Config.IsDarkTheme = false;
        _themeService.ApplyTheme(false);
        _configService.Save();
        UpdateThemeButtons();
    }

    private void OptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var cfg = _configService.Config;
        cfg.HideWindowsTaskbar = HideTaskbarCheck.IsChecked == true;
        cfg.ShowTopBar = ShowTopBarCheck.IsChecked == true;
        cfg.ShowBottomStatusIsland = ShowBottomIslandCheck.IsChecked == true;
        cfg.ShowBottomStatsWidget = ShowBottomStatsCheck.IsChecked == true;
        cfg.ShowOnAllMonitors = ShowOnAllMonitorsCheck.IsChecked == true;
        cfg.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        cfg.DockMagnification = MagnificationCheck.IsChecked == true;
        cfg.EnableMinimizeAnimation = MinimizeAnimCheck.IsChecked == true;
        cfg.DockAutoHide = AutoHideDockCheck.IsChecked == true;
        cfg.ShowDockAppLauncher = ShowDockAppLauncherCheck.IsChecked == true;
        cfg.ShowDockVirtualDesktops = ShowDockVirtualDesktopsCheck.IsChecked == true;

        _taskbarService.SetTaskbarHidden(cfg.HideWindowsTaskbar);
        _configService.Save();
    }

    private void SliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _configService.Config.DockIconSize = IconSizeSlider.Value;
        _configService.Config.DockMaxScale = MaxScaleSlider.Value;
        _configService.Config.DockCornerRadius = CornerRadiusSlider.Value;
        IconSizeLabel.Text = $"{(int)IconSizeSlider.Value} px";
        MaxScaleLabel.Text = $"{MaxScaleSlider.Value:0.00}x";
        CornerRadiusLabel.Text = $"{(int)CornerRadiusSlider.Value} px";
        _configService.Save();
    }

    private void AddPinnedApp_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Seleccionar aplicación para anclar al Dock",
            Filter = "Aplicaciones y accesos directos (*.exe;*.lnk)|*.exe;*.lnk|Todos los archivos (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            string name = Path.GetFileNameWithoutExtension(dlg.FileName);
            _configService.PinApp(name, dlg.FileName);
            RefreshPinnedList();
        }
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (PinnedAppsList.SelectedItem is PinnedAppConfig app)
        {
            _configService.MovePinnedApp(app.Path, -1);
            RefreshPinnedList();
            PinnedAppsList.SelectedItem = app;
        }
    }

    private void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (PinnedAppsList.SelectedItem is PinnedAppConfig app)
        {
            _configService.MovePinnedApp(app.Path, 1);
            RefreshPinnedList();
            PinnedAppsList.SelectedItem = app;
        }
    }

    private void RemovePinned_Click(object sender, RoutedEventArgs e)
    {
        if (PinnedAppsList.SelectedItem is PinnedAppConfig app)
        {
            _configService.UnpinApp(app.Path);
            RefreshPinnedList();
        }
    }

    private void OpenGitHub_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://github.com/daburabreu93/WinFlow",
                UseShellExecute = true
            });
        }
        catch { }
    }
}
