using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using SnapClip.App.Native;
using SnapClip.Core.Logic;
using SnapClip.Core.Models;
using SnapClip.Core.Settings;
using SnapClip.Core.Storage;

namespace SnapClip.App.Services;

/// <summary>
/// Windows 全局快捷键与低级键盘钩子总控：
/// 1. RegisterHotKey 注册核心快捷键 + 每条快捷短语专属直填热键（ID >= 1000）
/// 2. WH_KEYBOARD_LL 负责双击 Alt / Ctrl / Shift 呼出短语，以及录制快捷键时在系统最前端拦截并吞键（彻底防丢键）
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private readonly AppSettingsStore _settings;
    private readonly PhraseRepository _phrases;
    private readonly DoubleTapDetector _doubleTap = new();

    private HwndSource? _messageWindow;
    private nint _keyboardHook;
    private Win32Interop.LowLevelKeyboardProc? _hookProc;

    private readonly Dictionary<int, string> _phraseIdByHotKeyId = new();
    private readonly List<int> _registeredIds = new();

    public Dictionary<HotkeyKind, HotkeyStatus> Statuses { get; } = new();
    public Dictionary<string, HotkeyStatus> PhraseStatuses { get; } = new();
    public bool IsSuspended { get; private set; }

    // 快捷键录制模式（由低级键盘钩子在系统最前端直接捕获并吞掉按键）
    private bool _isRecordingShortcut;
    private Action<ShortcutSpec?>? _onShortcutRecorded;
    private Action<KeyModifiers>? _onLiveModifiersChanged;
    private Action<string>? _onRecordRejectedHint;

    public event Action<HotkeyKind>? CoreHotkeyTriggered;
    public event Action<string>? PhraseHotkeyTriggered;
    public event Action? StatusesChanged;

    public bool HasAnyConflict =>
        Statuses.Values.Any(s => s == HotkeyStatus.Conflict) ||
        PhraseStatuses.Values.Any(s => s == HotkeyStatus.Conflict);

    public HotkeyService(AppSettingsStore settings, PhraseRepository phrases)
    {
        _settings = settings;
        _phrases = phrases;
    }

    public void Start()
    {
        var p = new HwndSourceParameters("SnapClipHotkeySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _messageWindow = new HwndSource(p);
        _messageWindow.AddHook(WndProc);

        _hookProc = KeyboardHookCallback;
        using var curProc = Process.GetCurrentProcess();
        using var curMod = curProc.MainModule;
        _keyboardHook = Win32Interop.SetWindowsHookEx(
            Win32Interop.WH_KEYBOARD_LL,
            _hookProc,
            Win32Interop.GetModuleHandle(curMod?.ModuleName),
            0);

        _settings.HotkeysChanged += ReloadAll;
        _phrases.ShortcutsChanged += ReloadAll;
        ReloadAll();
    }

    public void StartShortcutRecording(
        Action<ShortcutSpec?> onRecorded,
        Action<KeyModifiers>? onLiveModifiers = null,
        Action<string>? onRejectedHint = null)
    {
        StopShortcutRecording();
        IsSuspended = true;
        UnregisterAllHotKeys();
        _isRecordingShortcut = true;
        _onShortcutRecorded = onRecorded;
        _onLiveModifiersChanged = onLiveModifiers;
        _onRecordRejectedHint = onRejectedHint;
    }

    public void StopShortcutRecording()
    {
        if (!_isRecordingShortcut && !IsSuspended) return;
        _isRecordingShortcut = false;
        _onShortcutRecorded = null;
        _onLiveModifiersChanged = null;
        _onRecordRejectedHint = null;
        IsSuspended = false;
        ReloadAll();
    }

    public HotkeyKind? GlobalConflictKind(ShortcutSpec spec) =>
        ShortcutSpec.ConflictsWithGlobalShortcut(
            spec,
            _settings.Current.ScreenshotShortcut,
            _settings.Current.RecordingShortcut,
            _settings.Current.ClipboardShortcut,
            _settings.Current.PhraseAltShortcut);

    public void ReloadAll()
    {
        if (IsSuspended || _messageWindow is null) return;
        UnregisterAllHotKeys();
        Statuses.Clear();
        PhraseStatuses.Clear();
        _phraseIdByHotKeyId.Clear();

        var cur = _settings.Current;
        Statuses[HotkeyKind.Screenshot] = RegisterOne(1, cur.ScreenshotShortcut);
        Statuses[HotkeyKind.Clipboard] = RegisterOne(2, cur.ClipboardShortcut);
        Statuses[HotkeyKind.PhraseAlt] = cur.PhraseAltShortcut is not null
            ? RegisterOne(3, cur.PhraseAltShortcut)
            : HotkeyStatus.Disabled;
        Statuses[HotkeyKind.ScreenRecording] = RegisterOne(4, cur.RecordingShortcut);
        Statuses[HotkeyKind.PhraseDoubleTap] = cur.PhraseDoubleTap == DoubleTapModifier.Disabled
            ? HotkeyStatus.Disabled
            : HotkeyStatus.Registered;

        int nextId = 1000;
        foreach (var phrase in _phrases.Items)
        {
            if (phrase.Shortcut is null) continue;
            if (ShortcutSpec.IsReservedSystemShortcut(phrase.Shortcut) || GlobalConflictKind(phrase.Shortcut) is not null)
            {
                PhraseStatuses[phrase.Id] = HotkeyStatus.Conflict;
                continue;
            }
            var status = RegisterOne(nextId, phrase.Shortcut);
            PhraseStatuses[phrase.Id] = status;
            if (status == HotkeyStatus.Registered)
            {
                _phraseIdByHotKeyId[nextId] = phrase.Id;
            }
            nextId++;
        }

        _doubleTap.Reset();
        StatusesChanged?.Invoke();
    }

    private HotkeyStatus RegisterOne(int id, ShortcutSpec spec)
    {
        if (_messageWindow is null) return HotkeyStatus.Conflict;
        uint mods = (uint)spec.Modifiers | Win32Interop.MOD_NOREPEAT;
        bool ok = Win32Interop.RegisterHotKey(_messageWindow.Handle, id, mods, spec.VirtualKey);
        if (ok)
        {
            _registeredIds.Add(id);
            return HotkeyStatus.Registered;
        }
        return HotkeyStatus.Conflict;
    }

    private void UnregisterAllHotKeys()
    {
        if (_messageWindow is null) return;
        foreach (var id in _registeredIds)
        {
            _ = Win32Interop.UnregisterHotKey(_messageWindow.Handle, id);
        }
        _registeredIds.Clear();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Win32Interop.WM_HOTKEY && !IsSuspended)
        {
            handled = true;
            _doubleTap.Reset();
            int id = wParam.ToInt32();
            if (id >= 1000 && _phraseIdByHotKeyId.TryGetValue(id, out var phraseId))
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => PhraseHotkeyTriggered?.Invoke(phraseId));
                return nint.Zero;
            }
            HotkeyKind? kind = id switch
            {
                1 => HotkeyKind.Screenshot,
                2 => HotkeyKind.Clipboard,
                3 => HotkeyKind.PhraseAlt,
                4 => HotkeyKind.ScreenRecording,
                _ => null
            };
            if (kind is not null)
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => CoreHotkeyTriggered?.Invoke(kind.Value));
            }
        }
        return nint.Zero;
    }

    private nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            bool isDown = msg is Win32Interop.WM_KEYDOWN or Win32Interop.WM_SYSKEYDOWN;
            bool isUp = msg is Win32Interop.WM_KEYUP or Win32Interop.WM_SYSKEYUP;
            var kb = Marshal.PtrToStructure<Win32Interop.KBDLLHOOKSTRUCT>(lParam);

            if (_isRecordingShortcut)
            {
                return HandleShortcutRecordingHook(kb.vkCode, isDown, isUp);
            }

            if (!IsSuspended && (isDown || isUp))
            {
                HandleDoubleTapHook(kb.vkCode, isDown);
            }
        }
        return Win32Interop.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private nint HandleShortcutRecordingHook(uint vk, bool isDown, bool isUp)
    {
        var mods = Win32Interop.GetCurrentPhysicalModifiers();
        if (ShortcutSpec.IsModifierKey(vk))
        {
            // 根据正在按下/松开的修饰键即时更新预览，绝不吞掉修饰键事件防系统粘键
            if (isDown) mods |= ModifierFlagForVk(vk);
            else if (isUp) mods &= ~ModifierFlagForVk(vk);
            var snapshot = mods;
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => _onLiveModifiersChanged?.Invoke(snapshot));
            return Win32Interop.CallNextHookEx(_keyboardHook, 0, nint.Zero, nint.Zero);
        }

        if (!isDown)
        {
            return Win32Interop.CallNextHookEx(_keyboardHook, 0, nint.Zero, nint.Zero);
        }

        // Esc 取消录制
        if (vk == 0x1B && mods == KeyModifiers.None)
        {
            var cb = _onShortcutRecorded;
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                StopShortcutRecording();
                cb?.Invoke(null);
            });
            return (nint)1;
        }

        bool hasPrimary = mods.HasFlag(KeyModifiers.Alt) || mods.HasFlag(KeyModifiers.Control) || mods.HasFlag(KeyModifiers.Win);
        if (!hasPrimary && !ShortcutSpec.IsFunctionKey(vk))
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                System.Media.SystemSounds.Beep.Play();
                _onRecordRejectedHint?.Invoke("请搭配 Alt / Ctrl / Win");
            });
            return (nint)1;
        }

        var spec = new ShortcutSpec(vk, mods);
        var callback = _onShortcutRecorded;
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            StopShortcutRecording();
            callback?.Invoke(spec);
        });
        return (nint)1;
    }

    private void HandleDoubleTapHook(uint vk, bool isDown)
    {
        var target = _settings.Current.PhraseDoubleTap switch
        {
            DoubleTapModifier.Alt => KeyModifiers.Alt,
            DoubleTapModifier.Control => KeyModifiers.Control,
            DoubleTapModifier.Shift => KeyModifiers.Shift,
            _ => KeyModifiers.None
        };
        if (target == KeyModifiers.None) return;

        bool isMod = ShortcutSpec.IsModifierKey(vk);
        var mods = Win32Interop.GetCurrentPhysicalModifiers();
        if (isMod)
        {
            if (isDown) mods |= ModifierFlagForVk(vk);
            else mods &= ~ModifierFlagForVk(vk);
        }

        double nowSec = Environment.TickCount64 / 1000.0;
        bool triggered = _doubleTap.Feed(
            isInterruptingInput: !isMod && isDown,
            activeModifiers: mods,
            targetFlag: target,
            timestampSec: nowSec);

        if (triggered)
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => CoreHotkeyTriggered?.Invoke(HotkeyKind.PhraseDoubleTap));
        }
    }

    private static KeyModifiers ModifierFlagForVk(uint vk) => vk switch
    {
        0x10 or 0xA0 or 0xA1 => KeyModifiers.Shift,
        0x11 or 0xA2 or 0xA3 => KeyModifiers.Control,
        0x12 or 0xA4 or 0xA5 => KeyModifiers.Alt,
        0x5B or 0x5C => KeyModifiers.Win,
        _ => KeyModifiers.None
    };

    public void Dispose()
    {
        _settings.HotkeysChanged -= ReloadAll;
        _phrases.ShortcutsChanged -= ReloadAll;
        UnregisterAllHotKeys();
        if (_keyboardHook != nint.Zero)
        {
            _ = Win32Interop.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = nint.Zero;
        }
        _messageWindow?.Dispose();
        _messageWindow = null;
    }
}
