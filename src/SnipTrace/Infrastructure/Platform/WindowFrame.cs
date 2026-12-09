using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace SnipTrace.App.Infrastructure.Platform;

/// <summary>
/// 让无边框窗口在**不使用 AllowsTransparency** 的前提下保持圆角。
///
/// 做法是用 SetWindowRgn 把窗口区域裁成圆角矩形：
/// - 圆角半径按「DIP × 显示器缩放」换算成物理像素，与 Border 的 CornerRadius 完全一致，
///   不会出现系统圆角与自绘圆角两条弧叠在一起的问题；
/// - 窗口不再是分层窗口，脱离 UpdateLayeredWindow 的软件合成路径，
///   文字回到 ClearType、界面走硬件合成；
/// - 代价是裁剪边缘没有抗锯齿，圆角处会有 1 px 阶梯（半径 ≤ 12 时基本看不出来）。
///
/// SizeToContent 的窗口会在尺寸变化后重算区域，DPI 变化（跨屏拖动）时同样重算。
/// </summary>
public static class WindowFrame
{
    /// <summary>在窗口首次呈现时应用圆角，并跟随尺寸 / DPI 变化重算。</summary>
    public static void ApplyRounded(Window window, double cornerRadius)
    {
        ArgumentNullException.ThrowIfNull(window);

        window.SourceInitialized += (_, _) =>
        {
            ApplyRegion(window, cornerRadius);
            window.SizeChanged += (_, _) => ApplyRegion(window, cornerRadius);
            window.DpiChanged += (_, _) => ApplyRegion(window, cornerRadius);
        };
    }

    private static void ApplyRegion(Window window, double cornerRadius)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;

        double width = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        double height = window.ActualHeight > 0 ? window.ActualHeight : window.Height;
        if (double.IsNaN(width) || double.IsNaN(height) || width <= 0 || height <= 0) return;

        DpiScale dpi = VisualTreeHelper.GetDpi(window);
        double scale = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;

        int pixelWidth = (int)Math.Round(width * scale);
        int pixelHeight = (int)Math.Round(height * scale);
        // 半径超过短边一半时 CreateRoundRectRgn 会画出畸形区域，先收敛。
        int radius = (int)Math.Round(Math.Min(cornerRadius, Math.Min(width, height) / 2) * scale);
        if (pixelWidth <= 0 || pixelHeight <= 0 || radius <= 0) return;

        // +1 是为了包含右 / 下边界（CreateRoundRectRgn 的 right / bottom 为开区间）。
        IntPtr region = CreateRoundRectRgn(0, 0, pixelWidth + 1, pixelHeight + 1, radius * 2, radius * 2);
        if (region == IntPtr.Zero) return;

        // 成功时区域所有权交给系统，不能再 DeleteObject。
        if (SetWindowRgn(handle, region, true) == 0) DeleteObject(region);
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
}
