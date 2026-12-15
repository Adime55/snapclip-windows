using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using ScreenRecorderLib;
using SnapClip.App.Native;
using SnapClip.Core.Models;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Storage;

namespace SnapClip.App.Services;

public sealed record RecordingCompletedInfo(
    string FilePath,
    int PixelWidth,
    int PixelHeight,
    int Fps,
    RecordingQuality Quality,
    double DurationSeconds);

/// <summary>
/// 临时录屏文件与「复制到剪贴板后自动删除」管家：
/// Windows 复制视频文件到剪贴板是写入 CF_HDROP 文件路径，微信/浏览器/资源管理器在 Ctrl+V 瞬间才读取磁盘文件；
/// 因此在剪贴板切换 + 12 秒缓冲（或 15 分钟 / 下次启动）后自动彻底清理，兼顾 100% 可粘贴与零本地垃圾。
/// </summary>
public sealed class TempRecordingCleanupService
{
    private sealed class ScheduledItem
    {
        public required string Path { get; init; }
        public required uint ClipboardSeq { get; init; }
        public required DateTime CreatedAt { get; init; }
        public DateTime? ClipboardChangedAt { get; set; }
    }

    private readonly ClipboardMonitorService _clipboardMonitor;
    private readonly List<ScheduledItem> _scheduled = new();
    private DispatcherTimer? _timer;

    public string TempDirectory { get; }
    public string ClipboardRecordingsDirectory { get; }

    public TempRecordingCleanupService(ClipboardMonitorService clipboardMonitor)
    {
        _clipboardMonitor = clipboardMonitor;
        var baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SnapClip");
        TempDirectory = Path.Combine(baseDir, "TempRecordings");
        ClipboardRecordingsDirectory = Path.Combine(baseDir, "ClipboardRecordings");
        Directory.CreateDirectory(TempDirectory);
        Directory.CreateDirectory(ClipboardRecordingsDirectory);
    }

    public string MakeNewTempPath() =>
        Path.Combine(TempDirectory, $"轻匣录屏_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..4]}.mp4");

    public string MakeClipboardCopyPath() =>
        Path.Combine(ClipboardRecordingsDirectory, $"轻匣录屏_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");

    public static string DefaultExportFilename() => $"轻匣录屏_{DateTime.Now:yyyyMMdd_HHmmss}.mp4";

    public void CleanupStaleOnLaunch()
    {
        if (!Directory.Exists(TempDirectory)) return;
        foreach (var file in Directory.GetFiles(TempDirectory))
        {
            try { File.Delete(file); } catch { }
        }
    }

