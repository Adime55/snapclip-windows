using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using System.Windows.Forms;
using SnapClip.App.Services;
using SnapClip.App.UI;
using SnapClip.Core.Models;
using SnapClip.Core.Settings;
using SnapClip.Core.Storage;
using Application = System.Windows.Application;

namespace SnapClip.App;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private SQLiteStore? _sqliteStore;
    private AppSettingsStore? _settings;
    private ClipboardRepository? _clipRepo;
    private PhraseRepository? _phraseRepo;
    private SoundEffectService? _sound;
    private ClipboardMonitorService? _clipboardMonitor;
    private FocusPasteService? _pasteService;
    private HotkeyService? _hotkeyService;
    private TempRecordingCleanupService? _recordingCleanup;
    private ScreenRecorderService? _recorderService;
    private RecordingCoordinator? _recordingCoordinator;

    private FloatingPanelWindow? _mainPanel;
    private SettingsWindow? _settingsWindow;
    private ScreenshotOverlayWindow? _activeScreenshot;
    private NotifyIcon? _trayIcon;
    private Icon? _normalTrayIcon;
    private Icon? _recordingTrayIcon;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "Local\\SnapClipWindowsSingleInstanceMutex", out bool createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        _settings = new AppSettingsStore();
        _sqliteStore = new SQLiteStore();
        _clipRepo = new ClipboardRepository(_sqliteStore);
        _phraseRepo = new PhraseRepository(_sqliteStore);
        _sound = new SoundEffectService(_settings);
        _clipboardMonitor = new ClipboardMonitorService(_clipRepo, _settings, _sound);
        _pasteService = new FocusPasteService(_settings, _clipboardMonitor, _sound);
        _hotkeyService = new HotkeyService(_settings, _phraseRepo);
        _recordingCleanup = new TempRecordingCleanupService(_clipboardMonitor);
        _recorderService = new ScreenRecorderService(_recordingCleanup);

        _recordingCleanup.CleanupStaleOnLaunch();

        bool isBrandNew = !_settings.Current.HasLaunchedBefore;
        SeedStarterPhrasesIfEmpty();
        _settings.Current.HasLaunchedBefore = true;
        _settings.Save();

        _mainPanel = new FloatingPanelWindow(
            _settings,
            _clipRepo,
            _phraseRepo,
            _hotkeyService,
            _pasteService,
            _sound,
            onStartScreenshot: StartScreenshot,
            onStartRecording: () => _recordingCoordinator?.ToggleOrBegin(),
            onOpenSettings: OpenSettings);

        _recordingCoordinator = new RecordingCoordinator(
            _settings,
            _recorderService,
            _recordingCleanup,
            _sound,
            hideMainPanel: () => _mainPanel.HidePanel());

        _recordingCoordinator.StateChanged += OnRecordingStateChanged;

        _hotkeyService.CoreHotkeyTriggered += OnCoreHotkey;
        _hotkeyService.PhraseHotkeyTriggered += OnPhraseHotkey;
        _hotkeyService.Start();
        _clipboardMonitor.Start();

        SetupTrayIcon();

        if (isBrandNew)
        {
            Dispatcher.BeginInvoke(async () =>
            {
                await Task.Delay(350);
                _mainPanel.ShowPanel(PanelTab.Phrases);
                ScreenToastWindow.ShowToast("欢迎使用轻匣 · Alt+1 截图 / Alt+2 录屏 / Ctrl+1 剪贴板 / 双击 Alt 短语", 3.2);
            });
        }
    }

    private void SeedStarterPhrasesIfEmpty()
    {
        if (_phraseRepo is null) return;
        _phraseRepo.EnsureDefaultGroupIfNeeded();
        if (_phraseRepo.Items.Count == 0 && _phraseRepo.Groups.Count > 0)
        {
            var g = _phraseRepo.Groups[0].Id;
            _phraseRepo.AddPhrase(g, "上手指南", "单击任意短语即可直接填入当前输入框（Alt+1 截图 · Alt+2 录屏 · Ctrl+1 剪贴板 · 双击 Alt 呼出短语）");
            _phraseRepo.AddPhrase(g, "动态模板", "请帮我优化并检查以下内容：\n{clipboard}");
        }
    }

    private void OnCoreHotkey(HotkeyKind kind)
    {
        switch (kind)
        {
            case HotkeyKind.Screenshot:
                StartScreenshot();
                break;
            case HotkeyKind.ScreenRecording:
                _recordingCoordinator?.ToggleOrBegin();
                break;
            case HotkeyKind.Clipboard:
                _mainPanel?.Toggle(PanelTab.Clipboard);
                break;
            case HotkeyKind.PhraseAlt:
            case HotkeyKind.PhraseDoubleTap:
                _mainPanel?.Toggle(PanelTab.Phrases);
                break;
        }
    }

    private void OnPhraseHotkey(string phraseId)
    {
        var phrase = _phraseRepo?.Items.FirstOrDefault(p => p.Id == phraseId);
        if (phrase is not null)
        {
            _mainPanel?.PastePhraseFromGlobalHotkey(phrase);
        }
    }

    private void StartScreenshot()
    {
        if (_activeScreenshot is not null || _settings is null || _sound is null || _pasteService is null) return;
        _pasteService.CapturePreviousForegroundWindow();
        _mainPanel?.HidePanel();

        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(30);
            try
            {
                var snap = ScreenCaptureService.CaptureVirtualScreen();
                var overlay = new ScreenshotOverlayWindow(snap, _settings, _sound, _pasteService);
                overlay.Closed += (_, _) => _activeScreenshot = null;
                _activeScreenshot = overlay;
                overlay.Show();
            }
            catch (Exception ex)
            {
                ScreenToastWindow.ShowToast($"截图失败：{ex.Message}", 2.2);
            }
        });
    }

    private void StartDelayedScreenshot()
    {
        Dispatcher.BeginInvoke(async () =>
        {
            for (int s = 3; s >= 1; s--)
            {
                ScreenToastWindow.ShowToast($"{s} 秒后开始截图…", 0.9);
                await Task.Delay(1000);
            }
            StartScreenshot();
        });
    }

    private void OpenSettings()
    {
        if (_settings is null || _hotkeyService is null || _phraseRepo is null || _clipRepo is null || _sound is null) return;
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }
        var win = new SettingsWindow(_settings, _hotkeyService, _phraseRepo, _clipRepo, _sound);
        win.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow = win;
        win.Show();
        win.Activate();
    }

    private void SetupTrayIcon()
    {
        _normalTrayIcon = CreateTrayIcon(isRecording: false);
        _recordingTrayIcon = CreateTrayIcon(isRecording: true);

        _trayIcon = new NotifyIcon
        {
            Icon = _normalTrayIcon,
            Text = "轻匣 SnapClip（截图 · 录屏 · 剪贴板 · 快捷短语）",
            Visible = true
        };
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                if (_recordingCoordinator?.IsRecording == true)
                    _ = _recordingCoordinator.StopRecordingAsync(discard: false);
                else
                    _mainPanel?.Toggle(PanelTab.Phrases);
            }
        };
        RebuildTrayMenu(isRecording: false, isPaused: false);
    }

    private void OnRecordingStateChanged(bool isRecording, bool isPaused, double elapsed)
    {
        if (_trayIcon is null) return;
        _trayIcon.Icon = isRecording ? _recordingTrayIcon : _normalTrayIcon;
        _trayIcon.Text = isRecording
            ? $"轻匣正在录屏 {RecordingGeometry.FormatClock(elapsed)}（左键点此停止）"
            : "轻匣 SnapClip（截图 · 录屏 · 剪贴板 · 快捷短语）";
        RebuildTrayMenu(isRecording, isPaused);
    }

    private void RebuildTrayMenu(bool isRecording, bool isPaused)
    {
        if (_trayIcon is null || _settings is null) return;
        var cur = _settings.Current;
        var menu = new ContextMenuStrip();

        if (isRecording)
        {
            menu.Items.Add($"■ 停止录屏并预览 ({cur.RecordingShortcut.DisplayString})", null, (_, _) => _ = _recordingCoordinator?.StopRecordingAsync(false));
            menu.Items.Add(isPaused ? "▶ 继续录屏" : "⏸ 暂停录屏", null, (_, _) => _recordingCoordinator?.TogglePause());
            menu.Items.Add("✕ 取消并丢弃录屏", null, (_, _) => _ = _recordingCoordinator?.StopRecordingAsync(true));
            menu.Items.Add(new ToolStripSeparator());
        }
        else
        {
            menu.Items.Add($"✂ 区域截图 ({cur.ScreenshotShortcut.DisplayString})", null, (_, _) => StartScreenshot());
            menu.Items.Add("⏱ 延迟 3 秒截图", null, (_, _) => StartDelayedScreenshot());
            menu.Items.Add($"● 录制屏幕 ({cur.RecordingShortcut.DisplayString})", null, (_, _) => _recordingCoordinator?.ToggleOrBegin());
            menu.Items.Add(new ToolStripSeparator());
        }

        menu.Items.Add($"📋 打开剪贴板 ({cur.ClipboardShortcut.DisplayString})", null, (_, _) => _mainPanel?.ShowPanel(PanelTab.Clipboard));
        menu.Items.Add("💬 打开快捷短语", null, (_, _) => _mainPanel?.ShowPanel(PanelTab.Phrases));
        menu.Items.Add("＋ 新建快捷短语…", null, (_, _) => _mainPanel?.ShowNewPhraseModal());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("关闭全部贴图", null, (_, _) => PinImageWindow.CloseAllPins());
        menu.Items.Add("⚙ 偏好设置…", null, (_, _) => OpenSettings());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出轻匣", null, (_, _) => Shutdown());

        _trayIcon.ContextMenuStrip?.Dispose();
        _trayIcon.ContextMenuStrip = menu;
    }

    private static Icon CreateTrayIcon(bool isRecording)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bgBrush = isRecording
                ? new LinearGradientBrush(new Rectangle(2, 2, 28, 28), Color.FromArgb(250, 82, 92), Color.FromArgb(220, 38, 60), 45f)
                : new LinearGradientBrush(new Rectangle(2, 2, 28, 28), Color.FromArgb(140, 130, 255), Color.FromArgb(94, 82, 245), 45f);
            using var path = RoundedRect(new Rectangle(2, 2, 28, 28), 8);
            g.FillPath(bgBrush, path);

            if (isRecording)
            {
                g.FillEllipse(Brushes.White, 10, 10, 12, 12);
            }
            else
            {
                using var pen = new Pen(Color.White, 2.2f);
                g.DrawRectangle(pen, 8, 9, 12, 10);
                g.FillRectangle(Brushes.White, 12, 14, 12, 9);
            }
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    private static GraphicsPath RoundedRect(Rectangle b, int r)
    {
        int d = r * 2;
        var gp = new GraphicsPath();
        gp.AddArc(b.X, b.Y, d, d, 180, 90);
        gp.AddArc(b.Right - d, b.Y, d, d, 270, 90);
        gp.AddArc(b.Right - d, b.Bottom - d, d, d, 0, 90);
        gp.AddArc(b.X, b.Bottom - d, d, d, 90, 90);
        gp.CloseFigure();
        return gp;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _recordingCoordinator?.Dispose();
        _hotkeyService?.Dispose();
        _clipboardMonitor?.Dispose();
        _sqliteStore?.Dispose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
