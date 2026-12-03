using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ThreebrookInterpret.Services;
using Rectangle = System.Drawing.Rectangle;

namespace ThreebrookInterpret.Views;

/// <summary>
/// 长截图：截图遮罩收起后，在选区四周画一圈边框（鼠标可穿透，滚轮直接作用于下面的窗口），
/// 旁边放控制条。每 100 毫秒截取一次选区，交给 ScrollStitcher 拼接；可自动向下滚动，滚到底自动停。
/// 边框和控制条对截图隐藏（见 RegionFrame），放在选区里也不会被截进长图。
/// </summary>
public partial class LongScreenshotWindow : Window
{
    private static readonly TimeSpan CaptureInterval = TimeSpan.FromMilliseconds(100);
    private const int AutoScrollEveryTicks = 3; // 自动滚动：每 300 毫秒滚一格
    private const int EndAfterUnchanged = 8;    // 自动滚动时连续这么多帧没变化，认为到底了

    private readonly Rectangle _region;
    private readonly ScrollStitcher _stitcher;
    private readonly DispatcherTimer _timer = new() { Interval = CaptureInterval };
    private readonly Window _frame;
    private bool _auto;
    private int _tick;
    private int _unchanged;
    private bool _done;

    /// <param name="region">屏幕物理像素区域。</param>
    public LongScreenshotWindow(Rectangle region)
    {
        InitializeComponent();
        _region = region;
        _stitcher = new ScrollStitcher(region.Width, region.Height);
        _frame = RegionFrame.Create(region);
        _timer.Tick += (_, _) => CaptureFrame();
        SizeText.Text = $"{region.Width} × {region.Height}";
        RegionFrame.SetupBar(this, Card);
        SourceInitialized += (_, _) =>
        {
            HwndSource.FromHwnd(Handle)!.AddHook(WndProc);
            RegisterHotKey(Handle, EscHotkeyId, MOD_NOREPEAT, VK_ESCAPE); // 用户在别的窗口里滚动时也能按 Esc 取消
        };
    }

    private IntPtr Handle => new WindowInteropHelper(this).Handle;

    public async void Start()
    {
        _frame.Show();
        Show();
        RegionFrame.PlaceBeside(this, _region);
        // 等截图遮罩完全消失再开始截，免得第一帧截到遮罩残影
        await Task.Delay(250);
        CaptureFrame();
        _timer.Start();
    }

    // —— 截取与拼接 ——

    private void CaptureFrame()
    {
        if (_done)
            return;
        if (_auto && ++_tick % AutoScrollEveryTicks == 0)
            ScrollDown();

        var result = _stitcher.Add(ScreenCapture.CaptureRegionPixels(_region));
        _unchanged = result == StitchResult.Unchanged ? _unchanged + 1 : 0;
        SizeText.Text = $"{_stitcher.Width} × {_stitcher.TotalHeight}";

        switch (result)
        {
            case StitchResult.Appended:
                StatusText.Text = Loc.T(_auto ? "Long.AutoScrolling" : "Long.Stitching");
                break;
            case StitchResult.NoOverlap:
                StatusText.Text = Loc.T("Long.TooFast");
                break;
            case StitchResult.Full:
                StatusText.Text = Loc.F("Long.MaxReached", ScrollStitcher.MaxHeight);
                SetAuto(false);
                _timer.Stop();
                break;
            case StitchResult.Unchanged when _auto && _unchanged >= EndAfterUnchanged:
                SetAuto(false);
                StatusText.Text = Loc.T("Long.AtEnd");
                break;
        }
    }

    private void Auto_Click(object sender, RoutedEventArgs e) => SetAuto(!_auto);

    private void SetAuto(bool on)
    {
        _auto = on;
        _unchanged = 0;
        AutoIcon.Text = (string)FindResource(on ? "I.Pause" : "I.Play");
        AutoText.Text = Loc.T(on ? "Long.Stop" : "Long.Auto");
        if (on)
        {
            // 滚轮消息发给鼠标下的窗口，先把鼠标移到选区中间
            SetCursorPos(_region.Left + _region.Width / 2, _region.Top + _region.Height / 2);
            StatusText.Text = Loc.T("Long.AutoScrolling");
        }
    }

    private static void ScrollDown() => mouse_event(MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)-120), IntPtr.Zero);

    // —— 完成 ——

    private BitmapSource Finish()
    {
        _done = true;
        _timer.Stop();
        SetAuto(false);
        return _stitcher.ToBitmap();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        ImageActions.Copy(Finish());
        Close();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var image = Finish();
        Topmost = false;
        if (ImageActions.Save(image, this) != null)
        {
            Close();
            return;
        }
        // 取消保存：继续截
        Topmost = true;
        _done = false;
        _timer.Start();
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        var image = Finish();
        // 长图通常比屏幕高，钉图时缩小到工作区高度的 85% 以内
        var workHeight = System.Windows.Forms.Screen.FromRectangle(_region).WorkingArea.Height;
        var zoom = Math.Min(1.0, workHeight * 0.85 / image.PixelHeight);
        new PinWindow(image, _region.Left, _region.Top, zoom).Show();
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _done = true;
        _timer.Stop();
        UnregisterHotKey(Handle, EscHotkeyId);
        _frame.Close();
        base.OnClosed(e);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == EscHotkeyId)
        {
            handled = true;
            Close();
        }
        return IntPtr.Zero;
    }

    /// <summary>界面预览用：显示一个示例进度。</summary>
    internal void ShowPreviewState(string status, int height)
    {
        StatusText.Text = status;
        SizeText.Text = $"{_region.Width} × {height}";
    }

    private const int EscHotkeyId = 1;
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_NOREPEAT = 0x4000, VK_ESCAPE = 0x1B;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, IntPtr extra);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
