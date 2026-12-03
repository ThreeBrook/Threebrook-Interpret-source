using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace ThreebrookInterpret.Services;

/// <summary>截图、钉图共用的复制 / 保存操作。</summary>
public static class ImageActions
{
    public static void Copy(BitmapSource image)
    {
        var data = new DataObject();
        data.SetImage(image);
        // 部分程序（如浏览器、聊天软件）优先读取 PNG 格式
        data.SetData("PNG", new MemoryStream(Encode(image, ".png")));
        SetClipboard(data);
    }

    /// <summary>复制钉图上选中的文字。</summary>
    public static void CopyText(string text)
    {
        var data = new DataObject();
        data.SetText(text);
        SetClipboard(data);
    }

    /// <summary>
    /// 剪贴板可能正被别的程序占用，稍等重试几次。放上去和"刷新"（让程序退出后数据还在）分两步：
    /// 远程控制、剪贴板同步之类的程序一见剪贴板变化就去读，SetDataObject(copy: true) 放上去后紧接着刷新会撞上它们打开剪贴板（CLIPBRD_E_CANT_OPEN），
    /// 整个重来又会再次触发它们去读。所以只重试刷新；一直刷不进去也没关系，数据已经在剪贴板上，程序开着就能粘贴。
    /// </summary>
    private static void SetClipboard(DataObject data)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                Clipboard.SetDataObject(data, copy: false);
                break;
            }
            catch (COMException) when (i < 5)
            {
                Thread.Sleep(30);
            }
        }
        for (var i = 0; i < 10; i++)
        {
            try
            {
                Clipboard.Flush();
                return;
            }
            catch (COMException)
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>保存图片，返回保存路径；用户取消时返回 null。</summary>
    public static string? Save(BitmapSource image, Window? owner)
    {
        var settings = App.Settings.Screenshot;
        var extension = settings.ImageFormat.Equals("jpg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ".png";
        var path = ChooseSavePath(extension, Loc.T("Image.Filter"), extension == ".jpg" ? 2 : 1, owner);
        if (path == null)
            return null;

        try
        {
            File.WriteAllBytes(path, Encode(image, Path.GetExtension(path)));
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowSaveFailed(ex.Message, owner);
            return null;
        }
    }

    /// <summary>
    /// 决定保存位置：设置里开了"每次询问"就弹另存为对话框（取消返回 null），否则直接用截图保存目录下的新文件名。
    /// 录屏导出也走这里，和截图存在同一个地方。
    /// </summary>
    public static string? ChooseSavePath(string extension, string filter, int filterIndex, Window? owner)
    {
        var settings = App.Settings.Screenshot;
        var directory = EnsureDirectory(settings.SaveDirectory);
        var fileName = UniqueFileName(directory, $"Threebrook_{DateTime.Now:yyyyMMdd_HHmmss}", extension);
        if (!settings.AskSavePath)
            return Path.Combine(directory, fileName);

        var dialog = new SaveFileDialog
        {
            InitialDirectory = directory,
            FileName = fileName,
            Filter = filter,
            FilterIndex = filterIndex,
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    public static void ShowSaveFailed(string message, Window? owner)
    {
        if (owner != null)
            MessageBox.Show(owner, Loc.F("Image.SaveFailed", message), AppInfo.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
        else
            MessageBox.Show(Loc.F("Image.SaveFailed", message), AppInfo.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>把文件放进剪贴板（同资源管理器里复制文件），聊天软件里可以直接粘贴发送。</summary>
    public static void CopyFile(string path)
    {
        var data = new DataObject();
        data.SetFileDropList(new System.Collections.Specialized.StringCollection { path });
        data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(1))); // DROPEFFECT_COPY
        SetClipboard(data);
    }

    /// <summary>设置的目录不可用（如拔掉的 U 盘、无权限）时改用默认目录 图片\三溪通译。</summary>
    private static string EnsureDirectory(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            try
            {
                Directory.CreateDirectory(configured);
                return configured;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // 落到默认目录
            }
        }
        Directory.CreateDirectory(ScreenshotSettings.DefaultSaveDirectory);
        return ScreenshotSettings.DefaultSaveDirectory;
    }

    /// <summary>同一秒内连续保存不会互相覆盖：已存在时加 _2、_3。</summary>
    private static string UniqueFileName(string directory, string baseName, string extension)
    {
        var name = baseName + extension;
        for (var i = 2; File.Exists(Path.Combine(directory, name)); i++)
            name = $"{baseName}_{i}{extension}";
        return name;
    }

    private static byte[] Encode(BitmapSource image, string extension)
    {
        BitmapEncoder encoder = extension.ToLowerInvariant() is ".jpg" or ".jpeg"
            ? new JpegBitmapEncoder { QualityLevel = 92 }
            : new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
