using System.Runtime.InteropServices;
using SnapVault.Native;

namespace SnapVault.Core;

internal sealed unsafe class TrayManager : IDisposable
{
    private const uint TrayIconId = 1;
    private const string PopupHostClassName = "SnapVault_TrayMenuHost";

    private const uint CmdOpenPanel = 1000;
    private const uint CmdCapture = 1001;
    private const uint CmdQuickOcr = 1002;
    private const uint CmdPinAnything = 1003;
    private const uint CmdTempVault = 1004;
    private const uint CmdRepeatLastCapture = 1005;

    private const uint CmdPresetAlt = 2001;
    private const uint CmdPresetFn = 2002;
    private const uint CmdPresetCtrlShift = 2003;

    private const uint CmdRecordCapture = 2101;
    private const uint CmdRecordQuickOcr = 2102;
    private const uint CmdRecordPinAnything = 2103;
    private const uint CmdRecordTempVault = 2104;
    private const uint CmdRecordIncognito = 2105;
    private const uint CmdRecordRepeatLastCapture = 2106;
    private const uint CmdRecordOpenPanel = 2107;
    private const uint CmdCheckConflicts = 2201;

    private const uint CmdStealthMode = 3001;
    private const uint CmdAutoStart = 3002;
    private const uint CmdClearUnstarredOnStartup = 3003;
    private const uint CmdEdgeTrigger = 3004;
    private const uint CmdExit = 4001;

    // Strong static reference so GC never collects the transient menu host WndProc.
    private static readonly Win32.WndProcDelegate s_popupHostWndProc = Win32.DefWindowProcW;
    private static readonly nint s_popupHostWndProcPtr = Marshal.GetFunctionPointerForDelegate(s_popupHostWndProc);
    private static bool s_popupClassRegistered;

    private readonly nint _hwnd;
    private readonly uint _callbackMsg;
    private readonly AppSettings _settings;
    private nint _normalIcon;
    private nint _stealthIcon;

    private bool _stealthMode;
    private bool _added;
    private bool _disposed;
    private long _lastDoubleClickTick;

    internal event Action<HotkeyAction>? ActionRequested;
    internal event Action<HotkeyPreset>? PresetSelected;
    internal event Action<HotkeyAction>? RecordHotkeyRequested;
    internal event Action? CheckConflictsRequested;
    internal event Action<bool>? StealthModeToggled;
    internal event Action<bool>? AutoStartToggled;
    internal event Action<bool>? ClearUnstarredOnStartupToggled;
    internal event Action<bool>? EdgeTriggerToggled;
    internal event Action? ExitRequested;

    internal TrayManager(nint hwnd, uint callbackMsg, AppSettings settings)
    {
        _hwnd = hwnd;
        _callbackMsg = callbackMsg;
        _settings = settings;
        _stealthMode = settings.StealthMode;

        _normalIcon = CreateTrayIcon(stealthDot: false);
        _stealthIcon = CreateTrayIcon(stealthDot: true);

        AddTrayIcon();
    }

    internal void SetStealthMode(bool enabled)
    {
        _stealthMode = enabled;
        if (!_added || _disposed) return;

        var nid = CreateBaseNid();
        nid.uFlags = Win32.NIF_ICON | Win32.NIF_TIP;
        nid.hIcon = _stealthMode ? _stealthIcon : _normalIcon;
        Win32.CopyToFixedBuffer(nid.szTip, 128, _stealthMode ? "SnapVault (无痕模式)" : "SnapVault");
        Win32.Shell_NotifyIconW(Win32.NIM_MODIFY, &nid);
    }

    internal void ShowNotification(string title, string message, bool isWarning = false)
    {
        if (!_added || _disposed) return;

        var nid = CreateBaseNid();
        nid.uFlags = Win32.NIF_INFO;
        nid.dwInfoFlags = (isWarning ? Win32.NIIF_WARNING : Win32.NIIF_INFO) | Win32.NIIF_NOSOUND;
        Win32.CopyToFixedBuffer(nid.szInfoTitle, 64, title);
        Win32.CopyToFixedBuffer(nid.szInfo, 256, message);
        Win32.Shell_NotifyIconW(Win32.NIM_MODIFY, &nid);
    }

