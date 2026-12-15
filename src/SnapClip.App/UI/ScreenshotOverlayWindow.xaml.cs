using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using SnapClip.App.Services;
using SnapClip.Core.Models;
using SnapClip.Core.Settings;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace SnapClip.App.UI;

public enum AnnotationTool
{
    Select = 0,
    Rect = 1,
    Ellipse = 2,
    Brush = 3,
    Arrow = 4,
    Mosaic = 5,
    Text = 6,
    Number = 7
}

internal sealed class AnnotationItem
{
    public AnnotationTool Tool { get; init; }
    public Color Color { get; init; }
    public double StrokeWidth { get; init; }
    public Point Start { get; set; }
    public Point End { get; set; }
    public List<Point> Points { get; } = new();
    public string Text { get; set; } = string.Empty;
    public int Number { get; set; }
}

public partial class ScreenshotOverlayWindow : Window
{
    private static readonly (AnnotationTool Tool, string Label, string Tip)[] ToolDefs =
    {
        (AnnotationTool.Rect, "□", "矩形 (1)"),
        (AnnotationTool.Ellipse, "○", "椭圆 (2)"),
        (AnnotationTool.Brush, "✎", "画笔 (3)"),
        (AnnotationTool.Arrow, "↗", "箭头 (4)"),
        (AnnotationTool.Mosaic, "▦", "马赛克 (5)"),
        (AnnotationTool.Text, "T", "文字 (6)"),
        (AnnotationTool.Number, "①", "序号 (7)")
    };

    private static readonly string[] PaletteHexes =
    {
        "#FF3B30", "#FF9500", "#FFCC00", "#34C759", "#007AFF", "#635BFF", "#181B22", "#FFFFFF"
    };

    private readonly VirtualScreenSnapshot _snapshot;
    private readonly AppSettingsStore _settings;
    private readonly SoundEffectService _sound;
    private readonly FocusPasteService _paste;

    private double _dpiX = 1.0;
    private double _dpiY = 1.0;

    private Rect _selectionDip = Rect.Empty;
    private Rect _hoverWindowDip = Rect.Empty;
    private bool _hasSelection;
    private bool _isDraggingSelection;
    private bool _isMovingSelection;
    private Point _dragOrigin;
    private Rect _moveInitialSelection;

    private AnnotationTool _activeTool = AnnotationTool.Select;
    private Color _activeColor;
    private double _strokeWidth;
    private readonly List<AnnotationItem> _annotations = new();
    private readonly Stack<AnnotationItem> _redoStack = new();
    private AnnotationItem? _activeDrawing;
    private int _nextNumber = 1;
    private Point _pendingTextPoint;

    private readonly Dictionary<AnnotationTool, Button> _toolButtons = new();
    private readonly Dictionary<string, Button> _colorButtons = new();
    private readonly Rectangle _selectionBorderRect = new()
    {
        Stroke = new SolidColorBrush(Color.FromRgb(108, 99, 255)),
        StrokeThickness = 1.8,
        Fill = System.Windows.Media.Brushes.Transparent,
        IsHitTestVisible = false
    };

    public ScreenshotOverlayWindow(
        VirtualScreenSnapshot snapshot,
        AppSettingsStore settings,
        SoundEffectService sound,
        FocusPasteService paste)
    {
        InitializeComponent();
        _snapshot = snapshot;
        _settings = settings;
        _sound = sound;
        _paste = paste;

        _activeColor = ParseColor(_settings.Current.LastAnnotationColorHex, Color.FromRgb(255, 59, 48));
        _strokeWidth = Math.Clamp(_settings.Current.LastAnnotationStrokeWidth, 2.0, 8.0);

        FrozenImage.Source = snapshot.FrozenBitmapSource;
        BuildToolbarControls();

        Loaded += OnLoaded;
        Closed += (_, _) => _snapshot.Dispose();
        PreviewKeyDown += OnPreviewKeyDown;
        AnnotationCanvas.MouseMove += OnCanvasMouseMove;
        AnnotationCanvas.MouseLeftButtonDown += OnCanvasMouseDown;
        AnnotationCanvas.MouseLeftButtonUp += OnCanvasMouseUp;
        AnnotationCanvas.MouseRightButtonDown += OnCanvasRightDown;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is not null)
        {
            _dpiX = source.CompositionTarget.TransformToDevice.M11;
            _dpiY = source.CompositionTarget.TransformToDevice.M22;
        }

