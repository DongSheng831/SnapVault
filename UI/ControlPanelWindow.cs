using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using SnapVault.Core;
using SnapVault.Native;
using SnapVault.Vault;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace SnapVault.UI;

internal sealed unsafe class ControlPanelWindow : IDisposable
{
    private const string WindowClassName = "SnapVault_ControlPanel";
    private const int LogicalWidth = 700;
    private const int LogicalHeight = 540;
    private const float HeaderHeight = 48f;
    private const float TabBarHeight = 38f;
    private const float FooterHeight = 30f;

    private const uint WM_APP_REFRESH_UI = Win32.WM_APP + 30;

    private enum PanelTab
    {
        Workspace = 0,
        Hotkeys = 1,
        Preferences = 2
    }

    private enum HitKind
    {
        None = 0,
        TitleDragArea,
        StatusPill,
        PinTopBtn,
        CloseBtn,
        TabWorkspace,
        TabHotkeys,
        TabPreferences,
        ActionCard,
        OpenVaultDirBtn,
        ClearUnstarredBtn,
        CloseAllPinsBtn,
        TestToastBtn,
        PresetAltBtn,
        PresetFnBtn,
        PresetCtrlShiftBtn,
        CheckConflictsBtn,
        CancelRecordBtn,
        RecordHotkeyBtn,
        TogglePreference,
        ResetDefaultHotkeysBtn,
        TrimMemoryBtn,
        ExitAppBtn
    }

    private readonly record struct HitRegion(
        HitKind Kind,
        RawRectF Bounds,
        HotkeyAction? Action = null,
        int Index = 0);

    // Strong static delegate reference so GC never collects WndProc.
    private static readonly Win32.WndProcDelegate s_wndProc = StaticWndProc;
    private static readonly nint s_wndProcPtr = Marshal.GetFunctionPointerForDelegate(s_wndProc);
    private static ControlPanelWindow? s_activeInstance;
    private static bool s_classRegistered;

    private readonly VaultStore _store;
    private readonly HotkeyManager _hotkeyManager;
    private readonly AppSettings _settings;

    private nint _hwnd;
    private float _dpi = 96f;
    private int _winX;
    private int _winY;
    private bool _hasSavedPosition;
    private int _clientPixelW;
    private int _clientPixelH;
    private bool _isVisible;
    private bool _isTopMost;
    private bool _autoStartEnabled;
    private bool _disposed;

    private PanelTab _activeTab = PanelTab.Workspace;
    private readonly List<HitRegion> _hitRegions = [];
    private HitKind _hoveredKind;
    private HotkeyAction? _hoveredAction;
    private int _hoveredIndex = -1;
    private bool _trackingMouseLeave;

    // Window drag state (strict anti-stick)
    private bool _isDragging;
    private Win32.POINT _dragStartScreenPt;
    private int _dragOrigWinX;
    private int _dragOrigWinY;

    // Direct2D / DirectWrite resources
    private ID2D1Factory? _d2dFactory;
    private IDWriteFactory? _dwriteFactory;
    private ID2D1HwndRenderTarget? _renderTarget;
    private ID2D1SolidColorBrush? _acrylicBgBrush;
    private ID2D1SolidColorBrush? _headerBgBrush;
    private ID2D1SolidColorBrush? _surfaceBrush;
    private ID2D1SolidColorBrush? _surfaceHoverBrush;
    private ID2D1SolidColorBrush? _borderBrush;
    private ID2D1SolidColorBrush? _dividerBrush;
    private ID2D1SolidColorBrush? _textBrush;
    private ID2D1SolidColorBrush? _mutedBrush;
    private ID2D1SolidColorBrush? _whiteBrush;
    private ID2D1SolidColorBrush? _blueBrush;
    private ID2D1SolidColorBrush? _blueSoftBrush;
    private ID2D1SolidColorBrush? _blueTextBrush;
    private ID2D1SolidColorBrush? _greenBrush;
    private ID2D1SolidColorBrush? _greenSoftBrush;
    private ID2D1SolidColorBrush? _amberBrush;
    private ID2D1SolidColorBrush? _amberSoftBrush;
    private ID2D1SolidColorBrush? _purpleBrush;
    private ID2D1SolidColorBrush? _purpleSoftBrush;
    private ID2D1SolidColorBrush? _purpleTextBrush;
    private ID2D1SolidColorBrush? _roseBrush;
    private ID2D1SolidColorBrush? _roseSoftBrush;
    private ID2D1SolidColorBrush? _toggleOffBgBrush;
    private IDWriteTextFormat? _titleFormat;
    private IDWriteTextFormat? _sectionFormat;
    private IDWriteTextFormat? _bodyFormat;
    private IDWriteTextFormat? _smallFormat;
    private IDWriteTextFormat? _microFormat;
    private IDWriteTextFormat? _monoFormat;

    internal event Action<HotkeyAction>? ActionRequested;
    internal event Action<HotkeyPreset>? PresetSelected;
    internal event Action<HotkeyAction>? RecordHotkeyRequested;
    internal event Action? CancelRecordRequested;
    internal event Action? CheckConflictsRequested;
    internal event Action? ResetDefaultHotkeysRequested;
    internal event Action<bool>? ActionHudToggled;
    internal event Action<bool>? TrayBalloonToggled;
    internal event Action<bool>? EdgeTriggerToggled;
    internal event Action<bool>? ClipboardAutoCaptureToggled;
    internal event Action<bool>? StealthModeToggled;
    internal event Action<bool>? ClearUnstarredOnStartupToggled;
    internal event Action<bool>? AutoStartToggled;
    internal event Action? OpenDataDirRequested;
    internal event Action? ClearUnstarredRequested;
    internal event Action? CloseAllPinsRequested;
    internal event Action? TrimMemoryRequested;
    internal event Action? TestToastRequested;
    internal event Action? PanelHiddenByUser;
    internal event Action? ExitRequested;

    internal bool IsVisible => _isVisible && _hwnd != 0 && !_disposed;
    internal bool IsDragging => _isDragging;

    internal ControlPanelWindow(VaultStore store, HotkeyManager hotkeyManager, AppSettings settings)
    {
        _store = store;
        _hotkeyManager = hotkeyManager;
        _settings = settings;

        _store.ItemsChanged += RequestRefresh;
        _hotkeyManager.StateChanged += RequestRefresh;
        ActionFeedbackHub.HistoryChanged += RequestRefresh;
    }

    internal void RefreshAutoStartState()
    {
        _autoStartEnabled = AutoStartScheduler.IsEnabled();
        InvalidateIfVisible();
    }

