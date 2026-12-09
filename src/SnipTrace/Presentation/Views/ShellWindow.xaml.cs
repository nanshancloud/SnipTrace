using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using SnipTrace.App.Infrastructure.Platform;
using SnipTrace.App.Presentation.Services;
using SnipTrace.App.Presentation.ViewModels;
using SnipTrace.Domain;

namespace SnipTrace.App.Presentation.Views;

public partial class ShellWindow : Window
{
    /// <summary>导航项：文案键 + 矢量图标键（图标定义在 Themes/Icons.xaml）。</summary>
    private static readonly (string Key, string LabelKey, string IconKey)[] NavDefinitions =
    {
        ("home", "截图", "Icon.Screenshot"),
        ("gif", "GIF", "Icon.Gif"),
        ("video", "录屏", "Icon.Video"),
        ("recent", "最近", "Icon.Recent"),
        ("settings", "设置", "Icon.Settings"),
        ("about", "关于", "Icon.About")
    };

    private readonly List<(RadioButton Button, TextBlock Label, string LabelKey)> _navButtons = new();
    private readonly List<(string LabelKey, TextBlock Label)> _navLabels = new();
    private HomeView? _home;
    private ModeView? _gifPage;
    private ModeView? _videoPage;
    private RecentView? _recentPage;
    private SettingsView? _settingsPage;
    private AboutView? _aboutPage;
    private string _currentKey = "home";
    private bool _restoringLayout;

