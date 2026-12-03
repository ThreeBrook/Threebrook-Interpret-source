using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using Rectangle = System.Drawing.Rectangle;

namespace ThreebrookInterpret.Services;

/// <summary>
/// 录屏：后台线程按约 30 帧 / 秒截取一块屏幕区域（物理像素，画上鼠标指针），帧存进临时文件（见 RecordingFile）。
/// 停止后再由用户选 GIF 或 MP4 导出，所以录制时不编码，也不占大量内存。
/// 暂停时计时停住，继续后时间接着算，导出的视频里没有暂停那一段。
/// </summary>
public sealed class ScreenRecorder : IDisposable
{
    public const int CaptureFps = 30;

    /// <summary>录太久临时文件会很大，到这个时长自动停止。</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(30);

    private readonly Rectangle _region;
    private readonly Stopwatch _clock = new();
    private readonly RecordingFile _file;
    private readonly BlockingCollection<byte[]> _freeBuffers = new();
    private readonly BlockingCollection<(byte[] Pixels, TimeSpan Time)> _captured = new();
    private Thread? _thread;
    private Thread? _storeThread;
    private volatile bool _stop;
    private volatile bool _paused;
    private volatile Exception? _error;

    public ScreenRecorder(Rectangle region)
    {
        _region = region;
        _file = new RecordingFile(region.Width, region.Height);
    }

    public TimeSpan Elapsed => _clock.Elapsed;
    public bool IsPaused => _paused;
    public int FrameCount => _file.Count;

    /// <summary>录满 MaxDuration 或出错、录制线程自己停下时在后台线程触发。</summary>
    public event Action? LimitReached;

    public void Start()
    {
        _clock.Start();
        // 截屏和压缩存盘分两个线程，帧率只受截屏速度限制（整块 1080p 屏 BitBlt 一次就要 30 多毫秒）
        for (var i = 0; i < 3; i++)
            _freeBuffers.Add(new byte[_region.Width * _region.Height * 4]);
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "ScreenRecorder", Priority = ThreadPriority.AboveNormal };
        _storeThread = new Thread(StoreLoop) { IsBackground = true, Name = "ScreenRecorder.Store" };
        _storeThread.Start();
        _thread.Start();
    }

    public void Pause()
    {
        _paused = true;
        _clock.Stop();
    }

    public void Resume()
    {
        _clock.Start();
        _paused = false;
    }

    /// <summary>录制线程出错（多半是临时目录所在磁盘写满了）时的异常；出错前录的部分仍可导出。</summary>
    public Exception? Error => _error;

    /// <summary>停止录制，返回录好的帧（调用方负责 Dispose，删掉临时文件）。</summary>
    public RecordingFile Stop()
    {
        _stop = true;
        _thread?.Join();
        _storeThread?.Join();
        _clock.Stop();
        _file.Complete(_clock.Elapsed);
        return _file;
    }

    /// <summary>放弃录制：停线程、删临时文件。</summary>
    public void Dispose()
    {
        _stop = true;
        _thread?.Join();
        _storeThread?.Join();
        _file.Dispose();
    }

    private void CaptureLoop()
    {
        var interval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / CaptureFps);
        timeBeginPeriod(1); // Sleep 默认精度约 15.6 毫秒，凑不准 30 帧
        try
        {
            using var grabber = new ScreenGrabber(_region);
            var next = TimeSpan.Zero;
            while (!_stop && _error == null)
            {
                if (_paused)
                {
                    Thread.Sleep(10);
                    continue;
                }
                var now = _clock.Elapsed;
                if (now < next)
                {
                    Thread.Sleep(Math.Max(1, (int)(next - now).TotalMilliseconds));
                    continue;
                }
                if (now >= MaxDuration)
                {
                    LimitReached?.Invoke();
                    break;
                }

                // 存盘线程跟不上时在这里等一个空缓冲区，自然降帧
                byte[] buffer;
                while (!_freeBuffers.TryTake(out buffer!, 50))
                    if (_stop || _error != null)
                        return;
                grabber.Capture(buffer);
                _captured.Add((buffer, now));
                // 截一帧比间隔还慢（如整块 4K 屏）时不追帧，每帧带着自己的时间戳，导出时按实际时间排
                next += interval;
                if (next < _clock.Elapsed)
                    next = _clock.Elapsed;
            }
        }
        catch (Exception ex)
        {
            _error = ex;
            LimitReached?.Invoke(); // 当作录满处理：界面转到导出
        }
        finally
        {
            _captured.CompleteAdding();
            timeEndPeriod(1);
        }
    }

    private void StoreLoop()
    {
        foreach (var (pixels, time) in _captured.GetConsumingEnumerable())
        {
            if (_error == null)
            {
                try
                {
                    _file.Append(pixels, time);
                }
                catch (Exception ex)
                {
                    _error = ex; // 多半是临时目录所在磁盘写满了
                    LimitReached?.Invoke();
                }
            }
            _freeBuffers.Add(pixels);
        }
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);
}

