using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ThreebrookInterpret.Services;
using ThreebrookInterpret.Views;

namespace ThreebrookInterpret;

public partial class App : Application
{
    public static AppSettings Settings { get; private set; } = AppSettings.CreateDefault();
    public static bool IsExiting { get; private set; }
    public static App Instance => (App)Current;

    private const string ShowSettingsEventName = @"Local\ThreebrookInterpret.ShowSettings";

    private Mutex? _singleInstance;
    private EventWaitHandle? _showSettingsEvent;
    private EventWaitHandle? _quitEvent;
    private TrayIcon? _tray;
    private HotkeyManager? _hotkeys;
    private TranslateWindow? _translateWindow;
    private ClipboardHistory? _history;
    private TranslationHistory? _translations;
    private HistoryWindow? _historyWindow;
    private SettingsWindow? _settingsWindow;
    private ScreenshotOverlay? _screenshotOverlay;
    private bool _readingSelection;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 开发用：把各窗口按浅色 / 深色渲染成 PNG 后退出，不占用单实例、不读写用户数据
        if (e.Args.Length == 2 && e.Args[0] is "--render-previews" or "--render-promo")
        {
            base.OnStartup(e);
            if (e.Args[0] == "--render-promo")
                PreviewRenderer.RunPromo(e.Args[1]); // 宣传图：真实窗口摆在品牌背景上，2 倍分辨率
            else
                PreviewRenderer.Run(e.Args[1]);
            IsExiting = true;
            Shutdown();
            return;
        }

        // 开发用：同一张图分别用 Windows OCR 和高精度识别跑一遍，结果写进文本文件（不读写用户数据）
        if (e.Args.Length == 3 && e.Args[0] == "--ocr-compare")
        {
            base.OnStartup(e);
            PreviewRenderer.CompareOcr(e.Args[1], e.Args[2]);
            IsExiting = true;
            Shutdown();
            return;
        }

        // 开发用：原位翻译走一遍真实流程（识别 → 引擎 → 盖上译文），结果存成 PNG（不读写用户数据）
        if (e.Args.Length is 3 or 4 or 5 && e.Args[0] == "--translate-image")
        {
            base.OnStartup(e);
            PreviewRenderer.TranslateImage(e.Args[1], e.Args[2], e.Args.Length > 3 ? e.Args[3] : "bing", e.Args.Length > 4 ? e.Args[4] : "auto");
            IsExiting = true;
            Shutdown();
            return;
        }

        // 开发用：合成画面走一遍录屏存帧和 GIF / MP4 导出，检查能读回、帧数和时长对（不读写用户数据）
        if (e.Args.Length is 2 or 3 && e.Args[0] == "--record-test")
        {
            base.OnStartup(e);
            PreviewRenderer.RecordTest(e.Args[1], live: e.Args.Length == 3 && e.Args[2] == "live");
            IsExiting = true;
            Shutdown();
            return;
        }

        // 安装包 / 卸载：进入安装模式，不占用单实例、不读写配置、不建托盘
        if (Setup.SetupEntry.TryRun(this, e.Args))
        {
            base.OnStartup(e);
            return;
        }