    internal void InvalidateIfVisible()
    {
        if (IsVisible)
        {
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    internal void ToggleVisibility()
    {
        if (IsVisible)
        {
            Hide(notifyUser: false);
        }
        else
        {
            Show();
        }
    }

    internal void Show()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        MemoryTrimmer.CancelScheduledTrim();

        EnsureWindowCreated();
        PositionWindow();
        RefreshAutoStartState();

        _isVisible = true;
        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetWindowPos(
            _hwnd,
            _isTopMost ? Win32.HWND_TOPMOST : Win32.HWND_NOTOPMOST,
            _winX,
            _winY,
            _clientPixelW,
            _clientPixelH,
            Win32.SWP_SHOWWINDOW);
        Win32.SetForegroundWindow(_hwnd);
        Win32.SetFocus(_hwnd);
        Win32.InvalidateRect(_hwnd, null, false);
    }

    internal void Hide(bool notifyUser = false)
    {
        if (_hwnd == 0 || !_isVisible)
        {
            return;
        }

        CancelDrag();
        _isVisible = false;
        _hoveredKind = HitKind.None;
        _hoveredAction = null;
        _hoveredIndex = -1;

        Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
        MemoryTrimmer.ScheduleTrimAfterHide(delayMs: 2000);

        if (notifyUser)
        {
            PanelHiddenByUser?.Invoke();
        }
    }

    private void RequestRefresh()
    {
        if (_hwnd != 0 && _isVisible && !_disposed)
        {
            Win32.PostMessageW(_hwnd, WM_APP_REFRESH_UI, 0, 0);
        }
    }

    private void EnsureWindowCreated()
    {
        if (_hwnd != 0) return;

        nint hInstance = Win32.GetModuleHandleW(null);
        EnsureClassRegistered(hInstance);
        s_activeInstance = this;

        _hwnd = Win32.CreateWindowExW(
            0,
            WindowClassName,
            "SnapVault 控制面板",
            Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN,
            0, 0, LogicalWidth, LogicalHeight,
            0, 0, hInstance, 0);

        if (_hwnd == 0)
        {
            s_activeInstance = null;
            throw new InvalidOperationException($"Failed to create ControlPanelWindow (error {Marshal.GetLastWin32Error()}).");
        }

        DwmBackdrop.EnableAcrylic(_hwnd, darkMode: true, roundedCorners: true);
        CreateDirect2DResources();
    }

    private void PositionWindow()
    {
        Win32.GetCursorPos(out Win32.POINT pt);
        nint hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = (uint)sizeof(Win32.MONITORINFO) };
        Win32.RECT work = Win32.GetMonitorInfoW(hMon, ref mi)
            ? mi.rcWork
            : new Win32.RECT(0, 0, 1920, 1040);

        uint dpiVal = Win32.GetDpiForWindow(_hwnd);
        _dpi = dpiVal >= 96 ? dpiVal : 96f;
        float scale = _dpi / 96f;

        _clientPixelW = Math.Max(560, (int)MathF.Round(LogicalWidth * scale));
        _clientPixelH = Math.Max(440, (int)MathF.Round(LogicalHeight * scale));

        if (!_hasSavedPosition)
        {
            _winX = work.Left + Math.Max(0, (work.Width - _clientPixelW) / 2);
            _winY = work.Top + Math.Max(0, (work.Height - _clientPixelH) / 2);
            _hasSavedPosition = true;
        }
        else
        {
            int margin = (int)MathF.Round(12f * scale);
            _winX = Math.Clamp(_winX, work.Left + margin, Math.Max(work.Left + margin, work.Right - _clientPixelW - margin));
            _winY = Math.Clamp(_winY, work.Top + margin, Math.Max(work.Top + margin, work.Bottom - _clientPixelH - margin));
        }

        Win32.SetWindowPos(_hwnd, _isTopMost ? Win32.HWND_TOPMOST : Win32.HWND_NOTOPMOST, _winX, _winY, _clientPixelW, _clientPixelH, Win32.SWP_NOACTIVATE);
        ResizeRenderTarget();
    }

    private static void EnsureClassRegistered(nint hInstance)
    {
        if (s_classRegistered) return;

        fixed (char* classNamePtr = WindowClassName)
        {
            var wc = new Win32.WNDCLASSEXW
            {
                cbSize = (uint)sizeof(Win32.WNDCLASSEXW),
                style = Win32.CS_DBLCLKS,
                lpfnWndProc = s_wndProcPtr,
                hInstance = hInstance,
                hCursor = Win32.LoadCursorW(0, Win32.IDC_ARROW),
                lpszClassName = classNamePtr
            };

            if (Win32.RegisterClassExW(&wc) != 0 || Marshal.GetLastWin32Error() == 1410)
            {
                s_classRegistered = true;
            }
        }
    }

    private static nint StaticWndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            ControlPanelWindow? instance = s_activeInstance;
            if (instance is not null && (instance._hwnd == 0 || instance._hwnd == hWnd))
            {
                return instance.HandleMessage(hWnd, msg, wParam, lParam);
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("ControlPanel", $"StaticWndProc(msg=0x{msg:X})", ex);
        }
        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private nint HandleMessage(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case Win32.WM_ERASEBKGND:
                return 1;

            case Win32.WM_SIZE:
                _clientPixelW = (int)(lParam.ToInt64() & 0xFFFF);
                _clientPixelH = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                ResizeRenderTarget();
                return 0;

            case Win32.WM_DPICHANGED:
                _dpi = (float)(wParam & 0xFFFF);
                PositionWindow();
                Win32.InvalidateRect(hWnd, null, false);
                return 0;

            case Win32.WM_PAINT:
            {
                Win32.BeginPaint(hWnd, out Win32.PAINTSTRUCT ps);
                try
                {
                    Render();
                }
                finally
                {
                    Win32.EndPaint(hWnd, ref ps);
                }
                return 0;
            }

            case Win32.WM_MOUSEMOVE:
                OnMouseMove(lParam, wParam);
                return 0;

            case Win32.WM_MOUSELEAVE:
                _trackingMouseLeave = false;
                _hoveredKind = HitKind.None;
                _hoveredAction = null;
                _hoveredIndex = -1;
                Win32.InvalidateRect(hWnd, null, false);
                return 0;

            case Win32.WM_LBUTTONDOWN:
                OnLeftButtonDown(lParam);
                return 0;

            case Win32.WM_LBUTTONUP:
                OnLeftButtonUp(lParam);
                return 0;

            case Win32.WM_SETCURSOR:
                if ((lParam.ToInt64() & 0xFFFF) == 1)
                {
                    nint cursorId = _hoveredKind is HitKind.None or HitKind.TitleDragArea
                        ? Win32.IDC_ARROW
                        : Win32.IDC_HAND;
                    Win32.SetCursor(Win32.LoadCursorW(0, cursorId));
                    return 1;
                }
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);

            case Win32.WM_KEYDOWN:
                if ((uint)wParam == Win32.VK_ESCAPE)
                {
                    Hide(notifyUser: true);
                }
                return 0;

            case Win32.WM_ACTIVATE:
                if ((wParam & 0xFFFF) == Win32.WA_INACTIVE)
                {
                    CancelDrag();
                }
                return 0;

            case Win32.WM_KILLFOCUS:
            case Win32.WM_CAPTURECHANGED:
            case Win32.WM_CANCELMODE:
                CancelDrag();
                return 0;

            case WM_APP_REFRESH_UI:
                if (_isVisible)
                {
                    Win32.InvalidateRect(hWnd, null, false);
                }
                return 0;

            case Win32.WM_CLOSE:
                Hide(notifyUser: true);
                return 0;

            case Win32.WM_DESTROY:
                _hwnd = 0;
                _isVisible = false;
                if (ReferenceEquals(s_activeInstance, this))
                {
                    s_activeInstance = null;
                }
                return 0;

            default:
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private float ToDip(int px) => px * 96f / Math.Max(96f, _dpi);