/// <summary>
/// 反复截取同一块屏幕区域：DIB 和内存 DC 只建一次，每帧 BitBlt 进来再画上鼠标指针，输出 BGRX 像素（每行 width*4 字节，自上而下）。
/// 用 SetWindowDisplayAffinity 排除的窗口（录屏边框、控制条）不会被截进来。
/// </summary>
internal sealed class ScreenGrabber : IDisposable
{
    private readonly Rectangle _region;
    private readonly IntPtr _dc;
    private readonly IntPtr _bitmap;
    private readonly IntPtr _oldBitmap;
    private readonly IntPtr _bits;
    private readonly int _length;
    private IntPtr _lastCursor;
    private int _hotX, _hotY;

    public ScreenGrabber(Rectangle region)
    {
        _region = region;
        _length = region.Width * region.Height * 4;
        var info = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = region.Width,
            biHeight = -region.Height, // 负数 = 自上而下
            biPlanes = 1,
            biBitCount = 32,
        };
        var screen = GetDC(IntPtr.Zero);
        try
        {
            _dc = CreateCompatibleDC(screen);
            _bitmap = CreateDIBSection(screen, ref info, 0, out _bits, IntPtr.Zero, 0);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screen);
        }
        if (_dc == IntPtr.Zero || _bitmap == IntPtr.Zero)
            throw new IOException("CreateDIBSection failed");
        _oldBitmap = SelectObject(_dc, _bitmap);
    }

    /// <summary>截一帧写进 target（Width*Height*4 字节）。</summary>
    public void Capture(byte[] target)
    {
        var screen = GetDC(IntPtr.Zero);
        try
        {
            BitBlt(_dc, 0, 0, _region.Width, _region.Height, screen, _region.Left, _region.Top, SRCCOPY | CAPTUREBLT);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screen);
        }
        DrawCursor();
        GdiFlush();
        Marshal.Copy(_bits, target, 0, _length);
    }

    private void DrawCursor()
    {
        var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref info) || (info.flags & CURSOR_SHOWING) == 0 || info.hCursor == IntPtr.Zero)
            return;
        if (info.hCursor != _lastCursor)
        {
            // 热点（箭头尖、I 形光标中心）每种指针只取一次；GetIconInfo 会建两张位图，要删掉
            _lastCursor = info.hCursor;
            _hotX = _hotY = 0;
            if (GetIconInfo(info.hCursor, out var icon))
            {
                _hotX = icon.xHotspot;
                _hotY = icon.yHotspot;
                if (icon.hbmMask != IntPtr.Zero) DeleteObject(icon.hbmMask);
                if (icon.hbmColor != IntPtr.Zero) DeleteObject(icon.hbmColor);
            }
        }
        DrawIconEx(_dc, info.x - _region.Left - _hotX, info.y - _region.Top - _hotY, info.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
    }

    public void Dispose()
    {
        SelectObject(_dc, _oldBitmap);
        DeleteObject(_bitmap);
        DeleteDC(_dc);
    }

    private const int SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;
    private const int CURSOR_SHOWING = 1;
    private const int DI_NORMAL = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize, flags;
        public IntPtr hCursor;
        public int x, y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot, yHotspot;
        public IntPtr hbmMask, hbmColor;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int cx, int cy, int step, IntPtr brush, int flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, int usage, out IntPtr bits, IntPtr section, int offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr src, int srcX, int srcY, int rop);
}

