using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using SnapClip.App.Native;
using SnapClip.Core.Models;
using SnapClip.Core.Settings;
using SnapClip.Core.Storage;

namespace SnapClip.App.Services;

/// <summary>
/// 零轮询 Windows 剪贴板监听器（AddClipboardFormatListener）：
/// - 实时捕获文本、链接、截图/位图、微信/QQ/飞书单图文件（自动升级为真实图片预览）及普通文件
/// - 自动播放全局外部复制提示音（内置防重复抑制）
/// - 支持隐私忽略应用列表
/// </summary>
public sealed class ClipboardMonitorService : IDisposable
{
    private readonly ClipboardRepository _repo;
    private readonly AppSettingsStore _settings;
    private readonly SoundEffectService _sound;

    private HwndSource? _sinkWindow;
    private readonly HashSet<uint> _ignoredSequences = new();
    private readonly HashSet<uint> _suppressedSoundSequences = new();
    private uint _lastProcessedSequence;

    public ClipboardMonitorService(
        ClipboardRepository repo,
        AppSettingsStore settings,
        SoundEffectService sound)
    {
        _repo = repo;
        _settings = settings;
        _sound = sound;
    }

    public void Start()
    {
        _lastProcessedSequence = Win32Interop.GetClipboardSequenceNumber();
        var p = new HwndSourceParameters("SnapClipClipboardSink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _sinkWindow = new HwndSource(p);
        _sinkWindow.AddHook(WndProc);
        _ = Win32Interop.AddClipboardFormatListener(_sinkWindow.Handle);
    }

    public void IgnoreSequence(uint seq)
    {
        _ignoredSequences.Add(seq);
        if (_ignoredSequences.Count > 64) _ignoredSequences.Clear();
    }

    public void SuppressSoundForSequence(uint seq)
    {
        _suppressedSoundSequences.Add(seq);
        if (_suppressedSoundSequences.Count > 64) _suppressedSoundSequences.Clear();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Win32Interop.WM_CLIPBOARDUPDATE)
        {
            handled = true;
            HandleClipboardUpdate();
        }
        return nint.Zero;
    }

    private void HandleClipboardUpdate()
    {
        uint seq = Win32Interop.GetClipboardSequenceNumber();
        if (seq == _lastProcessedSequence) return;
        _lastProcessedSequence = seq;

        if (_ignoredSequences.Remove(seq)) return;
        bool shouldPlaySound = !_suppressedSoundSequences.Remove(seq);

        nint fg = Win32Interop.GetForegroundWindow();
        var (appName, procName) = Win32Interop.GetProcessInfo(fg);
        if (_settings.IsProcessIgnored(procName)) return;

        // 稍微延后 25ms 让来源应用（如微信/Chrome）完整写入全部数据格式
        Application.Current?.Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(25);
            CaptureCurrentClipboard(appName, procName, shouldPlaySound);
        });
    }

    private void CaptureCurrentClipboard(string appName, string procName, bool playSound)
    {
        int limit = _settings.Current.ClipboardHistoryLimit;

        try
        {
            // 1. 优先检查文件列表（兼容微信/QQ/飞书复制的本地单图文件 -> 自动升级为真实图片）
            if (Clipboard.ContainsFileDropList())
            {
                var drop = Clipboard.GetFileDropList();
                var paths = new List<string>();
                foreach (var p in drop)
                {
                    if (!string.IsNullOrWhiteSpace(p)) paths.Add(p);
                }
                if (paths.Count > 0)
                {
                    if (ClipboardClassifier.IsSingleImageFileDrop(paths) && File.Exists(paths[0]))
                    {
                        if (TryEncodeImageFileToPng(paths[0], out var pngBytes, out int w, out int h))
                        {
                            _repo.UpsertImage(pngBytes, w, h, appName, procName, limit);
                            if (playSound) _sound.Play(SnapSoundEffect.Copy);
                            return;
                        }
                    }

                    _repo.UpsertFiles(paths, appName, procName, limit);
                    if (playSound) _sound.Play(SnapSoundEffect.Copy);
                    return;
                }
            }

            // 2. 位图 / 截图
            if (Clipboard.ContainsImage())
            {
                var img = Clipboard.GetImage();
                if (img is not null && TryEncodeBitmapSourceToPng(img, out var pngBytes, out int w, out int h))
                {
                    _repo.UpsertImage(pngBytes, w, h, appName, procName, limit);
                    if (playSound) _sound.Play(SnapSoundEffect.Copy);
                    return;
                }
            }

            // 3. 文本 / 链接
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var kind = ClipboardClassifier.LooksLikeLink(text)
                        ? ClipboardItemKind.Link
                        : ClipboardItemKind.Text;
                    _repo.UpsertText(text, kind, appName, procName, limit);
                    if (playSound) _sound.Play(SnapSoundEffect.Copy);
                }
            }
        }
        catch { }
    }

    private static bool TryEncodeBitmapSourceToPng(BitmapSource source, out byte[] pngBytes, out int width, out int height)
    {
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            pngBytes = ms.ToArray();
            width = source.PixelWidth;
            height = source.PixelHeight;
            return pngBytes.Length > 0;
        }
        catch
        {
            pngBytes = Array.Empty<byte>();
            width = 0;
            height = 0;
            return false;
        }
    }

    private static bool TryEncodeImageFileToPng(string path, out byte[] pngBytes, out int width, out int height)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return TryEncodeBitmapSourceToPng(bmp, out pngBytes, out width, out height);
        }
        catch
        {
            pngBytes = Array.Empty<byte>();
            width = 0;
            height = 0;
            return false;
        }
    }

    public void Dispose()
    {
        if (_sinkWindow is not null)
        {
            _ = Win32Interop.RemoveClipboardFormatListener(_sinkWindow.Handle);
            _sinkWindow.Dispose();
            _sinkWindow = null;
        }
    }
}