        Left = _snapshot.VirtualBoundsPx.X / _dpiX;
        Top = _snapshot.VirtualBoundsPx.Y / _dpiY;
        Width = _snapshot.VirtualBoundsPx.Width / _dpiX;
        Height = _snapshot.VirtualBoundsPx.Height / _dpiY;

        RedrawCanvas();
        Activate();
        Focus();
        RootGrid.Focus();
    }

    private void BuildToolbarControls()
    {
        foreach (var (tool, label, tip) in ToolDefs)
        {
            var btn = new Button
            {
                Content = label,
                ToolTip = tip,
                Width = 28,
                Height = 28,
                Margin = new Thickness(1, 0, 1, 0),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13
            };
            btn.Click += (_, _) => SelectTool(tool);
            _toolButtons[tool] = btn;
            ToolsPanel.Children.Add(btn);
        }

        foreach (var hex in PaletteHexes)
        {
            var c = ParseColor(hex, Colors.Red);
            var btn = new Button
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(2, 0, 2, 0),
                Background = new SolidColorBrush(c),
                BorderBrush = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };
            var capturedHex = hex;
            btn.Click += (_, _) =>
            {
                _activeColor = ParseColor(capturedHex, Colors.Red);
                _settings.Current.LastAnnotationColorHex = capturedHex;
                _settings.Save();
                UpdateToolbarHighlights();
            };
            _colorButtons[hex] = btn;
            ColorsPanel.Children.Add(btn);
        }

        UpdateToolbarHighlights();
    }

    private void SelectTool(AnnotationTool tool)
    {
        CommitInlineTextIfOpen();
        _activeTool = (_activeTool == tool) ? AnnotationTool.Select : tool;
        UpdateToolbarHighlights();
    }

    private void UpdateToolbarHighlights()
    {
        foreach (var (tool, btn) in _toolButtons)
        {
            bool active = _activeTool == tool;
            btn.Background = active
                ? new SolidColorBrush(Color.FromRgb(99, 91, 255))
                : System.Windows.Media.Brushes.Transparent;
            btn.Foreground = active
                ? System.Windows.Media.Brushes.White
                : new SolidColorBrush(Color.FromRgb(24, 27, 34));
        }

        foreach (var (hex, btn) in _colorButtons)
        {
            bool active = ParseColor(hex, Colors.Red) == _activeColor;
            btn.BorderThickness = new Thickness(active ? 2.4 : 1.0);
            btn.BorderBrush = active
                ? new SolidColorBrush(Color.FromRgb(99, 91, 255))
                : new SolidColorBrush(Color.FromArgb(90, 0, 0, 0));
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (InlineTextInput.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                InlineTextInput.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            return;
        }

        if (InPlaceOcrOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                InPlaceOcrOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            return;
        }

        var mods = Keyboard.Modifiers;
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                e.Handled = true;
                return;

            case Key.D1 when mods == ModifierKeys.None: SelectTool(AnnotationTool.Rect); e.Handled = true; return;
            case Key.D2 when mods == ModifierKeys.None: SelectTool(AnnotationTool.Ellipse); e.Handled = true; return;
            case Key.D3 when mods == ModifierKeys.None: SelectTool(AnnotationTool.Brush); e.Handled = true; return;
            case Key.D4 when mods == ModifierKeys.None: SelectTool(AnnotationTool.Arrow); e.Handled = true; return;
            case Key.D5 when mods == ModifierKeys.None: SelectTool(AnnotationTool.Mosaic); e.Handled = true; return;
            case Key.D6 when mods == ModifierKeys.None: SelectTool(AnnotationTool.Text); e.Handled = true; return;
            case Key.D7 when mods == ModifierKeys.None: SelectTool(AnnotationTool.Number); e.Handled = true; return;

            case Key.C when mods is ModifierKeys.None or ModifierKeys.Control:
            case Key.Enter:
                if (_hasSelection) CopyAndClose();
                e.Handled = true;
                return;

            case Key.O when mods == ModifierKeys.None:
                if (_hasSelection) _ = RunInPlaceOcrAsync();
                e.Handled = true;
                return;

            case Key.P when mods == ModifierKeys.None:
                if (_hasSelection) PinAndClose();
                e.Handled = true;
                return;

            case Key.S when mods is ModifierKeys.None or ModifierKeys.Control:
                if (_hasSelection) SaveAndClose();
                e.Handled = true;
                return;

            case Key.Z when mods == ModifierKeys.Control:
                UndoAnnotation();
                e.Handled = true;
                return;

            case Key.Y when mods == ModifierKeys.Control:
            case Key.Z when mods == (ModifierKeys.Control | ModifierKeys.Shift):
                RedoAnnotation();
                e.Handled = true;
                return;

            case Key.Left or Key.Right or Key.Up or Key.Down when _hasSelection:
                double step = mods == ModifierKeys.Shift ? 10 : 1;
                double dx = e.Key == Key.Left ? -step : (e.Key == Key.Right ? step : 0);
                double dy = e.Key == Key.Up ? -step : (e.Key == Key.Down ? step : 0);
                MoveSelectionBy(dx, dy);
                e.Handled = true;
                return;
        }
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        var pt = e.GetPosition(AnnotationCanvas);

        if (_activeDrawing is not null && e.LeftButton == MouseButtonState.Pressed)
        {
            var clamped = ClampToSelection(pt);
            if (_activeDrawing.Tool is AnnotationTool.Brush or AnnotationTool.Mosaic)
            {
                if (_activeDrawing.Points.Count == 0 || (_activeDrawing.Points[^1] - clamped).Length >= 2.0)
                    _activeDrawing.Points.Add(clamped);
            }
            else
            {
                _activeDrawing.End = ApplyShiftConstraint(_activeDrawing.Tool, _activeDrawing.Start, clamped);
            }
            RedrawCanvas();
            return;
        }

        if (_isDraggingSelection && e.LeftButton == MouseButtonState.Pressed)
        {
            double x = Math.Min(_dragOrigin.X, pt.X);
            double y = Math.Min(_dragOrigin.Y, pt.Y);
            double w = Math.Abs(pt.X - _dragOrigin.X);
            double h = Math.Abs(pt.Y - _dragOrigin.Y);
            if (w >= 4 || h >= 4)
            {
                _hasSelection = true;
                _selectionDip = new Rect(x, y, Math.Max(8, w), Math.Max(8, h));
                RedrawCanvas();
            }
            return;
        }

        if (_isMovingSelection && e.LeftButton == MouseButtonState.Pressed)
        {
            double nx = Math.Clamp(_moveInitialSelection.X + (pt.X - _dragOrigin.X), 0, Math.Max(0, Width - _moveInitialSelection.Width));
            double ny = Math.Clamp(_moveInitialSelection.Y + (pt.Y - _dragOrigin.Y), 0, Math.Max(0, Height - _moveInitialSelection.Height));
            _selectionDip = new Rect(nx, ny, _moveInitialSelection.Width, _moveInitialSelection.Height);
            RedrawCanvas();
            return;
        }

        if (!_hasSelection)
        {
            var hovered = HitTestWindowDip(pt);
            if (hovered != _hoverWindowDip)
            {
                _hoverWindowDip = hovered;
                RedrawCanvas();
            }
        }
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        var pt = e.GetPosition(AnnotationCanvas);
        CommitInlineTextIfOpen();

        if (_hasSelection && _selectionDip.Contains(pt))
        {
            if (e.ClickCount == 2 && _activeTool == AnnotationTool.Select)
            {
                CopyAndClose();
                return;
            }

            if (_activeTool == AnnotationTool.Select)
            {
                _isMovingSelection = true;
                _dragOrigin = pt;
                _moveInitialSelection = _selectionDip;
                AnnotationCanvas.CaptureMouse();
                return;
            }

            if (_activeTool == AnnotationTool.Text)
            {
                _pendingTextPoint = pt;
                InlineTextInput.Text = string.Empty;
                InlineTextInput.Margin = new Thickness(pt.X, pt.Y, 0, 0);
                InlineTextInput.Foreground = new SolidColorBrush(_activeColor);
                InlineTextInput.Visibility = Visibility.Visible;
                InlineTextInput.Focus();
                return;
            }

            if (_activeTool == AnnotationTool.Number)
            {
                _annotations.Add(new AnnotationItem
                {
                    Tool = AnnotationTool.Number,
                    Color = _activeColor,
                    StrokeWidth = _strokeWidth,
                    Start = pt,
                    End = pt,
                    Number = _nextNumber++
                });
                _redoStack.Clear();
                RedrawCanvas();
                return;
            }

            _activeDrawing = new AnnotationItem
            {
                Tool = _activeTool,
                Color = _activeColor,
                StrokeWidth = _strokeWidth,
                Start = pt,
                End = pt
            };
            _activeDrawing.Points.Add(pt);
            AnnotationCanvas.CaptureMouse();
            RedrawCanvas();
            return;
        }

        // 新建框选
        _hasSelection = false;
        _annotations.Clear();
        _redoStack.Clear();
        _nextNumber = 1;
        _isDraggingSelection = true;
        _dragOrigin = pt;
        AnnotationCanvas.CaptureMouse();
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        AnnotationCanvas.ReleaseMouseCapture();
        var pt = e.GetPosition(AnnotationCanvas);

        if (_activeDrawing is not null)
        {
            _annotations.Add(_activeDrawing);
            _redoStack.Clear();
            _activeDrawing = null;
            RedrawCanvas();
            return;
        }

        if (_isMovingSelection)
        {
            _isMovingSelection = false;
            PositionToolbar();
            return;
        }

        if (_isDraggingSelection)
        {
            _isDraggingSelection = false;
            if ((pt - _dragOrigin).Length < 5 && !_hoverWindowDip.IsEmpty)
            {
                _hasSelection = true;
                _selectionDip = _hoverWindowDip;
            }
            RedrawCanvas();
            PositionToolbar();
        }
    }

    private void OnCanvasRightDown(object sender, MouseButtonEventArgs e)
    {
        if (_hasSelection)
        {
            _hasSelection = false;
            _selectionDip = Rect.Empty;
            _annotations.Clear();
            _redoStack.Clear();
            _activeTool = AnnotationTool.Select;
            ToolbarBorder.Visibility = Visibility.Collapsed;
            InPlaceOcrOverlay.Visibility = Visibility.Collapsed;
            UpdateToolbarHighlights();
            RedrawCanvas();
        }
        else
        {
            Close();
        }
    }

    private void InlineTextInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitInlineTextIfOpen();
            e.Handled = true;
        }
    }

    private void CommitInlineTextIfOpen()
    {
        if (InlineTextInput.Visibility != Visibility.Visible) return;
        var text = InlineTextInput.Text.Trim();
        InlineTextInput.Visibility = Visibility.Collapsed;
        if (!string.IsNullOrEmpty(text))
        {
            _annotations.Add(new AnnotationItem
            {
                Tool = AnnotationTool.Text,
                Color = _activeColor,
                StrokeWidth = _strokeWidth,
                Start = _pendingTextPoint,
                End = _pendingTextPoint,
                Text = text
            });
            _redoStack.Clear();
            RedrawCanvas();
        }
        RootGrid.Focus();
    }

    private void UndoAnnotation()
    {
        if (_annotations.Count == 0) return;
        var last = _annotations[^1];
        _annotations.RemoveAt(_annotations.Count - 1);
        _redoStack.Push(last);
        if (last.Tool == AnnotationTool.Number && _nextNumber > 1) _nextNumber--;
        RedrawCanvas();
    }

    private void RedoAnnotation()
    {
        if (_redoStack.Count == 0) return;
        var item = _redoStack.Pop();
        _annotations.Add(item);
        if (item.Tool == AnnotationTool.Number) _nextNumber++;
        RedrawCanvas();
    }

    private void MoveSelectionBy(double dx, double dy)
    {
        double nx = Math.Clamp(_selectionDip.X + dx, 0, Math.Max(0, Width - _selectionDip.Width));
        double ny = Math.Clamp(_selectionDip.Y + dy, 0, Math.Max(0, Height - _selectionDip.Height));
        _selectionDip = new Rect(nx, ny, _selectionDip.Width, _selectionDip.Height);
        RedrawCanvas();
        PositionToolbar();
    }

    private Rect HitTestWindowDip(Point pt)
    {
        int pxX = _snapshot.VirtualBoundsPx.X + (int)Math.Round(pt.X * _dpiX);
        int pxY = _snapshot.VirtualBoundsPx.Y + (int)Math.Round(pt.Y * _dpiY);
        var win = _snapshot.VisibleWindows.FirstOrDefault(w => w.BoundsPx.Contains(pxX, pxY));
        if (win is null) return Rect.Empty;
        return new Rect(
            (win.BoundsPx.X - _snapshot.VirtualBoundsPx.X) / _dpiX,
            (win.BoundsPx.Y - _snapshot.VirtualBoundsPx.Y) / _dpiY,
            win.BoundsPx.Width / _dpiX,
            win.BoundsPx.Height / _dpiY);
    }

    private Point ClampToSelection(Point pt) => new(
        Math.Clamp(pt.X, _selectionDip.Left, _selectionDip.Right),
        Math.Clamp(pt.Y, _selectionDip.Top, _selectionDip.Bottom));

    private static Point ApplyShiftConstraint(AnnotationTool tool, Point start, Point end)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0) return end;
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        if (tool is AnnotationTool.Rect or AnnotationTool.Ellipse)
        {
            double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            return new Point(start.X + Math.Sign(dx) * side, start.Y + Math.Sign(dy) * side);
        }
        if (tool == AnnotationTool.Arrow)
        {
            double angle = Math.Atan2(dy, dx);
            double snapped = Math.Round(angle / (Math.PI / 4.0)) * (Math.PI / 4.0);
            double len = Math.Sqrt(dx * dx + dy * dy);
            return new Point(start.X + Math.Cos(snapped) * len, start.Y + Math.Sin(snapped) * len);
        }
        return end;
    }

    private void RedrawCanvas()
    {
        var activeRect = _hasSelection ? _selectionDip : _hoverWindowDip;
        var fullGeom = new RectangleGeometry(new Rect(0, 0, Math.Max(1, Width), Math.Max(1, Height)));
        if (!activeRect.IsEmpty && activeRect.Width >= 4 && activeRect.Height >= 4)
        {
            DimMaskPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, fullGeom, new RectangleGeometry(activeRect));
        }
        else
        {
            DimMaskPath.Data = fullGeom;
        }

        AnnotationCanvas.Children.Clear();
        if (!activeRect.IsEmpty && activeRect.Width >= 4 && activeRect.Height >= 4)
        {
            Canvas.SetLeft(_selectionBorderRect, activeRect.X);
            Canvas.SetTop(_selectionBorderRect, activeRect.Y);
            _selectionBorderRect.Width = activeRect.Width;
            _selectionBorderRect.Height = activeRect.Height;
            AnnotationCanvas.Children.Add(_selectionBorderRect);

            int pxW = (int)Math.Round(activeRect.Width * _dpiX);
            int pxH = (int)Math.Round(activeRect.Height * _dpiY);
            SizeBadgeText.Text = $"{pxW} × {pxH}";
            SizeBadge.Visibility = Visibility.Visible;
            double by = activeRect.Top >= 30 ? activeRect.Top - 28 : activeRect.Top + 6;
            SizeBadge.Margin = new Thickness(Math.Clamp(activeRect.Left, 8, Math.Max(8, Width - 130)), by, 0, 0);
        }
        else
        {
            SizeBadge.Visibility = Visibility.Collapsed;
        }

        foreach (var item in _annotations) DrawAnnotationElement(item);
        if (_activeDrawing is not null) DrawAnnotationElement(_activeDrawing);

        if (_hasSelection && !_isDraggingSelection && !_isMovingSelection)
        {
            PositionToolbar();
        }
        else
        {
            ToolbarBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void DrawAnnotationElement(AnnotationItem item)
    {
        var brush = new SolidColorBrush(item.Color);
        switch (item.Tool)
        {
            case AnnotationTool.Rect:
                var r = new Rectangle
                {
                    Stroke = brush,
                    StrokeThickness = item.StrokeWidth,
                    Width = Math.Abs(item.End.X - item.Start.X),
                    Height = Math.Abs(item.End.Y - item.Start.Y),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(r, Math.Min(item.Start.X, item.End.X));
                Canvas.SetTop(r, Math.Min(item.Start.Y, item.End.Y));
                AnnotationCanvas.Children.Add(r);
                break;

            case AnnotationTool.Ellipse:
                var el = new Ellipse
                {
                    Stroke = brush,
                    StrokeThickness = item.StrokeWidth,
                    Width = Math.Abs(item.End.X - item.Start.X),
                    Height = Math.Abs(item.End.Y - item.Start.Y),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(el, Math.Min(item.Start.X, item.End.X));
                Canvas.SetTop(el, Math.Min(item.Start.Y, item.End.Y));
                AnnotationCanvas.Children.Add(el);
                break;

            case AnnotationTool.Brush:
            case AnnotationTool.Mosaic:
                var poly = new Polyline
                {
                    Stroke = item.Tool == AnnotationTool.Mosaic
                        ? new SolidColorBrush(Color.FromArgb(190, 140, 145, 160))
                        : brush,
                    StrokeThickness = item.Tool == AnnotationTool.Mosaic ? 16 : item.StrokeWidth,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false
                };
                foreach (var p in item.Points) poly.Points.Add(p);
                AnnotationCanvas.Children.Add(poly);
                break;

            case AnnotationTool.Arrow:
                var line = new Line
                {
                    X1 = item.Start.X, Y1 = item.Start.Y,
                    X2 = item.End.X, Y2 = item.End.Y,
                    Stroke = brush,
                    StrokeThickness = item.StrokeWidth,
                    StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false
                };
                AnnotationCanvas.Children.Add(line);
                var head = BuildArrowHead(item.Start, item.End, brush, item.StrokeWidth);
                AnnotationCanvas.Children.Add(head);
                break;

            case AnnotationTool.Text:
                var tb = new TextBlock
                {
                    Text = item.Text,
                    Foreground = brush,
                    FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"),
                    FontSize = 18,
                    FontWeight = FontWeights.Bold,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(tb, item.Start.X);
                Canvas.SetTop(tb, item.Start.Y);
                AnnotationCanvas.Children.Add(tb);
                break;

            case AnnotationTool.Number:
                var badge = new Border
                {
                    Width = 26, Height = 26, CornerRadius = new CornerRadius(13),
                    Background = brush,
                    Child = new TextBlock
                    {
                        Text = item.Number.ToString(),
                        Foreground = System.Windows.Media.Brushes.White,
                        FontWeight = FontWeights.Bold,
                        FontSize = 13,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(badge, item.Start.X - 13);
                Canvas.SetTop(badge, item.Start.Y - 13);
                AnnotationCanvas.Children.Add(badge);
                break;
        }
    }

    private static Polygon BuildArrowHead(Point start, Point end, SolidColorBrush brush, double strokeWidth)
    {
        double angle = Math.Atan2(end.Y - start.Y, end.X - start.X);
        double len = Math.Max(13, strokeWidth * 4.2);
        double spread = Math.PI / 6.0;
        var p1 = end;
        var p2 = new Point(end.X - len * Math.Cos(angle - spread), end.Y - len * Math.Sin(angle - spread));
        var p3 = new Point(end.X - len * Math.Cos(angle + spread), end.Y - len * Math.Sin(angle + spread));
        return new Polygon
        {
            Fill = brush,
            Points = new PointCollection { p1, p2, p3 },
            IsHitTestVisible = false
        };
    }

    private void PositionToolbar()
    {
        ToolbarBorder.Visibility = Visibility.Visible;
        ToolbarBorder.UpdateLayout();
        double tw = ToolbarBorder.ActualWidth > 0 ? ToolbarBorder.ActualWidth : 540;
        double th = ToolbarBorder.ActualHeight > 0 ? ToolbarBorder.ActualHeight : 42;
        double tx = Math.Clamp(_selectionDip.Right - tw, 12, Math.Max(12, Width - tw - 12));
        double ty = (_selectionDip.Bottom + 10 + th <= Height - 12)
            ? _selectionDip.Bottom + 10
            : Math.Max(12, _selectionDip.Top - th - 10);
        ToolbarBorder.Margin = new Thickness(tx, ty, 0, 0);
    }

    private Bitmap RenderFinalBitmap()
    {
        CommitInlineTextIfOpen();
        var localPx = new PixelRect(
            (int)Math.Round(_selectionDip.X * _dpiX),
            (int)Math.Round(_selectionDip.Y * _dpiY),
            Math.Max(1, (int)Math.Round(_selectionDip.Width * _dpiX)),
            Math.Max(1, (int)Math.Round(_selectionDip.Height * _dpiY)));

        var bmp = _snapshot.CropRegion(localPx);
        if (_annotations.Count == 0) return bmp;

        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        foreach (var item in _annotations)
        {
            var c = System.Drawing.Color.FromArgb(item.Color.A, item.Color.R, item.Color.G, item.Color.B);
            float sx = (float)((item.Start.X - _selectionDip.X) * _dpiX);
            float sy = (float)((item.Start.Y - _selectionDip.Y) * _dpiY);
            float ex = (float)((item.End.X - _selectionDip.X) * _dpiX);
            float ey = (float)((item.End.Y - _selectionDip.Y) * _dpiY);
            float sw = (float)(item.StrokeWidth * _dpiX);

            switch (item.Tool)
            {
                case AnnotationTool.Rect:
                    using (var pen = new System.Drawing.Pen(c, sw))
                        g.DrawRectangle(pen, Math.Min(sx, ex), Math.Min(sy, ey), Math.Abs(ex - sx), Math.Abs(ey - sy));
                    break;
                case AnnotationTool.Ellipse:
                    using (var pen = new System.Drawing.Pen(c, sw))
                        g.DrawEllipse(pen, Math.Min(sx, ex), Math.Min(sy, ey), Math.Abs(ex - sx), Math.Abs(ey - sy));
                    break;
                case AnnotationTool.Brush:
                    if (item.Points.Count > 1)
                    {
                        using var pen = new System.Drawing.Pen(c, sw) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                        var pts = item.Points.Select(p => new PointF((float)((p.X - _selectionDip.X) * _dpiX), (float)((p.Y - _selectionDip.Y) * _dpiY))).ToArray();
                        g.DrawLines(pen, pts);
                    }
                    break;
                case AnnotationTool.Mosaic:
                    ApplyPixelatedMosaic(bmp, item.Points);
                    break;
                case AnnotationTool.Arrow:
                    using (var pen = new System.Drawing.Pen(c, sw) { StartCap = LineCap.Round, EndCap = LineCap.ArrowAnchor })
                        g.DrawLine(pen, sx, sy, ex, ey);
                    break;
                case AnnotationTool.Text:
                    using (var font = new Font("Microsoft YaHei UI", (float)(18 * _dpiX), System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var br = new SolidBrush(c))
                        g.DrawString(item.Text, font, br, sx, sy);
                    break;
                case AnnotationTool.Number:
                    float r = (float)(13 * _dpiX);
                    using (var br = new SolidBrush(c))
                        g.FillEllipse(br, sx - r, sy - r, r * 2, r * 2);
                    using (var font = new Font("Segoe UI", (float)(13 * _dpiX), System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString(item.Number.ToString(), font, System.Drawing.Brushes.White, new RectangleF(sx - r, sy - r, r * 2, r * 2), sf);
                    break;
            }
        }
        return bmp;
    }

    private void ApplyPixelatedMosaic(Bitmap bmp, List<Point> points)
    {
        int block = Math.Max(8, (int)Math.Round(10 * _dpiX));
        int radius = Math.Max(10, (int)Math.Round(12 * _dpiX));
        using var g = Graphics.FromImage(bmp);
        foreach (var p in points)
        {
            int cx = (int)Math.Round((p.X - _selectionDip.X) * _dpiX);
            int cy = (int)Math.Round((p.Y - _selectionDip.Y) * _dpiY);
            int minBx = Math.Max(0, ((cx - radius) / block) * block);
            int minBy = Math.Max(0, ((cy - radius) / block) * block);
            int maxBx = Math.Min(bmp.Width - 1, cx + radius);
            int maxBy = Math.Min(bmp.Height - 1, cy + radius);
            for (int bx = minBx; bx <= maxBx; bx += block)
            {
                for (int by = minBy; by <= maxBy; by += block)
                {
                    int sx = Math.Clamp(bx + block / 2, 0, bmp.Width - 1);
                    int sy = Math.Clamp(by + block / 2, 0, bmp.Height - 1);
                    var col = bmp.GetPixel(sx, sy);
                    using var br = new SolidBrush(col);
                    g.FillRectangle(br, bx, by, Math.Min(block, bmp.Width - bx), Math.Min(block, bmp.Height - by));
                }
            }
        }
    }

    private void CopyAndClose()
    {
        using var bmp = RenderFinalBitmap();
        var src = ScreenCaptureService.BitmapToFrozenBitmapSource(bmp);
        FocusPasteService.RunClipboardAction(() => Clipboard.SetImage(src));
        _sound.Play(SnapSoundEffect.ScreenshotCopy);
        Close();
        ScreenToastWindow.ShowToast("截图已复制到剪贴板");
    }

    private void PinAndClose()
    {
        using var bmp = RenderFinalBitmap();
        var src = ScreenCaptureService.BitmapToFrozenBitmapSource(bmp);
        var bytes = ScreenCaptureService.BitmapToPngBytes(bmp);
        double left = Left + _selectionDip.Left - 8;
        double top = Top + _selectionDip.Top - 8;
        Close();
        _sound.Play(SnapSoundEffect.Pin);
        var pin = new PinImageWindow(src, bytes, _sound, left, top);
        pin.Show();
    }

    private void SaveAndClose()
    {
        using var bmp = RenderFinalBitmap();
        var bytes = ScreenCaptureService.BitmapToPngBytes(bmp);
        var dir = _settings.Current.ScreenshotSaveDirectory;
        Close();

        var dlg = new SaveFileDialog
        {
            Filter = "PNG 图片 (*.png)|*.png",
            FileName = $"轻匣截图_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            InitialDirectory = Directory.Exists(dir) ? dir : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllBytes(dlg.FileName, bytes);
            _settings.Current.ScreenshotSaveDirectory = System.IO.Path.GetDirectoryName(dlg.FileName) ?? dir;
            _settings.Save();
            _sound.Play(SnapSoundEffect.SaveOrOcr);
            ScreenToastWindow.ShowToast($"已保存截图：{System.IO.Path.GetFileName(dlg.FileName)}");
        }
    }

    private async Task RunInPlaceOcrAsync()
    {
        using var bmp = RenderFinalBitmap();
        var pngBytes = ScreenCaptureService.BitmapToPngBytes(bmp);
        OcrResultTextBox.Text = "正在离线识别选区文字…";
        InPlaceOcrOverlay.Width = Math.Clamp(_selectionDip.Width, 260, Math.Min(560, Width - 24));
        InPlaceOcrOverlay.Height = Math.Clamp(_selectionDip.Height, 160, Math.Min(420, Height - 80));
        InPlaceOcrOverlay.Margin = new Thickness(
            Math.Clamp(_selectionDip.Left, 12, Math.Max(12, Width - InPlaceOcrOverlay.Width - 12)),
            Math.Clamp(_selectionDip.Top, 12, Math.Max(12, Height - InPlaceOcrOverlay.Height - 60)),
            0, 0);
        InPlaceOcrOverlay.Visibility = Visibility.Visible;

        try
        {
            var text = await OcrService.RecognizePngBytesAsync(pngBytes);
            OcrResultTextBox.Text = string.IsNullOrWhiteSpace(text) ? "未在选区内识别到文字" : text;
            _sound.Play(SnapSoundEffect.SaveOrOcr);
        }
        catch (Exception ex)
        {
            OcrResultTextBox.Text = $"OCR 识别失败：{ex.Message}";
        }
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => UndoAnnotation();
    private void Ocr_Click(object sender, RoutedEventArgs e) { if (_hasSelection) _ = RunInPlaceOcrAsync(); }
    private void Pin_Click(object sender, RoutedEventArgs e) { if (_hasSelection) PinAndClose(); }
    private void Save_Click(object sender, RoutedEventArgs e) { if (_hasSelection) SaveAndClose(); }
    private void Copy_Click(object sender, RoutedEventArgs e) { if (_hasSelection) CopyAndClose(); }
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
    private void CloseOcrOverlay_Click(object sender, RoutedEventArgs e) => InPlaceOcrOverlay.Visibility = Visibility.Collapsed;

    private void CopyOcrAll_Click(object sender, RoutedEventArgs e)
    {
        var txt = OcrResultTextBox.Text;
        if (!string.IsNullOrWhiteSpace(txt))
        {
            _paste.CopyText(txt, transient: false);
            _sound.Play(SnapSoundEffect.Copy);
            Close();
            ScreenToastWindow.ShowToast($"已复制识别文字（{txt.Length} 字）");
        }
    }

    private static Color ParseColor(string hex, Color fallback)
    {
        try
        {
            return (Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return fallback;
        }
    }
}
