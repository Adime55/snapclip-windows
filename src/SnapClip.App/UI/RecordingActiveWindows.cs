using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using SnapClip.App.Native;
using SnapClip.Core.Models;

namespace SnapClip.App.UI;

/// <summary>
/// 录制中非阻塞边界指示红框（WDA_EXCLUDEFROMCAPTURE 绝不入画，WS_EX_TRANSPARENT 鼠标完全穿透）
/// </summary>
public sealed class RecordingBorderWindow : Window
{
    private readonly Border _border;

    public RecordingBorderWindow(RecordingTarget target)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;

        _border = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(230, 245, 70, 86)),
            BorderThickness = new Thickness(target.IsFullScreen ? 2.5 : 2.0),
            CornerRadius = new CornerRadius(target.IsFullScreen ? 0 : 4),
            Background = Brushes.Transparent,
            IsHitTestVisible = false
        };
        Content = _border;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.MakeToolWindowClickThrough(hwnd, clickThrough: true, noActivate: true);
            Win32Interop.ExcludeFromScreenCapture(hwnd);
        };

        Loaded += (_, _) =>
        {
            double dpiX = 1.0, dpiY = 1.0;
            var src = PresentationSource.FromVisual(this);
            if (src?.CompositionTarget is not null)
            {
                dpiX = src.CompositionTarget.TransformToDevice.M11;
                dpiY = src.CompositionTarget.TransformToDevice.M22;
            }
            var g = target.GlobalCaptureRectPx;
            double pad = target.IsFullScreen ? 0 : 3;
            Left = g.X / dpiX - pad;
            Top = g.Y / dpiY - pad;
            Width = g.Width / dpiX + pad * 2;
            Height = g.Height / dpiY + pad * 2;
        };
    }

    public void SetPaused(bool paused)
    {
        _border.BorderBrush = paused
            ? new SolidColorBrush(Color.FromArgb(230, 245, 158, 11))
            : new SolidColorBrush(Color.FromArgb(230, 245, 70, 86));
    }
}

/// <summary>
/// 录制中防入画液态玻璃悬浮控制胶囊（计时 / 实时体积 / 暂停继续 / 完成预览 / 丢弃，可拖拽）
/// </summary>
public sealed class RecordingControlHudWindow : Window
{
    private readonly Ellipse _dot;
    private readonly TextBlock _timerText;
    private readonly TextBlock _sizeText;
    private readonly Button _pauseBtn;

    public RecordingControlHudWindow(
        RecordingTarget target,
        Action onTogglePause,
        Action onStop,
        Action onDiscard)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;

        _dot = new Ellipse
        {
            Width = 8, Height = 8,
            Fill = new SolidColorBrush(Color.FromRgb(245, 62, 78)),
            Margin = new Thickness(4, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _timerText = new TextBlock
        {
            Text = "00:00",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(24, 27, 34)),
            VerticalAlignment = VerticalAlignment.Center
        };
        _sizeText = new TextBlock
        {
            Text = "0 KB",
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(100, 108, 125)),
            MinWidth = 46,
            TextAlignment = TextAlignment.Right,
            Margin = new Thickness(6, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        _pauseBtn = new Button
        {
            Content = "⏸",
            ToolTip = "暂停录制",
            Width = 26, Height = 26,
            Margin = new Thickness(2, 0, 4, 0),
            Background = new SolidColorBrush(Color.FromArgb(18, 0, 0, 0)),
            Foreground = new SolidColorBrush(Color.FromRgb(24, 27, 34)),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        _pauseBtn.Click += (_, _) => onTogglePause();

        var stopBtn = new Button
        {
            Content = "■ 完成",
            ToolTip = "停止录制并进入预览与裁切",
            Height = 26,
            Padding = new Thickness(11, 0, 11, 0),
            Margin = new Thickness(0, 0, 4, 0),
            Background = new SolidColorBrush(Color.FromRgb(232, 51, 68)),
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        stopBtn.Click += (_, _) => onStop();

        var discardBtn = new Button
        {
            Content = "✕",
            ToolTip = "取消并丢弃本次录屏",
            Width = 26, Height = 26,
            Background = new SolidColorBrush(Color.FromArgb(14, 0, 0, 0)),
            Foreground = new SolidColorBrush(Color.FromRgb(90, 96, 112)),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        discardBtn.Click += (_, _) => onDiscard();

        var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(_dot);
        stack.Children.Add(_timerText);
        stack.Children.Add(_sizeText);
        stack.Children.Add(_pauseBtn);
        stack.Children.Add(stopBtn);
        stack.Children.Add(discardBtn);

        var pill = new Border
        {
            Margin = new Thickness(10),
            Padding = new Thickness(10, 6, 10, 6),
            CornerRadius = new CornerRadius(20),
            Background = new SolidColorBrush(Color.FromArgb(242, 247, 248, 252)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 18, ShadowDepth = 4, Opacity = 0.22 },
            Child = stack
        };
        pill.MouseLeftButtonDown += (_, _) => { try { DragMove(); } catch { } };
        Content = pill;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.MakeToolWindowClickThrough(hwnd, clickThrough: false, noActivate: true);
            Win32Interop.ExcludeFromScreenCapture(hwnd);
        };

        Loaded += (_, _) =>
        {
            double dpiX = 1.0, dpiY = 1.0;
            var src = PresentationSource.FromVisual(this);
            if (src?.CompositionTarget is not null)
            {
                dpiX = src.CompositionTarget.TransformToDevice.M11;
                dpiY = src.CompositionTarget.TransformToDevice.M22;
            }
            var m = target.MonitorBoundsPx;
            double mLeft = m.X / dpiX;
            double mTop = m.Y / dpiY;
            double mWidth = m.Width / dpiX;
            Left = mLeft + (mWidth - ActualWidth) / 2.0;
            Top = mTop + 26;
        };
    }

    public void UpdateStats(double elapsedSec, long bytes, bool paused)
    {
        _timerText.Text = RecordingGeometry.FormatClock(elapsedSec);
        _sizeText.Text = bytes > 0 ? RecordingGeometry.FormatFileSize(bytes) : "0 KB";
        _dot.Fill = paused
            ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
            : new SolidColorBrush(Color.FromRgb(245, 62, 78));
        _pauseBtn.Content = paused ? "▶" : "⏸";
        _pauseBtn.ToolTip = paused ? "继续录制" : "暂停录制";
    }
}
