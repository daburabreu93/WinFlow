using System.Globalization;
using MacBar.Native;
using Microsoft.Win32;

namespace MacBar.Services;

public sealed class InputLanguageItem
{
    public IntPtr Hkl { get; init; }
    public string ShortCode { get; init; } = "ESP";        // e.g. "ESP", "ENG"
    public string SubCode { get; init; } = "";             // e.g. "INTL", "LAT", "US" (shown when multiple layouts share ShortCode)
    public string LanguageName { get; init; } = "";        // e.g. "Español (México)"
    public string LayoutName { get; init; } = "";          // e.g. "Estados Unidos - Internacional"
    public bool IsActive { get; init; }
}

/// <summary>
/// Reads and switches Windows keyboard input layouts natively via GetKeyboardLayoutList,
/// GetKeyboardLayout, and WM_INPUTLANGCHANGEREQUEST without touching Win+Space hooks.
/// </summary>
public static class InputLanguageService
{
    private static readonly uint OwnPid = (uint)Environment.ProcessId;
    private static IntPtr _lastExternalHwnd = IntPtr.Zero;
    private static Dictionary<string, string>? _layoutTextCache;
    private static Dictionary<string, string>? _layoutIdToKlidCache;

    /// <summary>
    /// Tracks the last non-WinFlow foreground window so clicking WinFlow's language pill
    /// still reflects and switches the real app you were typing in.
    /// </summary>
    public static IntPtr GetTargetExternalWindow()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg != IntPtr.Zero && Win32.IsWindow(fg))
        {
            Win32.GetWindowThreadProcessId(fg, out uint pid);
            if (pid != 0 && pid != OwnPid)
            {
                _lastExternalHwnd = fg;
                return fg;
            }
        }

        if (_lastExternalHwnd != IntPtr.Zero && Win32.IsWindow(_lastExternalHwnd))
            return _lastExternalHwnd;

        return IntPtr.Zero;
    }

    public static IntPtr GetActiveHkl()
    {
        IntPtr target = GetTargetExternalWindow();
        if (target != IntPtr.Zero)
        {
            uint tid = Win32.GetWindowThreadProcessId(target, out _);
            if (tid != 0)
            {
                IntPtr hkl = Win32.GetKeyboardLayout(tid);
                if (hkl != IntPtr.Zero) return hkl;
            }
        }
        return Win32.GetKeyboardLayout(0);
    }

    public static List<InputLanguageItem> GetInstalledLayouts()
    {
        var result = new List<InputLanguageItem>();
        try
        {
            int count = Win32.GetKeyboardLayoutList(0, null);
            if (count <= 0) return result;

            var hkls = new IntPtr[count];
            int actual = Win32.GetKeyboardLayoutList(count, hkls);
            IntPtr activeHkl = GetActiveHkl();

            // Count duplicates per 3-letter code so we know whether to show a distinguishing sub-tag (INTL / LAT)
            var shortCodes = new List<string>(actual);
            for (int i = 0; i < actual; i++)
            {
                int langId = (int)((ulong)hkls[i].ToInt64() & 0xFFFF);
                shortCodes.Add(GetShortLanguageCode(langId));
            }
            var codeCounts = shortCodes
                .GroupBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < actual; i++)
            {
                IntPtr hkl = hkls[i];
                ulong raw = (ulong)hkl.ToInt64();
                int langId = (int)(raw & 0xFFFF);
                uint devId = (uint)((raw >> 16) & 0xFFFF);

                string langName = GetCultureDisplayName(langId);
                string shortCode = shortCodes[i];
                string layoutName = ResolveKeyboardLayoutName(langId, devId);
                bool hasDup = codeCounts.TryGetValue(shortCode, out int c) && c > 1;
                string subCode = hasDup ? BuildCompactSubCode(layoutName, langId) : "";

                result.Add(new InputLanguageItem
                {
                    Hkl = hkl,
                    ShortCode = shortCode,
                    SubCode = subCode,
                    LanguageName = langName,
                    LayoutName = layoutName,
                    IsActive = hkl == activeHkl
                });
            }

            if (result.Count > 0 && !result.Any(x => x.IsActive))
            {
                // Fallback match by low word if high word differs
                int activeLang = (int)((ulong)activeHkl.ToInt64() & 0xFFFF);
                int idx = result.FindIndex(x => (int)((ulong)x.Hkl.ToInt64() & 0xFFFF) == activeLang);
                if (idx >= 0)
                {
                    var old = result[idx];
                    result[idx] = new InputLanguageItem
                    {
                        Hkl = old.Hkl,
                        ShortCode = old.ShortCode,
                        SubCode = old.SubCode,
                        LanguageName = old.LanguageName,
                        LayoutName = old.LayoutName,
                        IsActive = true
                    };
                }
            }
        }
        catch { }

        return result;
    }

    public static InputLanguageItem? GetActiveLayoutInfo()
    {
        var all = GetInstalledLayouts();
        return all.FirstOrDefault(x => x.IsActive) ?? all.FirstOrDefault();
    }

    public static void SwitchToLayout(IntPtr targetHkl)
    {
        if (targetHkl == IntPtr.Zero) return;
        try
        {
            Win32.ActivateKeyboardLayout(targetHkl, Win32.KLF_SETFORPROCESS);

            IntPtr target = GetTargetExternalWindow();
            if (target != IntPtr.Zero)
            {
                Win32.SetForegroundWindow(target);
                Win32.PostMessage(target, Win32.WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, targetHkl);
            }
            else
            {
                // Fallback broadcast to shell/foreground
                IntPtr fg = Win32.GetForegroundWindow();
                if (fg != IntPtr.Zero)
                    Win32.PostMessage(fg, Win32.WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, targetHkl);
            }
        }
        catch { }
    }

    public static void CycleLayout(bool next = true)
    {
        var list = GetInstalledLayouts();
        if (list.Count <= 1) return;

        int cur = list.FindIndex(x => x.IsActive);
        if (cur < 0) cur = 0;
        int nextIdx = (cur + (next ? 1 : -1) + list.Count) % list.Count;
        SwitchToLayout(list[nextIdx].Hkl);
    }

    private static string GetCultureDisplayName(int langId)
    {
        try
        {
            var ci = CultureInfo.GetCultureInfo(langId);
            string name = ci.DisplayName;
            return string.IsNullOrEmpty(name) ? $"0x{langId:X4}" : char.ToUpper(name[0], ci) + name[1..];
        }
        catch
        {
            return $"0x{langId:X4}";
        }
    }

    private static string GetShortLanguageCode(int langId)
    {
        try
        {
            var ci = CultureInfo.GetCultureInfo(langId);
            return ci.TwoLetterISOLanguageName.ToUpperInvariant() switch
            {
                "ES" => "ESP",
                "EN" => "ENG",
                "PT" => "POR",
                "FR" => "FRA",
                "DE" => "DEU",
                "IT" => "ITA",
                "JA" => "JPN",
                "ZH" => "CHS",
                "KO" => "KOR",
                "RU" => "RUS",
                _ => ci.ThreeLetterWindowsLanguageName.ToUpperInvariant()
            };
        }
        catch
        {
            return "IDM";
        }
    }

    private static string BuildCompactSubCode(string layoutName, int langId)
    {
        if (layoutName.Contains("Internacional", StringComparison.OrdinalIgnoreCase) ||
            layoutName.Contains("International", StringComparison.OrdinalIgnoreCase))
            return "INTL";

        if (layoutName.Contains("Latino", StringComparison.OrdinalIgnoreCase))
            return "LAT";

        if (layoutName.Contains("Estados Unidos", StringComparison.OrdinalIgnoreCase) ||
            layoutName.Contains("United States", StringComparison.OrdinalIgnoreCase) ||
            layoutName.Equals("US", StringComparison.OrdinalIgnoreCase))
            return "US";

        if (layoutName.Contains("España", StringComparison.OrdinalIgnoreCase) ||
            layoutName.Contains("Spanish", StringComparison.OrdinalIgnoreCase))
            return "ES";

        try
        {
            var ci = CultureInfo.GetCultureInfo(langId);
            var region = new RegionInfo(ci.Name);
            return region.TwoLetterISORegionName.ToUpperInvariant();
        }
        catch
        {
            return layoutName.Length >= 3 ? layoutName[..3].ToUpperInvariant() : layoutName.ToUpperInvariant();
        }
    }

    private static string ResolveKeyboardLayoutName(int langId, uint devId)
    {
        EnsureLayoutRegistryCache();

        string? klid = null;

        // Case 1: High word 0xFxxx encodes a Layout Id (e.g. 0xF001 -> Layout Id "0001" -> KLID "00020409")
        if ((devId & 0xF000) == 0xF000)
        {
            string layoutIdHex = (devId & 0x0FFF).ToString("X4");
            if (_layoutIdToKlidCache!.TryGetValue(layoutIdHex, out string? mappedKlid))
                klid = mappedKlid;
        }
        else if (devId != 0)
        {
            klid = devId.ToString("X8");
        }

        // Fallback: check HKCU\Keyboard Layout\Substitutes for this langId
        if (string.IsNullOrEmpty(klid))
        {
            try
            {
                using var subKey = Registry.CurrentUser.OpenSubKey(@"Keyboard Layout\Substitutes");
                string langHex = langId.ToString("x8");
                if (subKey?.GetValue(langHex) is string subVal && !string.IsNullOrWhiteSpace(subVal))
                    klid = subVal;
            }
            catch { }
        }

        klid ??= langId.ToString("X8");

        if (_layoutTextCache!.TryGetValue(klid, out string? name) && !string.IsNullOrWhiteSpace(name))
            return name;

        return GetCultureDisplayName(langId);
    }

    private static void EnsureLayoutRegistryCache()
    {
        if (_layoutTextCache is not null && _layoutIdToKlidCache is not null)
            return;

        _layoutTextCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _layoutIdToKlidCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var layoutsKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Keyboard Layouts");
            if (layoutsKey is null) return;

            foreach (string subName in layoutsKey.GetSubKeyNames())
            {
                try
                {
                    using var k = layoutsKey.OpenSubKey(subName);
                    if (k is null) continue;

                    string? text = k.GetValue("Layout Text") as string;
                    if (!string.IsNullOrWhiteSpace(text))
                        _layoutTextCache[subName] = text;

                    string? layoutId = k.GetValue("Layout Id") as string;
                    if (!string.IsNullOrWhiteSpace(layoutId) && !_layoutIdToKlidCache.ContainsKey(layoutId))
                        _layoutIdToKlidCache[layoutId] = subName;
                }
                catch { }
            }
        }
        catch { }
    }
}