    internal void HandleTrayMessage(nuint wParam, nint lParam)
    {
        if (_disposed) return;

        uint msg = (uint)(lParam.ToInt64() & 0xFFFF);
        if (msg == Win32.WM_RBUTTONUP || msg == Win32.WM_CONTEXTMENU)
        {
            ShowContextMenu();
        }
        else if (msg == Win32.WM_LBUTTONDBLCLK)
        {
            _lastDoubleClickTick = Environment.TickCount64;
            ActionRequested?.Invoke(HotkeyAction.Capture);
        }
        else if (msg == Win32.WM_MBUTTONUP)
        {
            ActionRequested?.Invoke(HotkeyAction.Capture);
        }
        else if (msg == Win32.WM_LBUTTONUP)
        {
            if (_lastDoubleClickTick == 0 || Environment.TickCount64 - _lastDoubleClickTick > 350)
            {
                ActionRequested?.Invoke(HotkeyAction.OpenPanel);
            }
        }
    }

    internal void ReAddTrayIcon()
    {
        if (_disposed) return;
        _added = false;
        AddTrayIcon();
    }

    private void AddTrayIcon()
    {
        var nid = CreateBaseNid();
        nid.uFlags = Win32.NIF_MESSAGE | Win32.NIF_ICON | Win32.NIF_TIP;
        nid.uCallbackMessage = _callbackMsg;
        nid.hIcon = _stealthMode ? _stealthIcon : _normalIcon;
        Win32.CopyToFixedBuffer(nid.szTip, 128, _stealthMode ? "SnapVault (无痕模式)" : "SnapVault");

        _added = Win32.Shell_NotifyIconW(Win32.NIM_ADD, &nid);
    }

    private Win32.NOTIFYICONDATAW CreateBaseNid() => new()
    {
        cbSize = (uint)sizeof(Win32.NOTIFYICONDATAW),
        hWnd = _hwnd,
        uID = TrayIconId
    };

