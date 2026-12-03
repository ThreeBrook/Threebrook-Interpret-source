using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ThreebrookInterpret.Services;

/// <summary>
/// 录屏导出 MP4：用 Windows 自带的 Media Foundation（IMFSinkWriter + 系统 H.264 编码器），不带 ffmpeg。
/// 和 WindowsOcr 一样直接按 vtable 调用 COM 接口，方法顺序取自 Windows SDK 的 mfreadwrite.h / mfobjects.h。
/// 输入 RGB32（自上而下），SinkWriter 自己插入颜色转换；每帧带实际时间戳（可变帧率），不补帧。
/// Windows N / KN 版没有装媒体功能包时 MFStartup 或创建编码器会失败，界面上提示改用 GIF。
/// </summary>
public static unsafe class Mp4Encoder
{
    /// <summary>系统 H.264 编码器支持的最大尺寸；超过就整体缩小一半（录 4K 以上整屏时）。</summary>
    private const int MaxWidth = 4096, MaxHeight = 2304;

    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00aa00389b71");
    private static readonly Guid MF_TRANSCODE_CONTAINERTYPE = new("150ff23f-4abc-478b-ac4f-e1916fba1cca");
    private static readonly Guid MFTranscodeContainerType_MPEG4 = new("dc6cd05d-b9d0-40ef-bd35-fa622c1ab28a");
    private static readonly Guid MF_SINK_WRITER_DISABLE_THROTTLING = new("08b845d8-2b74-4afe-9d53-be16d2d5ae4f");
    private static readonly Guid MF_PD_DURATION = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static readonly Guid IID_IMF2DBuffer = new("7dc9d5f9-9ed9-44ec-9bbf-0600bb589fbb");
    private static readonly Guid MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");

    private const uint MF_VERSION = 0x00020070;
    private const int MFVideoInterlace_Progressive = 2;
    private const int eAVEncH264VProfile_High = 100;

    // vtable 序号
    private const int Release = 2;
    private const int Attr_GetUINT32 = 7, Attr_GetUINT64 = 8, Attr_SetUINT32 = 21, Attr_SetUINT64 = 22, Attr_SetGUID = 24;
    private const int Sample_SetSampleTime = 36, Sample_SetSampleDuration = 38, Sample_GetBufferByIndex = 40, Sample_AddBuffer = 42;
    private const int Buffer_Lock = 3, Buffer_Unlock = 4, Buffer_SetCurrentLength = 6;
    private const int Buffer2D_Lock2D = 3, Buffer2D_Unlock2D = 4;
    private const int Writer_AddStream = 3, Writer_SetInputMediaType = 4, Writer_BeginWriting = 5, Writer_WriteSample = 6, Writer_Finalize = 11;
    private const int Reader_GetCurrentMediaType = 6, Reader_SetCurrentMediaType = 7, Reader_ReadSample = 9, Reader_GetPresentationAttribute = 12;

    /// <summary>输出尺寸：H.264 要求偶数宽高（裁掉最后一列 / 行），太大时缩小一半。</summary>
    public static (int Width, int Height, int Scale) OutputSize(int width, int height)
    {
        var scale = 1;
        while (width / scale > MaxWidth || height / scale > MaxHeight)
            scale *= 2;
        return ((width / scale) & ~1, (height / scale) & ~1, scale);
    }

