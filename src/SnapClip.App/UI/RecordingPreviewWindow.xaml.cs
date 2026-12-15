using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using SnapClip.App.Native;
using SnapClip.App.Services;
using SnapClip.Core.Models;
using SnapClip.Core.Settings;

namespace SnapClip.App.UI;

public partial class RecordingPreviewWindow : Window
{
    private enum DragPart { None, LeftHandle, RightHandle, Playhead }

    private readonly RecordingCompletedInfo _info;
    private readonly AppSettingsStore _settings;
    private readonly TempRecordingCleanupService _cleanup;
    private readonly SoundEffectService _sound;
    private readonly DispatcherTimer _tickTimer;

    private double _totalDuration;
    private double _trimStart;
    private double _trimEnd;
    private bool _isPlaying = true;
    private bool _isExporting;
    private bool _handedOffRawToCleanup;
    private DragPart _dragPart = DragPart.None;
    private const double HandleWidth = 13.0;

    public RecordingPreviewWindow(
        RecordingCompletedInfo info,
        AppSettingsStore settings,
        TempRecordingCleanupService cleanup,
        SoundEffectService sound)
    {
        InitializeComponent();
        _info = info;
        _settings = settings;
        _cleanup = cleanup;
        _sound = sound;

        _totalDuration = Math.Max(0.25, info.DurationSeconds);
        _trimStart = 0;
        _trimEnd = _totalDuration;

        long bytes = File.Exists(info.FilePath) ? new FileInfo(info.FilePath).Length : 0;
        MetaText.Text = $"{info.PixelWidth}×{info.PixelHeight} · {info.Fps} fps · {RecordingGeometry.FormatFileSize(bytes)}";

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _tickTimer.Tick += OnPlaybackTick;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyWindows11GlassAndRoundCorners(hwnd, enableAcrylic: false);
        };

        Loaded += (_, _) =>
        {
            VideoPlayer.Source = new Uri(_info.FilePath, UriKind.Absolute);
            VideoPlayer.Play();
            _tickTimer.Start();
            UpdateTrimVisuals();
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Space)
            {
                TogglePlayPause();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };

