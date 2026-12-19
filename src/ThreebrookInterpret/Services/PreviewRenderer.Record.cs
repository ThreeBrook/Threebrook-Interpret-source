using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ThreebrookInterpret.Views;

namespace ThreebrookInterpret.Services;

internal static partial class PreviewRenderer
{
    /// <summary>录屏控制条：录制中、暂停、录完（GIF）、正在生成 MP4。</summary>
    private static void RenderRecord(string directory, string theme)
    {
        var region = new System.Drawing.Rectangle(0, 0, 1280, 720);
        var states = new (string Name, Action<RecordWindow> Apply)[]
        {
            ("record-bar", w => w.ShowPreviewState(TimeSpan.FromSeconds(12))),
            ("record-paused", w => w.ShowPreviewState(TimeSpan.FromSeconds(47), paused: true)),
            ("record-done", w => w.ShowPreviewState(TimeSpan.FromSeconds(18), finished: true)),
            ("record-encoding", w => w.ShowPreviewState(TimeSpan.FromSeconds(18), finished: true, format: "mp4", progress: 0.42)),
        };
        foreach (var (name, apply) in states)
        {
            var window = new RecordWindow(region);
            apply(window);
            Render(window, directory, theme, name);
            window.Close();
        }

        // 鼠标光圈：平时 / 按住 / 波纹中途 / 波纹快结束，铺在卡片底色上
        var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        row.SetResourceReference(System.Windows.Controls.Panel.BackgroundProperty, "B.Card");
        foreach (var (pressed, since) in new[] { (false, double.MaxValue), (true, 0.0), (false, CursorHaloWindow.RippleSeconds / 2), (false, CursorHaloWindow.RippleSeconds * 0.85) })
        {
            var halo = new CursorHaloWindow();
            halo.SetState(pressed, since);
            var content = (UIElement)halo.Content;
            halo.Content = null;
            halo.Close();
            row.Children.Add(content);
        }
        RenderElement(row, directory, theme, "record-halo");
    }

