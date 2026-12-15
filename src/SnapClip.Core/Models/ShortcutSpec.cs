using System.Text.Json.Serialization;

namespace SnapClip.Core.Models;

[Flags]
public enum KeyModifiers : uint
{
    None = 0,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Win = 0x0008
}

public enum HotkeyKind
{
    Screenshot,
    ScreenRecording,
    Clipboard,
    PhraseAlt,
    PhraseDoubleTap
}

public enum DoubleTapModifier
{
    Alt,
    Control,
    Shift,
    Disabled
}

public enum HotkeyStatus
{
    Registered,
    Conflict,
    Disabled
}

/// <summary>
/// Windows 全局快捷键规范（兼容 Win32 RegisterHotKey 与虚拟键码 VK）
/// </summary>
public sealed record ShortcutSpec(
    [property: JsonPropertyName("vk")] uint VirtualKey,
    [property: JsonPropertyName("mods")] KeyModifiers Modifiers)
{
    // 默认 Windows 顺手热键（贴合 Mac 版 ⌥1/⌥2/⌘1/⌥⌥ 肌肉记忆）
    public static ShortcutSpec DefaultScreenshot => new(0x31, KeyModifiers.Alt);                       // Alt + 1
    public static ShortcutSpec DefaultRecording => new(0x32, KeyModifiers.Alt);                        // Alt + 2
    public static ShortcutSpec DefaultClipboard => new(0x31, KeyModifiers.Control);                    // Ctrl + 1
    public static ShortcutSpec DefaultPhraseAlt => new(0x53, KeyModifiers.Control | KeyModifiers.Alt); // Ctrl + Alt + S

    [JsonIgnore]
    public string DisplayString
    {
        get
        {
            var parts = new List<string>(4);
            if (Modifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
            if (Modifiers.HasFlag(KeyModifiers.Win)) parts.Add("Win");
            parts.Add(VirtualKeyToString(VirtualKey));
            return string.Join("+", parts);
        }
    }

    public static string VirtualKeyToString(uint vk) => vk switch
    {
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),         // 0-9
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),         // A-Z
        >= 0x60 and <= 0x69 => $"Num{vk - 0x60}",             // Numpad 0-9
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",               // F1-F24
        0x08 => "Backspace",
        0x09 => "Tab",
        0x0D => "Enter",
        0x1B => "Esc",
        0x20 => "Space",
        0x25 => "←",
        0x26 => "↑",
        0x27 => "→",
        0x28 => "↓",
        0x2D => "Ins",
        0x2E => "Del",
        0xBA => ";",
        0xBB => "=",
        0xBC => ",",
        0xBD => "-",
        0xBE => ".",
        0xBF => "/",
        0xC0 => "`",
        0xDB => "[",
        0xDC => "\\",
        0xDD => "]",
        0xDE => "'",
        _ => $"Key(0x{vk:X2})"
    };

    public static bool IsModifierKey(uint vk) => vk is
        0x10 or 0x11 or 0x12 or          // Shift / Ctrl / Alt
        0xA0 or 0xA1 or 0xA2 or 0xA3 or  // L/R Shift / Ctrl
        0xA4 or 0xA5 or                  // L/R Alt
        0x5B or 0x5C;                    // L/R Win

    public static bool IsFunctionKey(uint vk) => vk is >= 0x70 and <= 0x87;

    /// <summary>
    /// 拦截会破坏系统基础编辑或造成 Ctrl+V 粘贴自触发死循环的保留键
    /// </summary>
    public static bool IsReservedSystemShortcut(ShortcutSpec spec)
    {
        if (spec.Modifiers == KeyModifiers.Control && spec.VirtualKey is 0x56 or 0x43 or 0x58 or 0x41 or 0x5A) // Ctrl+V/C/X/A/Z
            return true;
        if (spec.Modifiers == KeyModifiers.Alt && spec.VirtualKey is 0x73 or 0x09) // Alt+F4 / Alt+Tab
            return true;
        return false;
    }

    public static HotkeyKind? ConflictsWithGlobalShortcut(
        ShortcutSpec candidate,
        ShortcutSpec screenshot,
        ShortcutSpec recording,
        ShortcutSpec clipboard,
        ShortcutSpec? phraseAlt)
    {
        if (candidate == screenshot) return HotkeyKind.Screenshot;
        if (candidate == recording) return HotkeyKind.ScreenRecording;
        if (candidate == clipboard) return HotkeyKind.Clipboard;
        if (phraseAlt is not null && candidate == phraseAlt) return HotkeyKind.PhraseAlt;
        return null;
    }

    public static string HotkeyTitle(HotkeyKind kind) => kind switch
    {
        HotkeyKind.Screenshot => "区域截图",
        HotkeyKind.ScreenRecording => "录制屏幕",
        HotkeyKind.Clipboard => "打开剪贴板",
        HotkeyKind.PhraseAlt => "打开快捷短语（组合键）",
        HotkeyKind.PhraseDoubleTap => "打开快捷短语（双击修饰键）",
        _ => kind.ToString()
    };
}
