using System.Runtime.InteropServices;
using SnapVault.Native;

namespace SnapVault.Core;

internal enum ConflictKind
{
    None,
    InvalidKey,
    InternalDuplicate,
    SystemOccupied
}

internal readonly record struct HotkeyConflictInfo(
    HotkeyAction Action,
    HotkeyBinding Binding,
    ConflictKind Kind,
    string Description);

internal readonly record struct HotkeyRecordResult(
    HotkeyAction Action,
    bool Cancelled,
    bool Success,
    HotkeyBinding? NewBinding,
    string Message);

internal sealed class HotkeyManager : IDisposable
{
    private const int ProbeHotkeyId = 0x7F00;
    private const nuint RecordTimeoutTimerId = 0x7F01;
    private const uint RecordTimeoutMs = 15000;

    private readonly nint _hwnd;
    private readonly AppSettings _settings;

    // Strong reference so GC never collects the low-level keyboard hook delegate.
    private readonly Win32.LowLevelKeyboardProc _keyboardHookProc;
    private readonly nint _keyboardHookPtr;

    private readonly Dictionary<HotkeyAction, HotkeyBinding> _registeredBindings = new();
    private readonly Dictionary<HotkeyAction, HotkeyConflictInfo> _lastConflicts = new();

    private nint _hookHandle;
    private bool _isRecording;
    private HotkeyAction _recordingAction;
    private uint _completionMsgId;
    private bool _pendingCancelled;
    private HotkeyBinding? _pendingBinding;
    private bool _disposed;

    internal event Action<HotkeyAction>? HotkeyPressed;
    internal event Action<HotkeyRecordResult>? RecordingCompleted;
    internal event Action? StateChanged;

    internal bool IsRecording => _isRecording;
    internal HotkeyAction? RecordingAction => _isRecording ? _recordingAction : null;
    internal int ConflictCount => _lastConflicts.Count;

    internal bool TryGetConflict(HotkeyAction action, out HotkeyConflictInfo info) =>
        _lastConflicts.TryGetValue(action, out info);

    internal HotkeyManager(nint hwnd, AppSettings settings)
    {
        _hwnd = hwnd;
        _settings = settings;
        _keyboardHookProc = KeyboardHookCallback;
        _keyboardHookPtr = Marshal.GetFunctionPointerForDelegate(_keyboardHookProc);
    }

    internal static string GetActionDisplayName(HotkeyAction action) => action switch
    {
        HotkeyAction.Capture => "开始截图",
        HotkeyAction.QuickOcr => "无图秒提字",
        HotkeyAction.PinAnything => "万物皆可钉",
        HotkeyAction.TempVault => "临时存放库",
        HotkeyAction.ToggleIncognito => "无痕模式",
        HotkeyAction.RepeatLastCapture => "连拍上次区域",
        HotkeyAction.OpenPanel => "软件控制面板",
        _ => action.ToString()
    };

