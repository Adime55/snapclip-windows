namespace SnapClip.Core.Models;

public enum RecordingQuality
{
    Ultra,    // 超清 60fps
    Balanced, // 高清 30fps（推荐）
    Compact   // 轻量分享 24fps
}

public static class RecordingQualityExtensions
{
    public static string ShortTitle(this RecordingQuality q) => q switch
    {
        RecordingQuality.Ultra => "超清 60fps",
        RecordingQuality.Balanced => "高清 30fps",
        RecordingQuality.Compact => "轻量分享",
        _ => "高清 30fps"
    };

    public static int Fps(this RecordingQuality q) => q switch
    {
        RecordingQuality.Ultra => 60,
        RecordingQuality.Balanced => 30,
        RecordingQuality.Compact => 24,
        _ => 30
    };

    public static int MaxPixelLongEdge(this RecordingQuality q) => q switch
    {
        RecordingQuality.Ultra => 3840,
        RecordingQuality.Balanced => 1920,
        RecordingQuality.Compact => 1280,
        _ => 1920
    };

    public static int TargetBitrateBps(this RecordingQuality q, int pixelWidth, int pixelHeight)
    {
        double area = Math.Max(1.0, (double)pixelWidth * pixelHeight);
        double factor = Math.Clamp(area / (1920.0 * 1080.0), 0.35, 2.5);
        return q switch
        {
            RecordingQuality.Ultra => (int)Math.Round(16_000_000 * factor),
            RecordingQuality.Balanced => (int)Math.Round(7_500_000 * factor),
            RecordingQuality.Compact => (int)Math.Round(3_000_000 * factor),
            _ => (int)Math.Round(7_500_000 * factor)
        };
    }
}

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsValid => Width >= 16 && Height >= 16;

    public bool Contains(int px, int py) => px >= X && px < Right && py >= Y && py < Bottom;

    public PixelRect Intersect(PixelRect other)
    {
        int left = Math.Max(X, other.X);
        int top = Math.Max(Y, other.Y);
        int right = Math.Min(Right, other.Right);
        int bottom = Math.Min(Bottom, other.Bottom);
        if (right <= left || bottom <= top) return default;
        return new PixelRect(left, top, right - left, bottom - top);
    }
}

public sealed record WindowRectInfo(
    nint Handle,
    string OwnerName,
    string Title,
    PixelRect BoundsPx);

public enum RecordingTargetKind
{
    FullScreen,
    Window,
    Region
}

public sealed record RecordingTarget(
    RecordingTargetKind Kind,
    string MonitorDeviceName,
    PixelRect MonitorBoundsPx,
    PixelRect LocalCaptureRectPx,
    string Label)
{
    public bool IsFullScreen => Kind == RecordingTargetKind.FullScreen;
    public PixelRect GlobalCaptureRectPx => new(
        MonitorBoundsPx.X + LocalCaptureRectPx.X,
        MonitorBoundsPx.Y + LocalCaptureRectPx.Y,
        LocalCaptureRectPx.Width,
        LocalCaptureRectPx.Height);
}

public static class RecordingGeometry
{
    /// <summary>
    /// 计算硬件 H.264 编码安全偶数像素尺寸（杜绝奇数分辨率导致的绿边/编码失败）
    /// </summary>
    public static (int Width, int Height) ComputeEncoderPixelSize(int sourceWidthPx, int sourceHeightPx, RecordingQuality quality)
    {
        double w = Math.Max(64, sourceWidthPx);
        double h = Math.Max(64, sourceHeightPx);
        double longEdge = Math.Max(w, h);
        double cap = quality.MaxPixelLongEdge();
        if (longEdge > cap)
        {
            double ratio = cap / longEdge;
            w *= ratio;
            h *= ratio;
        }
        int evenW = Math.Max(64, ((int)Math.Round(w) / 2) * 2);
        int evenH = Math.Max(64, ((int)Math.Round(h) / 2) * 2);
        return (evenW, evenH);
    }

    public static PixelRect ClampLocalRect(PixelRect rect, int monitorWidthPx, int monitorHeightPx)
    {
        var bounds = new PixelRect(0, 0, Math.Max(64, monitorWidthPx), Math.Max(64, monitorHeightPx));
        var clipped = rect.Intersect(bounds);
        if (!clipped.IsValid) return bounds;
        int w = Math.Max(16, (clipped.Width / 2) * 2);
        int h = Math.Max(16, (clipped.Height / 2) * 2);
        int x = Math.Clamp(clipped.X, 0, Math.Max(0, bounds.Width - w));
        int y = Math.Clamp(clipped.Y, 0, Math.Max(0, bounds.Height - h));
        return new PixelRect(x, y, w, h);
    }

