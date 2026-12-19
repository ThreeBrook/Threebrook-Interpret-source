using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ThreebrookInterpret.Views;

/// <summary>
/// 录屏时的鼠标光圈：一个跟着鼠标走的小窗口（鼠标穿透、不抢焦点、置顶），画半透明的黄色圆点，
/// 按住左 / 右键时变成橙色，按下的那一刻向外扩一圈波纹、0.4 秒淡出。
/// 屏幕上看得到（演示、共享屏幕时观众也看得到），录屏照常把它截进去，鼠标指针画在它上面。
/// </summary>
internal sealed class CursorHaloWindow : Window
{
    /// <summary>光圈半径（与设备无关的像素）。</summary>
    public const double Radius = 20;
    public const double RippleSeconds = 0.4;
    private const double Reach = Radius * 2.3 + 4; // 波纹最大半径再留点边

    private static readonly Color Idle = Color.FromRgb(255, 214, 0);
    private static readonly Color Pressed = Color.FromRgb(255, 140, 0);

    private readonly Ellipse _dot;
    private readonly Ellipse _ripple;
    private readonly GradientStop _inner = new(Colors.Transparent, 0);
    private readonly GradientStop _edge = new(Colors.Transparent, 0.7);
    private readonly SolidColorBrush _rippleBrush = new(Pressed);
    private bool _wasPressed;
    private long _pressedAt = long.MinValue;
    private bool _following;

    public CursorHaloWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        IsHitTestVisible = false;
        Width = Height = Reach * 2;
        Left = Top = -10000;

        _dot = new Ellipse
        {
            Width = Radius * 2,
            Height = Radius * 2,
            // 中间实、外圈 30% 渐隐
            Fill = new RadialGradientBrush(new GradientStopCollection { _inner, _edge, new GradientStop(Colors.Transparent, 1) }),
        };
        _ripple = new Ellipse { Stroke = _rippleBrush, StrokeThickness = 3, Visibility = Visibility.Collapsed };
        var canvas = new Canvas { Width = Reach * 2, Height = Reach * 2 };
        canvas.Children.Add(_ripple);
        canvas.Children.Add(_dot);
        Canvas.SetLeft(_dot, Reach - Radius);
        Canvas.SetTop(_dot, Reach - Radius);
        Content = canvas;
        SetState(pressed: false, secondsSinceClick: double.MaxValue);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        };
    }

    /// <summary>开始跟着鼠标走（每次屏幕刷新更新一次位置和按键状态）。</summary>
    public void StartFollowing()
    {
        if (_following)
            return;
        _following = true;
        Show();
        CompositionTarget.Rendering += OnRendering;
        OnRendering(null, EventArgs.Empty);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_following)
            CompositionTarget.Rendering -= OnRendering;
        _following = false;
        base.OnClosed(e);
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetCursorPos(out var cursor) || !GetWindowRect(hwnd, out var rect))
            return;

        var pressed = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0 || (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0;
        var now = Stopwatch.GetTimestamp();
        if (pressed && !_wasPressed)
            _pressedAt = now;
        _wasPressed = pressed;
        SetState(pressed, _pressedAt == long.MinValue ? double.MaxValue : (now - _pressedAt) / (double)Stopwatch.Frequency);

        // 用物理像素摆位置，跨不同缩放的显示器也对得准
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        int x = cursor.X - width / 2, y = cursor.Y - height / 2;
        if (x != rect.Left || y != rect.Top)
            SetWindowPos(hwnd, HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>按住时变橙；secondsSinceClick 小于 RippleSeconds 时画波纹。界面预览也用它。</summary>
    internal void SetState(bool pressed, double secondsSinceClick)
    {
        var color = pressed ? Pressed : Idle;
        var alpha = pressed ? 0.65 : 0.5;
        _inner.Color = _edge.Color = Color.FromArgb((byte)(alpha * 255), color.R, color.G, color.B);

        if (secondsSinceClick >= RippleSeconds)
        {
            _ripple.Visibility = Visibility.Collapsed;
            return;
        }
        var t = secondsSinceClick / RippleSeconds;
        var radius = Radius * (1 + 1.3 * t);
        _ripple.Width = _ripple.Height = radius * 2;
        Canvas.SetLeft(_ripple, Reach - radius);
        Canvas.SetTop(_ripple, Reach - radius);
        _ripple.Opacity = 0.9 * (1 - t);
        _ripple.Visibility = Visibility.Visible;
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    private const int VK_LBUTTON = 0x01, VK_RBUTTON = 0x02;
    private const uint SWP_NOSIZE = 0x1, SWP_NOACTIVATE = 0x10;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