    private void GetClientDipPoint(nint lParam, out float x, out float y)
    {
        int px = (short)(lParam.ToInt64() & 0xFFFF);
        int py = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        x = ToDip(px);
        y = ToDip(py);
    }

    private void OnMouseMove(nint lParam, nuint wParam)
    {
        if (!_trackingMouseLeave && _hwnd != 0)
        {
            var tme = new Win32.TRACKMOUSEEVENT
            {
                cbSize = (uint)sizeof(Win32.TRACKMOUSEEVENT),
                dwFlags = Win32.TME_LEAVE,
                hwndTrack = _hwnd
            };
            _trackingMouseLeave = Win32.TrackMouseEvent(ref tme);
        }

        if (_isDragging)
        {
            if ((wParam & Win32.MK_LBUTTON) == 0 || (Win32.GetAsyncKeyState((int)Win32.VK_LBUTTON) & 0x8000) == 0)
            {
                CancelDrag();
                return;
            }

            if (Win32.GetCursorPos(out Win32.POINT curPt))
            {
                _winX = _dragOrigWinX + (curPt.X - _dragStartScreenPt.X);
                _winY = _dragOrigWinY + (curPt.Y - _dragStartScreenPt.Y);
                _hasSavedPosition = true;
                Win32.SetWindowPos(_hwnd, 0, _winX, _winY, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
            }
            return;
        }

        GetClientDipPoint(lParam, out float x, out float y);
        HitRegion? hit = HitTest(x, y);
        HitKind kind = hit?.Kind ?? HitKind.None;
        HotkeyAction? action = hit?.Action;
        int idx = hit?.Index ?? -1;

        if (kind != _hoveredKind || action != _hoveredAction || idx != _hoveredIndex)
        {
            _hoveredKind = kind;
            _hoveredAction = action;
            _hoveredIndex = idx;
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private void OnLeftButtonDown(nint lParam)
    {
        Win32.SetForegroundWindow(_hwnd);
        Win32.SetFocus(_hwnd);

        GetClientDipPoint(lParam, out float x, out float y);
        HitRegion? hit = HitTest(x, y);
        if (hit is { Kind: HitKind.TitleDragArea })
        {
            _isDragging = true;
            Win32.GetCursorPos(out _dragStartScreenPt);
            _dragOrigWinX = _winX;
            _dragOrigWinY = _winY;
            Win32.SetCapture(_hwnd);
        }
    }

    private void OnLeftButtonUp(nint lParam)
    {
        if (_isDragging)
        {
            CancelDrag();
            return;
        }

        GetClientDipPoint(lParam, out float x, out float y);
        HitRegion? hit = HitTest(x, y);
        if (hit is null) return;

        switch (hit.Value.Kind)
        {
            case HitKind.StatusPill:
                if (_hotkeyManager.ConflictCount > 0)
                {
                    _activeTab = PanelTab.Hotkeys;
                    Win32.InvalidateRect(_hwnd, null, false);
                }
                return;

            case HitKind.PinTopBtn:
                _isTopMost = !_isTopMost;
                Win32.SetWindowPos(
                    _hwnd,
                    _isTopMost ? Win32.HWND_TOPMOST : Win32.HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
                ActionFeedbackHub.Notify(
                    FeedbackLevel.Info,
                    _isTopMost ? "控制面板已置顶" : "控制面板已取消置顶",
                    _isTopMost ? "将始终保持在最前端" : "恢复普通窗口层级",
                    key: "panel-topmost");
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.CloseBtn:
                Hide(notifyUser: true);
                return;

            case HitKind.TabWorkspace:
                _activeTab = PanelTab.Workspace;
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.TabHotkeys:
                _activeTab = PanelTab.Hotkeys;
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.TabPreferences:
                _activeTab = PanelTab.Preferences;
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.ActionCard when hit.Value.Action.HasValue:
                HotkeyAction act = hit.Value.Action.Value;
                if (act is HotkeyAction.Capture or HotkeyAction.QuickOcr or HotkeyAction.RepeatLastCapture)
                {
                    Hide(notifyUser: false);
                    Win32.DwmFlush();
                }
                ActionRequested?.Invoke(act);
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.OpenVaultDirBtn:
                OpenDataDirRequested?.Invoke();
                return;

            case HitKind.ClearUnstarredBtn:
                ClearUnstarredRequested?.Invoke();
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.CloseAllPinsBtn:
                CloseAllPinsRequested?.Invoke();
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.TestToastBtn:
                TestToastRequested?.Invoke();
                return;

            case HitKind.PresetAltBtn:
                PresetSelected?.Invoke(HotkeyPreset.AltDefault);
                return;

            case HitKind.PresetFnBtn:
                PresetSelected?.Invoke(HotkeyPreset.FunctionKeys);
                return;

            case HitKind.PresetCtrlShiftBtn:
                PresetSelected?.Invoke(HotkeyPreset.CtrlShift);
                return;

            case HitKind.CheckConflictsBtn:
                CheckConflictsRequested?.Invoke();
                return;

            case HitKind.CancelRecordBtn:
                CancelRecordRequested?.Invoke();
                return;

            case HitKind.RecordHotkeyBtn when hit.Value.Action.HasValue:
                RecordHotkeyRequested?.Invoke(hit.Value.Action.Value);
                return;

            case HitKind.TogglePreference:
                HandlePreferenceToggle(hit.Value.Index);
                return;

            case HitKind.ResetDefaultHotkeysBtn:
                ResetDefaultHotkeysRequested?.Invoke();
                return;

            case HitKind.TrimMemoryBtn:
                TrimMemoryRequested?.Invoke();
                return;

            case HitKind.ExitAppBtn:
                ExitRequested?.Invoke();
                return;
        }
    }

    private void HandlePreferenceToggle(int index)
    {
        switch (index)
        {
            case 0:
                ActionHudToggled?.Invoke(!_settings.EnableActionHud);
                break;
            case 1:
                TrayBalloonToggled?.Invoke(!_settings.EnableTrayBalloon);
                break;
            case 2:
                EdgeTriggerToggled?.Invoke(!_settings.EdgeTriggerEnabled);
                break;
            case 3:
                ClipboardAutoCaptureToggled?.Invoke(!_settings.ClipboardAutoCapture);
                break;
            case 4:
                StealthModeToggled?.Invoke(!_settings.StealthMode);
                break;
            case 5:
                ClearUnstarredOnStartupToggled?.Invoke(!_settings.ClearUnstarredOnStartup);
                break;
            case 6:
                AutoStartToggled?.Invoke(!_autoStartEnabled);
                break;
        }
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void CancelDrag()
    {
        _isDragging = false;
        if (_hwnd != 0 && Win32.GetCapture() == _hwnd)
        {
            Win32.ReleaseCapture();
        }
    }

    private HitRegion? HitTest(float x, float y)
    {
        for (int i = _hitRegions.Count - 1; i >= 0; i--)
        {
            RawRectF r = _hitRegions[i].Bounds;
            if (x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom)
            {
                return _hitRegions[i];
            }
        }
        return null;
    }

    private void Render()
    {
        if (_renderTarget is null || _clientPixelW <= 0 || _clientPixelH <= 0)
        {
            return;
        }

        _hitRegions.Clear();
        float dipW = ToDip(_clientPixelW);
        float dipH = ToDip(_clientPixelH);

        _renderTarget.BeginDraw();
        try
        {
            _renderTarget.Clear(new Color4(0f, 0f, 0f, 0f));
            _renderTarget.FillRectangle(new RawRectF(0f, 0f, dipW, dipH), _acrylicBgBrush!);
            _renderTarget.DrawRoundedRectangle(
                new RoundedRectangle(new RectangleF(0.5f, 0.5f, dipW - 1f, dipH - 1f), 10f, 10f),
                _borderBrush!,
                1f,
                null!);

            DrawHeader(dipW);
            DrawTabBar(dipW);

            float contentTop = HeaderHeight + TabBarHeight;
            float contentBottom = dipH - FooterHeight;

            switch (_activeTab)
            {
                case PanelTab.Workspace:
                    DrawWorkspaceTab(dipW, contentTop, contentBottom);
                    break;
                case PanelTab.Hotkeys:
                    DrawHotkeysTab(dipW, contentTop, contentBottom);
                    break;
                case PanelTab.Preferences:
                    DrawPreferencesTab(dipW, contentTop, contentBottom);
                    break;
            }

            DrawFooter(dipW, dipH - FooterHeight);
        }
        finally
        {
            if (_renderTarget.EndDraw().Failure)
            {
                RecreateRenderTarget();
            }
        }
    }

    private void DrawHeader(float dipW)
    {
        _renderTarget!.FillRectangle(new RawRectF(0f, 0f, dipW, HeaderHeight), _headerBgBrush!);
        _renderTarget.DrawLine(new Vector2(0f, HeaderHeight - 0.5f), new Vector2(dipW, HeaderHeight - 0.5f), _dividerBrush!, 1f, null);

        // Drag area covers header except right buttons
        _hitRegions.Add(new HitRegion(HitKind.TitleDragArea, new RawRectF(0f, 0f, dipW - 116f, HeaderHeight)));

        // Drawn SnapVault aperture icon
        DrawBrandIcon(20f, HeaderHeight * 0.5f);
        _renderTarget.DrawText("SnapVault 控制面板", _titleFormat!, new Rect(46f, 13f, 175f, 24f), _textBrush!);

        // Status pill
        int conflicts = _hotkeyManager.ConflictCount;
        string statusText;
        ID2D1SolidColorBrush pillBg;
        ID2D1SolidColorBrush pillFg;
        if (_settings.StealthMode)
        {
            statusText = "◉ 无痕模式中";
            pillBg = _purpleSoftBrush!;
            pillFg = _purpleTextBrush!;
        }
        else if (conflicts > 0)
        {
            statusText = $"! {conflicts} 处快捷键冲突";
            pillBg = _amberSoftBrush!;
            pillFg = _amberBrush!;
        }
        else
        {
            statusText = "● 后台运行中";
            pillBg = _greenSoftBrush!;
            pillFg = _greenBrush!;
        }

        float pillW = conflicts > 0 ? 124f : 96f;
        var pillRect = new RawRectF(224f, 13f, 224f + pillW, 35f);
        _hitRegions.Add(new HitRegion(HitKind.StatusPill, pillRect));
        _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(pillRect), 11f, 11f), pillBg);
        _renderTarget.DrawText(statusText, _microFormat!, new Rect(pillRect.Left + 10f, pillRect.Top + 4f, pillW - 16f, 16f), pillFg);

        // Topmost pin button
        var pinRect = new RawRectF(dipW - 106f, 10f, dipW - 50f, 38f);
        _hitRegions.Add(new HitRegion(HitKind.PinTopBtn, pinRect));
        if (_isTopMost)
        {
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(pinRect), 7f, 7f), _blueSoftBrush!);
        }
        else if (_hoveredKind == HitKind.PinTopBtn)
        {
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(pinRect), 7f, 7f), _surfaceHoverBrush!);
        }
        _renderTarget.DrawText(_isTopMost ? "已置顶" : "置顶", _smallFormat!, new Rect(pinRect.Left + 10f, pinRect.Top + 6f, 44f, 16f), _isTopMost ? _blueTextBrush! : _mutedBrush!);