    private void ShowContextMenu()
    {
        nint hMenu = Win32.CreatePopupMenu();
        nint hHotkeySubMenu = Win32.CreatePopupMenu();
        if (hMenu == 0 || hHotkeySubMenu == 0)
        {
            if (hHotkeySubMenu != 0) Win32.DestroyMenu(hHotkeySubMenu);
            if (hMenu != 0) Win32.DestroyMenu(hMenu);
            return;
        }

        nint popupHost = CreateTransientPopupHost();
        nint menuOwner = popupHost != 0 ? popupHost : _hwnd;
        bool subMenuAttached = false;

        try
        {
            // Main actions with current hotkey labels
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdOpenPanel, $"打开软件面板\t{_settings.Hotkeys.OpenPanel.FormatDisplay()}");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdCapture, $"开始截图\t{_settings.Hotkeys.Capture.FormatDisplay()}");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdRepeatLastCapture, $"连拍上次区域\t{_settings.Hotkeys.RepeatLastCapture.FormatDisplay()}");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdQuickOcr, $"无图秒提字\t{_settings.Hotkeys.QuickOcr.FormatDisplay()}");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdPinAnything, $"万物皆可钉\t{_settings.Hotkeys.PinAnything.FormatDisplay()}");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdTempVault, $"临时存放库\t{_settings.Hotkeys.TempVault.FormatDisplay()}");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);

            // Hotkey customization submenu
            HotkeyPreset activePreset = _settings.GetPresetEnum();
            Win32.AppendMenuW(
                hHotkeySubMenu,
                Win32.MF_STRING | (activePreset == HotkeyPreset.AltDefault ? Win32.MF_CHECKED : Win32.MF_UNCHECKED),
                CmdPresetAlt,
                "预设一：默认 Alt 系 (Alt+A/T/P/Space)");
            Win32.AppendMenuW(
                hHotkeySubMenu,
                Win32.MF_STRING | (activePreset == HotkeyPreset.FunctionKeys ? Win32.MF_CHECKED : Win32.MF_UNCHECKED),
                CmdPresetFn,
                "预设二：避让 QQ/微信 (F1–F4/F6/F7)");
            Win32.AppendMenuW(
                hHotkeySubMenu,
                Win32.MF_STRING | (activePreset == HotkeyPreset.CtrlShift ? Win32.MF_CHECKED : Win32.MF_UNCHECKED),
                CmdPresetCtrlShift,
                "预设三：Ctrl+Shift 系");
            Win32.AppendMenuW(hHotkeySubMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hHotkeySubMenu, Win32.MF_STRING, CmdRecordCapture, "录制「开始截图」快捷键...");
            Win32.AppendMenuW(hHotkeySubMenu, Win32.MF_STRING, CmdRecordQuickOcr, "录制「无图秒提字」快捷键...");
            Win32.AppendMenuW(hHotkeySubMenu, Win32.MF_STRING, CmdRecordPinAnything, "录制「万物皆可钉」快捷键...");
            Win32.AppendMenuW(hHotkeySubMenu, Win32.MF_STRING, CmdRecordTempVault, "录制「临时存放库」快捷键...");
            Win32.AppendMenuW(hHotkeySubMenu, Win32.MF_STRING, CmdRecordIncognito, "录制「无痕模式」快捷键...");
            Win32.AppendMenuW(hHotkeySubMenu, Win32.MF_STRING, CmdRecordRepeatLastCapture, "录制「连拍上次区域」快捷键...");
            Win32.AppendMenuW(hHotkeySubMenu, Win32.MF_STRING, CmdRecordOpenPanel, "录制「软件控制面板」快捷键...");
            Win32.AppendMenuW(hHotkeySubMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hHotkeySubMenu, Win32.MF_STRING, CmdCheckConflicts, "检测当前快捷键冲突");

            subMenuAttached = Win32.AppendMenuW(hMenu, Win32.MF_POPUP, (nuint)hHotkeySubMenu, "自定义快捷键");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);

            // Toggles
            bool autoStartEnabled = AutoStartScheduler.IsEnabled();
            Win32.AppendMenuW(
                hMenu,
                Win32.MF_STRING | (_stealthMode ? Win32.MF_CHECKED : Win32.MF_UNCHECKED),
                CmdStealthMode,
                $"无痕模式\t{_settings.Hotkeys.ToggleIncognito.FormatDisplay()}");
            Win32.AppendMenuW(
                hMenu,
                Win32.MF_STRING | (autoStartEnabled ? Win32.MF_CHECKED : Win32.MF_UNCHECKED),
                CmdAutoStart,
                "开机自启");
            Win32.AppendMenuW(
                hMenu,
                Win32.MF_STRING | (_settings.ClearUnstarredOnStartup ? Win32.MF_CHECKED : Win32.MF_UNCHECKED),
                CmdClearUnstarredOnStartup,
                "重启自动清空未星标");
            Win32.AppendMenuW(
                hMenu,
                Win32.MF_STRING | (_settings.EdgeTriggerEnabled ? Win32.MF_CHECKED : Win32.MF_UNCHECKED),
                CmdEdgeTrigger,
                "右边缘悬停呼出临时库");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdExit, "退出");

            if (popupHost != 0)
            {
                Win32.ShowWindow(popupHost, Win32.SW_SHOWNOACTIVATE);
            }
            Win32.GetCursorPos(out Win32.POINT pt);
            Win32.SetForegroundWindow(menuOwner);

            uint flags = Win32.TPM_RETURNCMD | Win32.TPM_NONOTIFY | Win32.TPM_RIGHTBUTTON | Win32.TPM_BOTTOMALIGN | Win32.TPM_LEFTALIGN;
            int selected = Win32.TrackPopupMenuEx(hMenu, flags, pt.X, pt.Y, menuOwner, 0);
            Win32.PostMessageW(menuOwner, Win32.WM_NULL, 0, 0);

            DispatchCommand((uint)selected, autoStartEnabled);
        }
        finally
        {
            if (!subMenuAttached)
            {
                Win32.DestroyMenu(hHotkeySubMenu);
            }
            Win32.DestroyMenu(hMenu);
            if (popupHost != 0)
            {
                Win32.DestroyWindow(popupHost);
            }
        }
    }

    private void DispatchCommand(uint cmd, bool currentAutoStart)
    {
        switch (cmd)
        {
            case CmdOpenPanel:
                ActionRequested?.Invoke(HotkeyAction.OpenPanel);
                break;
            case CmdCapture:
                ActionRequested?.Invoke(HotkeyAction.Capture);
                break;
            case CmdQuickOcr:
                ActionRequested?.Invoke(HotkeyAction.QuickOcr);
                break;
            case CmdPinAnything:
                ActionRequested?.Invoke(HotkeyAction.PinAnything);
                break;
            case CmdTempVault:
                ActionRequested?.Invoke(HotkeyAction.TempVault);
                break;
            case CmdRepeatLastCapture:
                ActionRequested?.Invoke(HotkeyAction.RepeatLastCapture);
                break;
            case CmdPresetAlt:
                PresetSelected?.Invoke(HotkeyPreset.AltDefault);
                break;
            case CmdPresetFn:
                PresetSelected?.Invoke(HotkeyPreset.FunctionKeys);
                break;
            case CmdPresetCtrlShift:
                PresetSelected?.Invoke(HotkeyPreset.CtrlShift);
                break;
            case CmdRecordCapture:
                RecordHotkeyRequested?.Invoke(HotkeyAction.Capture);
                break;
            case CmdRecordQuickOcr:
                RecordHotkeyRequested?.Invoke(HotkeyAction.QuickOcr);
                break;
            case CmdRecordPinAnything:
                RecordHotkeyRequested?.Invoke(HotkeyAction.PinAnything);
                break;
            case CmdRecordTempVault:
                RecordHotkeyRequested?.Invoke(HotkeyAction.TempVault);
                break;
            case CmdRecordIncognito:
                RecordHotkeyRequested?.Invoke(HotkeyAction.ToggleIncognito);
                break;
            case CmdRecordRepeatLastCapture:
                RecordHotkeyRequested?.Invoke(HotkeyAction.RepeatLastCapture);
                break;
            case CmdRecordOpenPanel:
                RecordHotkeyRequested?.Invoke(HotkeyAction.OpenPanel);
                break;
            case CmdCheckConflicts:
                CheckConflictsRequested?.Invoke();
                break;
            case CmdStealthMode:
                StealthModeToggled?.Invoke(!_stealthMode);
                break;
            case CmdAutoStart:
                AutoStartToggled?.Invoke(!currentAutoStart);
                break;
            case CmdClearUnstarredOnStartup:
                ClearUnstarredOnStartupToggled?.Invoke(!_settings.ClearUnstarredOnStartup);
                break;
            case CmdEdgeTrigger:
                EdgeTriggerToggled?.Invoke(!_settings.EdgeTriggerEnabled);
                break;
            case CmdExit:
                ExitRequested?.Invoke();
                break;
        }
    }

    private static nint CreateTransientPopupHost()
    {
        nint hInstance = Win32.GetModuleHandleW(null);
        if (!s_popupClassRegistered)
        {
            fixed (char* classNamePtr = PopupHostClassName)
            {
                var wc = new Win32.WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(Win32.WNDCLASSEXW),
                    lpfnWndProc = s_popupHostWndProcPtr,
                    hInstance = hInstance,
                    lpszClassName = classNamePtr
                };
                if (Win32.RegisterClassExW(&wc) != 0 || Marshal.GetLastWin32Error() == 1410)
                {
                    s_popupClassRegistered = true;
                }
            }
        }

        return Win32.CreateWindowExW(
            Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_TOPMOST,
            PopupHostClassName,
            string.Empty,
            Win32.WS_POPUP,
            -32000, -32000, 1, 1,
            0, 0, hInstance, 0);
    }

    private static nint CreateTrayIcon(bool stealthDot)
    {
        const int size = 32;
        var bmi = new Win32.BITMAPINFO
        {
            bmiHeader = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(Win32.BITMAPINFOHEADER),
                biWidth = size,
                biHeight = -size, // Top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = Win32.BI_RGB
            }
        };

        nint hbmColor = Win32.CreateDIBSection(0, ref bmi, Win32.DIB_RGB_COLORS, out nint bitsPtr, 0, 0);
        if (hbmColor == 0 || bitsPtr == 0)
        {
            return 0;
        }

        byte[] maskBytes = new byte[(size / 8) * size];
        nint hbmMask = 0;

        try
        {
            uint* pixels = (uint*)bitsPtr;
            RenderIconPixels(pixels, size, stealthDot);

            fixed (byte* maskPtr = maskBytes)
            {
                hbmMask = Win32.CreateBitmap(size, size, 1, 1, (nint)maskPtr);
            }

            var iconInfo = new Win32.ICONINFO
            {
                fIcon = 1,
                xHotspot = 0,
                yHotspot = 0,
                hbmMask = hbmMask,
                hbmColor = hbmColor
            };

            return Win32.CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            if (hbmMask != 0) Win32.DeleteObject(hbmMask);
            Win32.DeleteObject(hbmColor);
        }
    }

    private static void RenderIconPixels(uint* pixels, int size, bool stealthDot)
    {
        const float cx = 15.5f;
        const float cy = 15.5f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = MathF.Abs(x - cx) - 10.5f;
                float dy = MathF.Abs(y - cy) - 10.5f;
                float outerDist = MathF.Sqrt(MathF.Max(dx, 0f) * MathF.Max(dx, 0f) + MathF.Max(dy, 0f) * MathF.Max(dy, 0f))
                                  + MathF.Min(MathF.Max(dx, dy), 0f) - 3.5f;

                float bgAlpha = Math.Clamp(0.5f - outerDist, 0f, 1f);
                if (bgAlpha <= 0f)
                {
                    pixels[y * size + x] = 0;
                    continue;
                }

                // Deep slate/indigo gradient background (#1E2436 -> #151926)
                float grad = y / (float)(size - 1);
                float r = 30f - 9f * grad;
                float g = 36f - 11f * grad;
                float b = 54f - 16f * grad;
                float a = bgAlpha * 255f;

                // Subtle 1px inner border (#475569)
                if (outerDist > -1.35f)
                {
                    float borderT = Math.Clamp((outerDist + 1.35f) / 1.35f, 0f, 1f) * 0.55f;
                    r = r * (1f - borderT) + 99f * borderT;
                    g = g * (1f - borderT) + 102f * borderT;
                    b = b * (1f - borderT) + 241f * borderT;
                }

                // Viewfinder corner brackets (#E2E8F0)
                bool inCornerX = (x >= 7 && x <= 12) || (x >= 19 && x <= 24);
                bool inCornerY = (y >= 7 && y <= 12) || (y >= 19 && y <= 24);
                bool onBracket =
                    ((y == 7 || y == 8 || y == 23 || y == 24) && inCornerX) ||
                    ((x == 7 || x == 8 || x == 23 || x == 24) && inCornerY);

                if (onBracket)
                {
                    r = 226f;
                    g = 232f;
                    b = 240f;
                }

                // Center aperture ring (#818CF8)
                float distCenter = MathF.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                float ringAlpha = Math.Clamp(1.1f - MathF.Abs(distCenter - 3.6f), 0f, 1f);
                if (ringAlpha > 0f)
                {
                    r = r * (1f - ringAlpha) + 129f * ringAlpha;
                    g = g * (1f - ringAlpha) + 140f * ringAlpha;
                    b = b * (1f - ringAlpha) + 248f * ringAlpha;
                }

                // Stealth mode purple indicator dot (#A855F7) with dark halo at bottom-right
                if (stealthDot)
                {
                    const float dotX = 24.5f;
                    const float dotY = 24.5f;
                    float dDot = MathF.Sqrt((x - dotX) * (x - dotX) + (y - dotY) * (y - dotY));

                    if (dDot <= 6.2f)
                    {
                        float haloAlpha = Math.Clamp(6.2f - dDot, 0f, 1f);
                        r = r * (1f - haloAlpha) + 15f * haloAlpha;
                        g = g * (1f - haloAlpha) + 23f * haloAlpha;
                        b = b * (1f - haloAlpha) + 42f * haloAlpha;
                        a = MathF.Max(a, haloAlpha * 255f);
                    }

                    if (dDot <= 4.4f)
                    {
                        float dotAlpha = Math.Clamp(4.4f - dDot, 0f, 1f);
                        r = r * (1f - dotAlpha) + 168f * dotAlpha;
                        g = g * (1f - dotAlpha) + 85f * dotAlpha;
                        b = b * (1f - dotAlpha) + 247f * dotAlpha;
                        a = MathF.Max(a, dotAlpha * 255f);
                    }
                }

                byte br = (byte)Math.Clamp((int)r, 0, 255);
                byte bg = (byte)Math.Clamp((int)g, 0, 255);
                byte bb = (byte)Math.Clamp((int)b, 0, 255);
                byte ba = (byte)Math.Clamp((int)a, 0, 255);

                pixels[y * size + x] = ((uint)ba << 24) | ((uint)br << 16) | ((uint)bg << 8) | bb;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_added)
        {
            var nid = CreateBaseNid();
            Win32.Shell_NotifyIconW(Win32.NIM_DELETE, &nid);
            _added = false;
        }

        if (_normalIcon != 0)
        {
            Win32.DestroyIcon(_normalIcon);
            _normalIcon = 0;
        }
        if (_stealthIcon != 0)
        {
            Win32.DestroyIcon(_stealthIcon);
            _stealthIcon = 0;
        }
    }
}
