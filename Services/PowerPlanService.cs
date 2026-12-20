using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using MacBar.Native;

namespace MacBar.Services;

public class PowerPlanInfo
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsActive { get; set; }
}

public static class PowerPlanService
{
    private static readonly Regex PlanRegex = new(
        @"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\s*\((.+?)\)\s*(\*?)",
        RegexOptions.Compiled);

    public static List<PowerPlanInfo> GetPowerPlans()
    {
        var list = new List<PowerPlanInfo>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powercfg.exe",
                Arguments = "/list",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return list;
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(2000);

            foreach (string line in output.Split('\n'))
            {
                var m = PlanRegex.Match(line);
                if (m.Success)
                {
                    list.Add(new PowerPlanInfo
                    {
                        Guid = m.Groups[1].Value,
                        Name = m.Groups[2].Value.Trim(),
                        IsActive = m.Groups[3].Value == "*"
                    });
                }
            }
        }
        catch { }

        return list;
    }

    public static void SetActivePlan(string guid)
    {
        if (string.IsNullOrWhiteSpace(guid)) return;
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "powercfg.exe",
                Arguments = $"/setactive {guid}",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            proc?.WaitForExit(1500);
        }
        catch { }
    }

    public static string GetBatteryTimeRemainingText()
    {
        if (!Win32.GetSystemPowerStatus(out var st)) return "";
        if (st.ACLineStatus == 1) return "Conectado a corriente";
        if (st.BatteryLifeTime > 0 && st.BatteryLifeTime < 86400 * 3)
        {
            var ts = TimeSpan.FromSeconds(st.BatteryLifeTime);
            return ts.Hours > 0
                ? $"~{ts.Hours} h {ts.Minutes} min restantes"
                : $"~{ts.Minutes} min restantes";
        }
        return "En batería";
    }
}
