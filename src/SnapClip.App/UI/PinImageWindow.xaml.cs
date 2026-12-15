using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SnapClip.App.Services;

namespace SnapClip.App.UI;

public partial class PinImageWindow : Window
{
    private static readonly List<PinImageWindow> ActivePins = new();
    private readonly byte[] _pngBytes;
    private readonly SoundEffectService _sound;
    private double _zoom = 1.0;
    private readonly double _baseWidth;
    private readonly double _baseHeight;

    public PinImageWindow(BitmapSource image, byte[] pngBytes, SoundEffectService sound, double? initialLeft = null, double? initialTop = null)
    {
        InitializeComponent();
        _pngBytes = pngBytes;
        _sound = sound;
        PinnedImage.Source = image;

        _baseWidth = Math.Clamp(image.Width, 80, SystemParameters.WorkArea.Width * 0.78);
        _baseHeight = _baseWidth * (image.Height / Math.Max(1.0, image.Width));
        Width = _baseWidth + 16;
        Height = _baseHeight + 16;

        if (initialLeft.HasValue && initialTop.HasValue)
        {
            Left = initialLeft.Value;
            Top = initialTop.Value;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        BuildContextMenu();
        ActivePins.Add(this);
        Closed += (_, _) => ActivePins.Remove(this);

        MouseEnter += (_, _) => CloseBtn.Visibility = Visibility.Visible;
        MouseLeave += (_, _) => CloseBtn.Visibility = Visibility.Collapsed;
        MouseLeftButtonDown += OnMouseLeftDown;
        MouseWheel += OnMouseWheelZoom;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    public static void CloseAllPins()
    {
        foreach (var w in ActivePins.ToList())
        {
            try { w.Close(); } catch { }
        }
        ActivePins.Clear();
    }

    private void OnMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            Close();
            return;
        }
        try { DragMove(); } catch { }
    }

    private void OnMouseWheelZoom(object sender, MouseWheelEventArgs e)
    {
        double factor = e.Delta > 0 ? 1.08 : 0.92;
        _zoom = Math.Clamp(_zoom * factor, 0.35, 3.0);
        Width = _baseWidth * _zoom + 16;
        Height = _baseHeight * _zoom + 16;
    }

    private void BuildContextMenu()
    {
        var menu = new ContextMenu();

        var copyItem = new MenuItem { Header = "复制图片 (Ctrl+C)" };
        copyItem.Click += (_, _) =>
        {
            if (PinnedImage.Source is BitmapSource src)
            {
                FocusPasteService.RunClipboardAction(() => Clipboard.SetImage(src));
                _sound.Play(SnapSoundEffect.Copy);
                ScreenToastWindow.ShowToast("已复制贴图到剪贴板");
            }
        };
        menu.Items.Add(copyItem);

        var ocrItem = new MenuItem { Header = "离线 OCR 识字并复制" };
        ocrItem.Click += async (_, _) =>
        {
            try
            {
                var text = await OcrService.RecognizePngBytesAsync(_pngBytes);
                if (string.IsNullOrWhiteSpace(text))
                {
                    ScreenToastWindow.ShowToast("未识别到文字");
                }
                else
                {
                    FocusPasteService.RunClipboardAction(() => Clipboard.SetText(text));
                    _sound.Play(SnapSoundEffect.SaveOrOcr);
                    ScreenToastWindow.ShowToast($"已识别并复制 {text.Length} 字");
                }
            }
            catch (Exception ex)
            {
                ScreenToastWindow.ShowToast($"OCR 失败：{ex.Message}", 2.2);
            }
        };
        menu.Items.Add(ocrItem);

        var saveItem = new MenuItem { Header = "另存为 PNG…" };
        saveItem.Click += (_, _) =>
        {
            var dlg = new SaveFileDialog
            {
                Filter = "PNG 图片 (*.png)|*.png",
                FileName = $"轻匣贴图_{DateTime.Now:yyyyMMdd_HHmmss}.png"
            };
            if (dlg.ShowDialog(this) == true)
            {
                File.WriteAllBytes(dlg.FileName, _pngBytes);
                _sound.Play(SnapSoundEffect.SaveOrOcr);
                ScreenToastWindow.ShowToast("已保存图片");
            }
        };
        menu.Items.Add(saveItem);

        menu.Items.Add(new Separator());
        var closeItem = new MenuItem { Header = "关闭贴图 (双击 / Esc)" };
        closeItem.Click += (_, _) => Close();
        menu.Items.Add(closeItem);

        ContextMenu = menu;
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
}