/// <summary>
/// 录好的帧，存在 %TEMP% 下的临时文件里：每帧和上一帧异或后用 Deflate 压缩（屏幕画面大部分不动，异或后几乎全是 0，压得很小也很快）。
/// 导出时按顺序解出来交给 GIF / MP4 编码器。Dispose 时删除临时文件。
/// </summary>
public sealed class RecordingFile : IDisposable
{
    private readonly FileStream _stream;
    private readonly List<(long Offset, int Length, TimeSpan Time)> _index = new();
    private readonly byte[] _previous;
    private readonly byte[] _delta;
    private readonly MemoryStream _buffer = new();
    private readonly object _lock = new();

    public RecordingFile(int width, int height)
    {
        Width = width;
        Height = height;
        _previous = new byte[width * height * 4];
        _delta = new byte[_previous.Length];
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ThreebrookInterpret-rec-{Guid.NewGuid():N}.tmp");
        _stream = new FileStream(Path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1 << 16, FileOptions.DeleteOnClose);
    }

    public int Width { get; }
    public int Height { get; }
    public string Path { get; }

    public int Count
    {
        get { lock (_lock) return _index.Count; }
    }

    /// <summary>录制总时长（停止时的计时，不含暂停）。最后一帧显示到这个时间。</summary>
    public TimeSpan Duration { get; private set; }

    /// <summary>pixels 为 BGRX，每行 Width*4 字节。time 必须递增。</summary>
    public void Append(byte[] pixels, TimeSpan time)
    {
        var current = MemoryMarshal.Cast<byte, ulong>(pixels.AsSpan(0, _previous.Length & ~7));
        var previous = MemoryMarshal.Cast<byte, ulong>(_previous.AsSpan(0, _previous.Length & ~7));
        var delta = MemoryMarshal.Cast<byte, ulong>(_delta.AsSpan(0, _previous.Length & ~7));
        for (var i = 0; i < current.Length; i++)
            delta[i] = current[i] ^ previous[i];
        for (var i = _previous.Length & ~7; i < _previous.Length; i++)
            _delta[i] = (byte)(pixels[i] ^ _previous[i]);
        Buffer.BlockCopy(pixels, 0, _previous, 0, _previous.Length);

        _buffer.SetLength(0);
        using (var deflate = new DeflateStream(_buffer, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(_delta, 0, _delta.Length);

        lock (_lock)
        {
            var offset = _stream.Position;
            _stream.Write(_buffer.GetBuffer(), 0, (int)_buffer.Length);
            _index.Add((offset, (int)_buffer.Length, time));
        }
    }

    internal void Complete(TimeSpan duration)
    {
        lock (_lock)
        {
            _stream.Flush();
            var last = _index.Count > 0 ? _index[^1].Time : TimeSpan.Zero;
            // 至少给最后一帧留一帧的时长
            Duration = duration > last ? duration : last + TimeSpan.FromTicks(TimeSpan.TicksPerSecond / ScreenRecorder.CaptureFps);
        }
    }

    /// <summary>
    /// 按顺序解出每一帧。为了不每帧分配几 MB，返回的像素数组是同一个、会被下一帧覆盖，调用方需要留着就复制。
    /// </summary>
    public IEnumerable<(byte[] Pixels, TimeSpan Time)> ReadFrames()
    {
        List<(long Offset, int Length, TimeSpan Time)> index;
        lock (_lock)
            index = new List<(long, int, TimeSpan)>(_index);

        var frame = new byte[Width * Height * 4];
        var delta = new byte[frame.Length];
        using var reader = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        foreach (var (offset, length, time) in index)
        {
            reader.Position = offset;
            var compressed = new byte[length];
            reader.ReadExactly(compressed);
            using (var deflate = new DeflateStream(new MemoryStream(compressed), CompressionMode.Decompress))
                deflate.ReadExactly(delta);

            var f = MemoryMarshal.Cast<byte, ulong>(frame.AsSpan(0, frame.Length & ~7));
            var d = MemoryMarshal.Cast<byte, ulong>(delta.AsSpan(0, frame.Length & ~7));
            for (var i = 0; i < f.Length; i++)
                f[i] ^= d[i];
            for (var i = frame.Length & ~7; i < frame.Length; i++)
                frame[i] ^= delta[i];
            yield return (frame, time);
        }
    }

    public void Dispose()
    {
        lock (_lock)
            _stream.Dispose(); // DeleteOnClose：临时文件随之删除
    }
}