    /// <summary>
    /// 开发用：ThreebrookInterpret.exe --record-test 输出目录
    /// 用合成画面（渐变背景 + 移动的方块，中间停 0.5 秒）走一遍录屏的存帧和导出：帧文件能原样读回，
    /// GIF 能被 WPF 解码、帧延时合计等于录制时长，MP4 能被 Media Foundation 读回、帧数 / 时长 / 第一帧画面对得上。
    /// 加 live 参数再在真实屏幕上录 2 秒看实际帧率（只记帧数和间隔，不保存画面）。
    /// 尺寸：320×240、奇数的 301×199（MP4 要裁成偶数）、超过编码器上限的 4200×2400（MP4 缩小一半）。结果写进 record-test.txt，文件留在输出目录里可以用播放器打开看。
    /// </summary>
    public static void RecordTest(string outputDirectory, bool live = false)
    {
        App.UsePreviewSettings("light");
        Directory.CreateDirectory(outputDirectory);
        var report = new StringBuilder();
        var allPassed = true;
        void Check(bool ok, string what)
        {
            report.AppendLine((ok ? "PASS " : "FAIL ") + what);
            allPassed &= ok;
        }

        // 最后一组超过 H.264 编码器上限（4096×2304），检查缩小一半的路径，只测 MP4
        foreach (var (width, height, seconds) in new[] { (320, 240, 3), (301, 199, 3), (4200, 2400, 1) })
        {
            report.AppendLine($"== {width}×{height}");
            var frameCount = seconds * 30;
            var duration = TimeSpan.FromSeconds(seconds);
            var gifToo = width < 1000;
            using var recording = new RecordingFile(width, height);
            for (var i = 0; i < frameCount; i++)
                recording.Append(SyntheticFrame(width, height, i), TimeSpan.FromTicks(duration.Ticks * i / frameCount));
            recording.Complete(duration);

            // 帧文件原样读回
            var roundTrip = recording.ReadFrames().Select((f, i) => f.Pixels.AsSpan().SequenceEqual(SyntheticFrame(width, height, i))).ToList();
            Check(roundTrip.Count == frameCount && roundTrip.All(x => x), $"frame store round trip ({roundTrip.Count(x => x)}/{frameCount})");

            var watch = System.Diagnostics.Stopwatch.StartNew();
            if (gifToo)
            {
                // GIF
                var gifPath = Path.Combine(outputDirectory, $"test-{width}x{height}.gif");
                GifEncoder.Encode(recording, gifPath);
                report.AppendLine($"   gif {new FileInfo(gifPath).Length / 1024.0:0.0} KB, {watch.ElapsedMilliseconds} ms");
                try
                {
                    using var stream = File.OpenRead(gifPath);
                    var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    var delays = decoder.Frames.Select(f => Convert.ToInt32(((BitmapMetadata)f.Metadata).GetQuery("/grctlext/Delay"))).ToList();
                    var totalCs = delays.Sum();
                    report.AppendLine($"   gif frames {decoder.Frames.Count}, delays(cs) {string.Join(",", delays)}");
                    Check(Math.Abs(totalCs - 300) <= 1, $"gif total delay {totalCs} cs ≈ 300");
                    // 15 帧 / 秒取帧：45 帧里有一段 0.5 秒静止合并成一帧
                    Check(decoder.Frames.Count is >= 36 and <= 46, $"gif frame count {decoder.Frames.Count} (15 fps, still part merged)");
                    Check(delays.All(d => d >= 2), "gif delays >= 2 cs");
                }
                catch (Exception ex)
                {
                    Check(false, "gif decode: " + ex.Message);
                }

            }

            // MP4
            var mp4Path = Path.Combine(outputDirectory, $"test-{width}x{height}.mp4");
            try
            {
                watch.Restart();
                Mp4Encoder.Encode(recording, mp4Path);
                report.AppendLine($"   mp4 {new FileInfo(mp4Path).Length / 1024.0:0.0} KB, {watch.ElapsedMilliseconds} ms");
                var (frames, mp4Duration, w, h, first) = Mp4Encoder.Probe(mp4Path);
                var (expectW, expectH, _) = Mp4Encoder.OutputSize(width, height);
                report.AppendLine($"   mp4 probe: {frames} frames, {mp4Duration.TotalSeconds:0.000} s, {w}×{h}");
                Check(frames == frameCount, $"mp4 frame count {frames} == {frameCount}");
                Check(Math.Abs((mp4Duration - duration).TotalMilliseconds) <= 40, $"mp4 duration {mp4Duration.TotalSeconds:0.000} s ≈ {duration.TotalSeconds:0.000}");
                Check(w == expectW && h == expectH, $"mp4 size {w}×{h} == {expectW}×{expectH}");
                if (first != null && w == expectW && h == expectH && w == (width & ~1))
                {
                    // 第一帧画面和原图逐像素比（有损压缩，看平均误差）；画面倒过来或颜色通道错位时误差会很大
                    var source = SyntheticFrame(width, height, 0);
                    double sum = 0;
                    for (var y = 0; y < h; y++)
                    for (var x = 0; x < w; x++)
                    for (var c = 0; c < 3; c++)
                        sum += Math.Abs(first[(y * w + x) * 4 + c] - source[(y * width + x) * 4 + c]);
                    var mean = sum / (w * h * 3);
                    Check(mean < 6, $"mp4 first frame mean abs error {mean:0.00} < 6");
                }
            }
            catch (Exception ex)
            {
                Check(false, "mp4: " + ex.Message);
            }
        }
        if (live)
        {
            // 真实屏幕：主屏左上角录 2 秒，只看帧数和间隔（不保存画面，不动鼠标键盘）
            var screen = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
            foreach (var (w, h) in new[] { (640, 360), (screen.Width, screen.Height) })
            {
                var recorder = new ScreenRecorder(new System.Drawing.Rectangle(screen.Left, screen.Top, w, h));
                recorder.Start();
                System.Threading.Thread.Sleep(2000);
                using var recording = recorder.Stop();
                var times = recording.ReadFrames().Select(f => f.Time.TotalMilliseconds).ToList();
                var gaps = times.Zip(times.Skip(1), (a, b) => b - a).ToList();
                report.AppendLine($"== live {w}×{h}: {recording.Count} frames in {recording.Duration.TotalSeconds:0.00} s, " +
                    $"gap avg {(gaps.Count > 0 ? gaps.Average() : 0):0.0} ms, max {(gaps.Count > 0 ? gaps.Max() : 0):0.0} ms, temp file {new FileInfo(recording.Path).Length / 1024} KB");
                {
                    using var grabber = new ScreenGrabber(new System.Drawing.Rectangle(screen.Left, screen.Top, w, h));
                    using var store = new RecordingFile(w, h);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    double grab = 0, append = 0;
                    for (var i = 0; i < 15; i++)
                    {
                        sw.Restart();
                        var px = new byte[w * h * 4];
                        grabber.Capture(px);
                        grab += sw.Elapsed.TotalMilliseconds;
                        sw.Restart();
                        store.Append(px, TimeSpan.FromMilliseconds(i * 33));
                        append += sw.Elapsed.TotalMilliseconds;
                    }
                    report.AppendLine($"   per frame: capture {grab / 15:0.0} ms, store {append / 15:0.0} ms");
                }
                // 截屏速度取决于显卡和桌面合成（同一台机器上几次测量能差好几倍），只记录不判定
                report.AppendLine($"   INFO live capture rate {recording.Count / recording.Duration.TotalSeconds:0.0} fps");
            }
        }
        report.AppendLine(allPassed ? "ALL PASSED" : "SOME FAILED");
        File.WriteAllText(Path.Combine(outputDirectory, "record-test.txt"), report.ToString());
    }

    /// <summary>合成的一帧 BGRX：横向蓝、纵向绿的渐变（颜色远超 255 种，走中位切分）上一个向右移动的红方块，第 60–74 帧不动。</summary>
    private static byte[] SyntheticFrame(int width, int height, int index)
    {
        var pixels = new byte[width * height * 4];
        var step = index is >= 60 and < 75 ? 60 : index;
        var squareX = step * 3 % Math.Max(1, width - 40);
        var squareY = height / 3;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var p = (y * width + x) * 4;
            var inSquare = x >= squareX && x < squareX + 40 && y >= squareY && y < squareY + 40;
            pixels[p] = inSquare ? (byte)60 : (byte)(x * 255 / width);
            pixels[p + 1] = inSquare ? (byte)40 : (byte)(y * 255 / height);
            pixels[p + 2] = inSquare ? (byte)230 : (byte)128;
        }
        return pixels;
    }
}
