using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using SnapClip.App.Native;
using SnapClip.Core.Models;
using SnapClip.Core.Settings;

namespace SnapClip.App.UI;

/// <summary>
/// 透明全屏录屏选区浮层：
/// - 鼠标滑过窗口实时自动识别高亮
/// - 鼠标未停在任何窗口时自动切到全屏，直接按回车即录整个屏幕
/// - 支持手绘框选区域、单击锁定窗口、方向键微调、底栏自选三档画质与系统音频
/// </summary>
public partial class RecordingSelectionWindow : Window
{
    private readonly AppSettingsStore _settings;
    private readonly List<WindowRectInfo> _windows;
    private readonly PixelRect _virtualBoundsPx;

    private double _dpiX = 1.0;
    private double _dpiY = 1.0;

    private WindowRectInfo? _hoveredWindow;
    private WindowRectInfo? _lockedWindow;
    private PixelRect? _customGlobalRegionPx;
    private bool _forceFullScreen;
    private System.Windows.Forms.Screen _activeScreen;

    private bool _isDragging;
    private Point _dragStartDip;

    private RecordingQuality _selectedQuality;
    private bool _captureAudio;
    private readonly Dictionary<RecordingQuality, Button> _qualityButtons = new();

    private readonly Rectangle _highlightRect = new()
    {
        Stroke = new SolidColorBrush(Color.FromRgb(108, 99, 255)),
        StrokeThickness = 2.4,
        Fill = Brushes.Transparent,
        IsHitTestVisible = false
    };

    public event Action<RecordingTarget, RecordingQuality, bool>? StartRequested;
    public event Action? Cancelled;

    public RecordingSelectionWindow(AppSettingsStore settings)
    {
        InitializeComponent();
        _settings = settings;
        _selectedQuality = settings.Current.RecordingQuality;
        _captureAudio = settings.Current.RecordingCaptureSystemAudio;

        var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
        _virtualBoundsPx = new PixelRect(vs.X, vs.Y, Math.Max(1, vs.Width), Math.Max(1, vs.Height));
        _windows = Win32Interop.EnumerateVisibleWindows();
        _activeScreen = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position);

        BuildQualityButtons();
        Loaded += OnLoaded;
        PreviewKeyDown += OnPreviewKeyDown;
        OverlayCanvas.MouseMove += OnCanvasMouseMove;
        OverlayCanvas.MouseLeftButtonDown += OnCanvasMouseDown;
        OverlayCanvas.MouseLeftButtonUp += OnCanvasMouseUp;
        OverlayCanvas.MouseRightButtonDown += OnCanvasRightDown;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var src = PresentationSource.FromVisual(this);
        if (src?.CompositionTarget is not null)
        {
            _dpiX = src.CompositionTarget.TransformToDevice.M11;
            _dpiY = src.CompositionTarget.TransformToDevice.M22;
        }

        Left = _virtualBoundsPx.X / _dpiX;
        Top = _virtualBoundsPx.Y / _dpiY;
        Width = _virtualBoundsPx.Width / _dpiX;
        Height = _virtualBoundsPx.Height / _dpiY;