    public void DeleteImmediately(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public bool CopyVideoAndScheduleAutoDelete(string sourcePath)
    {
        if (!File.Exists(sourcePath)) return false;

        string ephemeral = sourcePath;
        if (!string.Equals(Path.GetDirectoryName(sourcePath), TempDirectory, StringComparison.OrdinalIgnoreCase))
        {
            var dest = MakeNewTempPath();
            try
            {
                File.Move(sourcePath, dest, overwrite: true);
                ephemeral = dest;
            }
            catch { ephemeral = sourcePath; }
        }

        bool ok = FocusPasteService.RunClipboardAction(() =>
        {
            var sc = new StringCollection { ephemeral };
            Clipboard.SetFileDropList(sc);
        });
        if (!ok) return false;

        uint seq = Win32Interop.GetClipboardSequenceNumber();
        _clipboardMonitor.IgnoreSequence(seq);
        _clipboardMonitor.SuppressSoundForSequence(seq);

        _scheduled.Add(new ScheduledItem
        {
            Path = ephemeral,
            ClipboardSeq = seq,
            CreatedAt = DateTime.UtcNow
        });
        EnsureTimer();
        return true;
    }

    public string? CopyVideoKeepingFile(string sourcePath)
    {
        if (!File.Exists(sourcePath)) return null;
        var dest = MakeClipboardCopyPath();
        try
        {
            File.Copy(sourcePath, dest, overwrite: true);
        }
        catch { return null; }

        bool ok = FocusPasteService.RunClipboardAction(() =>
        {
            var sc = new StringCollection { dest };
            Clipboard.SetFileDropList(sc);
        });
        if (!ok) return null;

        uint seq = Win32Interop.GetClipboardSequenceNumber();
        _clipboardMonitor.SuppressSoundForSequence(seq);
        PruneOldClipboardRecordings(keepLatest: 20);
        return dest;
    }

    private void EnsureTimer()
    {
        if (_timer is not null) return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += (_, _) => TickCleanup();
        _timer.Start();
    }

    private void TickCleanup()
    {
        var now = DateTime.UtcNow;
        uint curSeq = Win32Interop.GetClipboardSequenceNumber();
        var keep = new List<ScheduledItem>();

        foreach (var item in _scheduled)
        {
            if (curSeq != item.ClipboardSeq && item.ClipboardChangedAt is null)
            {
                item.ClipboardChangedAt = now;
            }
            bool expiredTtl = (now - item.CreatedAt).TotalMinutes >= 15;
            bool expiredAfterMove = item.ClipboardChangedAt is not null && (now - item.ClipboardChangedAt.Value).TotalSeconds >= 12;

            if (expiredTtl || expiredAfterMove)
            {
                DeleteImmediately(item.Path);
            }
            else
            {
                keep.Add(item);
            }
        }

        _scheduled.Clear();
        _scheduled.AddRange(keep);
        if (_scheduled.Count == 0 && _timer is not null)
        {
            _timer.Stop();
            _timer = null;
        }
    }

    private void PruneOldClipboardRecordings(int keepLatest)
    {
        try
        {
            var files = new DirectoryInfo(ClipboardRecordingsDirectory)
                .GetFiles("*.mp4")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(keepLatest);
            foreach (var f in files)
            {
                try { f.Delete(); } catch { }
            }
        }
        catch { }
    }
}

/// <summary>
/// Windows 10/11 原生 WinRT MediaComposition 首尾时间轴裁切导出器（零外部依赖，未裁切时 0ms 直拷）
/// </summary>
public static class VideoTrimExporter
{
    public static async Task<string> ExportTrimmedIfNeededAsync(
        string sourcePath,
        VideoTrimRange trimRange,
        double totalDuration,
        string destinationPath)
    {
        if (File.Exists(destinationPath)) File.Delete(destinationPath);

        if (!trimRange.IsTrimmed(totalDuration))
        {
            File.Copy(sourcePath, destinationPath, overwrite: true);
            return destinationPath;
        }

        var srcFile = await StorageFile.GetFileFromPathAsync(sourcePath);
        var clip = await MediaClip.CreateFromFileAsync(srcFile);

        double startTrim = Math.Max(0, trimRange.Start);
        double endTrim = Math.Max(0, totalDuration - trimRange.End);
        if (startTrim > 0.02) clip.TrimTimeFromStart = TimeSpan.FromSeconds(startTrim);
        if (endTrim > 0.02) clip.TrimTimeFromEnd = TimeSpan.FromSeconds(endTrim);

        var composition = new MediaComposition();
        composition.Clips.Add(clip);

        var destDir = Path.GetDirectoryName(destinationPath) ?? Path.GetTempPath();
        Directory.CreateDirectory(destDir);
        var folder = await StorageFolder.GetFolderFromPathAsync(destDir);
        var destFile = await folder.CreateFileAsync(Path.GetFileName(destinationPath), CreationCollisionOption.ReplaceExisting);

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
        var renderResult = await composition.RenderToFileAsync(destFile, MediaTrimmingPreference.Fast, profile);
        if (renderResult != Windows.Media.Transcoding.TranscodeFailureReason.None)
        {
            throw new InvalidOperationException($"视频裁切转码失败：{renderResult}");
        }
        return destinationPath;
    }
}

/// <summary>
/// 基于 ScreenRecorderLib (Windows.Graphics.Capture + MediaFoundation H.264 硬编) 的轻便录屏引擎
/// </summary>
public sealed class ScreenRecorderService : IDisposable
{
    private readonly TempRecordingCleanupService _cleanup;
    private Recorder? _recorder;
    private TaskCompletionSource<RecordingCompletedInfo?>? _stopTcs;
    private string? _activeOutputPath;
    private int _activePixelW;
    private int _activePixelH;
    private int _activeFps;
    private RecordingQuality _activeQuality = RecordingQuality.Balanced;
    private bool _discardRequested;
    private DateTime _startedAtUtc;

    public bool IsRecording { get; private set; }
    public bool IsPaused { get; private set; }
    public string? ActiveOutputPath => _activeOutputPath;

    public event Action<string>? RecordingFailed;

    public ScreenRecorderService(TempRecordingCleanupService cleanup)
    {
        _cleanup = cleanup;
    }

