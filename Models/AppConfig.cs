namespace MacBar.Models;

public class PinnedAppConfig
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Arguments { get; set; } = "";
}

public class AppConfig
{
    public bool IsDarkTheme { get; set; } = true;
    public bool HideWindowsTaskbar { get; set; } = true;
    public bool ShowTopBar { get; set; } = true;
    public bool ShowBottomStatusIsland { get; set; } = true;
    public bool ShowBottomStatsWidget { get; set; } = true;
    public bool ShowOnAllMonitors { get; set; } = true;
    public bool ShowDockAppLauncher { get; set; } = true;
    public bool ShowDockVirtualDesktops { get; set; } = true;
    public bool DockAutoHide { get; set; } = false;
    public bool DockMagnification { get; set; } = true;
    public bool EnableMinimizeAnimation { get; set; } = true;
    public double DockIconSize { get; set; } = 46;
    public double DockMaxScale { get; set; } = 1.5;
    public double DockCornerRadius { get; set; } = 10;
    public double TopBarHeight { get; set; } = 30;
    public bool StartWithWindows { get; set; } = false;
    public List<PinnedAppConfig> PinnedApps { get; set; } = [];
}