    internal static HotkeyMap GetPresetBindings(HotkeyPreset preset) => preset switch
    {
        HotkeyPreset.AltDefault => new HotkeyMap
        {
            Capture = new HotkeyBinding(Win32.MOD_ALT, 0x41),                      // Alt+A
            QuickOcr = new HotkeyBinding(Win32.MOD_ALT, 0x54),                     // Alt+T
            PinAnything = new HotkeyBinding(Win32.MOD_ALT, 0x50),                  // Alt+P
            TempVault = new HotkeyBinding(Win32.MOD_ALT, 0x20),                    // Alt+Space
            ToggleIncognito = new HotkeyBinding(Win32.MOD_ALT | Win32.MOD_SHIFT, 0x49), // Alt+Shift+I
            RepeatLastCapture = new HotkeyBinding(Win32.MOD_ALT | Win32.MOD_SHIFT, 0x41), // Alt+Shift+A
            OpenPanel = new HotkeyBinding(Win32.MOD_ALT | Win32.MOD_SHIFT, 0x53) // Alt+Shift+S
        },
        HotkeyPreset.FunctionKeys => new HotkeyMap
        {
            Capture = new HotkeyBinding(Win32.MOD_NONE, 0x70),                     // F1
            QuickOcr = new HotkeyBinding(Win32.MOD_NONE, 0x71),                    // F2
            PinAnything = new HotkeyBinding(Win32.MOD_NONE, 0x72),                 // F3
            TempVault = new HotkeyBinding(Win32.MOD_NONE, 0x73),                   // F4
            ToggleIncognito = new HotkeyBinding(Win32.MOD_NONE, 0x75),             // F6
            RepeatLastCapture = new HotkeyBinding(Win32.MOD_SHIFT, 0x70),          // Shift+F1
            OpenPanel = new HotkeyBinding(Win32.MOD_NONE, Win32.VK_F7)             // F7
        },
        HotkeyPreset.CtrlShift => new HotkeyMap
        {
            Capture = new HotkeyBinding(Win32.MOD_CONTROL | Win32.MOD_SHIFT, 0x41),     // Ctrl+Shift+A
            QuickOcr = new HotkeyBinding(Win32.MOD_CONTROL | Win32.MOD_SHIFT, 0x54),    // Ctrl+Shift+T
            PinAnything = new HotkeyBinding(Win32.MOD_CONTROL | Win32.MOD_SHIFT, 0x50), // Ctrl+Shift+P
            TempVault = new HotkeyBinding(Win32.MOD_CONTROL | Win32.MOD_SHIFT, 0x56),   // Ctrl+Shift+V
            ToggleIncognito = new HotkeyBinding(Win32.MOD_CONTROL | Win32.MOD_SHIFT, 0x49), // Ctrl+Shift+I
            RepeatLastCapture = new HotkeyBinding(Win32.MOD_CONTROL | Win32.MOD_ALT, 0x41), // Ctrl+Alt+A
            OpenPanel = new HotkeyBinding(Win32.MOD_CONTROL | Win32.MOD_SHIFT, 0x4F) // Ctrl+Shift+O
        },
        _ => GetPresetBindings(HotkeyPreset.AltDefault)
    };

    internal IReadOnlyList<HotkeyConflictInfo> RegisterAll()
    {
        UnregisterAll();
        _lastConflicts.Clear();

        var conflicts = new List<HotkeyConflictInfo>();
        ReadOnlySpan<HotkeyAction> actions =
        [
            HotkeyAction.Capture,
            HotkeyAction.QuickOcr,
            HotkeyAction.PinAnything,
            HotkeyAction.TempVault,
            HotkeyAction.ToggleIncognito,
            HotkeyAction.RepeatLastCapture,
            HotkeyAction.OpenPanel
        ];

        foreach (HotkeyAction action in actions)
        {
            HotkeyBinding binding = _settings.Hotkeys.Get(action);

            // Check internal duplicate first
            bool duplicate = false;
            foreach (var kvp in _registeredBindings)
            {
                if (kvp.Value.Equals(binding))
                {
                    duplicate = true;
                    var info = new HotkeyConflictInfo(
                        action,
                        binding,
                        ConflictKind.InternalDuplicate,
                        $"{GetActionDisplayName(action)} ({binding.FormatDisplay()}) 与 {GetActionDisplayName(kvp.Key)} 重复");
                    _lastConflicts[action] = info;
                    conflicts.Add(info);
                    break;
                }
            }

            if (duplicate)
            {
                continue;
            }

            bool ok = Win32.RegisterHotKey(_hwnd, (int)action, binding.Modifiers | Win32.MOD_NOREPEAT, binding.VirtualKey);
            if (ok)
            {
                _registeredBindings[action] = binding.Clone();
                DiagnosticsLog.Info("Hotkey", $"RegisterHotKey OK: action={action}, key={binding.FormatDisplay()}, hwnd=0x{_hwnd:X}, thread={Environment.CurrentManagedThreadId}");
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                DiagnosticsLog.Info("Hotkey", $"RegisterHotKey FAILED: action={action}, key={binding.FormatDisplay()}, err={err}, hwnd=0x{_hwnd:X}, thread={Environment.CurrentManagedThreadId}");
                string reason = err == Win32.ERROR_HOTKEY_ALREADY_REGISTERED
                    ? BuildOccupiedConflictDescription(action, binding)
                    : $"{GetActionDisplayName(action)} ({binding.FormatDisplay()}) 注册失败 (错误 {err})";
                var info = new HotkeyConflictInfo(action, binding, ConflictKind.SystemOccupied, reason);
                _lastConflicts[action] = info;
                conflicts.Add(info);
            }
        }

        StateChanged?.Invoke();
        return conflicts;
    }

