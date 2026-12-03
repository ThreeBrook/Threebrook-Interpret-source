using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ThreebrookInterpret.Services;

/// <summary>
/// 录屏导出 GIF（自己写的编码器，不引入第三方库）：
/// - 帧率最多 15 帧 / 秒，和上一帧完全一样的帧合并成一帧（延时加长），静止画面几乎不占体积；
/// - 每帧只写变化的矩形，矩形里没变的像素用透明色（处置方式"保留"，显示上一帧），LZW 压得更小；
/// - 每帧单独一张调色板：颜色不超过 255 种（界面截图常见）时原样保留，否则在 15 位色直方图上中位切分出 255 色；不做抖动，文字边缘干净；
/// - Netscape 扩展无限循环。
/// </summary>
public static class GifEncoder
{
    public const int MaxFps = 15;

    public static void Encode(RecordingFile recording, string path, IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        int width = recording.Width, height = recording.Height;
        var minInterval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / MaxFps - TimeSpan.TicksPerMillisecond * 3); // 留 3 毫秒余量，30 帧录的隔一帧取一帧
        var total = Math.Max(1, recording.Count);

        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        var writer = new Writer(file, width, height);

        var pending = new byte[width * height * 4]; // 等着确定延时的那一帧
        var pendingTime = TimeSpan.Zero;
        var hasPending = false;
        var read = 0;
        foreach (var (pixels, time) in recording.ReadFrames())
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Report((double)++read / total);
            if (hasPending && (time - pendingTime < minInterval || pixels.AsSpan().SequenceEqual(pending)))
                continue; // 太密或没变化：前一帧多显示一会儿
            if (hasPending)
                writer.WriteFrame(pending, pendingTime, time);
            Buffer.BlockCopy(pixels, 0, pending, 0, pending.Length);
            pendingTime = time;
            hasPending = true;
        }
        if (hasPending)
            writer.WriteFrame(pending, pendingTime, recording.Duration);
        writer.Finish();
    }

    /// <summary>逐帧写 GIF：记着已经显示出来的画面（用来算变化区域）和已写的总时长（延时以百分之一秒计，累计取整不漂移）。</summary>
    private sealed class Writer
    {
        private readonly Stream _out;
        private readonly int _width, _height;
        private readonly byte[] _shown; // 播放器当前显示的原始像素（上一帧写完后的画面）
        private bool _first = true;
        private long _writtenCs;

        public Writer(Stream output, int width, int height)
        {
            _out = output;
            _width = width;
            _height = height;
            _shown = new byte[width * height * 4];

            WriteAscii("GIF89a");
            WriteUInt16(width);
            WriteUInt16(height);
            _out.WriteByte(0); // 没有全局调色板，每帧用自己的
            _out.WriteByte(0); // 背景色索引
            _out.WriteByte(0); // 像素宽高比
            // Netscape 2.0 应用扩展：无限循环
            _out.Write([0x21, 0xFF, 0x0B]);
            WriteAscii("NETSCAPE2.0");
            _out.Write([0x03, 0x01, 0x00, 0x00, 0x00]);
        }

        public void WriteFrame(byte[] pixels, TimeSpan start, TimeSpan end)
        {
            var endCs = Math.Max(_writtenCs + 2, (long)Math.Round(end.TotalMilliseconds / 10)); // 小于 2 的延时浏览器会当成 10
            var delay = (int)Math.Min(ushort.MaxValue, endCs - _writtenCs);
            _writtenCs += delay;

            // 变化区域
            int left = 0, top = 0, right = _width, bottom = _height;
            if (!_first && !ChangedBounds(pixels, out left, out top, out right, out bottom))
            {
                // 理论上不会走到这里（相同帧已在外面合并），保险起见写一个 1×1 的透明帧占住延时
                left = top = 0;
                right = bottom = 1;
            }
            int w = right - left, h = bottom - top;

            // 收集变化的像素；第一帧全部写出，之后没变的像素用透明色
            var useTransparency = !_first;
            var indices = new byte[w * h];
            var colors = new List<int>(); // 需要上色的像素的 RGB
            var source = MemoryMarshal.Cast<byte, uint>(pixels);
            var shown = MemoryMarshal.Cast<byte, uint>(_shown.AsSpan());
            var mask = new bool[w * h];
            for (var y = 0; y < h; y++)
            {
                var row = (top + y) * _width + left;
                for (var x = 0; x < w; x++)
                {
                    var p = source[row + x] & 0xFFFFFF;
                    if (useTransparency && p == (shown[row + x] & 0xFFFFFF))
                        continue;
                    mask[y * w + x] = true;
                    colors.Add((int)p);
                }
            }

            var palette = Palette.Build(colors);
            var transparent = useTransparency ? palette.Count : -1;
            var paletteSize = palette.Count + (useTransparency ? 1 : 0);
            var bits = 1;
            while ((1 << bits) < paletteSize)
                bits++;

            var c = 0;
            for (var i = 0; i < indices.Length; i++)
                indices[i] = mask[i] ? palette.IndexOf(colors[c++]) : (byte)transparent;

            // 图形控制扩展：处置方式 1（保留），透明色，延时
            _out.Write([0x21, 0xF9, 0x04, (byte)((1 << 2) | (useTransparency ? 1 : 0))]);
            WriteUInt16(delay);
            _out.WriteByte((byte)Math.Max(0, transparent));
            _out.WriteByte(0);

            // 图像描述 + 局部调色板
            _out.WriteByte(0x2C);
            WriteUInt16(left);
            WriteUInt16(top);
            WriteUInt16(w);
            WriteUInt16(h);
            _out.WriteByte((byte)(0x80 | (bits - 1)));
            for (var i = 0; i < 1 << bits; i++)
            {
                var rgb = i < palette.Count ? palette.Colors[i] : 0;
                _out.WriteByte((byte)(rgb >> 16));
                _out.WriteByte((byte)(rgb >> 8));
                _out.WriteByte((byte)rgb);
            }
            Lzw.Write(_out, indices, Math.Max(2, bits));

            // 更新"当前显示的画面"：写出的像素按原始颜色记（和下一帧比较用原始颜色，不用量化后的）
            for (var y = 0; y < h; y++)
            {
                var row = (top + y) * _width + left;
                for (var x = 0; x < w; x++)
                    if (mask[y * w + x])
                        shown[row + x] = source[row + x];
            }
            _first = false;
        }

        private bool ChangedBounds(byte[] pixels, out int left, out int top, out int right, out int bottom)
        {
            var source = MemoryMarshal.Cast<byte, uint>(pixels);
            var shown = MemoryMarshal.Cast<byte, uint>(_shown);
            left = _width;
            right = 0;
            top = -1;
            bottom = 0;
            for (var y = 0; y < _height; y++)
            {
                var a = source.Slice(y * _width, _width);
                var b = shown.Slice(y * _width, _width);
                if (a.SequenceEqual(b))
                    continue;
                if (top < 0)
                    top = y;
                bottom = y + 1;
                var l = 0;
                while ((a[l] & 0xFFFFFF) == (b[l] & 0xFFFFFF) && l < _width - 1)
                    l++;
                var r = _width - 1;
                while ((a[r] & 0xFFFFFF) == (b[r] & 0xFFFFFF) && r > l)
                    r--;
                left = Math.Min(left, l);
                right = Math.Max(right, r + 1);
            }
            if (top < 0 || right <= left)
            {
                top = 0;
                return false;
            }
            return true;
        }

        public void Finish()
        {
            _out.WriteByte(0x3B);
            _out.Flush();
        }

        private void WriteUInt16(int value)
        {
            _out.WriteByte((byte)value);
            _out.WriteByte((byte)(value >> 8));
        }

        private void WriteAscii(string text)
        {
            foreach (var ch in text)
                _out.WriteByte((byte)ch);
        }
    }

    /// <summary>一帧的调色板（最多 255 色，留一个给透明色）。</summary>
    private sealed class Palette
    {
        private const int MaxColors = 255;

        public readonly List<int> Colors = new();
        private Dictionary<int, byte>? _exact;
        private byte[]? _binToIndex; // 15 位色 → 调色板序号

        public int Count => Colors.Count;

        public byte IndexOf(int rgb) =>
            _exact != null ? _exact[rgb] : _binToIndex![Bin(rgb)];

        private static int Bin(int rgb) => ((rgb >> 9) & 0x7C00) | ((rgb >> 6) & 0x3E0) | ((rgb >> 3) & 0x1F);

        public static Palette Build(List<int> colors)
        {
            var palette = new Palette();
            // 颜色少：原样保留
            var exact = new Dictionary<int, byte>();
            foreach (var rgb in colors)
            {
                if (exact.ContainsKey(rgb))
                    continue;
                if (exact.Count == MaxColors)
                {
                    exact = null;
                    break;
                }
                exact[rgb] = (byte)exact.Count;
                palette.Colors.Add(rgb);
            }
            if (exact != null)
            {
                if (palette.Colors.Count == 0)
                    palette.Colors.Add(0);
                palette._exact = exact;
                return palette;
            }

            palette.Colors.Clear();
            palette.MedianCut(colors);
            return palette;
        }

        /// <summary>在 32×32×32 的直方图上中位切分：每次切开"颜色跨度 × 像素数"最大的盒子，沿最长的轴按像素数对半分。</summary>
        private void MedianCut(List<int> colors)
        {
            var count = new int[32768];
            var sumR = new long[32768];
            var sumG = new long[32768];
            var sumB = new long[32768];
            foreach (var rgb in colors)
            {
                var bin = Bin(rgb);
                count[bin]++;
                sumR[bin] += (rgb >> 16) & 0xFF;
                sumG[bin] += (rgb >> 8) & 0xFF;
                sumB[bin] += rgb & 0xFF;
            }
            var bins = new List<int>();
            for (var i = 0; i < count.Length; i++)
                if (count[i] > 0)
                    bins.Add(i);

            var boxes = new List<List<int>> { bins };
            while (boxes.Count < MaxColors)
            {
                // 挑最值得切的盒子
                int best = -1, bestAxis = 0;
                long bestScore = 0;
                for (var b = 0; b < boxes.Count; b++)
                {
                    if (boxes[b].Count < 2)
                        continue;
                    var (axis, range) = LongestAxis(boxes[b]);
                    long pixels = 0;
                    foreach (var bin in boxes[b])
                        pixels += count[bin];
                    var score = range * pixels;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = b;
                        bestAxis = axis;
                    }
                }
                if (best < 0)
                    break;

                var box = boxes[best];
                var shift = bestAxis * 5;
                box.Sort((x, y) => ((x >> shift) & 31).CompareTo((y >> shift) & 31));
                long half = 0, totalPixels = 0;
                foreach (var bin in box)
                    totalPixels += count[bin];
                var split = 1;
                for (var i = 0; i < box.Count - 1; i++)
                {
                    half += count[box[i]];
                    split = i + 1;
                    if (half * 2 >= totalPixels)
                        break;
                }
                boxes[best] = box.GetRange(0, split);
                boxes.Add(box.GetRange(split, box.Count - split));
            }

            _binToIndex = new byte[32768];
            foreach (var box in boxes)
            {
                long n = 0, r = 0, g = 0, b = 0;
                foreach (var bin in box)
                {
                    n += count[bin];
                    r += sumR[bin];
                    g += sumG[bin];
                    b += sumB[bin];
                    _binToIndex[bin] = (byte)Colors.Count;
                }
                Colors.Add((int)(((r / n) << 16) | ((g / n) << 8) | (b / n)));
            }
        }

        /// <summary>返回跨度最大的轴（0 = 蓝，1 = 绿，2 = 红，对应 15 位色里的位置）和跨度。</summary>
        private static (int Axis, int Range) LongestAxis(List<int> box)
        {
            int bestAxis = 0, bestRange = -1;
            for (var axis = 0; axis < 3; axis++)
            {
                int min = 31, max = 0;
                foreach (var bin in box)
                {
                    var v = (bin >> (axis * 5)) & 31;
                    min = Math.Min(min, v);
                    max = Math.Max(max, v);
                }
                if (max - min > bestRange)
                {
                    bestRange = max - min;
                    bestAxis = axis;
                }
            }
            return (bestAxis, bestRange);
        }
    }

    /// <summary>GIF 的变长 LZW（最长 12 位码，字典满了发清除码重来），按经典 compress 的散列表实现；输出分成不超过 255 字节的子块。</summary>
    private static class Lzw
    {
        private const int MaxBits = 12;
        private const int MaxMaxCode = 1 << MaxBits;
        private const int HashSize = 5003; // 80% 占用率的素数
        private const int HashShift = 4;

        public static void Write(Stream output, byte[] pixels, int minCodeSize)
        {
            output.WriteByte((byte)minCodeSize);
            var state = new State(output, minCodeSize + 1);
            var hashCodes = new int[HashSize];
            var hashValues = new int[HashSize];
            Array.Fill(hashCodes, -1);

            var clearCode = 1 << minCodeSize;
            var freeEntry = clearCode + 2;
            state.Output(clearCode, freeEntry);

            var prefix = pixels.Length > 0 ? pixels[0] : 0;
            for (var p = 1; p < pixels.Length; p++)
            {
                int c = pixels[p];
                var key = (c << MaxBits) + prefix;
                var i = (c << HashShift) ^ prefix;
                if (hashCodes[i] == key)
                {
                    prefix = hashValues[i];
                    continue;
                }
                if (hashCodes[i] >= 0)
                {
                    var step = i == 0 ? 1 : HashSize - i;
                    var found = false;
                    do
                    {
                        if ((i -= step) < 0)
                            i += HashSize;
                        if (hashCodes[i] == key)
                        {
                            prefix = hashValues[i];
                            found = true;
                            break;
                        }
                    } while (hashCodes[i] >= 0);
                    if (found)
                        continue;
                }
                state.Output(prefix, freeEntry);
                prefix = c;
                if (freeEntry < MaxMaxCode)
                {
                    hashValues[i] = freeEntry++;
                    hashCodes[i] = key;
                }
                else
                {
                    Array.Fill(hashCodes, -1);
                    freeEntry = clearCode + 2;
                    state.Clear = true;
                    state.Output(clearCode, freeEntry);
                }
            }
            state.Output(prefix, freeEntry);
            state.Output(clearCode + 1, freeEntry); // 结束码
            state.Flush();
            output.WriteByte(0); // 块结束
        }

        private sealed class State
        {
            private readonly Stream _output;
            private readonly int _initBits;
            private readonly byte[] _block = new byte[255];
            private int _blockLength;
            private int _accumulator;
            private int _bitCount;
            private int _bits;
            private int _maxCode;
            public bool Clear;

            public State(Stream output, int initBits)
            {
                _output = output;
                _initBits = _bits = initBits;
                _maxCode = (1 << initBits) - 1;
            }

            /// <summary>写一个码；写完后如果下一个要分配的码超出了当前位数能表示的范围，位数加一。</summary>
            public void Output(int code, int freeEntry)
            {
                _accumulator &= (1 << _bitCount) - 1;
                _accumulator |= code << _bitCount;
                _bitCount += _bits;
                while (_bitCount >= 8)
                {
                    AddByte((byte)_accumulator);
                    _accumulator >>= 8;
                    _bitCount -= 8;
                }
                if (freeEntry > _maxCode || Clear)
                {
                    if (Clear)
                    {
                        _bits = _initBits;
                        _maxCode = (1 << _bits) - 1;
                        Clear = false;
                    }
                    else
                    {
                        _bits++;
                        _maxCode = _bits == MaxBits ? MaxMaxCode : (1 << _bits) - 1;
                    }
                }
            }

            public void Flush()
            {
                while (_bitCount > 0)
                {
                    AddByte((byte)_accumulator);
                    _accumulator >>= 8;
                    _bitCount -= 8;
                }
                FlushBlock();
            }

            private void AddByte(byte value)
            {
                _block[_blockLength++] = value;
                if (_blockLength == 255)
                    FlushBlock();
            }

            private void FlushBlock()
            {
                if (_blockLength == 0)
                    return;
                _output.WriteByte((byte)_blockLength);
                _output.Write(_block, 0, _blockLength);
                _blockLength = 0;
            }
        }
    }
}
