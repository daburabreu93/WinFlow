using System.Windows.Media;

namespace MacBar.Models;

public enum DockItemKind
{
    StartButton,
    AppLauncher,
    TaskView,
    App,
    Separator,
    RecycleBin
}

public class DockWindowEntry
{
    public IntPtr Handle { get; set; }
    public string Title { get; set; } = "";
    public bool IsActive { get; set; }
    public bool IsMinimized { get; set; }
}

public class DockItem
{
    public DockItemKind Kind { get; set; } = DockItemKind.App;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ExecutablePath { get; set; } = "";
    public string Arguments { get; set; } = "";
    public bool IsPinned { get; set; }
    public bool IsRunning { get; set; }
    public bool IsActive { get; set; }
    public List<IntPtr> WindowHandles { get; set; } = [];
    public List<DockWindowEntry> Windows { get; set; } = [];
    public ImageSource? Icon { get; set; }
    public long RecycleBinItemCount { get; set; }
}

public class ActiveWindowInfo
{
    public IntPtr Handle { get; set; }
    public string AppName { get; set; } = "Escritorio";
    public string WindowTitle { get; set; } = "";
    public string ExecutablePath { get; set; } = "";
    public uint ProcessId { get; set; }
    public ImageSource? Icon { get; set; }
}

public class SpotlightItem
{
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Path { get; set; } = "";
    public string Category { get; set; } = "Aplicación";
    public ImageSource? Icon { get; set; }
    public Action? CustomAction { get; set; }
}
