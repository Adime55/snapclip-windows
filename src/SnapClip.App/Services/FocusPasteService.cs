using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using SnapClip.App.Native;
using SnapClip.Core.Settings;

namespace SnapClip.App.Services;

/// <summary>
/// Windows 焦点恢复与防串键直填引擎：
/// - 记忆浮窗弹出前的目标窗口 HWND，粘贴时瞬间还回焦点
/// - 专属短语快捷键直填时等待物理 Alt/Shift/Win 松开（上限 650ms），防串键
/// - 短语粘贴后自动还原用户原有剪贴板（连续快贴保护最原始快照不被覆盖）
/// </summary>
public sealed class FocusPasteService
{
    private sealed record ClipboardTextSnapshot(string? Text, StringCollection? Files, BitmapSource? Image);

    private readonly AppSettingsStore _settings;
    private readonly ClipboardMonitorService _clipboardMonitor;
    private readonly SoundEffectService _sound;

    private nint _previousTargetHwnd;
    private ClipboardTextSnapshot? _pendingRestoreSnapshot;
    private CancellationTokenSource? _pendingRestoreCts;
    private uint _pendingExpectedSeq;

    public FocusPasteService(
        AppSettingsStore settings,
        ClipboardMonitorService clipboardMonitor,
        SoundEffectService sound)
    {
        _settings = settings;
        _clipboardMonitor = clipboardMonitor;
        _sound = sound;
    }

    public void CapturePreviousForegroundWindow()
    {
        nint fg = Win32Interop.GetForegroundWindow();
        if (fg == nint.Zero) return;
        _ = Win32Interop.GetWindowThreadProcessId(fg, out uint pid);
        if (pid != (uint)Environment.ProcessId)
        {
            _previousTargetHwnd = fg;
        }
    }

    public bool CopyText(string text, bool transient = false)
    {
        bool ok = RunClipboardAction(() => Clipboard.SetText(text));
        if (ok)
        {
            var seq = Win32Interop.GetClipboardSequenceNumber();
            if (transient) _clipboardMonitor.IgnoreSequence(seq);
            else _clipboardMonitor.SuppressSoundForSequence(seq);
        }
        return ok;
    }

    public bool CopyImageFile(string imagePath, bool transient = false)
    {
        if (!File.Exists(imagePath)) return false;
        bool ok = RunClipboardAction(() =>
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(imagePath, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();

            // 同时写位图与文件列表？微信/浏览器优先读 DIB 位图，直接 SetImage 兼容性最好！
            Clipboard.SetImage(bmp);
        });
        if (ok)
        {
            var seq = Win32Interop.GetClipboardSequenceNumber();
            if (transient) _clipboardMonitor.IgnoreSequence(seq);
            else _clipboardMonitor.SuppressSoundForSequence(seq);
        }
        return ok;
    }

    public bool CopyFiles(IReadOnlyList<string> paths, bool transient = false)
    {
        var existing = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (existing.Count == 0) return false;

        bool ok = RunClipboardAction(() =>
        {
            var sc = new StringCollection();
            foreach (var p in existing) sc.Add(p);
            Clipboard.SetFileDropList(sc);
        });
        if (ok)
        {
            var seq = Win32Interop.GetClipboardSequenceNumber();
            if (transient) _clipboardMonitor.IgnoreSequence(seq);
            else _clipboardMonitor.SuppressSoundForSequence(seq);
        }
        return ok;
    }

    public void PasteText(string text, bool restoreAfter, bool waitForModifiersRelease, Action dismissPanel)
    {
        ClipboardTextSnapshot? snapshot = null;
        if (restoreAfter)
        {
            uint curSeq = Win32Interop.GetClipboardSequenceNumber();
            if (_pendingRestoreSnapshot is not null && curSeq == _pendingExpectedSeq)
            {
                _pendingRestoreCts?.Cancel();
                snapshot = _pendingRestoreSnapshot;
            }
            else
            {
                _pendingRestoreCts?.Cancel();
                snapshot = CaptureClipboardSnapshot();
                _pendingRestoreSnapshot = snapshot;
            }
        }
        else
        {
            CancelPendingRestore();
        }

        if (!CopyText(text, transient: restoreAfter)) return;
        uint writeSeq = Win32Interop.GetClipboardSequenceNumber();
        if (restoreAfter) _pendingExpectedSeq = writeSeq;

        PerformDirectPaste(dismissPanel, snapshot, writeSeq, waitForModifiersRelease);
    }

