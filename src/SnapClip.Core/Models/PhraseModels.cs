using System.Text.Json.Serialization;

namespace SnapClip.Core.Models;

public sealed class PhraseGroup
{
    public static readonly string[] PaletteHexes =
    {
        "#EC4899", "#22C55E", "#6366F1", "#3B82F6", "#F59E0B", "#06B6D4", "#8B5CF6", "#F43F5E"
    };

    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("D");

    [JsonPropertyName("name")]
    public string Name { get; set; } = "常用";

    [JsonPropertyName("colorHex")]
    public string ColorHex { get; set; } = PaletteHexes[0];

    [JsonPropertyName("sortOrder")]
    public int SortOrder { get; set; }

    [JsonPropertyName("createdAt")]
    public double CreatedAtUnix { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}

public sealed class PhraseItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("D");

    [JsonPropertyName("groupId")]
    public string GroupId { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [JsonPropertyName("sortOrder")]
    public int SortOrder { get; set; }

    [JsonPropertyName("createdAt")]
    public double CreatedAtUnix { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    [JsonPropertyName("updatedAt")]
    public double UpdatedAtUnix { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    [JsonPropertyName("winShortcut")]
    public ShortcutSpec? Shortcut { get; set; }

    [JsonIgnore]
    public string DisplayTitle
    {
        get
        {
            var trimmed = Title.Trim();
            if (!string.IsNullOrEmpty(trimmed)) return trimmed;
            var preview = SingleLinePreview;
            return preview.Length > 16 ? preview[..16] + "…" : preview;
        }
    }

    [JsonIgnore]
    public string SingleLinePreview =>
        string.Join(" ", Content.Trim().Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries));

    [JsonIgnore]
    public bool HasDynamicVariables => PhraseTemplateExpander.ContainsDynamicVariables(Content);
}

/// <summary>
/// 快捷短语动态模板变量展开器（100% 对齐 Mac 版 {clipboard} / {date} / {time} / {datetime} / {weekday}）
/// </summary>
public static class PhraseTemplateExpander
{
    private static readonly string[] SupportedTokens =
    {
        "{clipboard}", "{date}", "{time}", "{datetime}", "{weekday}"
    };

    private static readonly string[] ChineseWeekdays =
    {
        "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"
    };

    public static bool ContainsDynamicVariables(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var token in SupportedTokens)
        {
            if (text.Contains(token, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static string Expand(string template, string? clipboardText, DateTime? now = null)
    {
        if (!ContainsDynamicVariables(template)) return template;
        var dt = now ?? DateTime.Now;
        var result = template;
        result = result.Replace("{clipboard}", clipboardText ?? string.Empty, StringComparison.Ordinal);
        result = result.Replace("{date}", dt.ToString("yyyy-MM-dd"), StringComparison.Ordinal);
        result = result.Replace("{time}", dt.ToString("HH:mm"), StringComparison.Ordinal);
        result = result.Replace("{datetime}", dt.ToString("yyyy-MM-dd HH:mm"), StringComparison.Ordinal);
        result = result.Replace("{weekday}", ChineseWeekdays[(int)dt.DayOfWeek], StringComparison.Ordinal);
        return result;
    }
}

/// <summary>
/// 兼容 Mac 版与 Windows 版双向互导的 JSON 备份结构
/// </summary>
public sealed class PhraseBackupPayload
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("exportedAt")]
    public double ExportedAt { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    [JsonPropertyName("groups")]
    public List<PhraseGroup> Groups { get; set; } = new();

    [JsonPropertyName("items")]
    public List<PhraseItem> Items { get; set; } = new();
}
