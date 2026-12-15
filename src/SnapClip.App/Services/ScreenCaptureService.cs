using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Media.Imaging;
using SnapClip.App.Native;
using SnapClip.Core.Models;

namespace SnapClip.App.Services;

public sealed class VirtualScreenSnapshot : IDisposable
{
    public PixelRect VirtualBoundsPx { get; }
    public Bitmap FullBitmap { get; }
    public BitmapSource FrozenBitmapSource { get; }
    public List<WindowRectInfo> VisibleWindows { get; }

    public VirtualScreenSnapshot(
        PixelRect virtualBoundsPx,
        Bitmap fullBitmap,
        BitmapSource frozenBitmapSource,
        List<WindowRectInfo> visibleWindows)
    {
        VirtualBoundsPx = virtualBoundsPx;
        FullBitmap = fullBitmap;
        FrozenBitmapSource = frozenBitmapSource;
        VisibleWindows = visibleWindows;
    }

    public Bitmap CropRegion(PixelRect localRectPx)
    {
        var bounds = new PixelRect(0, 0, FullBitmap.Width, FullBitmap.Height);
        var safe = localRectPx.Intersect(bounds);
        if (safe.Width < 1 || safe.Height < 1)
            safe = new PixelRect(0, 0, Math.Max(1, FullBitmap.Width), Math.Max(1, FullBitmap.Height));

        var rect = new Rectangle(safe.X, safe.Y, safe.Width, safe.Height);
        return FullBitmap.Clone(rect, PixelFormat.Format32bppArgb);
    }

    public void Dispose()
    {
        FullBitmap.Dispose();
    }
}

public static class ScreenCaptureService
{
    public static VirtualScreenSnapshot CaptureVirtualScreen()
    {
        var vs = SystemInformation.VirtualScreen;
        var bounds = new PixelRect(vs.X, vs.Y, Math.Max(1, vs.Width), Math.Max(1, vs.Height));
        var windows = Win32Interop.EnumerateVisibleWindows();

        var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, new System.Drawing.Size(bounds.Width, bounds.Height), CopyPixelOperation.SourceCopy);
        }

        var source = BitmapToFrozenBitmapSource(bmp);
        return new VirtualScreenSnapshot(bounds, bmp, source, windows);
    }

    public static BitmapSource BitmapToFrozenBitmapSource(Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        ms.Position = 0;

        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = ms;
        img.EndInit();
        img.Freeze();
        return img;
    }

    public static byte[] BitmapToPngBytes(Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }
}
