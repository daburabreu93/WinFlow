using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MacBar.Native;
using MacBar.Services;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfButton = System.Windows.Controls.Button;

namespace MacBar.Views;

/// <summary>
/// Sleek Windows 11 Fluent "Acerca de WinFlow" information & developer credits dialog.
/// </summary>
public class AboutWindow : Window
{
    private readonly ThemeService _themeService;
    private readonly System.Windows.Forms.Screen _screen;
    private IntPtr _hwnd;

    public AboutWindow(ThemeService themeService, System.Windows.Forms.Screen? targetScreen = null)
    {
        _themeService = themeService;
        _screen = targetScreen ?? (Win32.GetCursorPos(out var curPt)
            ? System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(curPt.X, curPt.Y))
            : System.Windows.Forms.Screen.PrimaryScreen!);

        Title = "Acerca de WinFlow";
        Icon = IconHelper.GetAppLogoIcon();
        Width = 410;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI");
        SetResourceReference(BackgroundProperty, "SettingsWindowBgBrush");
        SetResourceReference(ForegroundProperty, "PrimaryTextBrush");

        var root = new StackPanel { Margin = new Thickness(22, 20, 22, 20) };

        // Header: Fluent WinFlow emblem + Title + Version pill
        var header = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 16)
        };

        header.Children.Add(BuildWinFlowEmblem());

        var titleStack = new StackPanel
        {
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var titleRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        var appName = new TextBlock
        {
            Text = "WinFlow",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        appName.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        titleRow.Children.Add(appName);

        var versionBadge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(9, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        versionBadge.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
        var versionTxt = new TextBlock
        {
            Text = "v1.0.0",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold
        };
        versionTxt.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        versionBadge.Child = versionTxt;
        titleRow.Children.Add(versionBadge);

        titleStack.Children.Add(titleRow);

        var subtitle = new TextBlock
        {
            Text = "Barra superior y Dock Fluent para Windows 11",
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 0)
        };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        titleStack.Children.Add(subtitle);

        header.Children.Add(titleStack);
        root.Children.Add(header);

        // Info card
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 16)
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        var infoStack = new StackPanel();
        infoStack.Children.Add(MakeInfoRow("Desarrollado por", "Deivi Junior Abreu Abreu"));
        infoStack.Children.Add(MakeDivider());
        infoStack.Children.Add(MakeInfoRow("GitHub", "@daburabreu93"));
        infoStack.Children.Add(MakeDivider());
        infoStack.Children.Add(MakeInfoRow("Tecnología", "C# / WPF (.NET 10) · Nativo Win32"));
        infoStack.Children.Add(MakeDivider());
        infoStack.Children.Add(MakeInfoRow("Licencia", "MIT © 2026"));

        card.Child = infoStack;
        root.Children.Add(card);

        // Footer buttons
        var footer = new DockPanel();

        var closeBtn = MakeButton("Cerrar", isAccent: false, () => Close());
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);

        var githubBtn = MakeButton("Ver en GitHub ↗", isAccent: true, () =>
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "https://github.com/daburabreu93/WinFlow",
                    UseShellExecute = true
                });
            }
            catch { }
        });
        githubBtn.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        footer.Children.Add(githubBtn);

        root.Children.Add(footer);
        Content = root;

        MultiMonitorPopupPositioner.PrePlaceOnScreen(this, _screen, estimatedWidthDip: 410);

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            UpdateTitleBarTheme();
        };
        Loaded += (_, _) =>
        {
            CenterOnTargetScreen();
            Topmost = true;
            Activate();
            if (_hwnd != IntPtr.Zero)
            {
                Win32.BringWindowToTop(_hwnd);
                Win32.SetForegroundWindow(_hwnd);
            }
            Topmost = false;
        };
        _themeService.ThemeChanged += _ => Dispatcher.BeginInvoke(UpdateTitleBarTheme);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void CenterOnTargetScreen()
    {
        if (_hwnd == IntPtr.Zero) return;
        var (sx, sy) = Win32.GetScreenDpiScale(_screen);
        int wPx = (int)Math.Round(Math.Max(ActualWidth, 410) * sx);
        int hPx = (int)Math.Round(Math.Max(ActualHeight, 260) * sy);
        if (Win32.GetWindowRect(_hwnd, out var wr) && (wr.Right - wr.Left) > 50 && (wr.Bottom - wr.Top) > 50)
        {
            wPx = Math.Max(wPx, wr.Right - wr.Left);
            hPx = Math.Max(hPx, wr.Bottom - wr.Top);
        }
        int x = _screen.Bounds.Left + (_screen.Bounds.Width - wPx) / 2;
        int y = _screen.Bounds.Top + (_screen.Bounds.Height - hPx) / 2;
        Win32.SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOZORDER);
    }

    private void UpdateTitleBarTheme()
    {
        if (_hwnd == IntPtr.Zero) return;
        int darkVal = _themeService.IsDark ? 1 : 0;
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));
    }

    private static FrameworkElement BuildWinFlowEmblem()
    {
        var grid = new Grid { Width = 28, Height = 28 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3) });
        grid.RowDefinitions.Add(new RowDefinition());

        var p1 = MakePane(WpfColor.FromRgb(0x76, 0xD7, 0xFF), WpfColor.FromRgb(0x3B, 0xB2, 0xF6), new CornerRadius(3, 1, 1, 1));
        var p2 = MakePane(WpfColor.FromRgb(0x4F, 0xC1, 0xFF), WpfColor.FromRgb(0x1E, 0x96, 0xEB), new CornerRadius(1, 3, 1, 1));
        var p3 = MakePane(WpfColor.FromRgb(0x3B, 0xB2, 0xF6), WpfColor.FromRgb(0x0D, 0x7D, 0xD8), new CornerRadius(1, 1, 1, 3));
        var p4 = MakePane(WpfColor.FromRgb(0x1E, 0x96, 0xEB), WpfColor.FromRgb(0x00, 0x67, 0xC0), new CornerRadius(1, 1, 3, 1));

        Grid.SetRow(p1, 0); Grid.SetColumn(p1, 0);
        Grid.SetRow(p2, 0); Grid.SetColumn(p2, 2);
        Grid.SetRow(p3, 2); Grid.SetColumn(p3, 0);
        Grid.SetRow(p4, 2); Grid.SetColumn(p4, 2);

        grid.Children.Add(p1);
        grid.Children.Add(p2);
        grid.Children.Add(p3);
        grid.Children.Add(p4);

        return new Border
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(12),
            Background = new LinearGradientBrush(
                WpfColor.FromArgb(0x28, 0x60, 0xCD, 0xFF),
                WpfColor.FromArgb(0x16, 0x00, 0x78, 0xD4),
                90),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0x50, 0x76, 0xD7, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = grid
        };

        static Border MakePane(WpfColor c1, WpfColor c2, CornerRadius cr) => new()
        {
            CornerRadius = cr,
            Background = new LinearGradientBrush(c1, c2, 45)
        };
    }

    private static DockPanel MakeInfoRow(string label, string value)
    {
        var dp = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        var valTb = new TextBlock
        {
            Text = value,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        valTb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        DockPanel.SetDock(valTb, Dock.Right);
        dp.Children.Add(valTb);

        var lblTb = new TextBlock
        {
            Text = label,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        lblTb.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        dp.Children.Add(lblTb);
        return dp;
    }

    private static Border MakeDivider()
    {
        var b = new Border { Height = 1, Margin = new Thickness(0, 7, 0, 7) };
        b.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        return b;
    }

    private static WpfButton MakeButton(string text, bool isAccent, Action onClick)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = isAccent ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (isAccent) tb.Foreground = WpfBrushes.White;
        else tb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");

        var b = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 7, 14, 7),
            BorderThickness = new Thickness(isAccent ? 0 : 1),
            Child = tb
        };
        b.SetResourceReference(Border.BackgroundProperty, isAccent ? "AccentBrush" : "CardBackgroundBrush");
        if (!isAccent) b.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        var template = new ControlTemplate(typeof(WpfButton));
        template.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));

        var btn = new WpfButton
        {
            Content = b,
            Cursor = System.Windows.Input.Cursors.Hand,
            Template = template
        };
        btn.MouseEnter += (_, _) =>
        {
            if (isAccent) b.Opacity = 0.88;
            else b.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
        };
        btn.MouseLeave += (_, _) =>
        {
            if (isAccent) b.Opacity = 1.0;
            else b.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