    public void PasteImageFile(string imagePath, Action dismissPanel)
    {
        CancelPendingRestore();
        if (!CopyImageFile(imagePath, transient: true)) return;
        PerformDirectPaste(dismissPanel, null, Win32Interop.GetClipboardSequenceNumber(), false);
    }

    public void PasteFiles(IReadOnlyList<string> paths, Action dismissPanel)
    {
        CancelPendingRestore();
        if (!CopyFiles(paths, transient: true)) return;
        PerformDirectPaste(dismissPanel, null, Win32Interop.GetClipboardSequenceNumber(), false);
    }

    private void PerformDirectPaste(
        Action dismissPanel,
        ClipboardTextSnapshot? snapshotToRestore,
        uint expectedSeq,
        bool waitForModifiersRelease)
    {
        nint targetHwnd = _previousTargetHwnd;
        int delayMs = waitForModifiersRelease ? 35 : Math.Clamp(_settings.Current.PasteDelayMs, 40, 260);

        dismissPanel();
        if (targetHwnd != nint.Zero)
        {
            Win32Interop.ForceRestoreForeground(targetHwnd);
        }

        Task.Run(async () =>
        {
            await Task.Delay(delayMs);

            if (waitForModifiersRelease)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                bool waited = false;
                while (sw.ElapsedMilliseconds < 650 && Win32Interop.HasConflictingPhysicalModifiersForCtrlV())
                {
                    waited = true;
                    await Task.Delay(12);
                }
                if (waited) await Task.Delay(15);
            }

            Win32Interop.SendCtrlV();
            _sound.Play(SnapSoundEffect.Paste);

            if (snapshotToRestore is not null)
            {
                var cts = new CancellationTokenSource();
                _pendingRestoreCts?.Cancel();
                _pendingRestoreCts = cts;
                try
                {
                    await Task.Delay(650, cts.Token);
                    if (cts.IsCancellationRequested) return;
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        if (Win32Interop.GetClipboardSequenceNumber() == expectedSeq)
                        {
                            RestoreClipboardSnapshot(snapshotToRestore);
                        }
                        if (_pendingExpectedSeq == expectedSeq)
                        {
                            _pendingRestoreSnapshot = null;
                            _pendingExpectedSeq = 0;
                        }
                    });
                }
                catch (TaskCanceledException) { }
            }
        });
    }

    private void CancelPendingRestore()
    {
        _pendingRestoreCts?.Cancel();
        _pendingRestoreCts = null;
        _pendingRestoreSnapshot = null;
        _pendingExpectedSeq = 0;
    }

    private static ClipboardTextSnapshot CaptureClipboardSnapshot()
    {
        string? text = null;
        StringCollection? files = null;
        BitmapSource? img = null;
        RunClipboardAction(() =>
        {
            if (Clipboard.ContainsFileDropList()) files = Clipboard.GetFileDropList();
            else if (Clipboard.ContainsImage()) img = Clipboard.GetImage();
            else if (Clipboard.ContainsText()) text = Clipboard.GetText();
        });
        return new ClipboardTextSnapshot(text, files, img);
    }

    private void RestoreClipboardSnapshot(ClipboardTextSnapshot snap)
    {
        bool ok = RunClipboardAction(() =>
        {
            if (snap.Files is { Count: > 0 }) Clipboard.SetFileDropList(snap.Files);
            else if (snap.Image is not null) Clipboard.SetImage(snap.Image);
            else if (snap.Text is not null) Clipboard.SetText(snap.Text);
            else Clipboard.Clear();
        });
        if (ok)
        {
            _clipboardMonitor.IgnoreSequence(Win32Interop.GetClipboardSequenceNumber());
        }
    }

    public static bool RunClipboardAction(Action action)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                action();
                return true;
            }
            catch
            {
                Thread.Sleep(20);
            }
        }
        return false;
    }
}
