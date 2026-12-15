using System.Windows.Threading;
using SnapClip.App.Services;
using SnapClip.Core.Models;
using SnapClip.Core.Settings;

namespace SnapClip.App.UI;

/// <summary>
/// Windows 轻便录屏全流程协调器：选区 -> 录制中（防入画红框与悬浮胶囊）-> 录后预览裁切与四路导出
/// </summary>
public sealed class RecordingCoordinator : IDisposable
{
    private readonly AppSettingsStore _settings;
    private readonly ScreenRecorderService _recorder;
    private readonly TempRecordingCleanupService _cleanup;
    private readonly SoundEffectService _sound;
    private readonly Action _hideMainPanel;

    private RecordingSelectionWindow? _selectionWindow;
    private RecordingBorderWindow? _borderWindow;
    private RecordingControlHudWindow? _hudWindow;
    private RecordingPreviewWindow? _previewWindow;
    private DispatcherTimer? _tickTimer;

    private double _accumulatedSec;
    private DateTime? _segmentStartUtc;
    private bool _isFinalizing;

    public bool IsRecording => _recorder.IsRecording;
    public bool IsPaused => _recorder.IsPaused;

    public event Action<bool, bool, double>? StateChanged;

    public RecordingCoordinator(
        AppSettingsStore settings,
        ScreenRecorderService recorder,
        TempRecordingCleanupService cleanup,
        SoundEffectService sound,
        Action hideMainPanel)
    {
        _settings = settings;
        _recorder = recorder;
        _cleanup = cleanup;
        _sound = sound;
        _hideMainPanel = hideMainPanel;

        _recorder.RecordingFailed += err =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                TeardownRecordingUi();
                StateChanged?.Invoke(false, false, 0);
                ScreenToastWindow.ShowToast($"录屏失败：{err}", 2.6);
            });
        };
    }

    public void ToggleOrBegin()
    {
        if (_isFinalizing) return;

        if (_recorder.IsRecording)
        {
            _ = StopRecordingAsync(discard: false);
            return;
        }

        if (_selectionWindow is not null)
        {
            _selectionWindow.Close();
            _selectionWindow = null;
            return;
        }

        BeginSelection();
    }

    public void BeginSelection()
    {
        if (_recorder.IsRecording || _isFinalizing) return;
        _hideMainPanel();
        _previewWindow?.Close();
        _previewWindow = null;

        var sel = new RecordingSelectionWindow(_settings);
        sel.StartRequested += (target, quality, audio) =>
        {
            _selectionWindow = null;
            StartRecording(target, quality, audio);
        };
        sel.Cancelled += () => _selectionWindow = null;
        sel.Closed += (_, _) => _selectionWindow = null;
        _selectionWindow = sel;
        sel.Show();
    }

    private void StartRecording(RecordingTarget target, RecordingQuality quality, bool captureAudio)
    {
        _accumulatedSec = 0;
        _segmentStartUtc = DateTime.UtcNow;

        _borderWindow = new RecordingBorderWindow(target);
        _borderWindow.Show();

        _hudWindow = new RecordingControlHudWindow(
            target,
            onTogglePause: TogglePause,
            onStop: () => _ = StopRecordingAsync(discard: false),
            onDiscard: () => _ = StopRecordingAsync(discard: true));
        _hudWindow.Show();

        _sound.Play(SnapSoundEffect.Copy);

        try
        {
            _recorder.Start(target, quality, captureAudio);
        }
        catch (Exception ex)
        {
            TeardownRecordingUi();
            ScreenToastWindow.ShowToast($"启动录屏失败：{ex.Message}", 2.6);
            return;
        }

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _tickTimer.Tick += (_, _) =>
        {
            double elapsed = CurrentElapsedSeconds();
            long bytes = _recorder.CurrentFileSizeBytes();
            _hudWindow?.UpdateStats(elapsed, bytes, _recorder.IsPaused);
            StateChanged?.Invoke(true, _recorder.IsPaused, elapsed);
        };
        _tickTimer.Start();
        StateChanged?.Invoke(true, false, 0);
    }

    public void TogglePause()
    {
        if (!_recorder.IsRecording) return;
        if (_recorder.IsPaused)
        {
            _recorder.SetPaused(false);
            _segmentStartUtc = DateTime.UtcNow;
            _borderWindow?.SetPaused(false);
        }
        else
        {
            if (_segmentStartUtc.HasValue)
            {
                _accumulatedSec += (DateTime.UtcNow - _segmentStartUtc.Value).TotalSeconds;
                _segmentStartUtc = null;
            }
            _recorder.SetPaused(true);
            _borderWindow?.SetPaused(true);
        }
        double elapsed = CurrentElapsedSeconds();
        _hudWindow?.UpdateStats(elapsed, _recorder.CurrentFileSizeBytes(), _recorder.IsPaused);
        StateChanged?.Invoke(true, _recorder.IsPaused, elapsed);
    }

    public async Task StopRecordingAsync(bool discard = false)
    {
        if (!_recorder.IsRecording || _isFinalizing) return;
        _isFinalizing = true;
        TeardownRecordingUi();
        StateChanged?.Invoke(false, false, 0);

        try
        {
            var info = await _recorder.StopAsync(discard: discard);
            if (discard)
            {
                ScreenToastWindow.ShowToast("已取消并丢弃录屏");
                return;
            }
            if (info is not null)
            {
                _sound.Play(SnapSoundEffect.ScreenshotCopy);
                var preview = new RecordingPreviewWindow(info, _settings, _cleanup, _sound);
                preview.Closed += (_, _) => _previewWindow = null;
                _previewWindow = preview;
                preview.Show();
                preview.Activate();
            }
            else
            {
                ScreenToastWindow.ShowToast("录制时间过短，未生成视频文件");
            }
        }
        finally
        {
            _isFinalizing = false;
        }
    }

    private double CurrentElapsedSeconds() =>
        _recorder.IsPaused || !_segmentStartUtc.HasValue
            ? _accumulatedSec
            : _accumulatedSec + (DateTime.UtcNow - _segmentStartUtc.Value).TotalSeconds;

    private void TeardownRecordingUi()
    {
        _tickTimer?.Stop();
        _tickTimer = null;
        _borderWindow?.Close();
        _borderWindow = null;
        _hudWindow?.Close();
        _hudWindow = null;
    }

    public void Dispose()
    {
        TeardownRecordingUi();
        _selectionWindow?.Close();
        _previewWindow?.Close();
        _recorder.Dispose();
    }
}
