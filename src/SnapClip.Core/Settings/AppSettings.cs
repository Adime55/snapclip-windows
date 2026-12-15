using System.Text.Json;
using SnapClip.Core.Models;

namespace SnapClip.Core.Settings;

public sealed class AppSettingsData
{
    public ShortcutSpec ScreenshotShortcut { get; set; } = ShortcutSpec.DefaultScreenshot;
    public ShortcutSpec RecordingShortcut { get; set; } = ShortcutSpec.DefaultRecording;
    public ShortcutSpec ClipboardShortcut { get; set; } = ShortcutSpec.DefaultClipboard;
    public ShortcutSpec? PhraseAltShortcut { get; set; } = ShortcutSpec.DefaultPhraseAlt;
    public DoubleTapModifier PhraseDoubleTap { get; set; } = DoubleTapModifier.Alt;

    public bool FollowMouse { get; set; } = true;
    public bool HoverSwitchCategory { get; set; } = true;
    public bool RestoreClipboardAfterPhrasePaste { get; set; } = true;
    public bool SoundEffectsEnabled { get; set; } = true;
    public int PasteDelayMs { get; set; } = 90;
    public int ClipboardHistoryLimit { get; set; } = 200;

    public string ScreenshotSaveDirectory { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public string RecordingSaveDirectory { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public RecordingQuality RecordingQuality { get; set; } = RecordingQuality.Balanced;
    public bool RecordingCaptureSystemAudio { get; set; } = false;

    public string LastAnnotationColorHex { get; set; } = "#FF3B30";
    public double LastAnnotationStrokeWidth { get; set; } = 3.0;
    public List<string> IgnoredClipboardProcesses { get; set; } = new() { "KeePass", "1Password", "Bitwarden" };

    public bool LaunchAtLogin { get; set; } = true;
    public bool HasLaunchedBefore { get; set; } = false;
    public double LastPanelWidth { get; set; } = 500;
    public double LastPanelHeight { get; set; } = 420;
}

public sealed class AppSettingsStore
{
    private readonly string _settingsPath;
    public AppSettingsData Current { get; private set; }

    public event Action? HotkeysChanged;
    public event Action? SettingsChanged;

    public AppSettingsStore(string? customDirectory = null)
    {
        var dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SnapClip");
        Directory.CreateDirectory(dir);
        _settingsPath = Path.Combine(dir, "settings.json");
        Current = Load();
    }

    private AppSettingsData Load()
    {
        if (!File.Exists(_settingsPath)) return new AppSettingsData();
        try
        {
            var json = File.ReadAllText(_settingsPath);
            return JsonSerializer.Deserialize<AppSettingsData>(json) ?? new AppSettingsData();
        }
        catch
        {
            return new AppSettingsData();
        }
    }

    public void Save(bool notifyHotkeys = false)
    {
        try
        {
            var json = JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_settingsPath, json);
        }
        catch { }

        SettingsChanged?.Invoke();
        if (notifyHotkeys) HotkeysChanged?.Invoke();
    }

    public void ResetDefaultShortcuts()
    {
        Current.ScreenshotShortcut = ShortcutSpec.DefaultScreenshot;
        Current.RecordingShortcut = ShortcutSpec.DefaultRecording;
        Current.ClipboardShortcut = ShortcutSpec.DefaultClipboard;
        Current.PhraseAltShortcut = ShortcutSpec.DefaultPhraseAlt;
        Current.PhraseDoubleTap = DoubleTapModifier.Alt;
        Save(notifyHotkeys: true);
    }

    public bool IsProcessIgnored(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        return Current.IgnoredClipboardProcesses.Any(p =>
            string.Equals(p.Trim(), processName.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
