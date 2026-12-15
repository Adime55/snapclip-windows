using System.Security.Cryptography;
using System.Text;

namespace SnapClip.Core.Models;

public enum ClipboardItemKind
{
    Text,
    Link,
    Image,
    File
}

public enum ClipboardFilter
{
    All,
    Text,
    Image,
    Link,
    File,
    Pinned
}

public sealed class ClipboardItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("D");
    public ClipboardItemKind Kind { get; set; } = ClipboardItemKind.Text;
    public string TextContent { get; set; } = string.Empty;
    public string? ImageFileName { get; set; }
    public List<string> FilePaths { get; set; } = new();
    public string SourceAppName { get; set; } = string.Empty;
    public string SourceProcessName { get; set; } = string.Empty;
    public string ContentHash { get; set; } = string.Empty;
    public bool IsPinned { get; set; }
    public int ByteSize { get; set; }
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    public string PrimaryPreviewText
    {
        get
        {
            return Kind switch
            {
                ClipboardItemKind.Image => ImageWidth > 0 && ImageHeight > 0
                    ? $"图片 {ImageWidth} × {ImageHeight}"
                    : "图片",
                ClipboardItemKind.File => FilePaths.Count switch
                {
                    0 => "文件",
                    1 => Path.GetFileName(FilePaths[0]),
                    _ => $"{Path.GetFileName(FilePaths[0])} 等 {FilePaths.Count} 个文件"
                },
                _ => string.Join(" ", TextContent.Trim().Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            };
        }
    }

    public string DetailMetaText => Kind switch
    {
        ClipboardItemKind.Image => ImageWidth > 0 && ImageHeight > 0
            ? $"{ImageWidth}×{ImageHeight}"
            : "图片",
        ClipboardItemKind.File => $"{FilePaths.Count} 个文件",
        ClipboardItemKind.Link => Uri.TryCreate(TextContent.Trim(), UriKind.Absolute, out var u) && !string.IsNullOrEmpty(u.Host)
            ? u.Host
            : "链接",
        _ => $"{TextContent.Length} 字"
    };

    public string RelativeTimeText
    {
        get
        {
            var diff = DateTimeOffset.Now - UpdatedAt;
            if (diff.TotalSeconds < 60) return "刚刚";
            if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} 分钟前";
            if (diff.TotalHours < 24) return $"{(int)diff.TotalHours} 小时前";
            return UpdatedAt.LocalDateTime.ToString("MM/dd HH:mm");
        }
    }
}

/// <summary>
/// 剪贴板类型判定与微信/QQ/飞书单图文件升级工具（对齐 Mac 版兼容策略）
/// </summary>
public static class ClipboardClassifier
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".ico"
    };

    public static bool IsImageFilePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && ImageExtensions.Contains(ext);
    }

    public static bool IsSingleImageFileDrop(IReadOnlyList<string> filePaths) =>
        filePaths.Count == 1 && IsImageFilePath(filePaths[0]);

    public static bool LooksLikeLink(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Contains('\n') || trimmed.Contains(' ') || trimmed.Length > 2048) return false;
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase));
    }

    public static ClipboardItemKind Classify(bool hasBitmap, IReadOnlyList<string>? filePaths, string? text)
    {
        if (hasBitmap) return ClipboardItemKind.Image;
        if (filePaths is { Count: > 0 })
        {
            return IsSingleImageFileDrop(filePaths) ? ClipboardItemKind.Image : ClipboardItemKind.File;
        }
        if (!string.IsNullOrWhiteSpace(text))
        {
            return LooksLikeLink(text) ? ClipboardItemKind.Link : ClipboardItemKind.Text;
        }
        return ClipboardItemKind.Text;
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));
}
