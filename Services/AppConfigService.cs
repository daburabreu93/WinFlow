using System.IO;
using System.Text.Json;
using MacBar.Models;
using Microsoft.Win32;

namespace MacBar.Services;

public class AppConfigService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRunName = "WinFlow";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string ConfigDirectory { get; }
    public string ConfigPath { get; }
    public AppConfig Config { get; private set; } = new();

    public event Action? ConfigChanged;

    public AppConfigService()
    {
        ConfigDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WinFlow");
        ConfigPath = Path.Combine(ConfigDirectory, "config.json");
        Load();
    }

    public void Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var loaded = JsonSerializer.Deserialize<AppConfig>(json);
                if (loaded is not null)
                {
                    Config = loaded;
                    if (Config.PinnedApps.Count == 0)
                        Config.PinnedApps = DiscoverDefaultPinnedApps();
                    return;
                }
            }
        }
        catch { }

        Config = new AppConfig
        {
            IsDarkTheme = true,
            HideWindowsTaskbar = true,
            DockAutoHide = false,
            DockMagnification = true,
            DockIconSize = 46,
            DockMaxScale = 1.5,
            TopBarHeight = 30,
            StartWithWindows = false,
            PinnedApps = DiscoverDefaultPinnedApps()
        };
        Save();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            string json = JsonSerializer.Serialize(Config, JsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch { }

        ApplyStartupRegistration(Config.StartWithWindows);
        ConfigChanged?.Invoke();
    }

    public bool IsPinned(string exePath, string arguments = "")
    {
        return Config.PinnedApps.Any(p =>
            string.Equals(p.Path, exePath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p.Arguments ?? "", arguments ?? "", StringComparison.OrdinalIgnoreCase));
    }

    public void PinApp(string name, string exePath, string arguments = "")
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        if (IsPinned(exePath, arguments))
            return;

        Config.PinnedApps.Add(new PinnedAppConfig
        {
            Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(exePath) : name,
            Path = exePath,
            Arguments = arguments
        });
        Save();
    }

    public void UnpinApp(string exePath, string arguments = "")
    {
        int removed = Config.PinnedApps.RemoveAll(p =>
            string.Equals(p.Path, exePath, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(arguments) || string.Equals(p.Arguments ?? "", arguments, StringComparison.OrdinalIgnoreCase)));
        if (removed > 0) Save();
    }

    public void MovePinnedApp(string exePath, int delta, string arguments = "")
    {
        int idx = Config.PinnedApps.FindIndex(p =>
            string.Equals(p.Path, exePath, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(arguments) || string.Equals(p.Arguments ?? "", arguments, StringComparison.OrdinalIgnoreCase)));
        if (idx < 0) return;
        int target = Math.Clamp(idx + delta, 0, Config.PinnedApps.Count - 1);
        if (target == idx) return;

        var item = Config.PinnedApps[idx];
        Config.PinnedApps.RemoveAt(idx);
        Config.PinnedApps.Insert(target, item);
        Save();
    }

    public void ReorderPinnedAppSilent(int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || fromIndex >= Config.PinnedApps.Count) return;
        if (toIndex < 0 || toIndex >= Config.PinnedApps.Count) return;
        if (fromIndex == toIndex) return;

        var item = Config.PinnedApps[fromIndex];
        Config.PinnedApps.RemoveAt(fromIndex);
        Config.PinnedApps.Insert(toIndex, item);
    }

    private static void ApplyStartupRegistration(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;
            if (enable)
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                    key.SetValue(AppRunName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(AppRunName, throwOnMissingValue: false);
            }
        }
        catch { }
    }

    private static List<PinnedAppConfig> DiscoverDefaultPinnedApps()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        var candidates = new (string Name, string[] Paths)[]
        {
            ("Explorador", [Path.Combine(winDir, "explorer.exe")]),
            ("Brave", [
                Path.Combine(programFiles, @"BraveSoftware\Brave-Browser\Application\brave.exe"),
                Path.Combine(localAppData, @"BraveSoftware\Brave-Browser\Application\brave.exe")
            ]),
            ("Chrome", [
                Path.Combine(programFiles, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(programFilesX86, @"Google\Chrome\Application\chrome.exe")
            ]),
            ("Edge", [
                Path.Combine(programFilesX86, @"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(programFiles, @"Microsoft\Edge\Application\msedge.exe")
            ]),
            ("VS Code", [
                Path.Combine(localAppData, @"Programs\Microsoft VS Code\Code.exe"),
                Path.Combine(programFiles, @"Microsoft VS Code\Code.exe")
            ]),
            ("Antigravity", [
                Path.Combine(localAppData, @"Programs\Antigravity\Antigravity.exe"),
                Path.Combine(localAppData, @"Antigravity\Antigravity.exe")
            ]),
            ("Terminal", [
                Path.Combine(localAppData, @"Microsoft\WindowsApps\wt.exe"),
                Path.Combine(winDir, @"System32\WindowsPowerShell\v1.0\powershell.exe")
            ]),
            ("Bloc de notas", [
                Path.Combine(localAppData, @"Microsoft\WindowsApps\notepad.exe"),
                Path.Combine(winDir, @"System32\notepad.exe")
            ]),
            ("Spotify", [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Spotify\Spotify.exe")
            ]),
            ("Discord", [
                Path.Combine(localAppData, @"Discord\Update.exe")
            ])
        };

        var result = new List<PinnedAppConfig>();
        bool hasBrowser = false;

        foreach (var (name, paths) in candidates)
        {
            if (name is "Edge" && hasBrowser) continue; // avoid cluttering if Brave/Chrome already found

            string? match = paths.FirstOrDefault(File.Exists);
            if (match is not null)
            {
                if (name is "Brave" or "Chrome") hasBrowser = true;
                string args = name == "Discord" ? "--processStart Discord.exe" : "";
                result.Add(new PinnedAppConfig { Name = name, Path = match, Arguments = args });
            }
        }

        return result;
    }
}