        _singleInstance = new Mutex(true, @"Local\ThreebrookInterpret.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            // 已在运行：通知正在运行的实例打开设置窗口
            if (EventWaitHandle.TryOpenExisting(ShowSettingsEventName, out var showSettings))
            {
                showSettings.Set();
                showSettings.Dispose();
            }
            Shutdown();
            return;
        }
        _showSettingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSettingsEventName);
        ThreadPool.RegisterWaitForSingleObject(_showSettingsEvent,
            (_, _) => Dispatcher.BeginInvoke(ShowSettings), null, Timeout.Infinite, executeOnlyOnce: false);
        // 安装程序覆盖安装、卸载时通知正在运行的实例正常退出（删托盘图标）
        _quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Setup.SetupEngine.QuitEventName);
        ThreadPool.RegisterWaitForSingleObject(_quitEvent,
            (_, _) => Dispatcher.BeginInvoke(ExitApp), null, Timeout.Infinite, executeOnlyOnce: true);

        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        if (!SettingsStore.IsPortable)
            LegacyMigration.Run(); // 改名前的数据目录、开机自启项迁移到新名字
        Setup.SetupEngine.RemoveStaleOldFiles(AppContext.BaseDirectory); // 上次安装被占用没删成的旧文件
        LoadSettings();
        Loc.Apply(Settings.Language);
        SettingsStore.LocalizeDefaultEngineNames(Settings, Loc.IsEnglish);
        ThemeManager.Initialize();
        // 规范 §5：提示气泡悬停 0.4 秒后出现
        ToolTipService.InitialShowDelayProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(400));
        _translations = new TranslationHistory();
        _translateWindow = new TranslateWindow(_translations);
        _history = new ClipboardHistory();

        _tray = new TrayIcon();
        _tray.InputTranslateRequested += () => _translateWindow.ShowAndFocus();
        // 等托盘菜单消失后再截图，免得把菜单截进去
        _tray.ScreenshotRequested += async () =>
        {
            await Task.Delay(250);
            StartScreenshot(translateMode: false);
        };
        _tray.ScreenshotTranslateRequested += async () =>
        {
            await Task.Delay(250);
            StartScreenshot(translateMode: true);
        };
        _tray.HistoryRequested += ToggleHistory;
        _tray.SettingsRequested += ShowSettings;
        _tray.OpenSettingsFileRequested += () => Process.Start("notepad.exe", $"\"{SettingsStore.SettingsPath}\"");
        _tray.ReloadSettingsRequested += ReloadSettings;
        _tray.OpenDataFolderRequested += () => Process.Start("explorer.exe", $"\"{SettingsStore.DataDirectory}\"");
        _tray.ExitRequested += ExitApp;

        _hotkeys = new HotkeyManager();
        RegisterHotkeys();

        // 启动完成后回收初始化时的临时对象
        // 安装程序装好后打开（--welcome）：弹出设置窗口并提示在托盘里，免得以为没装好
        if (e.Args.Contains("--welcome"))
        {
            ShowSettings();
            _tray.ShowMessage(Loc.F("App.InstalledTitle", AppInfo.Name), Loc.T("App.InstalledText"));
        }

        _ = Task.Delay(3000).ContinueWith(_ => Dispatcher.Invoke(CollectGarbage));
    }

    // —— 配置 ——

    /// <summary>界面预览用默认配置，不读用户的 settings.json。</summary>
    internal static void UsePreviewSettings(string theme) => Settings = new AppSettings { Theme = theme, Engines = AppSettings.CreateDefault().Engines };

    private void LoadSettings()
    {
        try
        {
            Settings = SettingsStore.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // 配置文件写错时先备份原文件，再用默认配置运行；之后任何保存都不会让原内容（如 API Key）丢失
            Settings = AppSettings.CreateDefault();
            string backupNote;
            try
            {
                backupNote = SettingsStore.BackupBrokenFile() is { } backup ? Loc.F("App.SettingsBackedUp", backup) : "";
            }
            catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException)
            {
                backupNote = Loc.F("App.SettingsBackupFailed", backupError.Message);
            }
            MessageBox.Show(Loc.F("App.SettingsLoadFailed", ex.Message, backupNote),
                AppInfo.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ReloadSettings()
    {
        LoadSettings();
        OnSettingsChanged();
        _tray?.ShowMessage(AppInfo.Name, Loc.T("App.SettingsReloaded"));
    }

    /// <summary>设置窗口点"保存"后调用。</summary>
    public void ApplySettings(AppSettings settings)
    {
        Settings = settings;
        try
        {
            SettingsStore.Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(Loc.F("App.SettingsSaveFailed", ex.Message), AppInfo.Name,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        OnSettingsChanged();
    }

    /// <summary>设置窗口录入快捷键时暂停全局快捷键，否则按下已占用的组合会被截走（无法对调两个快捷键）。</summary>
    public void SuspendHotkeys() => _hotkeys?.UnregisterAll();

    public void ResumeHotkeys() => RegisterHotkeys();

    private void OnSettingsChanged()
    {
        ThemeManager.Apply();
        Loc.Apply(Settings.Language);
        SettingsStore.LocalizeDefaultEngineNames(Settings, Loc.IsEnglish);
        _translateWindow?.LoadTargets();
        _history?.Trim();
        _translations?.Trim();
        RegisterHotkeys();
    }

    private void ShowSettings()
    {
        if (_settingsWindow != null)
        {
            BringToFront(_settingsWindow);
            return;
        }
        _settingsWindow = new SettingsWindow();
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        BringToFront(_settingsWindow);
    }

    /// <summary>从托盘或另一个进程触发时，Activate 可能被系统的前台锁拦住，临时置顶确保窗口出现在最前。</summary>
    private static void BringToFront(Window window)
    {
        window.Topmost = true;
        window.Activate();
        window.Topmost = false;
    }

    private void RegisterHotkeys()
    {
        if (_hotkeys == null || _tray == null || _translateWindow == null)
            return;

        _hotkeys.UnregisterAll();
        var hotkeys = Settings.Hotkeys;
        _tray.SetHotkeys(hotkeys);

        var failed = new List<string>();
        var used = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Register(string name, string gesture, Action handler)
        {
            if (string.IsNullOrWhiteSpace(gesture))
                return;
            var key = HotkeyManager.Normalize(gesture);
            if (used.TryGetValue(key, out var other))
                failed.Add(Loc.F("App.HotkeyDuplicate", name, gesture, other));
            else if (!_hotkeys.Register(gesture, handler))
                failed.Add(Loc.F("App.HotkeyTaken", name, gesture));
            used[key] = name;
        }
        Register(Loc.T("Common.InputTranslate"), hotkeys.InputTranslate, _translateWindow.Toggle);
        Register(Loc.T("Common.SelectionTranslate"), hotkeys.SelectionTranslate, TranslateSelection);
        Register(Loc.T("Common.Screenshot"), hotkeys.Screenshot, () => StartScreenshot(translateMode: false));
        Register(Loc.T("Common.ScreenshotTranslate"), hotkeys.ScreenshotTranslate, () => StartScreenshot(translateMode: true));
        Register(Loc.T("Common.History"), hotkeys.History, ToggleHistory);

        if (failed.Count > 0)
            _tray.ShowMessage(Loc.T("App.HotkeyFailedTitle"), Loc.F("App.HotkeyFailedText", string.Join(Loc.T("App.HotkeySeparator"), failed)), warning: true);
    }

    // —— 功能入口 ——

    private async void TranslateSelection()
    {
        if (_readingSelection || _translateWindow == null)
            return;

        _readingSelection = true;
        try
        {
            var text = await SelectionReader.GetSelectedTextAsync();
            _translateWindow.ShowAtCursor(PrepareText(text));
        }
        finally
        {
            _readingSelection = false;
        }
    }

    public void TranslateText(string text) => _translateWindow?.ShowAtCursor(text);

    private LongScreenshotWindow? _longScreenshot;

    /// <summary>长截图：截图遮罩里框选后点「长截图」进入，region 为屏幕物理像素区域。</summary>
    public void StartLongScreenshot(System.Drawing.Rectangle region)
    {
        if (_longScreenshot != null || region.Width < 20 || region.Height < 40)
            return;
        _longScreenshot = new LongScreenshotWindow(region);
        _longScreenshot.Closed += (_, _) =>
        {
            _longScreenshot = null;
            Dispatcher.BeginInvoke(CollectGarbage, DispatcherPriority.ApplicationIdle);
        };
        _longScreenshot.Start();
    }

    private RecordWindow? _recordWindow;

    /// <summary>录屏：截图遮罩里框选后点「录屏」进入，region 为屏幕物理像素区域。</summary>
    public void StartScreenRecording(System.Drawing.Rectangle region)
    {
        if (_recordWindow != null || _longScreenshot != null || region.Width < 16 || region.Height < 16)
            return;
        _recordWindow = new RecordWindow(region);
        _recordWindow.Closed += (_, _) =>
        {
            _recordWindow = null;
            Dispatcher.BeginInvoke(CollectGarbage, DispatcherPriority.ApplicationIdle);
        };
        _recordWindow.Start();
    }

    private void StartScreenshot(bool translateMode)
    {
        // 长截图、录屏进行中不再开截图遮罩（遮罩会被截进去）
        if (_screenshotOverlay != null || _longScreenshot != null || _recordWindow != null)
            return;

        var (image, bounds) = ScreenCapture.CaptureVirtualScreen();
        _screenshotOverlay = new ScreenshotOverlay(image, bounds, translateMode);
        _screenshotOverlay.Closed += (_, _) =>
        {
            _screenshotOverlay = null;
            // 整屏截图位图较大，关闭后及时回收
            Dispatcher.BeginInvoke(CollectGarbage, DispatcherPriority.ApplicationIdle);
        };
        _screenshotOverlay.Show();
    }

    /// <summary>识别图片文字；translate 为 true 时直接翻译，否则只显示识别结果。</summary>
    public async void RecognizeImage(BitmapSource image, bool translate)
    {
        try
        {
            if (OcrService.UsesPaddle)
                _translateWindow?.ShowRecognizing();
            var text = await OcrService.RecognizeAsync(image);
            ShowRecognizedText(text, translate);
        }
        catch (Exception ex)
        {
            ShowOcrError(ex);
            if (_translateWindow?.IsVisible == true)
                _translateWindow.ShowAtCursor(null, translate: false, emptyHint: Loc.T("App.OcrFailed")); // 别停在"正在识别"
        }
    }

    /// <summary>显示已识别的文字（钉图已在后台识别过，不用再识别一遍）；translate 为 true 时直接翻译。</summary>
    /// <remarks>识别结果已按版面排好、按设置接好折行（OcrService.ToText），这里不再用 PrepareText 合并。</remarks>
    public void ShowRecognizedText(string text, bool translate) =>
        _translateWindow?.ShowAtCursor(text, translate, emptyHint: Loc.T("App.NoTextFound"));

    // OCR 走 WinRT，HRESULT 会被映射成各种异常类型；都用托盘提示，不弹程序出错对话框
    public void ShowOcrError(Exception ex) => _tray?.ShowMessage(Loc.T("App.OcrFailed"), ex.Message, warning: true);

    internal static string? PrepareText(string? text) =>
        text != null && Settings.MergeLineBreaks ? TextUtil.MergeLines(text) : text;

    private void ToggleHistory() => GetHistoryWindow()?.Toggle();

    /// <summary>翻译窗口的历史按钮、托盘菜单"翻译历史"：打开历史窗口的"翻译"页。</summary>
    public void ShowTranslationHistory() => GetHistoryWindow()?.ShowTranslations();

    /// <summary>历史窗口里打开一条翻译记录：原文和当时的译文放回翻译窗口。</summary>
    public void OpenTranslationRecord(TranslationRecord record) => _translateWindow?.ShowRecord(record);

    private HistoryWindow? GetHistoryWindow()
    {
        if (_history == null)
            return null;
        return _historyWindow ??= new HistoryWindow(_history, _translations);
    }

    public void ClearHistory() => _history?.Clear();

    public void ClearTranslationHistory() => _translations?.Clear();

    // —— 退出与异常 ——

    private void ExitApp()
    {
        IsExiting = true;
        _hotkeys?.Dispose();
        _history?.Dispose();
        _translations?.Dispose();
        _tray?.Dispose();
        Shutdown();
    }

    /// <summary>
    /// 只做垃圾回收，不再强制裁剪工作集：那样会把 WPF 代码和资源换出内存，下次按快捷键时首帧明显变慢。
    /// </summary>
    private static void CollectGarbage()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(SettingsStore.DataDirectory);
            File.AppendAllText(Path.Combine(SettingsStore.DataDirectory, "error.log"), $"[{DateTime.Now:u}] {e.Exception}\n\n");
        }
        catch (IOException)
        {
        }
        MessageBox.Show(e.Exception.Message, Loc.F("App.ErrorTitle", AppInfo.Name), MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