    public void Start(RecordingTarget target, RecordingQuality quality, bool captureSystemAudio)
    {
        if (IsRecording) return;

        var local = target.LocalCaptureRectPx;
        var (pxW, pxH) = RecordingGeometry.ComputeEncoderPixelSize(local.Width, local.Height, quality);

        var displaySource = string.IsNullOrWhiteSpace(target.MonitorDeviceName)
            ? DisplayRecordingSource.MainMonitor
            : new DisplayRecordingSource(target.MonitorDeviceName);
        displaySource.RecorderApi = RecorderApi.WindowsGraphicsCapture;
        displaySource.IsBorderRequired = false;
        displaySource.IsCursorCaptureEnabled = true;

        var audioOptions = captureSystemAudio
            ? AudioOptions.DefaultAudioPlaybackDevice
            : new AudioOptions { IsAudioEnabled = false };
        if (captureSystemAudio)
        {
            audioOptions.IsAudioEnabled = true;
        }

        var options = new RecorderOptions
        {
            SourceOptions = new SourceOptions
            {
                RecordingSources = new List<RecordingSourceBase> { displaySource }
            },
            OutputOptions = new OutputOptions
            {
                RecorderMode = RecorderMode.Video,
                SourceRect = new ScreenRect(local.X, local.Y, local.Width, local.Height),
                OutputFrameSize = new ScreenSize(pxW, pxH),
                Stretch = StretchMode.Uniform
            },
            VideoEncoderOptions = new VideoEncoderOptions
            {
                Framerate = quality.Fps(),
                Bitrate = quality.TargetBitrateBps(pxW, pxH),
                IsHardwareEncodingEnabled = true,
                IsMp4FastStartEnabled = true
            },
            AudioOptions = audioOptions,
            MouseOptions = new MouseOptions
            {
                IsMousePointerEnabled = true,
                IsMouseClicksDetected = false
            }
        };

        var outPath = _cleanup.MakeNewTempPath();
        _activeOutputPath = outPath;
        _activePixelW = pxW;
        _activePixelH = pxH;
        _activeFps = quality.Fps();
        _activeQuality = quality;
        _discardRequested = false;
        _startedAtUtc = DateTime.UtcNow;
        IsPaused = false;
        IsRecording = true;

        _stopTcs = new TaskCompletionSource<RecordingCompletedInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);

        _recorder = Recorder.CreateRecorder(options);
        _recorder.OnRecordingComplete += OnRecordingComplete;
        _recorder.OnRecordingFailed += OnRecordingFailed;
        _recorder.Record(outPath);
    }

    public void SetPaused(bool paused)
    {
        if (!IsRecording || _recorder is null) return;
        if (paused && !IsPaused)
        {
            _recorder.Pause();
            IsPaused = true;
        }
        else if (!paused && IsPaused)
        {
            _recorder.Resume();
            IsPaused = false;
        }
    }

    public long CurrentFileSizeBytes()
    {
        if (string.IsNullOrWhiteSpace(_activeOutputPath) || !File.Exists(_activeOutputPath)) return 0;
        try { return new FileInfo(_activeOutputPath).Length; } catch { return 0; }
    }

    public async Task<RecordingCompletedInfo?> StopAsync(bool discard = false)
    {
        if (!IsRecording || _recorder is null) return null;
        _discardRequested = discard;
        var tcs = _stopTcs;
        _recorder.Stop();
        if (tcs is null) return null;

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(8000));
        return completed == tcs.Task ? await tcs.Task : null;
    }

    private void OnRecordingComplete(object? sender, RecordingCompleteEventArgs e)
    {
        IsRecording = false;
        IsPaused = false;
        var path = string.IsNullOrWhiteSpace(e.FilePath) ? _activeOutputPath : e.FilePath;
        var elapsed = Math.Max(0.1, (DateTime.UtcNow - _startedAtUtc).TotalSeconds);
        CleanupRecorder();

        if (_discardRequested || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _cleanup.DeleteImmediately(path);
            _stopTcs?.TrySetResult(null);
            return;
        }

        _stopTcs?.TrySetResult(new RecordingCompletedInfo(
            path,
            _activePixelW,
            _activePixelH,
            _activeFps,
            _activeQuality,
            elapsed));
    }

    private void OnRecordingFailed(object? sender, RecordingFailedEventArgs e)
    {
        IsRecording = false;
        IsPaused = false;
        var path = _activeOutputPath;
        CleanupRecorder();
        _cleanup.DeleteImmediately(path);
        _stopTcs?.TrySetResult(null);
        RecordingFailed?.Invoke(e.Error ?? "未知录屏错误");
    }

    private void CleanupRecorder()
    {
        if (_recorder is not null)
        {
            _recorder.OnRecordingComplete -= OnRecordingComplete;
            _recorder.OnRecordingFailed -= OnRecordingFailed;
            _recorder.Dispose();
            _recorder = null;
        }
    }

    public void Dispose()
    {
        CleanupRecorder();
    }
}