        Closed += (_, _) =>
        {
            _tickTimer.Stop();
            VideoPlayer.Stop();
            VideoPlayer.Close();
            if (!_handedOffRawToCleanup)
            {
                _cleanup.DeleteImmediately(_info.FilePath);
            }
        };
    }

    private VideoTrimRange CurrentTrimRange => VideoTrimRange.Clamped(_trimStart, _trimEnd, _totalDuration);

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            double sec = VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds;
            if (sec > 0.05)
            {
                _totalDuration = sec;
                _trimStart = 0;
                _trimEnd = sec;
                UpdateTrimVisuals();
            }
        }
    }

    private void VideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        SeekTo(_trimStart, _isPlaying);
    }

    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        double cur = VideoPlayer.Position.TotalSeconds;
        var range = CurrentTrimRange;
        if (_isPlaying && range.End > range.Start && cur >= range.End - 0.04)
        {
            SeekTo(range.startOrZero(), true);
            cur = range.Start;
        }
        TimeReadout.Text = $"{RecordingGeometry.FormatPreciseTime(cur)} / {RecordingGeometry.FormatPreciseTime(_totalDuration)}";
        UpdatePlayheadOnly(cur);
    }

    private void TogglePlayPause()
    {
        if (_isPlaying)
        {
            VideoPlayer.Pause();
            _isPlaying = false;
        }
        else
        {
            var range = CurrentTrimRange;
            double cur = VideoPlayer.Position.TotalSeconds;
            if (cur < range.Start || cur >= range.End - 0.05)
            {
                VideoPlayer.Position = TimeSpan.FromSeconds(range.Start);
            }
            VideoPlayer.Play();
            _isPlaying = true;
        }
        BtnPlayPause.Content = _isPlaying ? "⏸" : "▶";
        CenterPlayBtn.Visibility = _isPlaying ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SeekTo(double seconds, bool resumePlaying)
    {
        double clamped = Math.Clamp(seconds, 0, _totalDuration);
        VideoPlayer.Position = TimeSpan.FromSeconds(clamped);
        _isPlaying = resumePlaying;
        if (resumePlaying) VideoPlayer.Play();
        else VideoPlayer.Pause();
        BtnPlayPause.Content = _isPlaying ? "⏸" : "▶";
        CenterPlayBtn.Visibility = _isPlaying ? Visibility.Collapsed : Visibility.Visible;
        UpdatePlayheadOnly(clamped);
    }

    private void TrimTrackCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTrimVisuals();

    private void TrimTrackCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var pt = e.GetPosition(TrimTrackCanvas);
        double leftHandleX = Canvas.GetLeft(LeftHandle);
        double rightHandleX = Canvas.GetLeft(RightHandle);

        if (pt.X >= leftHandleX - 4 && pt.X <= leftHandleX + HandleWidth + 4)
            _dragPart = DragPart.LeftHandle;
        else if (pt.X >= rightHandleX - 4 && pt.X <= rightHandleX + HandleWidth + 4)
            _dragPart = DragPart.RightHandle;
        else
            _dragPart = DragPart.Playhead;

        TrimTrackCanvas.CaptureMouse();
        ApplyDragAt(pt.X);
    }

    private void TrimTrackCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragPart == DragPart.None || e.LeftButton != MouseButtonState.Pressed) return;
        ApplyDragAt(e.GetPosition(TrimTrackCanvas).X);
    }

    private void TrimTrackCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _dragPart = DragPart.None;
        TrimTrackCanvas.ReleaseMouseCapture();
    }

    private void ApplyDragAt(double x)
    {
        double totalW = Math.Max(1, TrimTrackCanvas.ActualWidth);
        double trackW = Math.Max(1, totalW - HandleWidth * 2);
        double ratio = Math.Clamp((x - HandleWidth) / trackW, 0, 1);
        double sec = ratio * _totalDuration;

        switch (_dragPart)
        {
            case DragPart.LeftHandle:
                var nextL = VideoTrimRange.Clamped(sec, _trimEnd, _totalDuration);
                _trimStart = nextL.Start;
                _trimEnd = nextL.End;
                SeekTo(_trimStart, false);
                UpdateTrimVisuals();
                break;

            case DragPart.RightHandle:
                var nextR = VideoTrimRange.Clamped(_trimStart, sec, _totalDuration);
                _trimStart = nextR.Start;
                _trimEnd = nextR.End;
                SeekTo(_trimEnd, false);
                UpdateTrimVisuals();
                break;

            case DragPart.Playhead:
                SeekTo(sec, false);
                break;
        }
    }

    private void UpdateTrimVisuals()
    {
        double totalW = TrimTrackCanvas.ActualWidth;
        if (totalW <= HandleWidth * 2 + 4) return;
        double trackW = totalW - HandleWidth * 2;
        double dur = Math.Max(0.05, _totalDuration);

        var range = CurrentTrimRange;
        double leftX = HandleWidth + trackW * (range.Start / dur);
        double rightX = HandleWidth + trackW * (range.End / dur);

        Canvas.SetLeft(TrackBg, HandleWidth);
        TrackBg.Width = trackW;

        Canvas.SetLeft(LeftDimRect, HandleWidth);
        LeftDimRect.Width = Math.Max(0, leftX - HandleWidth);

        Canvas.SetLeft(RightDimRect, rightX);
        RightDimRect.Width = Math.Max(0, HandleWidth + trackW - rightX);

        Canvas.SetLeft(ActiveSpanBorder, leftX);
        ActiveSpanBorder.Width = Math.Max(2, rightX - leftX);

        Canvas.SetLeft(LeftHandle, leftX - HandleWidth);
        Canvas.SetLeft(RightHandle, rightX);

        bool trimmed = range.IsTrimmed(_totalDuration);
        BtnResetTrim.Visibility = trimmed ? Visibility.Visible : Visibility.Collapsed;
        TrimSummaryText.Text = trimmed
            ? $"已裁切 {RecordingGeometry.FormatPreciseTime(range.Start)} → {RecordingGeometry.FormatPreciseTime(range.End)}（共 {RecordingGeometry.FormatPreciseTime(range.Duration)}）"
            : "拖动左右紫色手柄可快速裁切首尾片段";

        UpdatePlayheadOnly(VideoPlayer.Position.TotalSeconds);
    }

    private void UpdatePlayheadOnly(double curSec)
    {
        double totalW = TrimTrackCanvas.ActualWidth;
        if (totalW <= HandleWidth * 2 + 4) return;
        double trackW = totalW - HandleWidth * 2;
        double ratio = Math.Clamp(curSec / Math.Max(0.05, _totalDuration), 0, 1);
        Canvas.SetLeft(PlayheadBar, HandleWidth + trackW * ratio - 1.25);
    }

    private void SetBusy(bool busy, string message = "")
    {
        _isExporting = busy;
        BusyOverlay.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BusyText.Text = message;
        BtnSaveAs.IsEnabled = !busy;
        BtnCopyKeep.IsEnabled = !busy;
        BtnCopyDelete.IsEnabled = !busy;
        BtnDiscard.IsEnabled = !busy;
    }

    private async void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        VideoPlayer.Pause();
        _isPlaying = false;

        var dir = _settings.Current.RecordingSaveDirectory;
        var dlg = new SaveFileDialog
        {
            Title = "保存录屏视频",
            Filter = "MP4 视频 (*.mp4)|*.mp4",
            FileName = TempRecordingCleanupService.DefaultExportFilename(),
            InitialDirectory = Directory.Exists(dir) ? dir : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dlg.ShowDialog(this) != true) return;

        _settings.Current.RecordingSaveDirectory = Path.GetDirectoryName(dlg.FileName) ?? dir;
        _settings.Save();

        var range = CurrentTrimRange;
        SetBusy(true, range.IsTrimmed(_totalDuration) ? "正在裁切并保存视频…" : "正在保存视频…");
        try
        {
            await VideoTrimExporter.ExportTrimmedIfNeededAsync(_info.FilePath, range, _totalDuration, dlg.FileName);
            _sound.Play(SnapSoundEffect.SaveOrOcr);
            NoticeText.Text = $"已保存：{Path.GetFileName(dlg.FileName)}";
            ScreenToastWindow.ShowToast($"已保存录屏：{Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex)
        {
            NoticeText.Text = $"保存失败：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void CopyKeep_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        var range = CurrentTrimRange;
        bool trimmed = range.IsTrimmed(_totalDuration);
        SetBusy(true, trimmed ? "正在裁切并复制到剪贴板…" : "正在复制到剪贴板…");
        try
        {
            string stage = _info.FilePath;
            if (trimmed)
            {
                stage = _cleanup.MakeNewTempPath();
                await VideoTrimExporter.ExportTrimmedIfNeededAsync(_info.FilePath, range, _totalDuration, stage);
            }

            var copied = _cleanup.CopyVideoKeepingFile(stage);
            if (trimmed) _cleanup.DeleteImmediately(stage);

            if (copied is not null)
            {
                _sound.Play(SnapSoundEffect.Copy);
                NoticeText.Text = "已复制到剪贴板";
                ScreenToastWindow.ShowToast("已复制视频到剪贴板，可直接 Ctrl+V 粘贴");
            }
            else
            {
                NoticeText.Text = "复制到剪贴板失败";
            }
        }
        catch (Exception ex)
        {
            NoticeText.Text = $"导出失败：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void CopyAndDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_isExporting) return;
        var range = CurrentTrimRange;
        bool trimmed = range.IsTrimmed(_totalDuration);
        SetBusy(true, trimmed ? "正在裁切并复制…" : "正在复制到剪贴板…");
        try
        {
            string targetForClip = _info.FilePath;
            if (trimmed)
            {
                targetForClip = _cleanup.MakeNewTempPath();
                await VideoTrimExporter.ExportTrimmedIfNeededAsync(_info.FilePath, range, _totalDuration, targetForClip);
            }
            else
            {
                // 释放 MediaElement 对原文件的占用后再移交自动清理
                VideoPlayer.Stop();
                VideoPlayer.Close();
                VideoPlayer.Source = null;
            }

            bool ok = _cleanup.CopyVideoAndScheduleAutoDelete(targetForClip);
            if (ok)
            {
                if (!trimmed) _handedOffRawToCleanup = true;
                _sound.Play(SnapSoundEffect.Copy);
                ScreenToastWindow.ShowToast("已复制到剪贴板，粘贴完成后将自动清理临时文件", 2.0);
                Close();
            }
            else
            {
                if (trimmed) _cleanup.DeleteImmediately(targetForClip);
                NoticeText.Text = "复制到剪贴板失败";
            }
        }
        catch (Exception ex)
        {
            NoticeText.Text = $"裁切失败：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        ScreenToastWindow.ShowToast("已丢弃本次录屏");
        Close();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayPause();
    private void VideoPlayer_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => TogglePlayPause();
    private void ResetTrim_Click(object sender, RoutedEventArgs e)
    {
        _trimStart = 0;
        _trimEnd = _totalDuration;
        SeekTo(0, true);
        UpdateTrimVisuals();
    }
}

file static class TrimRangeHelpers
{
    public static double startOrZero(this VideoTrimRange r) => Math.Max(0, r.Start);
}