    internal void UnregisterAll()
    {
        for (int id = (int)HotkeyAction.Capture; id <= (int)HotkeyAction.OpenPanel; id++)
        {
            Win32.UnregisterHotKey(_hwnd, id);
        }
        _registeredBindings.Clear();
    }

    internal IReadOnlyList<HotkeyConflictInfo> ApplyPreset(HotkeyPreset preset)
    {
        _settings.Hotkeys = GetPresetBindings(preset);
        _settings.ActivePreset = preset.ToString();
        AppSettings.Save(_settings);
        return RegisterAll();
    }

    internal HotkeyConflictInfo CheckConflict(HotkeyBinding candidate, HotkeyAction? targetAction = null)
    {
        HotkeyAction actionForInfo = targetAction ?? HotkeyAction.Capture;

        if (!IsValidBinding(candidate))
        {
            return new HotkeyConflictInfo(
                actionForInfo,
                candidate,
                ConflictKind.InvalidKey,
                $"无效快捷键 ({candidate.FormatDisplay()})：普通按键必须搭配 Ctrl / Alt / Shift / Win，或使用 F1–F12 / PrtSc");
        }

        ReadOnlySpan<HotkeyAction> actions =
        [
            HotkeyAction.Capture,
            HotkeyAction.QuickOcr,
            HotkeyAction.PinAnything,
            HotkeyAction.TempVault,
            HotkeyAction.ToggleIncognito,
            HotkeyAction.RepeatLastCapture,
            HotkeyAction.OpenPanel
        ];

        foreach (HotkeyAction other in actions)
        {
            if (targetAction.HasValue && other == targetAction.Value)
            {
                continue;
            }

            if (_settings.Hotkeys.Get(other).Equals(candidate))
            {
                return new HotkeyConflictInfo(
                    actionForInfo,
                    candidate,
                    ConflictKind.InternalDuplicate,
                    $"与「{GetActionDisplayName(other)}」({candidate.FormatDisplay()}) 冲突");
            }
        }

        if (targetAction.HasValue &&
            _registeredBindings.TryGetValue(targetAction.Value, out HotkeyBinding? currentRegistered) &&
            currentRegistered.Equals(candidate))
        {
            return new HotkeyConflictInfo(actionForInfo, candidate, ConflictKind.None, "可用");
        }

        bool probeOk = Win32.RegisterHotKey(_hwnd, ProbeHotkeyId, candidate.Modifiers | Win32.MOD_NOREPEAT, candidate.VirtualKey);
        if (probeOk)
        {
            Win32.UnregisterHotKey(_hwnd, ProbeHotkeyId);
            return new HotkeyConflictInfo(actionForInfo, candidate, ConflictKind.None, "可用");
        }

        int err = Marshal.GetLastWin32Error();
        string msg = err == Win32.ERROR_HOTKEY_ALREADY_REGISTERED
            ? BuildOccupiedConflictDescription(targetAction, candidate)
            : $"{candidate.FormatDisplay()} 不可用 (错误 {err})";

        return new HotkeyConflictInfo(actionForInfo, candidate, ConflictKind.SystemOccupied, msg);
    }

    internal IReadOnlyList<HotkeyConflictInfo> CheckAllConflicts()
    {
        return RegisterAll();
    }

