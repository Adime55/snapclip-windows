using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using SnapClip.App.Native;
using SnapClip.App.Services;
using SnapClip.Core.Models;
using SnapClip.Core.Settings;
using SnapClip.Core.Storage;

namespace SnapClip.App.UI;

public partial class SettingsWindow : Window
{
    private readonly AppSettingsStore _settings;
    private readonly HotkeyService _hotkeys;
    private readonly PhraseRepository _phrases;
    private readonly ClipboardRepository _clipboard;
    private readonly SoundEffectService _sound;
    private bool _loading;

    public SettingsWindow(
        AppSettingsStore settings,
        HotkeyService hotkeys,
        PhraseRepository phrases,
        ClipboardRepository clipboard,
        SoundEffectService sound)
    {
        InitializeComponent();
        _settings = settings;
        _hotkeys = hotkeys;
        _phrases = phrases;
        _clipboard = clipboard;
        _sound = sound;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyWindows11GlassAndRoundCorners(hwnd, enableAcrylic: false);
        };

        Closed += (_, _) => _hotkeys.StopShortcutRecording();

        LoadAllValues();
        SwitchTab(0);
    }

    private void SwitchTab(int idx)
    {
        GeneralPanel.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShortcutsPanel.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
        PrivacyPanel.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;

        ApplyTabStyle(TabGeneralBtn, idx == 0);
        ApplyTabStyle(TabShortcutsBtn, idx == 1);
        ApplyTabStyle(TabPrivacyBtn, idx == 2);

        if (idx == 1) RebuildHotkeysUi();
        if (idx == 2) RebuildPrivacyUi();
    }

    private void ApplyTabStyle(Button btn, bool active)
    {
        btn.Background = active ? (Brush)FindResource("AccentCapsuleBrush") : Brushes.Transparent;
        btn.Foreground = active ? Brushes.White : (Brush)FindResource("InkSecondary");
    }

    private void LoadAllValues()
    {
        _loading = true;
        var c = _settings.Current;
        ChkLaunchAtLogin.IsChecked = IsWindowsStartupEnabled();
        ChkFollowMouse.IsChecked = c.FollowMouse;
        ChkHoverSwitch.IsChecked = c.HoverSwitchCategory;
        ChkRestoreClip.IsChecked = c.RestoreClipboardAfterPhrasePaste;
        ChkSounds.IsChecked = c.SoundEffectsEnabled;
        SliderPasteDelay.Value = Math.Clamp(c.PasteDelayMs, 40, 220);
        LblPasteDelay.Text = $"自动粘贴延迟：{c.PasteDelayMs} ms";

        SelectComboByTag(CmbRecordingQuality, c.RecordingQuality.ToString());
        SelectComboByTag(CmbClipLimit, c.ClipboardHistoryLimit.ToString());
        SelectComboByTag(CmbDoubleTap, c.PhraseDoubleTap.ToString());
        _loading = false;
    }

    private static void SelectComboByTag(ComboBox box, string tag)
    {
        foreach (var item in box.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = cbi;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private void RebuildHotkeysUi()
    {
        CoreHotkeysStack.Children.Clear();
        var cur = _settings.Current;

        CoreHotkeysStack.Children.Add(BuildHotkeyRow("区域截图", HotkeyKind.Screenshot, cur.ScreenshotShortcut, false, spec =>
        {
            if (spec is not null) { _settings.Current.ScreenshotShortcut = spec; _settings.Save(notifyHotkeys: true); }
        }));
        CoreHotkeysStack.Children.Add(BuildHotkeyRow("录制屏幕", HotkeyKind.ScreenRecording, cur.RecordingShortcut, false, spec =>
        {
            if (spec is not null) { _settings.Current.RecordingShortcut = spec; _settings.Save(notifyHotkeys: true); }
        }));
        CoreHotkeysStack.Children.Add(BuildHotkeyRow("打开剪贴板", HotkeyKind.Clipboard, cur.ClipboardShortcut, false, spec =>
        {
            if (spec is not null) { _settings.Current.ClipboardShortcut = spec; _settings.Save(notifyHotkeys: true); }
        }));
        CoreHotkeysStack.Children.Add(BuildHotkeyRow("打开快捷短语（组合键）", HotkeyKind.PhraseAlt, cur.PhraseAltShortcut, true, spec =>
        {
            _settings.Current.PhraseAltShortcut = spec;
            _settings.Save(notifyHotkeys: true);
        }));

        PhraseHotkeysStack.Children.Clear();
        var bound = _phrases.Items.Where(p => p.Shortcut is not null).ToList();
        if (bound.Count == 0)
        {
            PhraseHotkeysStack.Children.Add(new TextBlock
            {
                Text = "在「快捷短语 → 编辑任意短语」中点击「直填快捷键」即可绑定专属组合键；在任意输入框按该键直接填入对应句子，无需呼出浮窗。",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("InkSecondary"),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        foreach (var phrase in bound)
        {
            var captured = phrase;
            var status = _hotkeys.PhraseStatuses.TryGetValue(phrase.Id, out var st) ? st : HotkeyStatus.Registered;
            PhraseHotkeysStack.Children.Add(BuildCustomHotkeyRow(phrase.DisplayTitle, status, phrase.Shortcut, allowClear: true, spec =>
            {
                if (spec is not null && (ShortcutSpec.IsReservedSystemShortcut(spec) || _hotkeys.GlobalConflictKind(spec) is not null))
                {
                    System.Media.SystemSounds.Beep.Play();
                    ScreenToastWindow.ShowToast("该热键与系统保留键或核心快捷键冲突");
                    return;
                }
                _phrases.UpdatePhraseShortcut(captured.Id, spec);
                RebuildHotkeysUi();
            }));
        }
    }

    private UIElement BuildHotkeyRow(string title, HotkeyKind kind, ShortcutSpec? current, bool allowClear, Action<ShortcutSpec?> onChanged)
    {
        var status = _hotkeys.Statuses.TryGetValue(kind, out var st) ? st : HotkeyStatus.Registered;
        return BuildCustomHotkeyRow(title, status, current, allowClear, spec =>
        {
            onChanged(spec);
            RebuildHotkeysUi();
        });
    }

    private UIElement BuildCustomHotkeyRow(string title, HotkeyStatus status, ShortcutSpec? current, bool allowClear, Action<ShortcutSpec?> onChanged)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(right, Dock.Right);

        var badgeText = status switch
        {
            HotkeyStatus.Registered => "正常",
            HotkeyStatus.Conflict => "被占用",
            _ => "已关闭"
        };
        var badgeFg = status switch
        {
            HotkeyStatus.Registered => Color.FromRgb(22, 163, 74),
            HotkeyStatus.Conflict => Color.FromRgb(217, 119, 6),
            _ => Color.FromRgb(120, 128, 145)
        };
        right.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(24, badgeFg.R, badgeFg.G, badgeFg.B)),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 0, 8, 0),
            Child = new TextBlock { Text = badgeText, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(badgeFg) }
        });

        var recordBtn = new Button
        {
            Content = current?.DisplayString ?? "未设置",
            MinWidth = 104,
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Style = (Style)FindResource("GlassSecondaryButton"),
            FontWeight = FontWeights.SemiBold
        };
        recordBtn.Click += (_, _) =>
        {
            recordBtn.Content = "按下快捷键…";
            recordBtn.Background = (Brush)FindResource("AccentCapsuleBrush");
            recordBtn.Foreground = Brushes.White;
            _hotkeys.StartShortcutRecording(
                onRecorded: spec =>
                {
                    if (spec is not null)
                    {
                        _sound.Play(SnapSoundEffect.Copy);
                        onChanged(spec);
                    }
                    else
                    {
                        RebuildHotkeysUi();
                    }
                },
                onRejectedHint: hint => recordBtn.Content = hint);
        };
        right.Children.Add(recordBtn);

        if (allowClear && current is not null)
        {
            var clr = new Button
            {
                Content = "✕", Width = 22, Height = 22, Margin = new Thickness(4, 0, 0, 0),
                Style = (Style)FindResource("GlassIconButton"), ToolTip = "清除快捷键"
            };
            clr.Click += (_, _) => onChanged(null);
            right.Children.Add(clr);
        }

        row.Children.Add(right);
        row.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            Foreground = (Brush)FindResource("InkPrimary"),
            VerticalAlignment = VerticalAlignment.Center
        });
        return row;
    }

    private void RebuildPrivacyUi()
    {
        IgnoredProcsPanel.Children.Clear();
        foreach (var proc in _settings.Current.IgnoredClipboardProcesses.ToList())
        {
            var captured = proc;
            var chip = new Border
            {
                Margin = new Thickness(0, 0, 6, 6),
                Padding = new Thickness(8, 3, 6, 3),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromRgb(236, 238, 246))
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock { Text = proc, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
            var del = new Button { Content = "✕", Width = 16, Height = 16, FontSize = 9.5, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand };
            del.Click += (_, _) =>
            {
                _settings.Current.IgnoredClipboardProcesses.RemoveAll(x => string.Equals(x, captured, StringComparison.OrdinalIgnoreCase));
                _settings.Save();
                RebuildPrivacyUi();
            };
            sp.Children.Add(del);
            chip.Child = sp;
            IgnoredProcsPanel.Children.Add(chip);
        }

        var (count, bytes) = _clipboard.ImageCacheStats();
        LblCacheStats.Text = $"剪贴板本地图片缓存：{count} 张（共 {RecordingGeometry.FormatFileSize(bytes)}）";
    }

    // MARK: - Windows Registry Startup Helper

    private const string RunRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "SnapClip";

    public static bool IsWindowsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, writable: false);
            return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch { return false; }
    }

    public static void SetWindowsStartup(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, writable: true);
            if (key is null) return;
            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe))
                    key.SetValue(RunValueName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }

    private void TabGeneral_Click(object sender, RoutedEventArgs e) => SwitchTab(0);
    private void TabShortcuts_Click(object sender, RoutedEventArgs e) => SwitchTab(1);
    private void TabPrivacy_Click(object sender, RoutedEventArgs e) => SwitchTab(2);

    private void GeneralCheckbox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool launch = ChkLaunchAtLogin.IsChecked == true;
        SetWindowsStartup(launch);
        _settings.Current.LaunchAtLogin = launch;
        _settings.Current.FollowMouse = ChkFollowMouse.IsChecked == true;
        _settings.Current.HoverSwitchCategory = ChkHoverSwitch.IsChecked == true;
        _settings.Current.RestoreClipboardAfterPhrasePaste = ChkRestoreClip.IsChecked == true;
        _settings.Current.SoundEffectsEnabled = ChkSounds.IsChecked == true;
        _settings.Save();
    }

    private void RecordingQuality_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (CmbRecordingQuality.SelectedItem is ComboBoxItem cbi &&
            Enum.TryParse<RecordingQuality>(cbi.Tag?.ToString(), out var q))
        {
            _settings.Current.RecordingQuality = q;
            _settings.Save();
        }
    }

    private void ClipLimit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (CmbClipLimit.SelectedItem is ComboBoxItem cbi && int.TryParse(cbi.Tag?.ToString(), out var lim))
        {
            _settings.Current.ClipboardHistoryLimit = lim;
            _settings.Save();
        }
    }

    private void PasteDelay_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        int ms = (int)Math.Round(SliderPasteDelay.Value);
        LblPasteDelay.Text = $"自动粘贴延迟：{ms} ms";
        _settings.Current.PasteDelayMs = ms;
        _settings.Save();
    }

    private void DoubleTap_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (CmbDoubleTap.SelectedItem is ComboBoxItem cbi &&
            Enum.TryParse<DoubleTapModifier>(cbi.Tag?.ToString(), out var dt))
        {
            _settings.Current.PhraseDoubleTap = dt;
            _settings.Save(notifyHotkeys: true);
            RebuildHotkeysUi();
        }
    }

    private void ReloadHotkeys_Click(object sender, RoutedEventArgs e)
    {
        _hotkeys.ReloadAll();
        RebuildHotkeysUi();
        ScreenToastWindow.ShowToast("已重新注册全部快捷键");
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        _settings.ResetDefaultShortcuts();
        LoadAllValues();
        RebuildHotkeysUi();
        ScreenToastWindow.ShowToast("已恢复默认快捷键");
    }

    private void ExportPhrases_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "JSON 备份文件 (*.json)|*.json",
            FileName = $"轻匣短语备份_{DateTime.Now:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog(this) == true)
        {
            File.WriteAllText(dlg.FileName, _phrases.ExportBackupJson());
            _sound.Play(SnapSoundEffect.SaveOrOcr);
            ScreenToastWindow.ShowToast("短语备份已导出");
        }
    }

    private void ImportPhrases_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "JSON 备份文件 (*.json)|*.json"
        };
        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                var json = File.ReadAllText(dlg.FileName);
                var (g, p) = _phrases.ImportBackupJson(json);
                _sound.Play(SnapSoundEffect.SaveOrOcr);
                ScreenToastWindow.ShowToast($"导入成功：新增 {g} 个分组、{p} 条短语");
            }
            catch (Exception ex)
            {
                ScreenToastWindow.ShowToast($"导入失败：{ex.Message}", 2.4);
            }
        }
    }

    private void AddIgnoredProc_Click(object sender, RoutedEventArgs e)
    {
        var name = (TxtAddIgnoredProc.Text ?? string.Empty).Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(name)) return;
        if (!_settings.Current.IgnoredClipboardProcesses.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase)))
        {
            _settings.Current.IgnoredClipboardProcesses.Add(name);
            _settings.Save();
        }
        TxtAddIgnoredProc.Text = string.Empty;
        RebuildPrivacyUi();
    }

    private void CleanCache_Click(object sender, RoutedEventArgs e)
    {
        _clipboard.CleanOrphanImages();
        RebuildPrivacyUi();
        ScreenToastWindow.ShowToast("已清理冗余缓存");
    }
}
