using System.IO;
using System.Windows.Threading;

namespace MacBar.Services;

/// <summary>
/// Watches Windows' native "User Pinned\TaskBar" folder so whenever the user chooses
/// "Anclar a la barra de tareas" from the native Windows 11 Start Menu, WinFlow
/// automatically pins that app to the Dock in real time.
/// </summary>
public class TaskbarPinSyncService : IDisposable
{
    private readonly AppConfigService _configService;
    private readonly Dispatcher _dispatcher;
    private FileSystemWatcher? _watcher;

    public TaskbarPinSyncService(AppConfigService configService, Dispatcher dispatcher)
    {
        _configService = configService;
        _dispatcher = dispatcher;
        StartWatching();
    }

    private void StartWatching()
    {
        try
        {
            string pinnedDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

            if (!Directory.Exists(pinnedDir)) return;

            _watcher = new FileSystemWatcher(pinnedDir, "*.lnk")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };

            _watcher.Created += OnShortcutAdded;
            _watcher.Renamed += OnShortcutAdded;
        }
        catch { }
    }

    private void OnShortcutAdded(object sender, FileSystemEventArgs e)
    {
        if (!e.FullPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return;

        // Wait briefly for Windows to finish writing the .lnk file
        Task.Delay(350).ContinueWith(_ =>
        {
            if (!File.Exists(e.FullPath)) return;
            string name = Path.GetFileNameWithoutExtension(e.FullPath);
            if (string.IsNullOrWhiteSpace(name)) return;

            _dispatcher.BeginInvoke(() =>
            {
                // Avoid duplicating an app already pinned under the same friendly name or path
                bool exists = _configService.Config.PinnedApps.Any(p =>
                    string.Equals(p.Path, e.FullPath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

                if (!exists)
                {
                    _configService.PinApp(name, e.FullPath);
                }
            });
        });
    }

    public void Dispose()
    {
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
    }
}