    internal void HandleHotkeyMessage(int hotkeyId)
    {
        if (_isRecording)
        {
            return;
        }

        switch (hotkeyId)
        {
            case (int)HotkeyAction.Capture:
                HotkeyPressed?.Invoke(HotkeyAction.Capture);
                break;
            case (int)HotkeyAction.QuickOcr:
                HotkeyPressed?.Invoke(HotkeyAction.QuickOcr);
                break;
            case (int)HotkeyAction.PinAnything:
                HotkeyPressed?.Invoke(HotkeyAction.PinAnything);
                break;
            case (int)HotkeyAction.TempVault:
                HotkeyPressed?.Invoke(HotkeyAction.TempVault);
                break;
            case (int)HotkeyAction.ToggleIncognito:
                HotkeyPressed?.Invoke(HotkeyAction.ToggleIncognito);
                break;
            case (int)HotkeyAction.RepeatLastCapture:
                HotkeyPressed?.Invoke(HotkeyAction.RepeatLastCapture);
                break;
            case (int)HotkeyAction.OpenPanel:
                HotkeyPressed?.Invoke(HotkeyAction.OpenPanel);
                break;
        }
    }

    internal bool StartRecording(HotkeyAction targetAction, uint completionMsgId)
    {
        if (_isRecording)
        {
            CancelRecording();
        }

        UnregisterAll();

        _recordingAction = targetAction;
        _completionMsgId = completionMsgId;
        _pendingCancelled = false;
        _pendingBinding = null;

        nint hMod = Win32.GetModuleHandleW(null);
        _hookHandle = Win32.SetWindowsHookExW(Win32.WH_KEYBOARD_LL, _keyboardHookPtr, hMod, 0);
        if (_hookHandle == 0)
        {
            RegisterAll();
            return false;
        }

        _isRecording = true;
        Win32.SetTimer(_hwnd, RecordTimeoutTimerId, RecordTimeoutMs, 0);
        StateChanged?.Invoke();
        return true;
    }

    internal void CancelRecording()
    {
        if (!_isRecording)
        {
            return;
        }

        CleanupHookAndTimer();
        _isRecording = false;
        RegisterAll();
    }

    internal void HandleTimer(nuint timerId)
    {
        if (timerId != RecordTimeoutTimerId || !_isRecording)
        {
            return;
        }

        HotkeyAction action = _recordingAction;
        CancelRecording();
        RecordingCompleted?.Invoke(new HotkeyRecordResult(
            action,
            Cancelled: true,
            Success: false,
            NewBinding: null,
            Message: $"录制「{GetActionDisplayName(action)}」快捷键已超时取消。"));
    }

    internal void ProcessRecordCompletion()
    {
        if (!_isRecording)
        {
            return;
        }

        HotkeyAction action = _recordingAction;
        bool cancelled = _pendingCancelled;
        HotkeyBinding? captured = _pendingBinding;

        CleanupHookAndTimer();
        _isRecording = false;

        if (cancelled || captured is null)
        {
            RegisterAll();
            RecordingCompleted?.Invoke(new HotkeyRecordResult(
                action,
                Cancelled: true,
                Success: false,
                NewBinding: null,
                Message: $"已取消修改「{GetActionDisplayName(action)}」快捷键。"));
            return;
        }

        HotkeyConflictInfo conflict = CheckConflict(captured, action);
        if (conflict.Kind != ConflictKind.None)
        {
            RegisterAll();
            RecordingCompleted?.Invoke(new HotkeyRecordResult(
                action,
                Cancelled: false,
                Success: false,
                NewBinding: captured,
                Message: conflict.Description));
            return;
        }

        _settings.Hotkeys.Set(action, captured);
        _settings.ActivePreset = nameof(HotkeyPreset.Custom);
        AppSettings.Save(_settings);

        IReadOnlyList<HotkeyConflictInfo> regConflicts = RegisterAll();
        foreach (HotkeyConflictInfo item in regConflicts)
        {
            if (item.Action == action)
            {
                RecordingCompleted?.Invoke(new HotkeyRecordResult(
                    action,
                    Cancelled: false,
                    Success: false,
                    NewBinding: captured,
                    Message: item.Description));
                return;
            }
        }

        RecordingCompleted?.Invoke(new HotkeyRecordResult(
            action,
            Cancelled: false,
            Success: true,
            NewBinding: captured,
            Message: $"「{GetActionDisplayName(action)}」快捷键已更新为 {captured.FormatDisplay()}"));
    }