        // Close/hide button
        var closeRect = new RawRectF(dipW - 44f, 10f, dipW - 12f, 38f);
        _hitRegions.Add(new HitRegion(HitKind.CloseBtn, closeRect));
        if (_hoveredKind == HitKind.CloseBtn)
        {
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(closeRect), 7f, 7f), _roseSoftBrush!);
        }
        _renderTarget.DrawText("✕", _bodyFormat!, new Rect(closeRect.Left + 10f, closeRect.Top + 5f, 16f, 18f), _hoveredKind == HitKind.CloseBtn ? _roseBrush! : _mutedBrush!);
    }

    private void DrawTabBar(float dipW)
    {
        float y = HeaderHeight;
        _renderTarget!.DrawLine(new Vector2(0f, y + TabBarHeight - 0.5f), new Vector2(dipW, y + TabBarHeight - 0.5f), _dividerBrush!, 1f, null);

        DrawTabButton("快捷工作台", PanelTab.Workspace, HitKind.TabWorkspace, 18f, y, 104f);
        DrawTabButton("快捷键管理", PanelTab.Hotkeys, HitKind.TabHotkeys, 128f, y, 104f);
        DrawTabButton("偏好与提示", PanelTab.Preferences, HitKind.TabPreferences, 238f, y, 104f);
    }

    private void DrawTabButton(string label, PanelTab tab, HitKind kind, float x, float y, float w)
    {
        var rect = new RawRectF(x, y + 5f, x + w, y + TabBarHeight - 5f);
        _hitRegions.Add(new HitRegion(kind, rect));
        bool active = _activeTab == tab;
        bool hovered = _hoveredKind == kind;

        if (active)
        {
            _renderTarget!.FillRoundedRectangle(new RoundedRectangle(ToRectF(rect), 7f, 7f), _blueSoftBrush!);
            _renderTarget.FillRectangle(new RawRectF(x + 16f, y + TabBarHeight - 2.5f, x + w - 16f, y + TabBarHeight - 0.5f), _blueBrush!);
        }
        else if (hovered)
        {
            _renderTarget!.FillRoundedRectangle(new RoundedRectangle(ToRectF(rect), 7f, 7f), _surfaceHoverBrush!);
        }

        _renderTarget!.DrawText(
            label,
            _bodyFormat!,
            new Rect(rect.Left + 16f, rect.Top + 5f, w - 24f, 18f),
            active ? _blueTextBrush! : _mutedBrush!);
    }

    private void DrawWorkspaceTab(float dipW, float topY, float bottomY)
    {
        const float padX = 18f;
        const float gap = 10f;
        float cardW = (dipW - padX * 2f - gap * 2f) / 3f;
        const float cardH = 82f;
        float startY = topY + 14f;

        (HotkeyAction Action, string Title, string Desc, string IconGlyph, bool IsAccent)[] cards =
        [
            (HotkeyAction.Capture, "开始截图", "框选 / 窗口智能吸附", "✂", false),
            (HotkeyAction.RepeatLastCapture, "连拍上次区域", "一键重复截取上次选区", "↻", false),
            (HotkeyAction.QuickOcr, "无图秒提字", "离线 OCR / 表格直出", "T", false),
            (HotkeyAction.PinAnything, "万物皆可钉", "剪贴板图/文钉在桌面", "📌", false),
            (HotkeyAction.TempVault, "临时存放库", "右侧滑出历史与拖拽", "🗂", false),
            (HotkeyAction.ToggleIncognito, "无痕模式", _settings.StealthMode ? "开启中：仅复制不落盘" : "开启后新截图不落盘", "◉", _settings.StealthMode)
        ];

        for (int i = 0; i < cards.Length; i++)
        {
            int row = i / 3;
            int col = i % 3;
            float cx = padX + col * (cardW + gap);
            float cy = startY + row * (cardH + gap);
            var rect = new RawRectF(cx, cy, cx + cardW, cy + cardH);
            var c = cards[i];

            _hitRegions.Add(new HitRegion(HitKind.ActionCard, rect, c.Action));
            bool hovered = _hoveredKind == HitKind.ActionCard && _hoveredAction == c.Action;

            ID2D1SolidColorBrush bg = c.IsAccent ? _purpleSoftBrush! : (hovered ? _surfaceHoverBrush! : _surfaceBrush!);
            ID2D1SolidColorBrush border = c.IsAccent ? _purpleBrush! : (hovered ? _blueTextBrush! : _borderBrush!);

            _renderTarget!.FillRoundedRectangle(new RoundedRectangle(ToRectF(rect), 10f, 10f), bg);
            _renderTarget.DrawRoundedRectangle(new RoundedRectangle(ToRectF(rect), 10f, 10f), border, c.IsAccent || hovered ? 1.2f : 1f, null!);

            // Icon pill
            var iconRect = new RawRectF(cx + 12f, cy + 12f, cx + 38f, cy + 38f);
            _renderTarget.FillRoundedRectangle(
                new RoundedRectangle(ToRectF(iconRect), 7f, 7f),
                c.IsAccent ? _purpleBrush! : _blueSoftBrush!);
            _renderTarget.DrawText(
                c.IconGlyph,
                _bodyFormat!,
                new Rect(iconRect.Left + 6f, iconRect.Top + 4f, 18f, 18f),
                c.IsAccent ? _whiteBrush! : _blueTextBrush!);

            // Hotkey badge on top-right
            string keyText = _settings.Hotkeys.Get(c.Action).FormatDisplay();
            float keyW = Math.Clamp(keyText.Length * 7.0f + 14f, 38f, 104f);
            var keyRect = new RawRectF(rect.Right - keyW - 10f, cy + 14f, rect.Right - 10f, cy + 32f);
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(keyRect), 5f, 5f), _headerBgBrush!);
            _renderTarget.DrawText(keyText, _microFormat!, new Rect(keyRect.Left + 6f, keyRect.Top + 2.5f, keyW - 10f, 14f), _mutedBrush!);

            // Title & desc
            _renderTarget.DrawText(c.Title, _sectionFormat!, new Rect(cx + 12f, cy + 43f, cardW - 24f, 18f), _textBrush!);
            _renderTarget.DrawText(c.Desc, _microFormat!, new Rect(cx + 12f, cy + 61f, cardW - 24f, 15f), c.IsAccent ? _purpleTextBrush! : _mutedBrush!);
        }

        // Status & quick maintenance strip
        float stripY = startY + cardH * 2f + gap + 12f;
        var stripRect = new RawRectF(padX, stripY, dipW - padX, stripY + 38f);
        _renderTarget!.FillRoundedRectangle(new RoundedRectangle(ToRectF(stripRect), 9f, 9f), _surfaceBrush!);
        _renderTarget.DrawRoundedRectangle(new RoundedRectangle(ToRectF(stripRect), 9f, 9f), _borderBrush!, 1f, null!);

        int total = _store.Count;
        int unstarred = _store.GetUnstarredCount();
        int starred = Math.Max(0, total - unstarred);
        int pins = PinWindow.ActiveCount;
        int notes = TextNotePinWindow.ActiveCount;
        string summary = $"库存 {total} 张（星标 {starred} · 临时 {unstarred}/{VaultStore.MaxUnstarredCount}） · 贴图 {pins} · 便签 {notes}";
        _renderTarget.DrawText(summary, _smallFormat!, new Rect(stripRect.Left + 12f, stripRect.Top + 11f, 340f, 16f), _textBrush!);

        DrawSmallPillButton("关闭全部贴图", HitKind.CloseAllPinsBtn, stripRect.Right - 96f, stripY + 7f, 86f, _hoveredKind == HitKind.CloseAllPinsBtn);
        DrawSmallPillButton("清理未星标", HitKind.ClearUnstarredBtn, stripRect.Right - 178f, stripY + 7f, 76f, _hoveredKind == HitKind.ClearUnstarredBtn);
        DrawSmallPillButton("打开目录", HitKind.OpenVaultDirBtn, stripRect.Right - 250f, stripY + 7f, 66f, _hoveredKind == HitKind.OpenVaultDirBtn);

        // Recent activity log
        float logTop = stripY + 50f;
        _renderTarget.DrawText("最近操作动态", _sectionFormat!, new Rect(padX, logTop, 120f, 18f), _textBrush!);
        DrawSmallPillButton("测试提示效果", HitKind.TestToastBtn, dipW - padX - 88f, logTop - 2f, 88f, _hoveredKind == HitKind.TestToastBtn, isAccent: true);

        float listTop = logTop + 24f;
        float listH = Math.Max(60f, bottomY - listTop - 10f);
        var listRect = new RawRectF(padX, listTop, dipW - padX, listTop + listH);
        _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(listRect), 9f, 9f), _surfaceBrush!);
        _renderTarget.DrawRoundedRectangle(new RoundedRectangle(ToRectF(listRect), 9f, 9f), _borderBrush!, 1f, null!);

        IReadOnlyList<FeedbackRecord> history = ActionFeedbackHub.GetRecentHistory(5);
        if (history.Count == 0)
        {
            _renderTarget.DrawText("暂无操作记录 — 每次截图、OCR、贴图、复制或修改设置都会在这里实时反馈。", _smallFormat!, new Rect(listRect.Left + 14f, listRect.Top + 16f, listRect.Right - listRect.Left - 28f, 36f), _mutedBrush!);
        }
        else
        {
            float rowY = listRect.Top + 8f;
            float rowH = Math.Min(28f, (listH - 14f) / 5f);
            for (int i = 0; i < history.Count; i++)
            {
                FeedbackRecord rec = history[i];
                ID2D1SolidColorBrush dotBrush = rec.Level switch
                {
                    FeedbackLevel.Success => _greenBrush!,
                    FeedbackLevel.Warning => _amberBrush!,
                    FeedbackLevel.Error => _roseBrush!,
                    FeedbackLevel.Stealth => _purpleBrush!,
                    _ => _blueTextBrush!
                };
                _renderTarget.FillEllipse(new Ellipse(new Vector2(listRect.Left + 16f, rowY + rowH * 0.5f), 3.5f, 3.5f), dotBrush);
                _renderTarget.DrawText(rec.Timestamp.ToString("HH:mm:ss"), _monoFormat!, new Rect(listRect.Left + 26f, rowY + 4f, 62f, 16f), _mutedBrush!);
                _renderTarget.DrawText(rec.Title, _smallFormat!, new Rect(listRect.Left + 92f, rowY + 4f, 148f, 16f), _textBrush!);
                if (!string.IsNullOrWhiteSpace(rec.Detail))
                {
                    _renderTarget.DrawText(rec.Detail, _microFormat!, new Rect(listRect.Left + 244f, rowY + 5f, listRect.Right - listRect.Left - 256f, 16f), _mutedBrush!);
                }
                rowY += rowH;
            }
        }
    }

    private void DrawHotkeysTab(float dipW, float topY, float bottomY)
    {
        const float padX = 18f;
        float y = topY + 14f;

        // Preset bar
        HotkeyPreset activePreset = _settings.GetPresetEnum();
        DrawPresetButton("默认 Alt 系", HotkeyPreset.AltDefault, HitKind.PresetAltBtn, padX, y, 106f, activePreset == HotkeyPreset.AltDefault);
        DrawPresetButton("避让 QQ/微信 (F1–F7)", HotkeyPreset.FunctionKeys, HitKind.PresetFnBtn, padX + 114f, y, 152f, activePreset == HotkeyPreset.FunctionKeys);
        DrawPresetButton("Ctrl+Shift 系", HotkeyPreset.CtrlShift, HitKind.PresetCtrlShiftBtn, padX + 274f, y, 112f, activePreset == HotkeyPreset.CtrlShift);
        DrawSmallPillButton("检测全部冲突", HitKind.CheckConflictsBtn, dipW - padX - 96f, y + 2f, 96f, _hoveredKind == HitKind.CheckConflictsBtn, isAccent: true);

        y += 38f;

        // Recording banner
        HotkeyAction? recordingAction = _hotkeyManager.RecordingAction;
        var bannerRect = new RawRectF(padX, y, dipW - padX, y + 32f);
        _renderTarget!.FillRoundedRectangle(
            new RoundedRectangle(ToRectF(bannerRect), 8f, 8f),
            recordingAction.HasValue ? _blueSoftBrush! : _surfaceBrush!);
        _renderTarget.DrawRoundedRectangle(
            new RoundedRectangle(ToRectF(bannerRect), 8f, 8f),
            recordingAction.HasValue ? _blueTextBrush! : _borderBrush!,
            1f,
            null!);

        if (recordingAction.HasValue)
        {
            string actName = HotkeyManager.GetActionDisplayName(recordingAction.Value);
            _renderTarget.DrawText($"正在录制「{actName}」新快捷键：请直接按下目标组合键（按 Esc 取消）", _smallFormat!, new Rect(bannerRect.Left + 12f, bannerRect.Top + 8f, 460f, 16f), _blueTextBrush!);
            DrawSmallPillButton("取消录制", HitKind.CancelRecordBtn, bannerRect.Right - 78f, y + 4f, 68f, _hoveredKind == HitKind.CancelRecordBtn);
        }
        else
        {
            _renderTarget.DrawText("点击任意行右侧「重新录制」后直接按键，支持组合键与 F1–F12，按 Esc 取消。", _smallFormat!, new Rect(bannerRect.Left + 12f, bannerRect.Top + 8f, dipW - padX * 2f - 24f, 16f), _mutedBrush!);
        }

        y += 42f;

        ReadOnlySpan<HotkeyAction> actions =
        [
            HotkeyAction.Capture,
            HotkeyAction.RepeatLastCapture,
            HotkeyAction.QuickOcr,
            HotkeyAction.PinAnything,
            HotkeyAction.TempVault,
            HotkeyAction.ToggleIncognito,
            HotkeyAction.OpenPanel
        ];

        float availH = Math.Max(220f, bottomY - y - 10f);
        float rowH = Math.Min(40f, (availH - (actions.Length - 1) * 6f) / actions.Length);

        for (int i = 0; i < actions.Length; i++)
        {
            HotkeyAction act = actions[i];
            var rowRect = new RawRectF(padX, y, dipW - padX, y + rowH);
            bool isRec = recordingAction == act;
            bool hasConflict = _hotkeyManager.TryGetConflict(act, out HotkeyConflictInfo conflict);

            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(rowRect), 8f, 8f), _surfaceBrush!);
            _renderTarget.DrawRoundedRectangle(
                new RoundedRectangle(ToRectF(rowRect), 8f, 8f),
                isRec ? _blueTextBrush! : (hasConflict ? _amberBrush! : _borderBrush!),
                isRec || hasConflict ? 1.2f : 1f,
                null!);

            _renderTarget.DrawText(HotkeyManager.GetActionDisplayName(act), _bodyFormat!, new Rect(rowRect.Left + 14f, rowRect.Top + 10f, 126f, 18f), _textBrush!);

            // Binding pill
            string keyStr = isRec ? "等待按键..." : _settings.Hotkeys.Get(act).FormatDisplay();
            var keyBox = new RawRectF(rowRect.Left + 148f, rowRect.Top + 7f, rowRect.Left + 266f, rowRect.Bottom - 7f);
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(keyBox), 6f, 6f), _headerBgBrush!);
            _renderTarget.DrawText(keyStr, _monoFormat!, new Rect(keyBox.Left + 10f, keyBox.Top + 5f, 102f, 16f), isRec ? _blueTextBrush! : _textBrush!);

            // Status / conflict text
            if (isRec)
            {
                _renderTarget.DrawText("录制中", _smallFormat!, new Rect(rowRect.Left + 280f, rowRect.Top + 11f, 260f, 16f), _blueTextBrush!);
            }
            else if (hasConflict)
            {
                _renderTarget.DrawText($"! {conflict.Description}", _microFormat!, new Rect(rowRect.Left + 280f, rowRect.Top + 12f, 278f, 16f), _amberBrush!);
            }
            else
            {
                _renderTarget.DrawText("✓ 已注册", _smallFormat!, new Rect(rowRect.Left + 280f, rowRect.Top + 11f, 120f, 16f), _greenBrush!);
            }

            var recBtn = new RawRectF(rowRect.Right - 84f, rowRect.Top + 7f, rowRect.Right - 10f, rowRect.Bottom - 7f);
            _hitRegions.Add(new HitRegion(HitKind.RecordHotkeyBtn, recBtn, act));
            bool hovered = _hoveredKind == HitKind.RecordHotkeyBtn && _hoveredAction == act;
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(recBtn), 6f, 6f), hovered ? _blueBrush! : _blueSoftBrush!);
            _renderTarget.DrawText("重新录制", _smallFormat!, new Rect(recBtn.Left + 13f, recBtn.Top + 4.5f, 54f, 16f), hovered ? _whiteBrush! : _blueTextBrush!);

            y += rowH + 6f;
        }
    }

    private void DrawPreferencesTab(float dipW, float topY, float bottomY)
    {
        const float padX = 18f;
        float y = topY + 14f;

        (string Title, string Desc, bool Value)[] items =
        [
            ("操作浮窗提示 (HUD)", "每次截图、OCR、贴图、复制及状态切换时，在屏幕顶部居中弹出轻量穿透提示", _settings.EnableActionHud),
            ("系统托盘气泡通知", "同步发送 Windows 原生托盘气泡通知（默认关闭，仅异常告警时兜底）", _settings.EnableTrayBalloon),
            ("右侧边缘悬停呼出临时库", "鼠标贴近屏幕右侧中部 300ms 自动滑出临时存放库", _settings.EdgeTriggerEnabled),
            ("自动收录剪贴板图片", "复制其他应用的图片时自动归档进临时存放库（无痕模式下暂停）", _settings.ClipboardAutoCapture),
            ("无痕模式（仅复制不落盘）", "开启后新截图仅写入剪贴板，不保存原图到磁盘", _settings.StealthMode),
            ("重启时自动清空未星标截图", "仅保留已星标锁定的截图，未星标临时截图在下次启动时清理", _settings.ClearUnstarredOnStartup),
            ("开机自启（普通用户权限）", "通过计划任务实现登录自启，保持与普通应用相同的 UIPI 权限以支持拖图", _autoStartEnabled)
        ];

        const float rowH = 42f;
        for (int i = 0; i < items.Length; i++)
        {
            var rowRect = new RawRectF(padX, y, dipW - padX, y + rowH);
            var item = items[i];
            bool hovered = _hoveredKind == HitKind.TogglePreference && _hoveredIndex == i;

            _renderTarget!.FillRoundedRectangle(new RoundedRectangle(ToRectF(rowRect), 8f, 8f), hovered ? _surfaceHoverBrush! : _surfaceBrush!);
            _renderTarget.DrawRoundedRectangle(new RoundedRectangle(ToRectF(rowRect), 8f, 8f), _borderBrush!, 1f, null!);

            _renderTarget.DrawText(item.Title, _sectionFormat!, new Rect(rowRect.Left + 14f, rowRect.Top + 6f, 460f, 18f), _textBrush!);
            _renderTarget.DrawText(item.Desc, _microFormat!, new Rect(rowRect.Left + 14f, rowRect.Top + 23f, 520f, 15f), _mutedBrush!);

            // Toggle switch
            var toggleRect = new RawRectF(rowRect.Right - 54f, rowRect.Top + 10f, rowRect.Right - 14f, rowRect.Top + 32f);
            _hitRegions.Add(new HitRegion(HitKind.TogglePreference, rowRect, Index: i));
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(toggleRect), 11f, 11f), item.Value ? _blueBrush! : _toggleOffBgBrush!);
            float knobCx = item.Value ? toggleRect.Right - 11f : toggleRect.Left + 11f;
            _renderTarget.FillEllipse(new Ellipse(new Vector2(knobCx, toggleRect.Top + 11f), 8f, 8f), _whiteBrush!);

            y += rowH + 6f;
        }

        // Bottom data & maintenance card
        float cardH = Math.Max(48f, bottomY - y - 10f);
        var dataCard = new RawRectF(padX, y + 4f, dipW - padX, y + 4f + cardH);
        _renderTarget!.FillRoundedRectangle(new RoundedRectangle(ToRectF(dataCard), 9f, 9f), _surfaceBrush!);
        _renderTarget.DrawRoundedRectangle(new RoundedRectangle(ToRectF(dataCard), 9f, 9f), _borderBrush!, 1f, null!);

        _renderTarget.DrawText("数据目录", _smallFormat!, new Rect(dataCard.Left + 14f, dataCard.Top + 10f, 70f, 16f), _mutedBrush!);
        _renderTarget.DrawText(AppPaths.RootDir, _monoFormat!, new Rect(dataCard.Left + 74f, dataCard.Top + 10f, 300f, 16f), _textBrush!);

        DrawSmallPillButton("打开目录", HitKind.OpenVaultDirBtn, dataCard.Right - 270f, dataCard.Top + 10f, 72f, _hoveredKind == HitKind.OpenVaultDirBtn);
        DrawSmallPillButton("恢复默认快捷键", HitKind.ResetDefaultHotkeysBtn, dataCard.Right - 192f, dataCard.Top + 10f, 102f, _hoveredKind == HitKind.ResetDefaultHotkeysBtn);
        DrawSmallPillButton("释放内存", HitKind.TrimMemoryBtn, dataCard.Right - 84f, dataCard.Top + 10f, 72f, _hoveredKind == HitKind.TrimMemoryBtn);
    }

    private void DrawFooter(float dipW, float y)
    {
        _renderTarget!.DrawLine(new Vector2(0f, y + 0.5f), new Vector2(dipW, y + 0.5f), _dividerBrush!, 1f, null);
        string panelKey = _settings.Hotkeys.OpenPanel.FormatDisplay();
        _renderTarget.DrawText($"快捷键 {panelKey} 随时呼出/收起此面板 · 点击托盘图标亦可直达", _microFormat!, new Rect(18f, y + 8f, 460f, 16f), _mutedBrush!);

        var exitRect = new RawRectF(dipW - 110f, y + 4f, dipW - 14f, y + FooterHeight - 4f);
        _hitRegions.Add(new HitRegion(HitKind.ExitAppBtn, exitRect));
        bool hovered = _hoveredKind == HitKind.ExitAppBtn;
        if (hovered)
        {
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(exitRect), 6f, 6f), _roseSoftBrush!);
        }
        _renderTarget.DrawText("退出 SnapVault", _microFormat!, new Rect(exitRect.Left + 10f, exitRect.Top + 4f, 84f, 14f), hovered ? _roseBrush! : _mutedBrush!);
    }

    private void DrawPresetButton(string label, HotkeyPreset preset, HitKind kind, float x, float y, float w, bool active)
    {
        var rect = new RawRectF(x, y, x + w, y + 28f);
        _hitRegions.Add(new HitRegion(kind, rect));
        bool hovered = _hoveredKind == kind;
        _renderTarget!.FillRoundedRectangle(
            new RoundedRectangle(ToRectF(rect), 7f, 7f),
            active ? _blueSoftBrush! : (hovered ? _surfaceHoverBrush! : _surfaceBrush!));
        _renderTarget.DrawRoundedRectangle(
            new RoundedRectangle(ToRectF(rect), 7f, 7f),
            active ? _blueTextBrush! : _borderBrush!,
            1f,
            null!);
        _renderTarget.DrawText(label, _smallFormat!, new Rect(rect.Left + 12f, rect.Top + 6f, w - 16f, 16f), active ? _blueTextBrush! : _textBrush!);
    }

    private void DrawSmallPillButton(string label, HitKind kind, float x, float y, float w, bool hovered, bool isAccent = false)
    {
        var rect = new RawRectF(x, y, x + w, y + 24f);
        _hitRegions.Add(new HitRegion(kind, rect));
        ID2D1SolidColorBrush bg = isAccent
            ? (hovered ? _blueBrush! : _blueSoftBrush!)
            : (hovered ? _surfaceHoverBrush! : _headerBgBrush!);
        ID2D1SolidColorBrush fg = isAccent
            ? (hovered ? _whiteBrush! : _blueTextBrush!)
            : _textBrush!;
        _renderTarget!.FillRoundedRectangle(new RoundedRectangle(ToRectF(rect), 6f, 6f), bg);
        _renderTarget.DrawRoundedRectangle(new RoundedRectangle(ToRectF(rect), 6f, 6f), _borderBrush!, 0.8f, null!);
        _renderTarget.DrawText(label, _microFormat!, new Rect(rect.Left + 8f, rect.Top + 5f, w - 12f, 14f), fg);
    }

    private void DrawBrandIcon(float cx, float cy)
    {
        _renderTarget!.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 8f, cy - 8f, 16f, 16f), 4f, 4f), _blueTextBrush!, 1.5f, null!);
        _renderTarget.DrawEllipse(new Ellipse(new Vector2(cx, cy), 3.2f, 3.2f), _blueBrush!, 1.6f, null);
    }

    private static RectangleF ToRectF(RawRectF r) =>
        new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    private void CreateDirect2DResources()
    {
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory>();
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();

        _titleFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.SemiBold, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 14.0f, "zh-CN");
        _sectionFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.SemiBold, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 12.5f, "zh-CN");
        _bodyFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 12.0f, "zh-CN");
        _smallFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 11.0f, "zh-CN");
        _smallFormat.WordWrapping = WordWrapping.NoWrap;
        _microFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 10.0f, "zh-CN");
        _microFormat.WordWrapping = WordWrapping.NoWrap;
        _monoFormat = _dwriteFactory.CreateTextFormat("Consolas", null, FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 11.0f, "en-US");
        _monoFormat.WordWrapping = WordWrapping.NoWrap;

        RecreateRenderTarget();
    }

    private void RecreateRenderTarget()
    {
        DisposeRenderTargetResources();
        if (_d2dFactory is null || _hwnd == 0) return;

        int w = Math.Max(1, _clientPixelW > 0 ? _clientPixelW : LogicalWidth);
        int h = Math.Max(1, _clientPixelH > 0 ? _clientPixelH : LogicalHeight);

        var rtProps = new RenderTargetProperties(
            RenderTargetType.Default,
            new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            _dpi,
            _dpi,
            RenderTargetUsage.None,
            Vortice.Direct2D1.FeatureLevel.Default);

        var hwndProps = new HwndRenderTargetProperties
        {
            Hwnd = _hwnd,
            PixelSize = new SizeI(w, h),
            PresentOptions = PresentOptions.None
        };

        _renderTarget = _d2dFactory.CreateHwndRenderTarget(rtProps, hwndProps);
        _acrylicBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(22 / 255f, 24 / 255f, 30 / 255f, 0.84f));
        _headerBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.045f));
        _surfaceBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.04f));
        _surfaceHoverBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.09f));
        _borderBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.10f));
        _dividerBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.08f));
        _textBrush = _renderTarget.CreateSolidColorBrush(new Color4(244 / 255f, 244 / 255f, 245 / 255f, 1.0f));
        _mutedBrush = _renderTarget.CreateSolidColorBrush(new Color4(161 / 255f, 161 / 255f, 170 / 255f, 1.0f));
        _whiteBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 1.0f));
        _blueBrush = _renderTarget.CreateSolidColorBrush(new Color4(59 / 255f, 130 / 255f, 246 / 255f, 1.0f));
        _blueSoftBrush = _renderTarget.CreateSolidColorBrush(new Color4(59 / 255f, 130 / 255f, 246 / 255f, 0.22f));
        _blueTextBrush = _renderTarget.CreateSolidColorBrush(new Color4(96 / 255f, 165 / 255f, 250 / 255f, 1.0f));
        _greenBrush = _renderTarget.CreateSolidColorBrush(new Color4(16 / 255f, 185 / 255f, 129 / 255f, 1.0f));
        _greenSoftBrush = _renderTarget.CreateSolidColorBrush(new Color4(16 / 255f, 185 / 255f, 129 / 255f, 0.18f));
        _amberBrush = _renderTarget.CreateSolidColorBrush(new Color4(251 / 255f, 191 / 255f, 36 / 255f, 1.0f));
        _amberSoftBrush = _renderTarget.CreateSolidColorBrush(new Color4(245 / 255f, 158 / 255f, 11 / 255f, 0.20f));
        _purpleBrush = _renderTarget.CreateSolidColorBrush(new Color4(168 / 255f, 85 / 255f, 247 / 255f, 1.0f));
        _purpleSoftBrush = _renderTarget.CreateSolidColorBrush(new Color4(168 / 255f, 85 / 255f, 247 / 255f, 0.20f));
        _purpleTextBrush = _renderTarget.CreateSolidColorBrush(new Color4(216 / 255f, 180 / 255f, 254 / 255f, 1.0f));
        _roseBrush = _renderTarget.CreateSolidColorBrush(new Color4(251 / 255f, 113 / 255f, 133 / 255f, 1.0f));
        _roseSoftBrush = _renderTarget.CreateSolidColorBrush(new Color4(244 / 255f, 63 / 255f, 94 / 255f, 0.20f));
        _toggleOffBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.18f));
    }

    private void ResizeRenderTarget()
    {
        if (_renderTarget is not null && _clientPixelW > 0 && _clientPixelH > 0)
        {
            _renderTarget.Resize(new SizeI(_clientPixelW, _clientPixelH));
        }
    }

    private void DisposeRenderTargetResources()
    {
        _toggleOffBgBrush?.Dispose();
        _roseSoftBrush?.Dispose();
        _roseBrush?.Dispose();
        _purpleTextBrush?.Dispose();
        _purpleSoftBrush?.Dispose();
        _purpleBrush?.Dispose();
        _amberSoftBrush?.Dispose();
        _amberBrush?.Dispose();
        _greenSoftBrush?.Dispose();
        _greenBrush?.Dispose();
        _blueTextBrush?.Dispose();
        _blueSoftBrush?.Dispose();
        _blueBrush?.Dispose();
        _whiteBrush?.Dispose();
        _mutedBrush?.Dispose();
        _textBrush?.Dispose();
        _dividerBrush?.Dispose();
        _borderBrush?.Dispose();
        _surfaceHoverBrush?.Dispose();
        _surfaceBrush?.Dispose();
        _headerBgBrush?.Dispose();
        _acrylicBgBrush?.Dispose();
        _renderTarget?.Dispose();
        _renderTarget = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isVisible = false;

        _store.ItemsChanged -= RequestRefresh;
        _hotkeyManager.StateChanged -= RequestRefresh;
        ActionFeedbackHub.HistoryChanged -= RequestRefresh;

        CancelDrag();
        if (_hwnd != 0)
        {
            Win32.DestroyWindow(_hwnd);
            _hwnd = 0;
        }

        DisposeRenderTargetResources();
        _monoFormat?.Dispose();
        _microFormat?.Dispose();
        _smallFormat?.Dispose();
        _bodyFormat?.Dispose();
        _sectionFormat?.Dispose();
        _titleFormat?.Dispose();
        _dwriteFactory?.Dispose();
        _d2dFactory?.Dispose();
    }

    internal static bool RunRenderSmokeTest(
        VaultStore store,
        HotkeyManager hotkeyManager,
        AppSettings settings,
        out string detail)
    {
        ControlPanelWindow? panel = null;
        try
        {
            panel = new ControlPanelWindow(store, hotkeyManager, settings);
            panel.EnsureWindowCreated();
            panel.PositionWindow();
            panel._isVisible = true;

            panel._activeTab = PanelTab.Workspace;
            panel.Render();
            panel._activeTab = PanelTab.Hotkeys;
            panel.Render();
            panel._activeTab = PanelTab.Preferences;
            panel.Render();

            panel._isDragging = true;
            panel.HandleMessage(panel._hwnd, Win32.WM_KILLFOCUS, 0, 0);

            bool ok = panel._clientPixelW > 0 && panel._clientPixelH > 0 && !panel.IsDragging;
            detail = $"ControlPanel {panel._clientPixelW}x{panel._clientPixelH} 3-tab render OK, AntiStick={!panel.IsDragging}";
            return ok;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
        finally
        {
            panel?.Dispose();
        }
    }
}
