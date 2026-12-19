using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ThreebrookInterpret.Services;
using Rectangle = System.Drawing.Rectangle;

namespace ThreebrookInterpret.Views;

/// <summary>
/// 录屏：截图遮罩收起后，在选区四周画边框（RegionFrame），旁边放控制条，ScreenRecorder 在后台按 30 帧 / 秒截取选区。
/// 停止后控制条变成导出面板：选 GIF 或 MP4（默认格式在设置里），复制（生成到临时目录后把文件放进剪贴板）或保存。
/// 同一种格式只编码一次，先复制再保存不会重新生成。边框和控制条对截图隐藏，不会被录进去。
/// 设置里开了"录屏时突出鼠标"时，录制期间鼠标带一个光圈（CursorHaloWindow），屏幕上看得到，也会录进去。
/// </summary>
public partial class RecordWindow : Window
{
    private readonly Rectangle _region;
    private readonly Window _frame;
    private CursorHaloWindow? _halo;
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly Dictionary<string, string> _exported = new(); // 格式 → 已生成的临时文件
    private ScreenRecorder? _recorder;
    private RecordingFile? _recording;
    private CancellationTokenSource? _cancel;
    private Task? _exporting;
    private bool _closed;

    /// <param name="region">屏幕物理像素区域。</param>
    public RecordWindow(Rectangle region)
    {
        InitializeComponent();
        _region = region;
        _frame = RegionFrame.Create(region);
        _clockTimer.Tick += (_, _) => UpdateClock();
        RegionFrame.SetupBar(this, Card);
    }

    public async void Start()
    {
        _frame.Show();
        Show();
        RegionFrame.PlaceBeside(this, _region);
        // 等截图遮罩完全消失再开始录，免得第一帧录到遮罩残影
        await Task.Delay(250);
        if (_closed)
            return;
        if (App.Settings.Screenshot.RecordCursorHalo)
        {
            _halo = new CursorHaloWindow();
            _halo.StartFollowing();
        }
        _recorder = new ScreenRecorder(_region);
        _recorder.LimitReached += () => Dispatcher.BeginInvoke(StopRecording);
        _recorder.Start();
        _clockTimer.Start();
    }

    // —— 录制中 ——

    private void UpdateClock()
    {
        if (_recorder == null)
            return;
        var elapsed = _recorder.Elapsed;
        TimeText.Text = FormatTime(elapsed);
        // 红点每秒闪一下；暂停时换成暂停图标
        RecDot.Opacity = _recorder.IsPaused || elapsed.TotalSeconds % 1 < 0.6 ? 1 : 0.3;
    }

