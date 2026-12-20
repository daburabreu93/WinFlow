using System.Windows;
using System.Windows.Media;
using MediaColor = System.Windows.Media.Color;

namespace MacBar.Services;

public class ThemeService
{
    public bool IsDark { get; private set; } = true;

    public event Action<bool>? ThemeChanged;

    public void ApplyTheme(bool isDark)
    {
        IsDark = isDark;
        var res = System.Windows.Application.Current.Resources;

        if (isDark)
        {
            // Windows 11 Fluent Dark Glass palette
            SetBrush(res, "TopBarBackgroundBrush", MediaColor.FromArgb(0x46, 0x16, 0x18, 0x1F));
            SetBrush(res, "TopBarBorderBrush", MediaColor.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
            SetGradientBrush(res, "DockBackgroundBrush",
                MediaColor.FromArgb(0xCC, 0x20, 0x22, 0x2A),
                MediaColor.FromArgb(0xD8, 0x17, 0x19, 0x20));
            SetGradientBrush(res, "DockInnerHighlightBrush",
                MediaColor.FromArgb(0x46, 0xFF, 0xFF, 0xFF),
                MediaColor.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "DockOuterBorderBrush", MediaColor.FromArgb(0x70, 0x00, 0x00, 0x00));
            SetBrush(res, "PopupBackgroundBrush", MediaColor.FromArgb(0xDC, 0x1E, 0x1E, 0x24));
            SetBrush(res, "PopupBorderBrush", MediaColor.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "CardBackgroundBrush", MediaColor.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "CardHoverBrush", MediaColor.FromArgb(0x32, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "PrimaryTextBrush", MediaColor.FromArgb(0xF5, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "SecondaryTextBrush", MediaColor.FromArgb(0xAA, 0xEB, 0xEB, 0xF5));
            SetBrush(res, "HoverPillBrush", MediaColor.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "DividerBrush", MediaColor.FromArgb(0x34, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "ActiveDotBrush", MediaColor.FromArgb(0xE8, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "AccentBrush", MediaColor.FromArgb(0xFF, 0x0A, 0x84, 0xFF));
            SetBrush(res, "AccentSoftBrush", MediaColor.FromArgb(0x38, 0x0A, 0x84, 0xFF));
            SetBrush(res, "TooltipBackgroundBrush", MediaColor.FromArgb(0xE8, 0x24, 0x24, 0x2B));
            SetBrush(res, "TooltipBorderBrush", MediaColor.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "SliderTrackBrush", MediaColor.FromArgb(0x34, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "SliderFillBrush", MediaColor.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "SettingsWindowBgBrush", MediaColor.FromArgb(0xFF, 0x1C, 0x1C, 0x1E));
            SetBrush(res, "SettingsSidebarBgBrush", MediaColor.FromArgb(0xFF, 0x24, 0x24, 0x28));
            SetBrush(res, "DangerBrush", MediaColor.FromArgb(0xFF, 0xFF, 0x45, 0x3A));
            SetBrush(res, "SuccessBrush", MediaColor.FromArgb(0xFF, 0x30, 0xD1, 0x58));
        }
        else
        {
            // Windows 11 Fluent Light Glass palette
            SetBrush(res, "TopBarBackgroundBrush", MediaColor.FromArgb(0x5A, 0xF5, 0xF6, 0xFA));
            SetBrush(res, "TopBarBorderBrush", MediaColor.FromArgb(0x20, 0x00, 0x00, 0x00));
            SetGradientBrush(res, "DockBackgroundBrush",
                MediaColor.FromArgb(0xD4, 0xF6, 0xF8, 0xFC),
                MediaColor.FromArgb(0xDE, 0xEB, 0xEE, 0xF5));
            SetGradientBrush(res, "DockInnerHighlightBrush",
                MediaColor.FromArgb(0xB8, 0xFF, 0xFF, 0xFF),
                MediaColor.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "DockOuterBorderBrush", MediaColor.FromArgb(0x2A, 0x00, 0x00, 0x00));
            SetBrush(res, "PopupBackgroundBrush", MediaColor.FromArgb(0xE6, 0xF6, 0xF6, 0xFA));
            SetBrush(res, "PopupBorderBrush", MediaColor.FromArgb(0x24, 0x00, 0x00, 0x00));
            SetBrush(res, "CardBackgroundBrush", MediaColor.FromArgb(0xA8, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "CardHoverBrush", MediaColor.FromArgb(0xDC, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "PrimaryTextBrush", MediaColor.FromArgb(0xEB, 0x11, 0x11, 0x14));
            SetBrush(res, "SecondaryTextBrush", MediaColor.FromArgb(0x9E, 0x3A, 0x3A, 0x42));
            SetBrush(res, "HoverPillBrush", MediaColor.FromArgb(0x18, 0x00, 0x00, 0x00));
            SetBrush(res, "DividerBrush", MediaColor.FromArgb(0x26, 0x00, 0x00, 0x00));
            SetBrush(res, "ActiveDotBrush", MediaColor.FromArgb(0xD8, 0x1C, 0x1C, 0x1E));
            SetBrush(res, "AccentBrush", MediaColor.FromArgb(0xFF, 0x00, 0x7A, 0xFF));
            SetBrush(res, "AccentSoftBrush", MediaColor.FromArgb(0x26, 0x00, 0x7A, 0xFF));
            SetBrush(res, "TooltipBackgroundBrush", MediaColor.FromArgb(0xEC, 0xF8, 0xF8, 0xFC));
            SetBrush(res, "TooltipBorderBrush", MediaColor.FromArgb(0x24, 0x00, 0x00, 0x00));
            SetBrush(res, "SliderTrackBrush", MediaColor.FromArgb(0x24, 0x00, 0x00, 0x00));
            SetBrush(res, "SliderFillBrush", MediaColor.FromArgb(0xFF, 0x00, 0x7A, 0xFF));
            SetBrush(res, "SettingsWindowBgBrush", MediaColor.FromArgb(0xFF, 0xF5, 0xF5, 0xF7));
            SetBrush(res, "SettingsSidebarBgBrush", MediaColor.FromArgb(0xFF, 0xEB, 0xEB, 0xF0));
            SetBrush(res, "DangerBrush", MediaColor.FromArgb(0xFF, 0xFF, 0x3B, 0x30));
            SetBrush(res, "SuccessBrush", MediaColor.FromArgb(0xFF, 0x34, 0xC7, 0x59));
        }

        ThemeChanged?.Invoke(isDark);
    }

    private static void SetBrush(ResourceDictionary res, string key, MediaColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        res[key] = brush;
    }

    private static void SetGradientBrush(ResourceDictionary res, string key, MediaColor topColor, MediaColor bottomColor)
    {
        var brush = new LinearGradientBrush(topColor, bottomColor, 90);
        brush.Freeze();
        res[key] = brush;
    }
}