        // 首次打开立刻按当前光标位置探测窗口或全屏，无需挪动鼠标
        if (Win32Interop.GetCursorPos(out var pt))
        {
            _activeScreen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(pt.X, pt.Y));
            _hoveredWindow = _windows.FirstOrDefault(w => w.BoundsPx.Contains(pt.X, pt.Y));
        }

        PositionDockOnActiveScreen();
        UpdateControlsState();
        RedrawOverlay();

        Activate();
        Focus();
        RootGrid.Focus();
    }

    private void BuildQualityButtons()
    {
        foreach (var q in Enum.GetValues<RecordingQuality>())
        {
            var captured = q;
            var btn = new Button
            {
                Content = q.ShortTitle(),
                Height = 26,
                Padding = new Thickness(9, 0, 9, 0),
                Margin = new Thickness(2, 0, 2, 0),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold
            };
            btn.Click += (_, _) =>
            {
                _selectedQuality = captured;
                _settings.Current.RecordingQuality = captured;
                _settings.Save();
                UpdateControlsState();
            };
            _qualityButtons[q] = btn;
            QualityPanel.Children.Add(btn);
        }
    }

    private void UpdateControlsState()
    {
        var target = CurrentTarget();
        bool isFull = target.IsFullScreen;
        BtnFullScreen.Content = isFull ? "整个屏幕" : "切回全屏";
        BtnFullScreen.Background = isFull
            ? new SolidColorBrush(Color.FromRgb(99, 91, 255))
            : new SolidColorBrush(Color.FromArgb(20, 0, 0, 0));
        BtnFullScreen.Foreground = isFull ? Brushes.White : new SolidColorBrush(Color.FromRgb(24, 27, 34));

        foreach (var (q, btn) in _qualityButtons)
        {
            bool active = q == _selectedQuality;
            btn.Background = active
                ? new SolidColorBrush(Color.FromRgb(99, 91, 255))
                : Brushes.Transparent;
            btn.Foreground = active ? Brushes.White : new SolidColorBrush(Color.FromRgb(75, 82, 98));
        }

        BtnAudio.Content = _captureAudio ? "录系统声" : "静音";
        BtnAudio.Background = _captureAudio
            ? new SolidColorBrush(Color.FromArgb(35, 99, 91, 255))
            : new SolidColorBrush(Color.FromArgb(16, 0, 0, 0));
        BtnAudio.Foreground = _captureAudio
            ? new SolidColorBrush(Color.FromRgb(99, 91, 255))
            : new SolidColorBrush(Color.FromRgb(75, 82, 98));
    }

    private RecordingTarget CurrentTarget()
    {
        var mb = _activeScreen.Bounds;
        var monitorRect = new PixelRect(mb.X, mb.Y, mb.Width, mb.Height);
        return RecordingGeometry.ResolveStartTarget(
            _activeScreen.DeviceName,
            monitorRect,
            _customGlobalRegionPx,
            _lockedWindow,
            _hoveredWindow,
            _forceFullScreen);
    }

    private void PositionDockOnActiveScreen()
    {
        DockBorder.UpdateLayout();
        double dw = DockBorder.ActualWidth > 0 ? DockBorder.ActualWidth : 640;
        double dh = DockBorder.ActualHeight > 0 ? DockBorder.ActualHeight : 46;
        var mb = _activeScreen.Bounds;
        double screenLeftDip = (mb.X - _virtualBoundsPx.X) / _dpiX;
        double screenBottomDip = (mb.Bottom - _virtualBoundsPx.Y) / _dpiY;
        double screenWidthDip = mb.Width / _dpiX;
        DockBorder.Margin = new Thickness(
            screenLeftDip + (screenWidthDip - dw) / 2.0,
            screenBottomDip - dh - 36,
            0, 0);
    }

    private bool IsPointOverDock(Point ptDip)
    {
        var m = DockBorder.Margin;
        var r = new Rect(m.Left - 8, m.Top - 8, (DockBorder.ActualWidth > 0 ? DockBorder.ActualWidth : 640) + 16, (DockBorder.ActualHeight > 0 ? DockBorder.ActualHeight : 46) + 16);
        return r.Contains(ptDip);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Cancelled?.Invoke();
                Close();
                e.Handled = true;
                return;
            case Key.Enter:
                ConfirmAndStart();
                e.Handled = true;
                return;
            case Key.F:
                ToggleFullScreen();
                e.Handled = true;
                return;
            case Key.Left or Key.Right or Key.Up or Key.Down when _customGlobalRegionPx is not null:
                int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
                var cur = _customGlobalRegionPx.Value;
                int dx = e.Key == Key.Left ? -step : (e.Key == Key.Right ? step : 0);
                int dy = e.Key == Key.Up ? -step : (e.Key == Key.Down ? step : 0);
                _customGlobalRegionPx = new PixelRect(cur.X + dx, cur.Y + dy, cur.Width, cur.Height);
                RedrawOverlay();
                e.Handled = true;
                return;
        }
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        var ptDip = e.GetPosition(OverlayCanvas);
        if (IsPointOverDock(ptDip))
        {
            // 鼠标进入底栏调整画质/点开始录制时冻结已识别窗口，不丢目标
            Cursor = Cursors.Arrow;
            return;
        }

        int globalPxX = _virtualBoundsPx.X + (int)Math.Round(ptDip.X * _dpiX);
        int globalPxY = _virtualBoundsPx.Y + (int)Math.Round(ptDip.Y * _dpiY);

        if (_isDragging && e.LeftButton == MouseButtonState.Pressed)
        {
            int startPxX = _virtualBoundsPx.X + (int)Math.Round(_dragStartDip.X * _dpiX);
            int startPxY = _virtualBoundsPx.Y + (int)Math.Round(_dragStartDip.Y * _dpiY);
            int w = Math.Abs(globalPxX - startPxX);
            int h = Math.Abs(globalPxY - startPxY);
            if (w >= 8 || h >= 8)
            {
                _lockedWindow = null;
                _forceFullScreen = false;
                _customGlobalRegionPx = new PixelRect(Math.Min(startPxX, globalPxX), Math.Min(startPxY, globalPxY), Math.Max(16, w), Math.Max(16, h));
                UpdateControlsState();
                RedrawOverlay();
            }
            return;
        }

        Cursor = Cursors.Cross;
        var nextScreen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(globalPxX, globalPxY));
        if (nextScreen.DeviceName != _activeScreen.DeviceName)
        {
            _activeScreen = nextScreen;
            PositionDockOnActiveScreen();
        }

        if (_customGlobalRegionPx is not null || _lockedWindow is not null || _forceFullScreen) return;

        var nextHover = _windows.FirstOrDefault(w => w.BoundsPx.Contains(globalPxX, globalPxY));
        if (nextHover?.Handle != _hoveredWindow?.Handle)
        {
            _hoveredWindow = nextHover;
            UpdateControlsState();
            RedrawOverlay();
        }
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        var ptDip = e.GetPosition(OverlayCanvas);
        if (IsPointOverDock(ptDip)) return;

        _forceFullScreen = false;
        _isDragging = true;
        _dragStartDip = ptDip;
        OverlayCanvas.CaptureMouse();
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        OverlayCanvas.ReleaseMouseCapture();
        if (!_isDragging) return;
        _isDragging = false;

        var ptDip = e.GetPosition(OverlayCanvas);
        if ((ptDip - _dragStartDip).Length < 6)
        {
            int globalPxX = _virtualBoundsPx.X + (int)Math.Round(ptDip.X * _dpiX);
            int globalPxY = _virtualBoundsPx.Y + (int)Math.Round(ptDip.Y * _dpiY);
            var hit = _windows.FirstOrDefault(w => w.BoundsPx.Contains(globalPxX, globalPxY));
            if (hit is not null)
            {
                _customGlobalRegionPx = null;
                _forceFullScreen = false;
                _lockedWindow = hit;
            }
            else
            {
                _customGlobalRegionPx = null;
                _lockedWindow = null;
                _hoveredWindow = null;
                _forceFullScreen = true;
            }
            UpdateControlsState();
            RedrawOverlay();
        }
    }

    private void OnCanvasRightDown(object sender, MouseButtonEventArgs e)
    {
        if (_customGlobalRegionPx is not null || _lockedWindow is not null || _forceFullScreen)
        {
            _customGlobalRegionPx = null;
            _lockedWindow = null;
            _forceFullScreen = false;
            UpdateControlsState();
            RedrawOverlay();
        }
        else
        {
            Cancelled?.Invoke();
            Close();
        }
    }

    private void RedrawOverlay()
    {
        var target = CurrentTarget();
        var gRect = target.GlobalCaptureRectPx;
        var rectDip = new Rect(
            (gRect.X - _virtualBoundsPx.X) / _dpiX,
            (gRect.Y - _virtualBoundsPx.Y) / _dpiY,
            gRect.Width / _dpiX,
            gRect.Height / _dpiY);

        var fullGeom = new RectangleGeometry(new Rect(0, 0, Math.Max(1, Width), Math.Max(1, Height)));
        if (target.IsFullScreen)
        {
            DimMaskPath.Data = null;
        }
        else
        {
            DimMaskPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, fullGeom, new RectangleGeometry(rectDip));
        }

        OverlayCanvas.Children.Clear();
        Canvas.SetLeft(_highlightRect, rectDip.X + (target.IsFullScreen ? 2 : 0));
        Canvas.SetTop(_highlightRect, rectDip.Y + (target.IsFullScreen ? 2 : 0));
        _highlightRect.Width = Math.Max(4, rectDip.Width - (target.IsFullScreen ? 4 : 0));
        _highlightRect.Height = Math.Max(4, rectDip.Height - (target.IsFullScreen ? 4 : 0));
        OverlayCanvas.Children.Add(_highlightRect);

        TargetBadgeText.Text = target.Kind switch
        {
            RecordingTargetKind.FullScreen => $"{target.Label} · 按 ⏎ 录制整个屏幕",
            RecordingTargetKind.Window => $"{target.Label} · 按 ⏎ 录此窗口",
            _ => $"{target.Label} · 按 ⏎ 开始录制"
        };
        TargetBadge.UpdateLayout();
        double bw = TargetBadge.ActualWidth > 0 ? TargetBadge.ActualWidth : 260;
        double bx = target.IsFullScreen
            ? rectDip.Left + (rectDip.Width - bw) / 2.0
            : Math.Clamp(rectDip.Left, 12, Math.Max(12, Width - bw - 12));
        double by = target.IsFullScreen
            ? rectDip.Top + 38
            : (rectDip.Top >= 42 ? rectDip.Top - 34 : rectDip.Top + 10);
        TargetBadge.Margin = new Thickness(bx, by, 0, 0);
    }

    private void ToggleFullScreen()
    {
        _forceFullScreen = !_forceFullScreen;
        if (_forceFullScreen)
        {
            _customGlobalRegionPx = null;
            _lockedWindow = null;
        }
        UpdateControlsState();
        RedrawOverlay();
    }

    private void ConfirmAndStart()
    {
        var target = CurrentTarget();
        Close();
        StartRequested?.Invoke(target, _selectedQuality, _captureAudio);
    }

    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();
    private void Audio_Click(object sender, RoutedEventArgs e)
    {
        _captureAudio = !_captureAudio;
        _settings.Current.RecordingCaptureSystemAudio = _captureAudio;
        _settings.Save();
        UpdateControlsState();
    }
    private void Start_Click(object sender, RoutedEventArgs e) => ConfirmAndStart();
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Cancelled?.Invoke();
        Close();
    }
}