    private unsafe nint KeyboardHookCallback(int nCode, nuint wParam, nint lParam)
    {
        try
        {
            if (nCode >= 0 && (wParam == Win32.WM_KEYDOWN || wParam == Win32.WM_SYSKEYDOWN))
            {
                var kb = (Win32.KBDLLHOOKSTRUCT*)lParam;
                uint vk = kb->vkCode;

                if (IsModifierKey(vk))
                {
                    return Win32.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
                }

                if (vk == Win32.VK_ESCAPE)
                {
                    _pendingCancelled = true;
                    _pendingBinding = null;
                    UnhookOnly();
                    Win32.PostMessageW(_hwnd, _completionMsgId, 0, 0);
                    return 1;
                }

                uint modifiers = Win32.MOD_NONE;
                if ((Win32.GetAsyncKeyState((int)Win32.VK_CONTROL) & 0x8000) != 0) modifiers |= Win32.MOD_CONTROL;
                if ((Win32.GetAsyncKeyState((int)Win32.VK_MENU) & 0x8000) != 0) modifiers |= Win32.MOD_ALT;
                if ((Win32.GetAsyncKeyState((int)Win32.VK_SHIFT) & 0x8000) != 0) modifiers |= Win32.MOD_SHIFT;
                if ((Win32.GetAsyncKeyState((int)Win32.VK_LWIN) & 0x8000) != 0 ||
                    (Win32.GetAsyncKeyState((int)Win32.VK_RWIN) & 0x8000) != 0)
                {
                    modifiers |= Win32.MOD_WIN;
                }

                _pendingCancelled = false;
                _pendingBinding = new HotkeyBinding(modifiers, vk);
                UnhookOnly();
                Win32.PostMessageW(_hwnd, _completionMsgId, 0, 0);
                return 1;
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("Hotkey", "KeyboardHookCallback", ex);
        }

        return Win32.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private void UnhookOnly()
    {
        if (_hookHandle != 0)
        {
            Win32.UnhookWindowsHookEx(_hookHandle);
            _hookHandle = 0;
        }
    }

    private void CleanupHookAndTimer()
    {
        Win32.KillTimer(_hwnd, RecordTimeoutTimerId);
        UnhookOnly();
    }

    private static string BuildOccupiedConflictDescription(HotkeyAction? action, HotkeyBinding binding)
    {
        string display = binding.FormatDisplay();
        string hint = string.Empty;
        if (binding.Modifiers == Win32.MOD_ALT && binding.VirtualKey == Win32.VK_A)
        {
            hint = "（常见于微信/QQ 截图占用）";
        }
        else if (binding.Modifiers == Win32.MOD_ALT && binding.VirtualKey == Win32.VK_SPACE)
        {
            hint = "（常见于系统窗口菜单或启动器占用）";
        }
        else if (binding.Modifiers == Win32.MOD_ALT && (binding.VirtualKey == Win32.VK_T || binding.VirtualKey == Win32.VK_P))
        {
            hint = "（可能被其他桌面工具占用）";
        }

        string prefix = action.HasValue
            ? $"{GetActionDisplayName(action.Value)} ({display})"
            : display;
        return $"{prefix} 已被其他应用占用{hint}，建议在托盘「自定义快捷键」中切换预设（如 F1–F4）或重新录制";
    }

    private static bool IsModifierKey(uint vk) => vk is
        Win32.VK_SHIFT or Win32.VK_LSHIFT or Win32.VK_RSHIFT or
        Win32.VK_CONTROL or Win32.VK_LCONTROL or Win32.VK_RCONTROL or
        Win32.VK_MENU or Win32.VK_LMENU or Win32.VK_RMENU or
        Win32.VK_LWIN or Win32.VK_RWIN;

    private static bool IsValidBinding(HotkeyBinding binding)
    {
        if (binding.VirtualKey == 0 || IsModifierKey(binding.VirtualKey))
        {
            return false;
        }

        if (binding.Modifiers != Win32.MOD_NONE)
        {
            return true;
        }

        // Allow F1-F12 and PrintScreen without modifiers
        return (binding.VirtualKey >= Win32.VK_F1 && binding.VirtualKey <= Win32.VK_F12)
               || binding.VirtualKey == Win32.VK_SNAPSHOT;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CleanupHookAndTimer();
        _isRecording = false;
        UnregisterAll();
    }
}