    public static void Encode(RecordingFile recording, string path, IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        var (width, height, scale) = OutputSize(recording.Width, recording.Height);
        if (width < 2 || height < 2)
            throw new InvalidOperationException("区域太小");

        CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED); // 已初始化过时返回 S_FALSE / RPC_E_CHANGED_MODE，都不影响
        Check(MFStartup(MF_VERSION, 0));
        IntPtr attributes = 0, writer = 0, outType = 0, inType = 0, held = 0;
        try
        {
            Check(MFCreateAttributes(out attributes, 2));
            SetGuid(attributes, MF_TRANSCODE_CONTAINERTYPE, MFTranscodeContainerType_MPEG4);
            SetUInt32(attributes, MF_SINK_WRITER_DISABLE_THROTTLING, 1);
            File.Delete(path); // SinkWriter 不覆盖已存在的文件
            Check(MFCreateSinkWriterFromURL(path, IntPtr.Zero, attributes, out writer));

            // 码率：屏幕内容按每像素每帧约 0.1 位估，限制在 1–16 Mbps
            var bitrate = (uint)Math.Clamp((long)width * height * ScreenRecorder.CaptureFps / 10, 1_000_000, 16_000_000);
            Check(MFCreateMediaType(out outType));
            SetGuid(outType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            SetGuid(outType, MF_MT_SUBTYPE, MFVideoFormat_H264);
            SetUInt32(outType, MF_MT_AVG_BITRATE, bitrate);
            SetUInt32(outType, MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            SetUInt32(outType, MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_High);
            SetSize(outType, MF_MT_FRAME_SIZE, width, height);
            SetSize(outType, MF_MT_FRAME_RATE, ScreenRecorder.CaptureFps, 1);
            SetSize(outType, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
            uint stream;
            Check(Call(writer, Writer_AddStream, outType, &stream));

            Check(MFCreateMediaType(out inType));
            SetGuid(inType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            SetGuid(inType, MF_MT_SUBTYPE, MFVideoFormat_RGB32);
            SetUInt32(inType, MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            SetUInt32(inType, MF_MT_DEFAULT_STRIDE, (uint)(width * 4)); // 正数 = 自上而下；不写的话 RGB 默认自下而上，视频会倒过来
            SetSize(inType, MF_MT_FRAME_SIZE, width, height);
            SetSize(inType, MF_MT_FRAME_RATE, ScreenRecorder.CaptureFps, 1);
            SetSize(inType, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, int>)VTable(writer, Writer_SetInputMediaType))(writer, stream, inType, IntPtr.Zero));
            Check(Call(writer, Writer_BeginWriting));

            // 每帧先建好样本，等下一帧到了知道时长再写进去
            var heldTime = 0L;
            var total = Math.Max(1, recording.Count);
            var done = 0;
            foreach (var (pixels, time) in recording.ReadFrames())
            {
                cancel.ThrowIfCancellationRequested();
                if (held != 0)
                {
                    WriteHeld(writer, stream, held, heldTime, time.Ticks);
                    held = 0;
                }
                held = CreateSample(pixels, recording.Width, width, height, scale);
                heldTime = time.Ticks; // TimeSpan 的刻度正好是 MF 用的 100 纳秒
                progress?.Report(0.98 * ++done / total);
            }
            if (held != 0)
            {
                WriteHeld(writer, stream, held, heldTime, recording.Duration.Ticks);
                held = 0;
            }
            Check(Call(writer, Writer_Finalize)); // 写 moov 头，收尾较慢
            progress?.Report(1);
        }
        finally
        {
            ReleaseIfNotNull(held);
            ReleaseIfNotNull(inType);
            ReleaseIfNotNull(outType);
            ReleaseIfNotNull(writer);
            ReleaseIfNotNull(attributes);
            MFShutdown();
        }
    }

    private static void WriteHeld(IntPtr writer, uint stream, IntPtr sample, long time, long end)
    {
        try
        {
            Check(((delegate* unmanaged[Stdcall]<IntPtr, long, int>)VTable(sample, Sample_SetSampleTime))(sample, time));
            Check(((delegate* unmanaged[Stdcall]<IntPtr, long, int>)VTable(sample, Sample_SetSampleDuration))(sample, Math.Max(1, end - time)));
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)VTable(writer, Writer_WriteSample))(writer, stream, sample));
        }
        finally
        {
            Marshal.Release(sample);
        }
    }

    /// <summary>把一帧 BGRX 像素拷进 MF 内存缓冲区（必要时裁成偶数、按 scale 取块平均缩小），包成样本。</summary>
    private static IntPtr CreateSample(byte[] pixels, int sourceWidth, int width, int height, int scale)
    {
        var length = width * height * 4;
        Check(MFCreateMemoryBuffer((uint)length, out var buffer));
        try
        {
            byte* data;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)VTable(buffer, Buffer_Lock))(buffer, &data, null, null));
            try
            {
                fixed (byte* src = pixels)
                {
                    if (scale == 1)
                    {
                        for (var y = 0; y < height; y++)
                            Buffer.MemoryCopy(src + (long)y * sourceWidth * 4, data + (long)y * width * 4, width * 4, width * 4);
                    }
                    else
                    {
                        var area = scale * scale;
                        for (var y = 0; y < height; y++)
                        for (var x = 0; x < width; x++)
                        {
                            int b = 0, g = 0, r = 0;
                            for (var dy = 0; dy < scale; dy++)
                            {
                                var p = src + ((long)(y * scale + dy) * sourceWidth + x * scale) * 4;
                                for (var dx = 0; dx < scale; dx++, p += 4)
                                {
                                    b += p[0];
                                    g += p[1];
                                    r += p[2];
                                }
                            }
                            var d = data + ((long)y * width + x) * 4;
                            d[0] = (byte)(b / area);
                            d[1] = (byte)(g / area);
                            d[2] = (byte)(r / area);
                            d[3] = 255;
                        }
                    }
                }
            }
            finally
            {
                Call(buffer, Buffer_Unlock);
            }
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)VTable(buffer, Buffer_SetCurrentLength))(buffer, (uint)length));

            Check(MFCreateSample(out var sample));
            var hr = Call(sample, Sample_AddBuffer, buffer);
            if (hr < 0)
            {
                Marshal.Release(sample);
                Check(hr);
            }
            return sample;
        }
        finally
        {
            Marshal.Release(buffer); // 样本自己持有一份引用
        }
    }

    /// <summary>
    /// 开发自检用：用 Media Foundation 读回 MP4，返回帧数、时长、尺寸和第一帧的 BGRX 像素（解码成 RGB32）。
    /// </summary>
    internal static (int Frames, TimeSpan Duration, int Width, int Height, byte[]? FirstFrame) Probe(string path)
    {
        CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
        Check(MFStartup(MF_VERSION, 0));
        IntPtr attributes = 0, reader = 0, type = 0, current = 0;
        try
        {
            Check(MFCreateAttributes(out attributes, 1));
            SetUInt32(attributes, MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, 1);
            Check(MFCreateSourceReaderFromURL(path, attributes, out reader));
            Check(MFCreateMediaType(out type));
            SetGuid(type, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            SetGuid(type, MF_MT_SUBTYPE, MFVideoFormat_RGB32);
            const uint FirstVideoStream = 0xFFFFFFFC, MediaSource = 0xFFFFFFFF;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, int>)VTable(reader, Reader_SetCurrentMediaType))(reader, FirstVideoStream, IntPtr.Zero, type));
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)VTable(reader, Reader_GetCurrentMediaType))(reader, FirstVideoStream, &current));
            ulong size;
            var guid = MF_MT_FRAME_SIZE;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, ulong*, int>)VTable(current, Attr_GetUINT64))(current, &guid, &size));
            int width = (int)(size >> 32), height = (int)(uint)size;
            uint strideValue;
            guid = MF_MT_DEFAULT_STRIDE;
            var stride = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint*, int>)VTable(current, Attr_GetUINT32))(current, &guid, &strideValue) >= 0
                ? (int)strideValue : width * 4;

            var duration = TimeSpan.Zero;
            var variant = stackalloc byte[32]; // PROPVARIANT，VT_UI8 的值在偏移 8
            new Span<byte>(variant, 32).Clear();
            guid = MF_PD_DURATION;
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, byte*, int>)VTable(reader, Reader_GetPresentationAttribute))(reader, MediaSource, &guid, variant) >= 0)
                duration = TimeSpan.FromTicks(*(long*)(variant + 8));

            var frames = 0;
            byte[]? first = null;
            while (true)
            {
                uint actualStream, flags;
                long timestamp;
                IntPtr sample = 0;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint*, uint*, long*, IntPtr*, int>)VTable(reader, Reader_ReadSample))
                    (reader, FirstVideoStream, 0, &actualStream, &flags, &timestamp, &sample));
                if (sample != 0)
                {
                    frames++;
                    if (first == null)
                        first = CopyFirst(sample, width, height, stride);
                    Marshal.Release(sample);
                }
                if ((flags & 0x2) != 0) // MF_SOURCE_READERF_ENDOFSTREAM
                    break;
            }
            return (frames, duration, width, height, first);
        }
        finally
        {
            ReleaseIfNotNull(current);
            ReleaseIfNotNull(type);
            ReleaseIfNotNull(reader);
            ReleaseIfNotNull(attributes);
            MFShutdown();
        }
    }

    /// <summary>
    /// 解码器输出的缓冲区宽高会补齐到 16 的倍数（如 300×198 实际是 304×208），媒体类型里的 stride 不可靠：
    /// 有 IMF2DBuffer 就用 Lock2D 拿真实行距，否则按缓冲区长度推算。
    /// </summary>
    private static byte[] CopyFirst(IntPtr sample, int width, int height, int stride)
    {
        IntPtr buffer;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)VTable(sample, Sample_GetBufferByIndex))(sample, 0, &buffer));
        try
        {
            var result = new byte[width * height * 4];
            var iid = IID_IMF2DBuffer;
            if (Marshal.QueryInterface(buffer, in iid, out var buffer2d) >= 0)
            {
                try
                {
                    byte* scan0;
                    int pitch;
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, int*, int>)VTable(buffer2d, Buffer2D_Lock2D))(buffer2d, &scan0, &pitch));
                    try
                    {
                        for (var y = 0; y < height; y++) // pitch 为负时 scan0 仍指向最上面一行
                            new ReadOnlySpan<byte>(scan0 + (long)y * pitch, width * 4).CopyTo(result.AsSpan(y * width * 4));
                    }
                    finally
                    {
                        Call(buffer2d, Buffer2D_Unlock2D);
                    }
                }
                finally
                {
                    Marshal.Release(buffer2d);
                }
                return result;
            }

            byte* data;
            uint length;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)VTable(buffer, Buffer_Lock))(buffer, &data, null, &length));
            try
            {
                // 普通内存缓冲区：按长度判断是否补齐到了 16 的倍数
                var padded = ((width + 15) & ~15) * 4;
                if (length != Math.Abs(stride) * height && length % padded == 0 && length / padded >= height)
                    stride = stride < 0 ? -padded : padded;
                // stride 为负表示自下而上
                for (var y = 0; y < height; y++)
                {
                    var row = stride >= 0 ? data + (long)y * stride : data + (long)(height - 1 - y) * -stride;
                    new ReadOnlySpan<byte>(row, width * 4).CopyTo(result.AsSpan(y * width * 4));
                }
                return result;
            }
            finally
            {
                Call(buffer, Buffer_Unlock);
            }
        }
        finally
        {
            Marshal.Release(buffer);
        }
    }

    // —— vtable 调用 ——

    private static void* VTable(IntPtr obj, int slot) => (*(void***)obj)[slot];

    private static int Call(IntPtr obj, int slot) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)VTable(obj, slot))(obj);

    private static int Call(IntPtr obj, int slot, IntPtr arg) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)VTable(obj, slot))(obj, arg);

    private static int Call(IntPtr obj, int slot, IntPtr arg, uint* result) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint*, int>)VTable(obj, slot))(obj, arg, result);

    private static void SetGuid(IntPtr attributes, Guid key, Guid value) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)VTable(attributes, Attr_SetGUID))(attributes, &key, &value));

    private static void SetUInt32(IntPtr attributes, Guid key, uint value) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, int>)VTable(attributes, Attr_SetUINT32))(attributes, &key, value));

    /// <summary>尺寸、帧率、宽高比都是高 32 位 + 低 32 位打包成 UINT64。</summary>
    private static void SetSize(IntPtr attributes, Guid key, int high, int low) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, ulong, int>)VTable(attributes, Attr_SetUINT64))(attributes, &key, ((ulong)(uint)high << 32) | (uint)low));

    private static void ReleaseIfNotNull(IntPtr obj)
    {
        if (obj != 0)
            Marshal.Release(obj);
    }

    private static void Check(int hr)
    {
        if (hr < 0)
            throw new COMException(Loc.F("Record.Mp4Failed", $"0x{hr:X8}"), hr);
    }

    private const int COINIT_MULTITHREADED = 0;

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, int flags);
    [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out IntPtr attributes, uint initialSize);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IntPtr type);
    [DllImport("mfplat.dll")] private static extern int MFCreateSample(out IntPtr sample);
    [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(uint maxLength, out IntPtr buffer);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] private static extern int MFCreateSinkWriterFromURL(string url, IntPtr byteStream, IntPtr attributes, out IntPtr writer);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] private static extern int MFCreateSourceReaderFromURL(string url, IntPtr attributes, out IntPtr reader);
}
