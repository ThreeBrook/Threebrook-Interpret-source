using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Rectangle = System.Drawing.Rectangle;

namespace ThreebrookInterpret.Views;

/// <summary>
/// 长截图、录屏共用：收起截图遮罩后，在一块屏幕区域（物理像素）四周画边框、在旁边放控制条。
/// 控制条用 SetWindowDisplayAffinity 对截图隐藏，放进区域里也不会被截进去（见 SetupBar）。
/// 边框在区域外面一圈，本来就截不到。
/// </summary>
internal static class RegionFrame
{
    /// <summary>区域四周的边框：鼠标穿透、不抢焦点、不进任务栏。线宽按物理像素算，高缩放下也不会压进区域。</summary>
    public static Window Create(Rectangle region)
    {
        var border = new Border { BorderThickness = new Thickness(2) };
        border.SetResourceReference(Border.BorderBrushProperty, "B.Brook");
        var frame = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Content = border,
        };
        frame.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(frame).Handle;
            SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
            ExcludeFromCapture(frame); // 分层窗口在 Windows 10 上会失败，不影响：边框在区域外
            SetWindowPos(hwnd, IntPtr.Zero, region.Left - 3, region.Top - 3, region.Width + 6, region.Height + 6, SWP_NOZORDER | SWP_NOACTIVATE);
            border.BorderThickness = new Thickness(2 / VisualTreeHelper.GetDpi(frame).DpiScaleX);
        };
        frame.DpiChanged += (_, e) => border.BorderThickness = new Thickness(2 / e.NewDpi.DpiScaleX);
        return frame;
    }

    /// <summary>
    /// 控制条窗口：对截图隐藏 + 圆角卡片。Windows 10 上分层窗口（AllowsTransparency）调 SetWindowDisplayAffinity 会失败（错误 8），
    /// 控制条放进区域时就会被录 / 截进去，所以控制条用普通窗口（XAML 里不开 AllowsTransparency、窗口背景透明只给界面预览用）：
    /// Windows 11 用系统圆角（自带阴影），Windows 10 用窗口区域裁出圆角。在构造函数里 InitializeComponent 之后调用。
    /// </summary>
    public static void SetupBar(Window window, Border card)
    {
        window.SetResourceReference(Control.BackgroundProperty, "B.Card");
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            ExcludeFromCapture(window);
            if (IsWindows11)
            {
                var round = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
                return;
            }
            // 窗口区域跟着窗口实际大小走：WPF 的 SizeChanged 可能在窗口真正变大之前触发，按那时的大小裁会把
            // 停止录制后变大的导出面板裁得只剩标题一行。所以在 WM_SIZE 里用系统给的新尺寸重裁。
            HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg == WM_SIZE)
                {
                    var size = lParam.ToInt64();
                    ClipCorners(window, h, (int)(size & 0xFFFF), (int)((size >> 16) & 0xFFFF), card.CornerRadius.TopLeft);
                }
                return IntPtr.Zero;
            });
            if (GetWindowRect(hwnd, out var rect))
                ClipCorners(window, hwnd, rect.Right - rect.Left, rect.Bottom - rect.Top, card.CornerRadius.TopLeft);
        };
        if (IsWindows11)
            card.CornerRadius = new CornerRadius(8); // 和系统圆角一致，边线不会被裁掉
    }

    private static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>width / height 是窗口的物理像素大小。</summary>
    private static void ClipCorners(Window window, IntPtr hwnd, int width, int height, double radius)
    {
        if (width <= 0 || height <= 0)
            return;
        var diameter = (int)Math.Round(radius * 2 * VisualTreeHelper.GetDpi(window).DpiScaleX);
        var region = CreateRoundRectRgn(0, 0, width + 1, height + 1, diameter, diameter);
        SetWindowRgn(hwnd, region, true); // 区域交给系统管理，不用自己删
    }

    /// <summary>控制条放在区域右侧；放不下放左侧；都放不下放进区域右上角（反正对截图隐藏）。</summary>
    public static void PlaceBeside(Window window, Rectangle region)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        GetWindowRect(hwnd, out var rect);
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        var gap = (int)Math.Round(10 * VisualTreeHelper.GetDpi(window).DpiScaleX);
        var work = System.Windows.Forms.Screen.FromRectangle(region).WorkingArea;

        int x;
        if (region.Right + gap + width <= work.Right)
            x = region.Right + gap;
        else if (region.Left - gap - width >= work.Left)
            x = region.Left - gap - width;
        else
            x = region.Right - gap - width;
        var y = Math.Clamp(region.Top, work.Top, Math.Max(work.Top, work.Bottom - height));
        SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>Windows 10 2004 起支持（只对非分层窗口）；更早的系统上失败也没关系，控制条一般在区域外。</summary>
    public static void ExcludeFromCapture(Window window) =>
        SetWindowDisplayAffinity(new WindowInteropHelper(window).Handle, WDA_EXCLUDEFROMCAPTURE);

    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    private const int GWL_EXSTYLE = -20;
    private const int WM_SIZE = 0x0005;
    private const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2;
    private const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