    public ShellWindow()
    {
        InitializeComponent();
        BuildNavigation();
        LanguageManager.Changed += OnLanguageChanged;
        Closed += (_, _) => LanguageManager.Changed -= OnLanguageChanged;
        ApplyStoredLayout();
        Navigate("home");
        UpdateStatusBar();

        // 句柄创建后按所在显示器的工作区再收敛一次，避免首次显示就顶出屏幕。
        SourceInitialized += (_, _) => EnsureWithinWorkArea();

        Loaded += (_, _) =>
        {
            EnsureWithinWorkArea();
            UpdateResponsiveLayout();
            RefreshRecent();
        };

        SizeChanged += (_, _) => UpdateResponsiveLayout();

        // 显示器分辨率、缩放或任务栏变化后重新收敛。
        DpiChanged += (_, _) => EnsureWithinWorkArea();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) =>
            Dispatcher.BeginInvoke(new Action(EnsureWithinWorkArea));
    }

    public bool AllowClose { get; set; }

    private static AppServices Services => AppServices.Current!;

    public void ShowPage(string key)
    {
        Navigate(key);
        ShowAndActivate();
    }

    public void ShowAndActivate()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        EnsureWithinWorkArea();
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    /// <summary>截图前隐藏主窗口，避免冻结帧里出现自身。</summary>
    public void HideForCapture()
    {
        if (IsVisible && WindowState != WindowState.Minimized) Hide();
    }

    public void RefreshRecent()
    {
        var items = Services.Recent.Items.Select(RecentItemView.FromItem).ToList();
        _home?.SetRecent(items);
        _recentPage?.SetItems(items);
    }

    public void RefreshSettings()
    {
        _settingsPage?.LoadFrom(Services.Settings);
        _home?.RefreshHotkeys(Services.Settings);
        UpdateStatusBar();
    }

    public void UpdateStatusBar()
    {
        var settings = Services.Settings;
        // 走 L.Format：译文格式串损坏时回退英文 / 键名，不再抛 FormatException 闪退。
        ShortcutHintText.Text = settings.HotkeyMode == HotkeyModes.Unified
            ? L.Format("{0} 唤起选区 · 选后在工具条选择 GIF / 录屏 / 完成", settings.CaptureHotkey)
            : L.Format("{0} 截图 · {1} GIF · {2} 录屏",
                settings.CaptureHotkey, settings.GifHotkey, settings.VideoHotkey);
        OutputDirectoryText.Text = L.T("输出目录：") + settings.ScreenshotDirectory;
        SetTrayState(L.T("托盘常驻"));
    }

    /// <summary>语言切换后刷新代码生成的导航标签与状态栏文案。</summary>
    private void OnLanguageChanged()
    {
        foreach (var (key, label) in _navLabels) label.Text = L.T(key);
        // 收起为图标栏后，标签只剩悬浮提示，语言切换时也要跟着换。
        foreach (var (button, _, labelKey) in _navButtons) button.ToolTip = L.T(labelKey);
        UpdateStatusBar();
        _settingsPage?.LoadFrom(Services.Settings);
        _home?.RefreshHotkeys(Services.Settings);
    }

    /// <summary>底部状态栏的托盘状态（标题栏不再重复显示）。</summary>
    public void SetTrayState(string text)
    {
        TrayHintText.Text = L.T("托盘：") + text;
    }

    private void BuildNavigation()
    {
        foreach (var (key, labelKey, iconKey) in NavDefinitions)
        {
            string label = L.T(labelKey);
            var button = new RadioButton
            {
                Style = (Style)FindResource("NavItem"),
                GroupName = "nav",
                Tag = key,
                Content = BuildNavContent(label, iconKey, out var labelBlock)
            };
            button.Checked += NavItem_Checked;
            button.ToolTip = label;
            ToolTipService.SetInitialShowDelay(button, 320);
            NavList.Children.Add(button);
            _navButtons.Add((button, labelBlock, labelKey));
            _navLabels.Add((labelKey, labelBlock));
        }
    }

    private static StackPanel BuildNavContent(string label, string iconKey, out TextBlock labelBlock)
    {
        // 矢量图标：描边色绑到宿主 RadioButton 的 Foreground，悬停 / 选中自动跟随主题。
        var icon = new System.Windows.Shapes.Path
        {
            Data = (Geometry)Application.Current.FindResource(iconKey),
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center
        };

        icon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new Binding(nameof(Control.Foreground))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(RadioButton), 1)
        });

        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(icon);
        labelBlock = new TextBlock
        {
            Text = label,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(labelBlock);
        return panel;
    }

    private void NavItem_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string key }) Navigate(key);
    }

    private void Navigate(string key)
    {
        _currentKey = key;
        PageHost.Content = GetPage(key);
        SyncNavSelection(key);
        UpdateResponsiveLayout();
    }

    private void SyncNavSelection(string key)
    {
        foreach (var button in NavList.Children.OfType<RadioButton>())
        {
            if (button.Tag as string == key && button.IsChecked != true) button.IsChecked = true;
        }
    }

    private FrameworkElement GetPage(string key)
    {
        switch (key)
        {
            case "gif":
                return _gifPage ??= CreateModePage(RecordingMode.Gif);
            case "video":
                return _videoPage ??= CreateModePage(RecordingMode.Video);
            case "recent":
                return _recentPage ??= CreateRecentPage();
            case "settings":
                return _settingsPage ??= CreateSettingsPage();
            case "about":
                return _aboutPage ??= new AboutView();
            default:
                return _home ??= CreateHomePage();
        }
    }

    private HomeView CreateHomePage()
    {
        var home = new HomeView();
        home.ScreenshotRequested += () => _ = Services.Capture.CaptureAsync(CaptureIntent.Screenshot);
        home.FullScreenRequested += () => _ = Services.Capture.CaptureFullScreenAsync(false);
        home.AllScreensRequested += () => _ = Services.Capture.CaptureFullScreenAsync(true);
        home.GifRequested += () => _ = Services.Capture.CaptureAsync(CaptureIntent.Gif);
        home.VideoRequested += () => _ = Services.Capture.CaptureAsync(CaptureIntent.Video);
        home.RecentActivated += OpenRecentItem;
        // 首页按需创建，创建时补一次快捷键徽标，避免自定义热键要等设置页刷新才生效。
        home.RefreshHotkeys(Services.Settings);
        return home;
    }

    private ModeView CreateModePage(RecordingMode mode)
    {
        var page = new ModeView();
        page.Configure(mode, Services.Settings);
        page.StartRequested += requested =>
        {
            if (page.TryApply(Services.Settings, out string? error))
            {
                Services.NotifySettingsChanged();
                _ = Services.Capture.CaptureAsync(requested == RecordingMode.Gif ? CaptureIntent.Gif : CaptureIntent.Video);
            }
            else
            {
                Services.Toasts.Warn(L.T("参数不合法"), error ?? L.T("请检查录制参数。"));
            }
        };
        return page;
    }

    private RecentView CreateRecentPage()
    {
        var page = new RecentView();
        page.ActionRequested += (item, action) => HandleRecentAction(item, action);
        page.SetItems(Services.Recent.Items.Select(RecentItemView.FromItem).ToList());
        return page;
    }

    private SettingsView CreateSettingsPage()
    {
        var page = new SettingsView(Services.Settings, Services.Paths);
        page.SettingsSaved += () =>
        {
            Services.NotifySettingsChanged();
            RefreshSettings();
            RefreshRecent();
        };
        return page;
    }

    private void HandleRecentAction(RecentItemView item, RecentAction action)
    {
        switch (action)
        {
            case RecentAction.Open:
                TryOpenFile(item.Item.Path);
                break;
            case RecentAction.Locate:
                TryLocateFile(item.Item.Path);
                break;
            case RecentAction.Delete:
                Services.Recent.Remove(item.Item);
                RefreshRecent();
                break;
        }
    }

    private void OpenRecentItem(RecentItemView item) => TryOpenFile(item.Item.Path);

    private void TryOpenFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                Services.Toasts.Warn(L.T("文件不存在"), path);
                Services.Recent.Prune();
                RefreshRecent();
                return;
            }

            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Services.Toasts.Warn(L.T("无法打开文件"), ex.Message);
        }
    }

    private void TryLocateFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Services.Toasts.Warn(L.T("无法定位文件"), ex.Message);
        }
    }

    private void UpdateResponsiveLayout()
    {
        if (!IsLoaded && ActualWidth <= 0) return;

        ShellLayoutMetrics metrics = ShellLayout.Resolve(ActualWidth, ActualHeight);

        // 两档导航：≥1040 展开 220 DIP；更窄一律收成 88 DIP 图标栏（不再切顶部标签栏）。
        bool wideNav = metrics.Mode is ShellLayoutMode.Expanded or ShellLayoutMode.Standard;

        NavColumn.Width = new GridLength(metrics.NavWidth);
        NavBorder.Visibility = Visibility.Visible;

        NavList.Margin = wideNav ? new Thickness(10, 12, 10, 12) : new Thickness(8, 12, 8, 12);
        foreach (var (button, label, _) in _navButtons)
        {
            label.Visibility = wideNav ? Visibility.Visible : Visibility.Collapsed;
            // 只留图标时居中，避免固定的 18 px 字形贴边或被裁切。
            if (button.Content is StackPanel content)
            {
                content.HorizontalAlignment = wideNav ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            }
        }

        PageHost.Margin = wideNav ? new Thickness(24, 22, 24, 16) : new Thickness(16, 18, 16, 12);

        _home?.ApplyLayout(
            ShellLayout.UsesSingleColumn(metrics.Mode),
            metrics.HeightTier,
            ShellLayout.UsesRecentSidebar(metrics.Mode, metrics.HeightTier));
    }

    private void ApplyStoredLayout()
    {
        var area = GetWorkArea();
        var saved = Services.Settings.MainWindow;

        if (saved is not null && saved.Width > 0 && saved.Height > 0)
        {
            _restoringLayout = true;
            Width = Math.Clamp(saved.Width, MinWidth, Math.Max(MinWidth, area.Width));
            Height = Math.Clamp(saved.Height, MinHeight, Math.Max(MinHeight, area.Height));
            Left = Math.Clamp(saved.Left, area.Left, Math.Max(area.Left, area.Right - Width));
            Top = Math.Clamp(saved.Top, area.Top, Math.Max(area.Top, area.Bottom - Height));
            if (saved.IsMaximized) WindowState = WindowState.Maximized;
            _restoringLayout = false;
            return;
        }

        Width = Math.Clamp(area.Width * 0.84, MinWidth, 1400);
        Height = Math.Clamp(area.Height * 0.82, MinHeight, 960);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
    }

    /// <summary>把窗口尺寸与位置收敛到所在显示器的工作区内，保证内容不被屏幕边缘裁切。</summary>
    private void EnsureWithinWorkArea()
    {
        if (WindowState != WindowState.Normal) return;

        Rect area = GetWorkArea();
        if (area.Width <= 0 || area.Height <= 0) return;

        double width = Math.Min(double.IsNaN(Width) ? ActualWidth : Width, area.Width);
        double height = Math.Min(double.IsNaN(Height) ? ActualHeight : Height, area.Height);
        double left = double.IsNaN(Left) ? area.Left : Left;
        double top = double.IsNaN(Top) ? area.Top : Top;

        // 工作区比最小尺寸还小时，优先保证不出屏。
        if (width < MinWidth) MinWidth = width;
        if (height < MinHeight) MinHeight = height;

        _restoringLayout = true;
        try
        {
            Width = width;
            Height = height;
            Left = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - width));
            Top = Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - height));
        }
        finally
        {
            _restoringLayout = false;
        }
    }

    /// <summary>窗口所在显示器的工作区，单位与 WPF 的 Width/Left 一致（DIP）。</summary>
    private Rect GetWorkArea()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            IntPtr monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
                double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
                return new Rect(
                    info.WorkArea.Left / scaleX,
                    info.WorkArea.Top / scaleY,
                    (info.WorkArea.Right - info.WorkArea.Left) / scaleX,
                    (info.WorkArea.Bottom - info.WorkArea.Top) / scaleY);
            }
        }

        return SystemParameters.WorkArea;
    }

    private const int MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect WorkArea;
        public int Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr handle, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    private void SaveLayout()
    {
        if (_restoringLayout) return;
        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;

        Services.Settings.MainWindow = new WindowLayout
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Width = bounds.Width,
            Height = bounds.Height,
            IsMaximized = WindowState == WindowState.Maximized
        };
        Services.SaveSettings();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            SaveLayout();
            Hide();

            // 提示可以一键永久关闭（也可在设置里重新打开）。
            if (!Services.Settings.SuppressTrayHint)
            {
                Services.Toasts.Info(L.T("已最小化到托盘"), L.T("双击托盘图标可重新打开主窗口。"), L.T("不再提示"), () =>
                {
                    Services.Settings.SuppressTrayHint = true;
                    Services.SaveSettings();
                    RefreshSettings();
                });
            }

            return;
        }

        SaveLayout();
        base.OnClosing(e);
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