    /// <summary>
    /// 统一录屏目标解析：强制全屏 > 手绘框选 > 锁定窗口 > 鼠标悬停窗口 > 空白处默认全屏
    /// </summary>
    public static RecordingTarget ResolveStartTarget(
        string monitorDeviceName,
        PixelRect monitorBoundsPx,
        PixelRect? customGlobalRegionPx,
        WindowRectInfo? lockedWindow,
        WindowRectInfo? hoveredWindow,
        bool forceFullScreen)
    {
        var fullLocal = new PixelRect(0, 0, monitorBoundsPx.Width, monitorBoundsPx.Height);

        if (forceFullScreen)
        {
            return new RecordingTarget(
                RecordingTargetKind.FullScreen,
                monitorDeviceName,
                monitorBoundsPx,
                fullLocal,
                $"全屏 · {fullLocal.Width}×{fullLocal.Height}");
        }

        if (customGlobalRegionPx is { IsValid: true } region)
        {
            var local = new PixelRect(
                region.X - monitorBoundsPx.X,
                region.Y - monitorBoundsPx.Y,
                region.Width,
                region.Height);
            var safe = ClampLocalRect(local, monitorBoundsPx.Width, monitorBoundsPx.Height);
            return new RecordingTarget(
                RecordingTargetKind.Region,
                monitorDeviceName,
                monitorBoundsPx,
                safe,
                $"框选区域 · {safe.Width}×{safe.Height}");
        }

        var win = lockedWindow ?? hoveredWindow;
        if (win is not null)
        {
            var local = new PixelRect(
                win.BoundsPx.X - monitorBoundsPx.X,
                win.BoundsPx.Y - monitorBoundsPx.Y,
                win.BoundsPx.Width,
                win.BoundsPx.Height);
            var safe = ClampLocalRect(local, monitorBoundsPx.Width, monitorBoundsPx.Height);
            var owner = string.IsNullOrWhiteSpace(win.OwnerName) ? "窗口" : win.OwnerName;
            return new RecordingTarget(
                RecordingTargetKind.Window,
                monitorDeviceName,
                monitorBoundsPx,
                safe,
                $"窗口 · {owner} · {safe.Width}×{safe.Height}");
        }

        return new RecordingTarget(
            RecordingTargetKind.FullScreen,
            monitorDeviceName,
            monitorBoundsPx,
            fullLocal,
            $"全屏 · {fullLocal.Width}×{fullLocal.Height}");
    }

    public static string FormatClock(double seconds)
    {
        int total = Math.Max(0, (int)Math.Floor(seconds));
        return $"{total / 60:00}:{total % 60:00}";
    }

    public static string FormatPreciseTime(double seconds)
    {
        double clamped = Math.Max(0, seconds);
        int mins = (int)(clamped / 60);
        double secs = clamped % 60;
        return $"{mins:00}:{secs:00.0}";
    }

    public static string FormatFileSize(long bytes)
    {
        double b = Math.Max(0, bytes);
        if (b < 1024 * 1024) return $"{Math.Max(1, Math.Round(b / 1024.0)):0} KB";
        return $"{b / (1024.0 * 1024.0):0.0} MB";
    }
}

public readonly record struct VideoTrimRange(double Start, double End)
{
    public const double MinSpan = 0.25;

    public double Duration => Math.Max(0, End - Start);

    public bool IsTrimmed(double totalDuration) =>
        totalDuration > 0 && (Start > 0.04 || (totalDuration - End) > 0.04);

    public static VideoTrimRange Clamped(double start, double end, double totalDuration)
    {
        if (!double.IsFinite(totalDuration) || totalDuration <= 0)
            return new VideoTrimRange(0, 0);

        double minGap = Math.Min(MinSpan, totalDuration);
        double s = Math.Clamp(double.IsFinite(start) ? start : 0, 0, Math.Max(0, totalDuration - minGap));
        double e = Math.Clamp(double.IsFinite(end) ? end : totalDuration, s + minGap, totalDuration);
        if (e - s < minGap)
            s = Math.Max(0, e - minGap);
        return new VideoTrimRange(s, e);
    }
}