    private static string FormatTime(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"mm\:ss");

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder == null)
            return;
        var pause = !_recorder.IsPaused;
        if (pause)
            _recorder.Pause();
        else
            _recorder.Resume();
        SetPausedLook(pause);
    }

    private void SetPausedLook(bool paused)
    {
        PauseButton.Content = FindResource(paused ? "I.Play" : "I.Pause");
        PauseButton.SetResourceReference(ToolTipProperty, paused ? "S.Record.Resume" : "S.Record.Pause");
        RecDot.Visibility = paused ? Visibility.Collapsed : Visibility.Visible;
        PausedIcon.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => StopRecording();

    private void StopRecording()
    {
        if (_recorder == null || _recording != null || _closed)
            return;
        _clockTimer.Stop();
        var limitReached = _recorder.Elapsed >= ScreenRecorder.MaxDuration;
        _recording = _recorder.Stop();
        _frame.Hide();
        _halo?.Close();
        _halo = null;
        if (_recording.Count == 0)
        {
            Close();
            return;
        }

        ShowFinishPanel(_recording.Duration, _recording.Width, _recording.Height);
        if (_recorder.Error != null)
            ShowStatus(Loc.F("Record.CaptureError", _recorder.Error.Message), error: true);
        else if (limitReached)
            ShowStatus(Loc.F("Record.Limit", (int)ScreenRecorder.MaxDuration.TotalMinutes), error: false);
        // 面板变大了，重新摆位置
        Dispatcher.BeginInvoke(() => RegionFrame.PlaceBeside(this, _region), DispatcherPriority.Loaded);
    }

    private void ShowFinishPanel(TimeSpan duration, int width, int height)
    {
        RecordingPanel.Visibility = Visibility.Collapsed;
        FinishPanel.Visibility = Visibility.Visible;
        SummaryText.Text = $"{FormatTime(duration)}  ·  {width} × {height}";
        var mp4 = App.Settings.Screenshot.RecordFormat.Equals("mp4", StringComparison.OrdinalIgnoreCase);
        (mp4 ? Mp4Option : GifOption).IsChecked = true;
    }

    // —— 导出 ——

    private string Format => Mp4Option.IsChecked == true ? "mp4" : "gif";

    private void Format_Checked(object sender, RoutedEventArgs e)
    {
        FormatHint.Text = Loc.T(Format == "mp4" ? "Record.Mp4Hint" : "Record.GifHint");
        if (_exporting == null)
            StatusText.Visibility = Visibility.Collapsed;
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        var path = await ExportToTemp(Format);
        if (path == null)
            return;
        try
        {
            ImageActions.CopyFile(path);
        }
        catch (ExternalException ex) // 剪贴板被别的程序占着
        {
            ShowStatus(Loc.F("Record.Failed", ex.Message), error: true);
            return;
        }
        Close();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var format = Format;
        Topmost = false; // 让"另存为"对话框显示在最前
        var target = ImageActions.ChooseSavePath("." + format, Loc.T(format == "mp4" ? "Record.FilterMp4" : "Record.FilterGif"), 1, this);
        Topmost = true;
        if (target == null)
            return;

        if (_exported.TryGetValue(format, out var ready))
        {
            try
            {
                File.Copy(ready, target, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ImageActions.ShowSaveFailed(ex.Message, this);
                return;
            }
            Close();
            return;
        }
        if (await Export(format, target))
            Close();
    }

    /// <summary>生成到 %TEMP%\ThreebrookInterpret\Recordings（复制到剪贴板的文件要一直留着，粘贴时才读得到；超过两天的旧文件顺手删掉）。</summary>
    private async Task<string?> ExportToTemp(string format)
    {
        if (_exported.TryGetValue(format, out var ready) && File.Exists(ready))
            return ready;
        var directory = Path.Combine(Path.GetTempPath(), "ThreebrookInterpret", "Recordings");
        try
        {
            Directory.CreateDirectory(directory);
            foreach (var old in Directory.EnumerateFiles(directory))
                if (File.GetLastWriteTime(old) < DateTime.Now.AddDays(-2))
                    File.Delete(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉的（可能正被别的程序打开）留着
        }
        var path = Path.Combine(directory, $"Threebrook_{DateTime.Now:yyyyMMdd_HHmmss}.{format}");
        if (!await Export(format, path))
            return null;
        _exported[format] = path;
        return path;
    }

    /// <summary>后台编码，界面显示进度；失败时在面板上显示原因并删掉写了一半的文件。</summary>
    private async Task<bool> Export(string format, string path)
    {
        if (_recording == null || _exporting != null)
            return false;
        var recording = _recording;
        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        SetBusy(true, format);
        var progress = new Progress<double>(value =>
        {
            if (_closed)
                return;
            ProgressFill.Width = ProgressTrack.ActualWidth * value;
            StatusText.Text = Loc.F("Record.Encoding", format.ToUpperInvariant(), (int)(value * 100));
        });

        Exception? error = null;
        var task = Task.Run(() =>
        {
            if (format == "mp4")
                Mp4Encoder.Encode(recording, path, progress, token);
            else
                GifEncoder.Encode(recording, path, progress, token);
        }, token);
        _exporting = task;
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            error = ex;
        }
        _exporting = null;
        if (_closed)
            return false;
        SetBusy(false, format);
        if (error == null)
            return true;

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        if (error is OperationCanceledException)
            return false;
        // Media Foundation 出错（多半是 Windows N 版没装媒体功能包）：提示改用 GIF
        var mediaFoundation = format == "mp4" && error is COMException or DllNotFoundException or EntryPointNotFoundException;
        ShowStatus(mediaFoundation
            ? Loc.F("Record.Mp4Failed", error is COMException com ? $"0x{com.HResult:X8}" : error.Message)
            : Loc.F("Record.Failed", error.Message), error: true);
        return false;
    }

    private void SetBusy(bool busy, string format)
    {
        ActionButtons.IsEnabled = !busy;
        GifOption.IsEnabled = Mp4Option.IsEnabled = !busy;
        ProgressTrack.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ProgressFill.Width = 0;
        if (busy)
            ShowStatus(Loc.F("Record.Encoding", format.ToUpperInvariant(), 0), error: false);
        else
            StatusText.Visibility = Visibility.Collapsed;
    }

    private void ShowStatus(string text, bool error)
    {
        StatusText.Text = text;
        StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, error ? "B.Danger" : "B.TextMuted");
        StatusText.Visibility = Visibility.Visible;
    }

    // —— 关闭 ——

    private void Discard_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _clockTimer.Stop();
        _frame.Close();
        _halo?.Close();
        _cancel?.Cancel();
        // 正在编码时等编码线程退出再删临时帧文件
        var recorder = _recorder;
        var recording = _recording;
        void Cleanup()
        {
            if (recording != null)
                recording.Dispose();
            else
                recorder?.Dispose();
        }
        if (_exporting != null)
            _exporting.ContinueWith(_ => Cleanup(), TaskScheduler.Default);
        else
            Cleanup();
        base.OnClosed(e);
    }

    // —— 界面预览 ——

    /// <summary>界面预览用：录制中（可暂停）或录完的导出面板（可带编码进度）。</summary>
    internal void ShowPreviewState(TimeSpan elapsed, bool paused = false, bool finished = false, string format = "gif", double? progress = null)
    {
        if (!finished)
        {
            TimeText.Text = FormatTime(elapsed);
            SetPausedLook(paused);
            return;
        }
        ShowFinishPanel(elapsed, _region.Width, _region.Height);
        (format == "mp4" ? Mp4Option : GifOption).IsChecked = true;
        if (progress is { } value)
        {
            SetBusy(true, format);
            StatusText.Text = Loc.F("Record.Encoding", format.ToUpperInvariant(), (int)(value * 100));
            ProgressFill.Width = 268 * value;
        }
    }
}
