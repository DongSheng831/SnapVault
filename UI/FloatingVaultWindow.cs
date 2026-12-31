using System.Diagnostics;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using SnapVault.Capture;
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

internal sealed unsafe class FloatingVaultWindow : IDisposable
{
    private const string WindowClassName = "SnapVault_FloatingVaultIsland";
    private const int LogicalWidth = 320;
    private const int EdgeHotZoneWidthPx = 2;
    private const long EdgeDwellMs = 300;

    // Layout proportions matching docs/snapvault.html
    private const float TopBarHeight = 44f;         // h-11
    private const float IncognitoBannerHeight = 26f;
    private const float QuickFilterHeight = 28f;
    private const float CardListPadding = 10f;      // p-2.5
    private const float CardWidth = 300f;           // 320 - 10*2
    private const float CardGap = 10f;              // space-y-2.5
    private const float CardMaxImgHeight = 168f;    // max-h-[168px]
    private const float CardMinImgHeight = 84f;
    private const float OcrSnippetHeight = 20f;
    private const float MultiSelectBarHeight = 38f;
    private const float FooterHeight = 28f;         // h-7
    private const float UndoBarHeight = 36f;
    private const float StackLayerExtraHeight = 8f;
    private const float StackExpandedHeaderHeight = 26f;

    private const nuint UndoRefreshTimerId = 0x5101;
    private const uint WM_APP_REFRESH_ITEMS = Win32.WM_APP + 20;
    private const uint WM_APP_RELEASE_BITMAPS = Win32.WM_APP + 21;

    private const uint CmdCopy = 5001;
    private const uint CmdPinCard = 5002;
    private const uint CmdOcrCard = 5003;
    private const uint CmdSecondaryEdit = 5004;
    private const uint CmdCleanShare = 5005;
    private const uint CmdRevealExplorer = 5006;
    private const uint CmdToggleStar = 5007;
    private const uint CmdStitchHoriz = 5008;
    private const uint CmdStitchVert = 5009;
    private const uint CmdDelete = 5010;
    private const uint CmdUndoDelete = 5011;

    private enum QuickFilterMode
    {
        All = 0,
        Starred = 1,
        OcrText = 2
    }

    private enum HitKind
    {
        None = 0,
        SearchBox,
        ClearSearchBtn,
        StarFilterBtn,
        IncognitoToggleBtn,
        PinPanelBtn,
        OpenControlPanelBtn,
        IncognitoCloseBtn,
        QuickFilterAllBtn,
        QuickFilterStarBtn,
        QuickFilterOcrBtn,
        StitchHorizBtn,
        StitchVertBtn,
        StitchClearBtn,
        ClearUnstarredBtn,
        UndoBtn,
        CardSelectCheckBtn,
        CardStarBtn,
        CardActionPinBtn,
        CardActionOcrBtn,
        CardActionCleanShareBtn,
        CardActionCopyBtn,
        Card,
        StackCard,
        StackQuickStepsBtn,
        StackHeaderCollapseBtn
    }

    private readonly record struct HitRegion(HitKind Kind, RawRectF Bounds, string? ItemId = null);

    // Strong static delegate reference so GC never collects WndProc.
    private static readonly Win32.WndProcDelegate s_wndProc = StaticWndProc;
    private static readonly nint s_wndProcPtr = Marshal.GetFunctionPointerForDelegate(s_wndProc);
    private static FloatingVaultWindow? s_activeInstance;
    private static bool s_classRegistered;

    private readonly VaultStore _store;
    private readonly ClipboardDragHelper _clipboardHelper;
    private readonly AppSettings _settings;

    private nint _hwnd;
    private float _dpi = 96f;
    private int _clientPixelW;
    private int _clientPixelH;
    private bool _isVisible;
    private bool _isDraggingOut;
    private bool _contextMenuOpen;
    private bool _disposed;

    // Edge trigger state
    private long _edgeHoverStartTick;
    private int _edgeHoverAnchorY;
    private long _lastShowTick;
    private bool _edgeRequireRearm;

    // Direct2D / DirectWrite resources
    private ID2D1Factory? _d2dFactory;
    private IDWriteFactory? _dwriteFactory;
    private ID2D1HwndRenderTarget? _renderTarget;
    private ID2D1SolidColorBrush? _acrylicBgBrush;
    private ID2D1SolidColorBrush? _outerBorderBrush;
    private ID2D1SolidColorBrush? _topHairlineBrush;
    private ID2D1SolidColorBrush? _dividerBrush;
    private ID2D1SolidColorBrush? _searchBgBrush;
    private ID2D1SolidColorBrush? _cardBgBrush;
    private ID2D1SolidColorBrush? _cardHoverBorderBrush;
    private ID2D1SolidColorBrush? _cardSelectedBorderBrush;
    private ID2D1SolidColorBrush? _blueBrush;
    private ID2D1SolidColorBrush? _blueSoftBrush;
    private ID2D1SolidColorBrush? _blueTextBrush;
    private ID2D1SolidColorBrush? _indigoBrush;
    private ID2D1SolidColorBrush? _amberBrush;
    private ID2D1SolidColorBrush? _amberSoftBrush;
    private ID2D1SolidColorBrush? _purpleBrush;
    private ID2D1SolidColorBrush? _purpleSoftBrush;
    private ID2D1SolidColorBrush? _purpleTextBrush;
    private ID2D1SolidColorBrush? _purpleBorderBrush;
    private ID2D1SolidColorBrush? _roseBrush;
    private ID2D1SolidColorBrush? _textBrush;
    private ID2D1SolidColorBrush? _mutedBrush;
    private ID2D1SolidColorBrush? _whiteBrush;
    private ID2D1SolidColorBrush? _overlayPillBrush;
    private ID2D1SolidColorBrush? _capsuleBgBrush;
    private ID2D1SolidColorBrush? _snippetBgBrush;
    private ID2D1SolidColorBrush? _btnHoverBrush;
    private IDWriteTextFormat? _bodyFormat;
    private IDWriteTextFormat? _smallFormat;
    private IDWriteTextFormat? _microFormat;
    private IDWriteTextFormat? _monoMicroFormat;

    private readonly Dictionary<string, ID2D1Bitmap> _thumbCache = new(StringComparer.Ordinal);
    private readonly List<HitRegion> _hitRegions = [];

    // UI state
    private IReadOnlyList<CaptureIndexEntry> _visibleEntries = [];
    private List<VaultCardDisplayItem> _displayItems = [];
    private readonly HashSet<string> _expandedStackKeys = new(StringComparer.Ordinal);
    private string _searchQuery = string.Empty;
    private bool _isSearchFocused;
    private bool _suppressNextChar;
    private bool _starFilterOnly;
    private QuickFilterMode _quickFilter = QuickFilterMode.All;
    private bool _isVaultPinned;
    private readonly List<string> _selectedIds = [];
    private float _scrollOffset;
    private float _maxScroll;
    private string? _hoveredCardId;
    private HitKind _hoveredKind;
    private string _toastText = string.Empty;
    private long _toastExpireTick;

    // Mouse / drag tracking
    private bool _pointerDownOnCard;
    private string _pressedCardId = string.Empty;
    private Win32.POINT _downScreenPt;
    private bool _trackingMouseLeave;

    internal event Action<CaptureIndexEntry>? SecondaryEditRequested;
    internal event Action<CaptureIndexEntry>? PinCardRequested;
    internal event Action<CaptureIndexEntry>? OcrCopyRequested;
    internal event Action<bool>? StealthModeChanged;
    internal event Action? OpenControlPanelRequested;

    internal bool IsVisible => _isVisible && _hwnd != 0 && !_disposed;
    internal int CachedBitmapCount => _thumbCache.Count;

    internal FloatingVaultWindow(VaultStore store, ClipboardDragHelper clipboardHelper, AppSettings settings)
    {
        _store = store;
        _clipboardHelper = clipboardHelper;
        _settings = settings;

        _store.ItemsChanged += OnStoreItemsChanged;
        _store.UndoStateChanged += OnStoreUndoChanged;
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
            Hide();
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
        PositionOnActiveMonitorRight();

        _isVisible = true;
        _lastShowTick = Environment.TickCount64;
        DwmBackdrop.SetWindowOpacityPercent(_hwnd, 1.0f, restoreAcrylicWhenOpaque: true);
        RefreshFilteredEntries(resetScroll: false);

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_SHOWWINDOW);
        Win32.SetForegroundWindow(_hwnd);
        Win32.SetFocus(_hwnd);

        if (_store.HasPendingUndo(out _, out _))
        {
            Win32.SetTimer(_hwnd, UndoRefreshTimerId, 100, 0);
        }

        Win32.InvalidateRect(_hwnd, null, false);
    }

    internal void Hide()
    {
        if (_hwnd == 0 || !_isVisible)
        {
            return;
        }

        _isVisible = false;
        _isSearchFocused = false;
        _pointerDownOnCard = false;
        _pressedCardId = string.Empty;
        _hoveredCardId = null;
        _hoveredKind = HitKind.None;

        Win32.KillTimer(_hwnd, UndoRefreshTimerId);
        DwmBackdrop.SetWindowOpacityPercent(_hwnd, 1.0f, restoreAcrylicWhenOpaque: true);
        Win32.ShowWindow(_hwnd, Win32.SW_HIDE);

        nint hwnd = _hwnd;
        MemoryTrimmer.ScheduleTrimAfterHide(() =>
        {
            if (hwnd != 0 && !_isVisible && !_disposed)
            {
                Win32.SendMessageW(hwnd, WM_APP_RELEASE_BITMAPS, 0, 0);
            }
        }, delayMs: 2000);
    }

    internal void PollEdgeTrigger(bool isCaptureActive)
    {
        if (_disposed || isCaptureActive || _isDraggingOut)
        {
            _edgeHoverStartTick = 0;
            return;
        }

        if (IsVisible)
        {
            _edgeHoverStartTick = 0;
            if (!_isVaultPinned &&
                !_isDraggingOut &&
                !_contextMenuOpen &&
                Environment.TickCount64 - _lastShowTick > 250)
            {
                bool anyDown =
                    (Win32.GetAsyncKeyState((int)Win32.VK_LBUTTON) & 0x8000) != 0 ||
                    (Win32.GetAsyncKeyState((int)Win32.VK_RBUTTON) & 0x8000) != 0 ||
                    (Win32.GetAsyncKeyState((int)Win32.VK_MBUTTON) & 0x8000) != 0;
                if (anyDown &&
                    Win32.GetCursorPos(out Win32.POINT curPt) &&
                    Win32.GetWindowRect(_hwnd, out Win32.RECT winRect) &&
                    (curPt.X < winRect.Left || curPt.X >= winRect.Right || curPt.Y < winRect.Top || curPt.Y >= winRect.Bottom))
                {
                    Hide();
                }
            }
            return;
        }

        if (!_settings.EdgeTriggerEnabled)
        {
            _edgeHoverStartTick = 0;
            return;
        }

        if (!Win32.GetCursorPos(out Win32.POINT pt))
        {
            _edgeHoverStartTick = 0;
            return;
        }

        nint hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = (uint)sizeof(Win32.MONITORINFO) };
        if (!Win32.GetMonitorInfoW(hMon, ref mi))
        {
            _edgeHoverStartTick = 0;
            return;
        }

        bool anyButtonDown =
            (Win32.GetAsyncKeyState((int)Win32.VK_LBUTTON) & 0x8000) != 0 ||
            (Win32.GetAsyncKeyState((int)Win32.VK_RBUTTON) & 0x8000) != 0 ||
            (Win32.GetAsyncKeyState((int)Win32.VK_MBUTTON) & 0x8000) != 0;

        bool fullscreenActive = IsFullscreenOrNotificationSuppressed(mi.rcMonitor);
        bool inHotZone = IsPointInRightMiddleHotZone(pt, mi.rcMonitor);

        if (!inHotZone)
        {
            _edgeRequireRearm = false;
            _edgeHoverStartTick = 0;
            return;
        }

        if (_edgeRequireRearm)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (anyButtonDown || fullscreenActive)
        {
            _edgeHoverStartTick = 0;
            return;
        }

        if (_edgeHoverStartTick == 0)
        {
            _edgeHoverStartTick = now;
            _edgeHoverAnchorY = pt.Y;
            return;
        }

        // Prevent accidental trigger while scrolling or sliding vertically along a maximized window's right edge.
        if (Math.Abs(pt.Y - _edgeHoverAnchorY) > 10)
        {
            _edgeHoverStartTick = now;
            _edgeHoverAnchorY = pt.Y;
            return;
        }

        if (EvaluateEdgeTriggerGuards(pt, mi.rcMonitor, anyButtonDown, fullscreenActive, _edgeHoverStartTick, now))
        {
            _edgeHoverStartTick = 0;
            _edgeRequireRearm = true;
            Show();
        }
    }

    internal static bool IsPointInRightMiddleHotZone(Win32.POINT pt, Win32.RECT monitorRect)
    {
        if (monitorRect.Width <= 0 || monitorRect.Height <= 0)
        {
            return false;
        }

        bool nearRightEdge = pt.X >= monitorRect.Right - EdgeHotZoneWidthPx && pt.X <= monitorRect.Right;
        if (!nearRightEdge)
        {
            return false;
        }

        float relY = (pt.Y - monitorRect.Top) / (float)monitorRect.Height;
        return relY >= 0.30f && relY <= 0.70f;
    }

    internal static bool EvaluateEdgeTriggerGuards(
        Win32.POINT cursorPt,
        Win32.RECT monitorRect,
        bool anyMouseButtonDown,
        bool fullscreenOrGameActive,
        long hoverStartTick,
        long currentTick)
    {
        if (anyMouseButtonDown || fullscreenOrGameActive || hoverStartTick <= 0)
        {
            return false;
        }

        if (!IsPointInRightMiddleHotZone(cursorPt, monitorRect))
        {
            return false;
        }

        return (currentTick - hoverStartTick) >= EdgeDwellMs;
    }

    private static bool IsFullscreenOrNotificationSuppressed(Win32.RECT monitorRect)
    {
        if (Win32.SHQueryUserNotificationState(out int quns) == 0)
        {
            if (quns is Win32.QUNS_BUSY or Win32.QUNS_RUNNING_D3D_FULL_SCREEN or Win32.QUNS_PRESENTATION_MODE)
            {
                return true;
            }
        }

        nint fg = Win32.GetForegroundWindow();
        if (fg == 0)
        {
            return false;
        }

        Win32.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == Win32.GetCurrentProcessId())
        {
            return false;
        }

        char* clsBuf = stackalloc char[64];
        int clsLen = Win32.GetClassNameW(fg, clsBuf, 64);
        if (clsLen > 0)
        {
            ReadOnlySpan<char> cls = new(clsBuf, clsLen);
            if (cls.SequenceEqual("Progman") || cls.SequenceEqual("WorkerW") || cls.SequenceEqual("Shell_TrayWnd"))
            {
                return false;
            }
        }

        nint style = Win32.GetWindowLongPtrW(fg, Win32.GWL_STYLE);
        if ((style & (nint)Win32.WS_CAPTION) != 0)
        {
            return false;
        }

        if (Win32.GetWindowRect(fg, out Win32.RECT fgRect))
        {
            return fgRect.Left <= monitorRect.Left &&
                   fgRect.Top <= monitorRect.Top &&
                   fgRect.Right >= monitorRect.Right &&
                   fgRect.Bottom >= monitorRect.Bottom;
        }

        return false;
    }

    internal static bool RunPhase4RenderSmokeTest(
        VaultStore store,
        ClipboardDragHelper helper,
        AppSettings settings,
        out string detail)
    {
        FloatingVaultWindow? win = null;
        try
        {
            win = new FloatingVaultWindow(store, helper, settings);
            win.EnsureWindowCreated();
            win.PositionOnActiveMonitorRight();
            win.RefreshFilteredEntries(resetScroll: true);
            win._isVisible = true;
            if (win._displayItems.Count > 0)
            {
                VaultCardDisplayItem first = win._displayItems[0];
                win._hoveredCardId = first.IsStack ? first.StackKey : first.PrimaryEntry.Id;
            }
            win.Render();

            for (int i = 0; i < win._displayItems.Count; i++)
            {
                if (win._displayItems[i].IsStack)
                {
                    win._expandedStackKeys.Add(win._displayItems[i].StackKey);
                    win.Render();
                    win._expandedStackKeys.Remove(win._displayItems[i].StackKey);
                    break;
                }
            }

            DwmBackdrop.SetWindowOpacityPercent(win._hwnd, 0.15f, restoreAcrylicWhenOpaque: true);
            DwmBackdrop.SetWindowOpacityPercent(win._hwnd, 1.0f, restoreAcrylicWhenOpaque: true);

            int cachedBefore = win.CachedBitmapCount;
            win.ReleaseAllThumbnailBitmaps();
            int cachedAfter = win.CachedBitmapCount;

            detail = $"Acrylic D2D island {win._clientPixelW}x{win._clientPixelH} rendered {win._visibleEntries.Count} cards, thumbCache {cachedBefore}->{cachedAfter}";
            return win._clientPixelW > 0 && win._clientPixelH > 0 && cachedAfter == 0;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
        finally
        {
            win?.Dispose();
        }
    }

    private void EnsureWindowCreated()
    {
        if (_hwnd != 0) return;

        nint hInstance = Win32.GetModuleHandleW(null);
        EnsureWindowClassRegistered(hInstance);
        s_activeInstance = this;

        _hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW,
            WindowClassName,
            "SnapVault",
            Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN,
            0, 0, LogicalWidth, 640,
            0, 0, hInstance, 0);

        if (_hwnd == 0)
        {
            s_activeInstance = null;
            throw new InvalidOperationException($"Failed to create FloatingVaultWindow (error {Marshal.GetLastWin32Error()}).");
        }

        DwmBackdrop.EnableAcrylic(_hwnd, darkMode: true, roundedCorners: true);
        DwmBackdrop.SetWindowOpacityPercent(_hwnd, 1.0f);
        CreateDirect2DResources();
    }

    private void PositionOnActiveMonitorRight()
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

        // Match docs/snapvault.html: fixed right-3 top-3 bottom-12 w-[320px]
        int pixelW = Math.Max(280, (int)MathF.Round(LogicalWidth * scale));
        int margin = (int)MathF.Round(12 * scale);
        int pixelH = Math.Clamp(work.Height - margin * 2, (int)MathF.Round(360 * scale), (int)MathF.Round(960 * scale));
        int x = work.Right - pixelW - margin;
        int y = work.Top + margin;

        _clientPixelW = pixelW;
        _clientPixelH = pixelH;

        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, x, y, pixelW, pixelH, Win32.SWP_NOACTIVATE);
        ResizeRenderTarget();
    }

    private static void EnsureWindowClassRegistered(nint hInstance)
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
            FloatingVaultWindow? instance = s_activeInstance;
            if (instance is not null && (instance._hwnd == 0 || instance._hwnd == hWnd))
            {
                return instance.HandleMessage(hWnd, msg, wParam, lParam);
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("FloatingVault", $"StaticWndProc(msg=0x{msg:X})", ex);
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
                PositionOnActiveMonitorRight();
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
                _hoveredCardId = null;
                _hoveredKind = HitKind.None;
                Win32.InvalidateRect(hWnd, null, false);
                return 0;

            case Win32.WM_LBUTTONDOWN:
                OnLeftButtonDown(lParam);
                return 0;

            case Win32.WM_LBUTTONUP:
                OnLeftButtonUp(lParam);
                return 0;

            case Win32.WM_LBUTTONDBLCLK:
                OnLeftButtonDoubleClick(lParam);
                return 0;

            case Win32.WM_RBUTTONUP:
                OnRightButtonUp(lParam);
                return 0;

            case Win32.WM_MOUSEWHEEL:
                OnMouseWheel((short)((wParam >> 16) & 0xFFFF));
                return 0;

            case Win32.WM_SETCURSOR:
                if ((lParam.ToInt64() & 0xFFFF) == 1)
                {
                    nint cursorId = _hoveredKind switch
                    {
                        HitKind.SearchBox => Win32.IDC_IBEAM,
                        HitKind.None => Win32.IDC_ARROW,
                        _ => Win32.IDC_HAND
                    };
                    Win32.SetCursor(Win32.LoadCursorW(0, cursorId));
                    return 1;
                }
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);

            case Win32.WM_SYSKEYDOWN:
            case Win32.WM_SYSKEYUP:
            case Win32.WM_SYSCHAR:
                return 0;

            case Win32.WM_SYSCOMMAND:
                if ((wParam & 0xFFF0) == Win32.SC_KEYMENU)
                {
                    return 0;
                }
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);

            case Win32.WM_CHAR:
                OnChar((char)wParam);
                return 0;

            case Win32.WM_KEYDOWN:
                OnKeyDown((uint)wParam);
                return 0;

            case Win32.WM_ACTIVATE:
                if ((wParam & 0xFFFF) == Win32.WA_INACTIVE)
                {
                    _pointerDownOnCard = false;
                    _pressedCardId = string.Empty;
                    if (!_isVaultPinned && !_isDraggingOut && !_contextMenuOpen && _isVisible)
                    {
                        Hide();
                    }
                }
                return 0;

            case Win32.WM_KILLFOCUS:
            case Win32.WM_CAPTURECHANGED:
            case Win32.WM_CANCELMODE:
                _pointerDownOnCard = false;
                _pressedCardId = string.Empty;
                return 0;

            case Win32.WM_TIMER:
                if (wParam == UndoRefreshTimerId)
                {
                    if (!_store.HasPendingUndo(out _, out _))
                    {
                        Win32.KillTimer(hWnd, UndoRefreshTimerId);
                    }
                    if (_isVisible)
                    {
                        Win32.InvalidateRect(hWnd, null, false);
                    }
                }
                return 0;

            case WM_APP_REFRESH_ITEMS:
                if (_isVisible)
                {
                    RefreshFilteredEntries(resetScroll: false);
                    if (_store.HasPendingUndo(out _, out _))
                    {
                        Win32.SetTimer(hWnd, UndoRefreshTimerId, 100, 0);
                    }
                    Win32.InvalidateRect(hWnd, null, false);
                }
                return 0;

            case WM_APP_RELEASE_BITMAPS:
                if (!_isVisible)
                {
                    ReleaseAllThumbnailBitmaps();
                }
                return 0;

            case Win32.WM_DESTROY:
                ReleaseAllThumbnailBitmaps();
                _hwnd = 0;
                if (ReferenceEquals(s_activeInstance, this))
                {
                    s_activeInstance = null;
                }
                return 0;

            default:
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private void OnStoreItemsChanged()
    {
        if (_hwnd != 0 && !_disposed)
        {
            Win32.PostMessageW(_hwnd, WM_APP_REFRESH_ITEMS, 0, 0);
        }
    }

    private void OnStoreUndoChanged(string _)
    {
        if (_hwnd != 0 && !_disposed)
        {
            Win32.PostMessageW(_hwnd, WM_APP_REFRESH_ITEMS, 0, 0);
        }
    }

    private void RefreshFilteredEntries(bool resetScroll)
    {
        bool starredOnly = _starFilterOnly || _quickFilter == QuickFilterMode.Starred;
        bool ocrOnly = _quickFilter == QuickFilterMode.OcrText;
        _visibleEntries = _store.Search(_searchQuery, starredOnly, ocrOnly);
        _displayItems = IndexSerializer.BuildSmartSessionStacks(_visibleEntries);

        if (resetScroll)
        {
            _scrollOffset = 0f;
        }
        var validSet = new HashSet<string>(_visibleEntries.Select(e => e.Id), StringComparer.Ordinal);
        _selectedIds.RemoveAll(id => !validSet.Contains(id));

        var validStacks = new HashSet<string>(
            _displayItems.Where(d => d.IsStack).Select(d => d.StackKey),
            StringComparer.Ordinal);
        _expandedStackKeys.RemoveWhere(k => !validStacks.Contains(k));

        PruneStaleThumbnailBitmaps();
    }

    internal void InvalidateThumbnail(string entryId)
    {
        if (string.IsNullOrEmpty(entryId)) return;
        if (_thumbCache.Remove(entryId, out ID2D1Bitmap? bmp))
        {
            bmp.Dispose();
        }
        if (IsVisible)
        {
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private void PruneStaleThumbnailBitmaps()
    {
        if (_thumbCache.Count == 0) return;

        IReadOnlyList<CaptureIndexEntry> allEntries = _store.GetAllEntries();
        var liveIds = new HashSet<string>(allEntries.Count, StringComparer.Ordinal);
        for (int i = 0; i < allEntries.Count; i++)
        {
            liveIds.Add(allEntries[i].Id);
        }

        List<string>? toRemove = null;
        foreach (string id in _thumbCache.Keys)
        {
            if (!liveIds.Contains(id))
            {
                toRemove ??= [];
                toRemove.Add(id);
            }
        }

        if (toRemove is null) return;
        for (int i = 0; i < toRemove.Count; i++)
        {
            if (_thumbCache.Remove(toRemove[i], out ID2D1Bitmap? bmp))
            {
                bmp.Dispose();
            }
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

        if (_pointerDownOnCard && !string.IsNullOrEmpty(_pressedCardId))
        {
            bool leftDown = (wParam & Win32.MK_LBUTTON) != 0;
            if (!leftDown)
            {
                _pointerDownOnCard = false;
                _pressedCardId = string.Empty;
                if (Win32.GetCapture() == _hwnd) Win32.ReleaseCapture();
            }
            else if (Win32.GetCursorPos(out Win32.POINT curScreen))
            {
                int dx = Math.Abs(curScreen.X - _downScreenPt.X);
                int dy = Math.Abs(curScreen.Y - _downScreenPt.Y);
                if (dx >= 6 || dy >= 6)
                {
                    string dragId = _pressedCardId;
                    _pointerDownOnCard = false;
                    _pressedCardId = string.Empty;
                    if (Win32.GetCapture() == _hwnd) Win32.ReleaseCapture();
                    BeginDragOutForCard(dragId);
                    return;
                }
            }
        }

        GetClientDipPoint(lParam, out float x, out float y);
        HitRegion? hit = HitTest(x, y);
        string? newCard = hit?.ItemId;
        HitKind newKind = hit?.Kind ?? HitKind.None;

        if (!string.Equals(newCard, _hoveredCardId, StringComparison.Ordinal) || newKind != _hoveredKind)
        {
            _hoveredCardId = newCard;
            _hoveredKind = newKind;
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private void OnLeftButtonDown(nint lParam)
    {
        Win32.SetForegroundWindow(_hwnd);
        Win32.SetFocus(_hwnd);

        GetClientDipPoint(lParam, out float x, out float y);
        HitRegion? hit = HitTest(x, y);
        _isSearchFocused = hit?.Kind == HitKind.SearchBox;
        Win32.InvalidateRect(_hwnd, null, false);
        if (hit is null) return;

        if (hit.Value.Kind == HitKind.Card && !string.IsNullOrEmpty(hit.Value.ItemId))
        {
            _pointerDownOnCard = true;
            _pressedCardId = hit.Value.ItemId;
            Win32.GetCursorPos(out _downScreenPt);
            Win32.SetCapture(_hwnd);
        }
    }

    private void OnLeftButtonUp(nint lParam)
    {
        bool wasDownOnCard = _pointerDownOnCard;
        string pressedId = _pressedCardId;
        _pointerDownOnCard = false;
        _pressedCardId = string.Empty;
        if (Win32.GetCapture() == _hwnd)
        {
            Win32.ReleaseCapture();
        }

        GetClientDipPoint(lParam, out float x, out float y);
        HitRegion? hit = HitTest(x, y);
        if (hit is null) return;

        switch (hit.Value.Kind)
        {
            case HitKind.ClearSearchBtn:
                _searchQuery = string.Empty;
                RefreshFilteredEntries(resetScroll: true);
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.StarFilterBtn:
                _starFilterOnly = !_starFilterOnly;
                RefreshFilteredEntries(resetScroll: true);
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.IncognitoToggleBtn:
            case HitKind.IncognitoCloseBtn:
                bool nextStealth = !_settings.StealthMode;
                _settings.StealthMode = nextStealth;
                AppSettings.Save(_settings);
                StealthModeChanged?.Invoke(nextStealth);
                ShowToast(nextStealth ? "已开启无痕模式：新截图仅进剪贴板不落盘" : "已退出无痕模式");
                ActionFeedbackHub.Notify(
                    nextStealth ? FeedbackLevel.Stealth : FeedbackLevel.Info,
                    nextStealth ? "已开启无痕模式" : "已退出无痕模式",
                    nextStealth ? "新截图仅进剪贴板不落盘" : "新截图将正常归档",
                    key: "stealth");
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.PinPanelBtn:
                _isVaultPinned = !_isVaultPinned;
                ShowToast(_isVaultPinned ? "临时库已固定（失焦不自动收起）" : "已取消固定");
                ActionFeedbackHub.Notify(
                    FeedbackLevel.Info,
                    _isVaultPinned ? "临时库已固定" : "临时库已取消固定",
                    _isVaultPinned ? "失焦时不会自动收起" : "点击外部区域将自动收起",
                    key: "vault-pin");
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.OpenControlPanelBtn:
                OpenControlPanelRequested?.Invoke();
                return;

            case HitKind.QuickFilterAllBtn:
                _quickFilter = QuickFilterMode.All;
                _starFilterOnly = false;
                RefreshFilteredEntries(resetScroll: true);
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.QuickFilterStarBtn:
                _quickFilter = QuickFilterMode.Starred;
                RefreshFilteredEntries(resetScroll: true);
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.QuickFilterOcrBtn:
                _quickFilter = QuickFilterMode.OcrText;
                RefreshFilteredEntries(resetScroll: true);
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.StitchHorizBtn:
                ExecuteStitch(StitchDirection.HorizontalCompare);
                return;

            case HitKind.StitchVertBtn:
                ExecuteStitch(StitchDirection.VerticalSteps);
                return;

            case HitKind.StitchClearBtn:
                _selectedIds.Clear();
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.ClearUnstarredBtn:
                int removed = _store.ClearAllUnstarredWithUndo(3500);
                if (removed == 0)
                {
                    ShowToast("没有可清理的未星标截图");
                    ActionFeedbackHub.Notify(FeedbackLevel.Info, "无需清理", "当前没有未星标截图", key: "vault-clear");
                    Win32.InvalidateRect(_hwnd, null, false);
                }
                else
                {
                    ActionFeedbackHub.Notify(FeedbackLevel.Warning, $"已清理 {removed} 张未星标截图", "3.5 秒内可点击撤销或按 Ctrl+Z 恢复", durationMs: 3500, key: "vault-clear");
                    Win32.SetTimer(_hwnd, UndoRefreshTimerId, 100, 0);
                }
                return;

            case HitKind.UndoBtn:
                if (_store.UndoLastDelete())
                {
                    ShowToast("已撤销删除");
                    ActionFeedbackHub.Notify(FeedbackLevel.Success, "已撤销删除", "截图已恢复到临时存放库", key: "vault-undo");
                }
                return;

            case HitKind.CardSelectCheckBtn when !string.IsNullOrEmpty(hit.Value.ItemId):
                ToggleCardSelection(hit.Value.ItemId);
                return;

            case HitKind.CardStarBtn when !string.IsNullOrEmpty(hit.Value.ItemId):
                bool starred = _store.ToggleStar(hit.Value.ItemId);
                ShowToast(starred ? "已星标锁定（免疫自动清理）" : "已取消星标");
                ActionFeedbackHub.Notify(
                    starred ? FeedbackLevel.Success : FeedbackLevel.Info,
                    starred ? "已星标锁定" : "已取消星标",
                    starred ? "免疫自动清理与重启清空" : "恢复普通临时保留策略",
                    key: "vault-star");
                return;

            case HitKind.CardActionPinBtn when !string.IsNullOrEmpty(hit.Value.ItemId):
                TriggerPinCard(hit.Value.ItemId);
                return;

            case HitKind.CardActionOcrBtn when !string.IsNullOrEmpty(hit.Value.ItemId):
                TriggerOcrCard(hit.Value.ItemId);
                return;

            case HitKind.CardActionCleanShareBtn when !string.IsNullOrEmpty(hit.Value.ItemId):
                TriggerCleanShareCard(hit.Value.ItemId);
                return;

            case HitKind.CardActionCopyBtn when !string.IsNullOrEmpty(hit.Value.ItemId):
                CopyCardToClipboard(hit.Value.ItemId);
                return;

            case HitKind.StackQuickStepsBtn when !string.IsNullOrEmpty(hit.Value.ItemId):
                ExecuteStackStepsStitch(hit.Value.ItemId);
                return;

            case HitKind.StackHeaderCollapseBtn when !string.IsNullOrEmpty(hit.Value.ItemId):
                _expandedStackKeys.Remove(hit.Value.ItemId);
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.StackCard when !string.IsNullOrEmpty(hit.Value.ItemId):
                if (!_expandedStackKeys.Add(hit.Value.ItemId))
                {
                    _expandedStackKeys.Remove(hit.Value.ItemId);
                }
                Win32.InvalidateRect(_hwnd, null, false);
                return;

            case HitKind.Card when wasDownOnCard && string.Equals(hit.Value.ItemId, pressedId, StringComparison.Ordinal):
                bool ctrlDown = (Win32.GetAsyncKeyState((int)Win32.VK_CONTROL) & 0x8000) != 0;
                // Matching docs/snapvault.html handleCardClick: Ctrl OR already in multi-select mode toggles selection
                if (ctrlDown || _selectedIds.Count > 0)
                {
                    ToggleCardSelection(pressedId);
                }
                else
                {
                    CopyCardToClipboard(pressedId);
                }
                return;
        }
    }

    private void OnLeftButtonDoubleClick(nint lParam)
    {
        GetClientDipPoint(lParam, out float x, out float y);
        HitRegion? hit = HitTest(x, y);
        if (hit is { Kind: HitKind.Card, ItemId: not null })
        {
            CaptureIndexEntry? entry = _store.GetById(hit.Value.ItemId);
            if (entry is not null)
            {
                SecondaryEditRequested?.Invoke(entry);
            }
        }
    }

    private void OnRightButtonUp(nint lParam)
    {
        GetClientDipPoint(lParam, out float x, out float y);
        HitRegion? hit = HitTest(x, y);
        CaptureIndexEntry? entry = hit is { ItemId: not null } ? _store.GetById(hit.Value.ItemId) : null;
        if (entry is null)
        {
            return;
        }

        nint hMenu = Win32.CreatePopupMenu();
        if (hMenu == 0) return;

        _contextMenuOpen = true;
        try
        {
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdCopy, "复制图片\tCtrl+C");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdPinCard, "钉在桌面贴图\tP");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdOcrCard, "提取文字 (OCR)\tT");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdSecondaryEdit, "二次编辑标注\tE");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdCleanShare, "✨ 一键极简装裱");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdRevealExplorer, "在资源管理器中显示");

            if (_selectedIds.Count is >= 2 and <= 4)
            {
                Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);
                Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdStitchHoriz, $"合成横向对比拼图 ({_selectedIds.Count} 张)");
                Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdStitchVert, $"合成纵向步骤拼图 ({_selectedIds.Count} 张)");
            }

            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdToggleStar, entry.IsStarred ? "取消星标锁定\tS" : "星标锁定\tS");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdDelete, "删除\tDel");

            if (_store.HasPendingUndo(out _, out _))
            {
                Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdUndoDelete, "撤销上次删除\tCtrl+Z");
            }

            Win32.GetCursorPos(out Win32.POINT screenPt);
            Win32.SetForegroundWindow(_hwnd);
            int cmd = Win32.TrackPopupMenuEx(
                hMenu,
                Win32.TPM_RETURNCMD | Win32.TPM_NONOTIFY | Win32.TPM_RIGHTBUTTON | Win32.TPM_LEFTALIGN,
                screenPt.X,
                screenPt.Y,
                _hwnd,
                0);

            switch ((uint)cmd)
            {
                case CmdCopy:
                    CopyCardToClipboard(entry.Id);
                    break;
                case CmdPinCard:
                    TriggerPinCard(entry.Id);
                    break;
                case CmdOcrCard:
                    TriggerOcrCard(entry.Id);
                    break;
                case CmdSecondaryEdit:
                    SecondaryEditRequested?.Invoke(entry);
                    break;
                case CmdCleanShare:
                    TriggerCleanShareCard(entry.Id);
                    break;
                case CmdRevealExplorer:
                    RevealInExplorer(entry);
                    break;
                case CmdToggleStar:
                    bool starred = _store.ToggleStar(entry.Id);
                    ShowToast(starred ? "已星标锁定（免疫自动清理）" : "已取消星标");
                    ActionFeedbackHub.Notify(
                        starred ? FeedbackLevel.Success : FeedbackLevel.Info,
                        starred ? "已星标锁定" : "已取消星标",
                        starred ? "免疫自动清理与重启清空" : "恢复普通临时保留策略",
                        key: "vault-star");
                    break;
                case CmdStitchHoriz:
                    ExecuteStitch(StitchDirection.HorizontalCompare);
                    break;
                case CmdStitchVert:
                    ExecuteStitch(StitchDirection.VerticalSteps);
                    break;
                case CmdDelete:
                    _selectedIds.Remove(entry.Id);
                    _store.SoftDelete(entry.Id, 3000);
                    ActionFeedbackHub.Notify(FeedbackLevel.Warning, "已删除截图", "3 秒内可按 Ctrl+Z 撤销", durationMs: 3000, key: "vault-del");
                    Win32.SetTimer(_hwnd, UndoRefreshTimerId, 100, 0);
                    break;
                case CmdUndoDelete:
                    if (_store.UndoLastDelete())
                    {
                        ShowToast("已撤销删除");
                        ActionFeedbackHub.Notify(FeedbackLevel.Success, "已撤销删除", "截图已恢复到临时存放库", key: "vault-undo");
                    }
                    break;
            }
        }
        finally
        {
            _contextMenuOpen = false;
            Win32.DestroyMenu(hMenu);
        }
    }

    private void OnMouseWheel(short delta)
    {
        _scrollOffset = Math.Clamp(_scrollOffset - delta * 0.45f, 0f, _maxScroll);
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void OnChar(char ch)
    {
        if (_suppressNextChar)
        {
            _suppressNextChar = false;
            return;
        }

        if (ch == '\b' || ch == '\r' || ch == '\n' || ch == '\x1B' || ch == '\x7F' || char.IsControl(ch))
        {
            return;
        }

        if (_searchQuery.Length < 64)
        {
            _isSearchFocused = true;
            _searchQuery += ch;
            RefreshFilteredEntries(resetScroll: true);
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private void OnKeyDown(uint vk)
    {
        _suppressNextChar = false;
        bool ctrlDown = (Win32.GetAsyncKeyState((int)Win32.VK_CONTROL) & 0x8000) != 0;

        if (vk == Win32.VK_ESCAPE)
        {
            if (_selectedIds.Count > 0)
            {
                _selectedIds.Clear();
                Win32.InvalidateRect(_hwnd, null, false);
            }
            else if (!string.IsNullOrEmpty(_searchQuery))
            {
                _searchQuery = string.Empty;
                RefreshFilteredEntries(resetScroll: true);
                Win32.InvalidateRect(_hwnd, null, false);
            }
            else
            {
                Hide();
            }
            return;
        }

        if (ctrlDown && vk == Win32.VK_BACK)
        {
            _suppressNextChar = true;
            if (!string.IsNullOrEmpty(_searchQuery))
            {
                _searchQuery = string.Empty;
                RefreshFilteredEntries(resetScroll: true);
                Win32.InvalidateRect(_hwnd, null, false);
            }
            return;
        }

        if (vk == Win32.VK_BACK && _searchQuery.Length > 0)
        {
            _searchQuery = _searchQuery[..^1];
            RefreshFilteredEntries(resetScroll: true);
            Win32.InvalidateRect(_hwnd, null, false);
            return;
        }

        if (ctrlDown && vk == Win32.VK_V)
        {
            if (_clipboardHelper.TryReadClipboardText(out string clip))
            {
                string singleLine = clip.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (!string.IsNullOrEmpty(singleLine) && _searchQuery.Length < 64)
                {
                    int remaining = 64 - _searchQuery.Length;
                    _searchQuery += singleLine.Length > remaining ? singleLine[..remaining] : singleLine;
                    _isSearchFocused = true;
                    RefreshFilteredEntries(resetScroll: true);
                    Win32.InvalidateRect(_hwnd, null, false);
                }
            }
            return;
        }

        if (ctrlDown && vk == Win32.VK_Z)
        {
            if (_store.UndoLastDelete())
            {
                ShowToast("已撤销删除");
                ActionFeedbackHub.Notify(FeedbackLevel.Success, "已撤销删除", "截图已恢复到临时存放库", key: "vault-undo");
            }
            return;
        }

        if (ctrlDown && vk == Win32.VK_C)
        {
            string? targetId = _hoveredCardId ?? (_visibleEntries.Count > 0 ? _visibleEntries[0].Id : null);
            if (!string.IsNullOrEmpty(targetId))
            {
                CopyCardToClipboard(targetId);
            }
            return;
        }

        if (!ctrlDown && !_isSearchFocused && !string.IsNullOrEmpty(_hoveredCardId))
        {
            switch (vk)
            {
                case Win32.VK_P:
                    TriggerPinCard(_hoveredCardId);
                    _suppressNextChar = true;
                    return;

                case Win32.VK_T:
                    TriggerOcrCard(_hoveredCardId);
                    _suppressNextChar = true;
                    return;

                case Win32.VK_E:
                    CaptureIndexEntry? entry = _store.GetById(_hoveredCardId);
                    if (entry is not null)
                    {
                        SecondaryEditRequested?.Invoke(entry);
                    }
                    _suppressNextChar = true;
                    return;

                case Win32.VK_S:
                    bool starred = _store.ToggleStar(_hoveredCardId);
                    ShowToast(starred ? "已星标锁定（免疫自动清理）" : "已取消星标");
                    ActionFeedbackHub.Notify(
                        starred ? FeedbackLevel.Success : FeedbackLevel.Info,
                        starred ? "已星标锁定" : "已取消星标",
                        starred ? "免疫自动清理与重启清空" : "恢复普通临时保留策略",
                        key: "vault-star");
                    Win32.InvalidateRect(_hwnd, null, false);
                    _suppressNextChar = true;
                    return;

                case Win32.VK_DELETE:
                    string delId = _hoveredCardId;
                    _selectedIds.Remove(delId);
                    _store.SoftDelete(delId, 3000);
                    ActionFeedbackHub.Notify(FeedbackLevel.Warning, "已删除截图", "3 秒内可按 Ctrl+Z 撤销", durationMs: 3000, key: "vault-del");
                    Win32.SetTimer(_hwnd, UndoRefreshTimerId, 100, 0);
                    return;
            }
        }
    }

    private void ToggleCardSelection(string id)
    {
        int idx = _selectedIds.IndexOf(id);
        if (idx >= 0)
        {
            _selectedIds.RemoveAt(idx);
        }
        else if (_selectedIds.Count < 4)
        {
            _selectedIds.Add(id);
        }
        else
        {
            ShowToast("最多同时选择 4 张截图拼图");
        }
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void CopyCardToClipboard(string id)
    {
        CaptureIndexEntry? entry = _store.GetById(id);
        if (entry is null) return;

        if (_store.EnsureComposedExport(entry, out byte[] bgra, out int w, out int h, out string filePath))
        {
            bool ok = _clipboardHelper.CopyImageToClipboard(bgra, w, h, filePath);
            ShowToast(ok ? "已复制图片（双格式：位图 + 文件路径）" : "剪贴板写入失败");
            ActionFeedbackHub.Notify(
                ok ? FeedbackLevel.Success : FeedbackLevel.Error,
                ok ? "已复制截图" : "剪贴板写入失败",
                ok ? $"{w}×{h} 双格式（位图 + 文件路径），可直接 Ctrl+V" : "请重试",
                key: "vault-copy");
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private void TriggerPinCard(string id)
    {
        CaptureIndexEntry? entry = _store.GetById(id);
        if (entry is null) return;
        if (PinCardRequested is not null)
        {
            PinCardRequested.Invoke(entry);
        }
        else
        {
            CopyCardToClipboard(id);
        }
    }

    private void TriggerOcrCard(string id)
    {
        CaptureIndexEntry? entry = _store.GetById(id);
        if (entry is null) return;

        if (OcrCopyRequested is not null)
        {
            OcrCopyRequested.Invoke(entry);
            ShowToast("正在提取文字...");
            Win32.InvalidateRect(_hwnd, null, false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(entry.OcrText))
        {
            CaptureOverlayWindow.CopyUnicodeTextToClipboard(entry.OcrText);
            ShowToast($"已复制 {entry.OcrText.Length} 字");
        }
        else
        {
            ShowToast("未识别到文字");
        }
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void TriggerCleanShareCard(string id)
    {
        CaptureIndexEntry? framed = _store.CreateCleanShareCopy(id, out byte[] bgra, out int w, out int h);
        if (framed is not null)
        {
            _clipboardHelper.CopyImageToClipboard(bgra, w, h, _store.GetRawImagePath(framed));
            RefreshFilteredEntries(resetScroll: true);
            ShowToast("✨ 已生成极简装裱分享图并复制");
            ActionFeedbackHub.Notify(FeedbackLevel.Success, "已生成极简装裱图", $"{w}×{h} 已入库并复制剪贴板", key: "vault-clean-share");
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private void ExecuteStitch(StitchDirection direction)
    {
        if (_selectedIds.Count < 2 || _selectedIds.Count > 4)
        {
            return;
        }

        int count = _selectedIds.Count;
        CaptureIndexEntry? stitched = _store.StitchItems(
            _selectedIds,
            direction,
            out byte[] stitchedBgra,
            out int w,
            out int h);

        if (stitched is not null)
        {
            string path = _store.GetRawImagePath(stitched);
            _clipboardHelper.CopyImageToClipboard(stitchedBgra, w, h, path);
            _selectedIds.Clear();
            RefreshFilteredEntries(resetScroll: true);
            string stitchDesc = $"已合成 {count} 张{(direction == StitchDirection.HorizontalCompare ? "横向对比" : "纵向步骤")}拼图并复制";
            ShowToast(stitchDesc);
            ActionFeedbackHub.Notify(FeedbackLevel.Success, "拼图合成完成", $"{stitchDesc} ({w}×{h})", key: "vault-stitch");
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private void ExecuteStackStepsStitch(string stackKey)
    {
        VaultCardDisplayItem? stack = null;
        for (int i = 0; i < _displayItems.Count; i++)
        {
            if (_displayItems[i].IsStack && string.Equals(_displayItems[i].StackKey, stackKey, StringComparison.Ordinal))
            {
                stack = _displayItems[i];
                break;
            }
        }
        if (stack is null) return;

        // Sort chronologically (earliest = step 1) and cap to 12 items for vertical step stitching.
        var orderedIds = stack.Entries
            .OrderBy(e => e.CreatedAt)
            .Take(12)
            .Select(e => e.Id)
            .ToList();

        if (orderedIds.Count < 2) return;

        CaptureIndexEntry? stitched = _store.StitchItems(
            orderedIds,
            StitchDirection.VerticalSteps,
            out byte[] stitchedBgra,
            out int w,
            out int h);

        if (stitched is not null)
        {
            string path = _store.GetRawImagePath(stitched);
            bool copied = _clipboardHelper.CopyImageToClipboard(stitchedBgra, w, h, path);
            _expandedStackKeys.Remove(stackKey);
            RefreshFilteredEntries(resetScroll: true);
            string msg = $"已将 {orderedIds.Count} 张连拍合成为步骤长图 ({w}×{h})";
            ShowToast(copied ? $"{msg}并复制" : msg);
            ActionFeedbackHub.Notify(
                copied ? FeedbackLevel.Success : FeedbackLevel.Warning,
                "一键步骤图已生成",
                copied ? $"{msg}，已写入双格式剪贴板" : msg,
                key: "vault-stack-stitch");
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private void BeginDragOutForCard(string id)
    {
        var dragIds = _selectedIds.Count >= 2 && _selectedIds.Contains(id)
            ? _selectedIds.ToList()
            : [id];

        var filePaths = new List<string>(dragIds.Count);
        byte[]? primaryBgra = null;
        int primaryW = 0;
        int primaryH = 0;

        for (int i = 0; i < dragIds.Count; i++)
        {
            CaptureIndexEntry? entry = _store.GetById(dragIds[i]);
            if (entry is null) continue;
            if (_store.EnsureComposedExport(entry, out byte[] bgra, out int w, out int h, out string path))
            {
                filePaths.Add(path);
                if (i == 0)
                {
                    primaryBgra = bgra;
                    primaryW = w;
                    primaryH = h;
                }
            }
        }

        if (filePaths.Count == 0 && primaryBgra is null)
        {
            return;
        }

        Win32.GetWindowRect(_hwnd, out Win32.RECT winRect);
        _isDraggingOut = true;
        try
        {
            uint dropEffect = _clipboardHelper.StartDragOut(
                filePaths,
                primaryBgra,
                primaryW,
                primaryH,
                winRect,
                outside =>
                {
                    if (_hwnd != 0 && !_disposed)
                    {
                        DwmBackdrop.SetWindowOpacityPercent(_hwnd, outside ? 0.15f : 1.0f, restoreAcrylicWhenOpaque: true);
                    }
                });
            if (dropEffect != Win32.DROPEFFECT_NONE)
            {
                ActionFeedbackHub.Notify(FeedbackLevel.Success, "已拖出截图", $"成功投递 {filePaths.Count} 张截图到目标应用", key: "vault-drag");
            }
        }
        finally
        {
            _isDraggingOut = false;
            if (_hwnd != 0 && !_disposed)
            {
                DwmBackdrop.SetWindowOpacityPercent(_hwnd, 1.0f, restoreAcrylicWhenOpaque: true);
            }
        }
    }

    private void RevealInExplorer(CaptureIndexEntry entry)
    {
        string path = _store.GetRawImagePath(entry);
        if (!File.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true
            });
            ActionFeedbackHub.Notify(FeedbackLevel.Info, "已在资源管理器中定位", Path.GetFileName(path), key: "vault-reveal");
        }
        catch
        {
            // Ignore shell launch error.
        }
    }

    internal void ShowExternalToast(string message)
    {
        ShowToast(message);
        InvalidateIfVisible();
    }

    private void ShowToast(string text)
    {
        _toastText = text;
        _toastExpireTick = Environment.TickCount64 + 2200;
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

            // Win11 Acrylic dark glass surface matching docs/snapvault.html (.acrylic)
            _renderTarget.FillRectangle(new RawRectF(0f, 0f, dipW, dipH), _acrylicBgBrush!);
            _renderTarget.DrawLine(new Vector2(0f, 0.5f), new Vector2(dipW, 0.5f), _topHairlineBrush!, 1f, null);

            DrawTopControlBar(dipW);
            float curY = TopBarHeight;

            if (_settings.StealthMode)
            {
                DrawIncognitoBanner(dipW, curY);
                curY += IncognitoBannerHeight;
            }

            if (_isSearchFocused || !string.IsNullOrEmpty(_searchQuery) || _starFilterOnly || _quickFilter != QuickFilterMode.All)
            {
                DrawQuickFilterBar(dipW, curY);
                curY += QuickFilterHeight;
            }

            bool hasMultiBar = _selectedIds.Count >= 2;
            bool hasUndo = _store.HasPendingUndo(out string undoLabel, out float undoRatio);
            float bottomReserved = FooterHeight + (hasMultiBar ? MultiSelectBarHeight : 0f);
            float listBottom = Math.Max(curY, dipH - bottomReserved);

            DrawCardList(dipW, curY, listBottom);

            if (hasMultiBar)
            {
                DrawMultiSelectBar(dipW, dipH - FooterHeight - MultiSelectBarHeight);
            }

            DrawFooter(dipW, dipH - FooterHeight);

            if (hasUndo)
            {
                DrawUndoBanner(dipW, listBottom, undoLabel, undoRatio);
            }

            if (Environment.TickCount64 < _toastExpireTick && !string.IsNullOrEmpty(_toastText))
            {
                DrawToast(dipW, listBottom);
            }
        }
        finally
        {
            if (_renderTarget.EndDraw().Failure)
            {
                RecreateRenderTarget();
            }
        }
    }

    private void DrawTopControlBar(float dipW)
    {
        // Bottom border of h-11 control bar
        _renderTarget!.DrawLine(new Vector2(0f, TopBarHeight - 0.5f), new Vector2(dipW, TopBarHeight - 0.5f), _dividerBrush!, 1f, null);

        // Right 4 square icon buttons (26x26, gap 4, right pad 10)
        float btnSize = 26f;
        float btnTop = 9f;
        float panelLeft = dipW - 10f - btnSize;
        float pinLeft = panelLeft - 4f - btnSize;
        float incLeft = pinLeft - 4f - btnSize;
        float starLeft = incLeft - 4f - btnSize;

        // Search input box (flex-1, left 10, right starLeft - 6)
        var searchRect = new RawRectF(10f, 8f, starLeft - 6f, 36f);
        _hitRegions.Add(new HitRegion(HitKind.SearchBox, searchRect));
        _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(searchRect), 8f, 8f), _searchBgBrush!);

        // Drawn magnifying glass icon
        float iconCx = searchRect.Left + 14f;
        float iconCy = 22f;
        _renderTarget.DrawEllipse(new Ellipse(new Vector2(iconCx, iconCy), 4.2f, 4.2f), _mutedBrush!, 1.4f, null);
        _renderTarget.DrawLine(new Vector2(iconCx + 3.1f, iconCy + 3.1f), new Vector2(iconCx + 6.4f, iconCy + 6.4f), _mutedBrush!, 1.4f, null);

        bool hasQuery = !string.IsNullOrEmpty(_searchQuery);
        bool showCaret = _isSearchFocused || hasQuery;
        string display = showCaret ? _searchQuery + "|" : "搜文字 / 来源应用...";
        _renderTarget.DrawText(
            display,
            _bodyFormat!,
            new Rect(searchRect.Left + 25f, 13.5f, searchRect.Right - searchRect.Left - (hasQuery ? 44f : 30f), 18f),
            showCaret ? _textBrush! : _mutedBrush!);

        if (hasQuery)
        {
            var clearRect = new RawRectF(searchRect.Right - 20f, 10f, searchRect.Right - 4f, 34f);
            _hitRegions.Add(new HitRegion(HitKind.ClearSearchBtn, clearRect));
            _renderTarget.DrawText("✕", _microFormat!, new Rect(clearRect.Left + 3f, 15f, 14f, 14f), _mutedBrush!);
        }

        // 1. Star filter button
        var starRect = new RawRectF(starLeft, btnTop, starLeft + btnSize, btnTop + btnSize);
        _hitRegions.Add(new HitRegion(HitKind.StarFilterBtn, starRect));
        if (_starFilterOnly)
        {
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(starRect), 8f, 8f), _amberSoftBrush!);
        }
        else if (_hoveredKind == HitKind.StarFilterBtn)
        {
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(starRect), 8f, 8f), _btnHoverBrush!);
        }
        _renderTarget.DrawText(
            _starFilterOnly ? "★" : "☆",
            _bodyFormat!,
            new Rect(starRect.Left + 6.5f, starRect.Top + 4.5f, 16f, 18f),
            _starFilterOnly ? _amberBrush! : _mutedBrush!);

        // 2. Incognito toggle button (drawn eye-off vector icon)
        var incRect = new RawRectF(incLeft, btnTop, incLeft + btnSize, btnTop + btnSize);
        _hitRegions.Add(new HitRegion(HitKind.IncognitoToggleBtn, incRect));
        if (_settings.StealthMode)
        {
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(incRect), 8f, 8f), _purpleSoftBrush!);
        }
        else if (_hoveredKind == HitKind.IncognitoToggleBtn)
        {
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(incRect), 8f, 8f), _btnHoverBrush!);
        }
        DrawEyeOffIcon(incRect.Left + 13f, incRect.Top + 13f, _settings.StealthMode ? _purpleBrush! : _mutedBrush!);

        // 3. Pin panel toggle button (drawn pin vector icon)
        var pinRect = new RawRectF(pinLeft, btnTop, pinLeft + btnSize, btnTop + btnSize);
        _hitRegions.Add(new HitRegion(HitKind.PinPanelBtn, pinRect));
        if (_isVaultPinned)
        {
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(pinRect), 8f, 8f), _blueSoftBrush!);
        }
        else if (_hoveredKind == HitKind.PinPanelBtn)
        {
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(pinRect), 8f, 8f), _btnHoverBrush!);
        }
        DrawPinIcon(pinRect.Left + 13f, pinRect.Top + 13f, _isVaultPinned ? _blueTextBrush! : _mutedBrush!);

        // 4. Open Control Panel button (drawn sliders/gear icon)
        var panelRect = new RawRectF(panelLeft, btnTop, panelLeft + btnSize, btnTop + btnSize);
        _hitRegions.Add(new HitRegion(HitKind.OpenControlPanelBtn, panelRect));
        if (_hoveredKind == HitKind.OpenControlPanelBtn)
        {
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(panelRect), 8f, 8f), _btnHoverBrush!);
        }
        DrawSettingsIcon(panelRect.Left + 13f, panelRect.Top + 13f, _hoveredKind == HitKind.OpenControlPanelBtn ? _blueTextBrush! : _mutedBrush!);
    }

    private void DrawIncognitoBanner(float dipW, float y)
    {
        var rect = new RawRectF(0f, y, dipW, y + IncognitoBannerHeight);
        _renderTarget!.FillRectangle(rect, _purpleSoftBrush!);
        _renderTarget.DrawLine(new Vector2(0f, rect.Bottom - 0.5f), new Vector2(dipW, rect.Bottom - 0.5f), _purpleBorderBrush!, 1f, null);

        _renderTarget.DrawText(
            "无痕模式 · 新截图仅进剪贴板，不落盘",
            _smallFormat!,
            new Rect(12f, y + 6f, dipW - 56f, 16f),
            _purpleTextBrush!);

        var closeBtn = new RawRectF(dipW - 42f, y + 2f, dipW - 8f, y + IncognitoBannerHeight - 2f);
        _hitRegions.Add(new HitRegion(HitKind.IncognitoCloseBtn, closeBtn));
        _renderTarget.DrawText("关闭", _smallFormat!, new Rect(closeBtn.Left + 6f, y + 6f, 30f, 16f), _purpleTextBrush!);
    }

    private void DrawQuickFilterBar(float dipW, float y)
    {
        _renderTarget!.DrawLine(new Vector2(0f, y + QuickFilterHeight - 0.5f), new Vector2(dipW, y + QuickFilterHeight - 0.5f), _dividerBrush!, 1f, null);

        float x = 10f;
        DrawFilterPill("全部", QuickFilterMode.All, HitKind.QuickFilterAllBtn, ref x, y + 4f, 40f);
        DrawFilterPill("仅星标", QuickFilterMode.Starred, HitKind.QuickFilterStarBtn, ref x, y + 4f, 52f);
        DrawFilterPill("含文字", QuickFilterMode.OcrText, HitKind.QuickFilterOcrBtn, ref x, y + 4f, 52f);
    }

    private void DrawFilterPill(string label, QuickFilterMode mode, HitKind kind, ref float x, float y, float w)
    {
        var r = new RawRectF(x, y, x + w, y + 20f);
        _hitRegions.Add(new HitRegion(kind, r));
        bool active = _quickFilter == mode;
        _renderTarget!.FillRoundedRectangle(new RoundedRectangle(ToRectF(r), 10f, 10f), active ? _blueSoftBrush! : _searchBgBrush!);
        _renderTarget.DrawText(label, _microFormat!, new Rect(r.Left + 9f, r.Top + 3.5f, w - 12f, 14f), active ? _blueTextBrush! : _mutedBrush!);
        x += w + 6f;
    }

    private void DrawCardList(float dipW, float topY, float bottomY)
    {
        if (bottomY <= topY) return;

        float totalContentH = CardListPadding;
        var itemHeights = new float[_displayItems.Count];
        for (int i = 0; i < _displayItems.Count; i++)
        {
            float h = ComputeDisplayItemHeight(_displayItems[i]);
            itemHeights[i] = h;
            totalContentH += h + CardGap;
        }

        float viewH = bottomY - topY;
        _maxScroll = Math.Max(0f, totalContentH - viewH);
        _scrollOffset = Math.Clamp(_scrollOffset, 0f, _maxScroll);

        _renderTarget!.PushAxisAlignedClip(new RawRectF(0f, topY, dipW, bottomY), AntialiasMode.PerPrimitive);
        try
        {
            if (_displayItems.Count == 0)
            {
                string emptyMsg = "暂无匹配截图\n按快捷键截取画面将自动入库";
                _renderTarget.DrawText(emptyMsg, _bodyFormat!, new Rect(24f, topY + 48f, dipW - 48f, 54f), _mutedBrush!);
                return;
            }

            float curY = topY + CardListPadding - _scrollOffset;
            for (int i = 0; i < _displayItems.Count; i++)
            {
                VaultCardDisplayItem item = _displayItems[i];
                float itemH = itemHeights[i];
                if (curY + itemH >= topY && curY <= bottomY)
                {
                    if (item.IsStack)
                    {
                        if (_expandedStackKeys.Contains(item.StackKey))
                        {
                            DrawExpandedStackGroup(item, CardListPadding, curY, CardWidth, itemH);
                        }
                        else
                        {
                            DrawCollapsedStackCard(item, CardListPadding, curY, CardWidth, itemH);
                        }
                    }
                    else
                    {
                        DrawCard(item.PrimaryEntry, CardListPadding, curY, CardWidth, itemH);
                    }
                }
                curY += itemH + CardGap;
            }
        }
        finally
        {
            _renderTarget.PopAxisAlignedClip();
        }
    }

    private float ComputeDisplayItemHeight(VaultCardDisplayItem item)
    {
        if (!item.IsStack)
        {
            return ComputeCardHeight(item.PrimaryEntry);
        }

        if (!_expandedStackKeys.Contains(item.StackKey))
        {
            return ComputeCardHeight(item.PrimaryEntry) + StackLayerExtraHeight;
        }

        float h = StackExpandedHeaderHeight + 6f;
        for (int i = 0; i < item.Entries.Count; i++)
        {
            h += ComputeCardHeight(item.Entries[i]) + (i < item.Entries.Count - 1 ? CardGap : 0f);
        }
        return h;
    }

    private void DrawCollapsedStackCard(VaultCardDisplayItem stack, float x, float y, float w, float h)
    {
        float mainH = Math.Max(40f, h - StackLayerExtraHeight);

        // Two subtle offset backing cards for layered stack depth
        var back2 = new RawRectF(x + 10f, y + 8f, x + w - 10f, y + mainH + 8f);
        _renderTarget!.FillRoundedRectangle(new RoundedRectangle(ToRectF(back2), 12f, 12f), _searchBgBrush!);
        _renderTarget.DrawRoundedRectangle(new RoundedRectangle(ToRectF(back2), 12f, 12f), _outerBorderBrush!, 1f, null!);

        var back1 = new RawRectF(x + 5f, y + 4f, x + w - 5f, y + mainH + 4f);
        _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(back1), 12f, 12f), _cardBgBrush!);
        _renderTarget.DrawRoundedRectangle(new RoundedRectangle(ToRectF(back1), 12f, 12f), _outerBorderBrush!, 1f, null!);

        CaptureIndexEntry primary = stack.PrimaryEntry;
        var cardRect = new RawRectF(x, y, x + w, y + mainH);
        _hitRegions.Add(new HitRegion(HitKind.StackCard, cardRect, stack.StackKey));

        bool isHovered = string.Equals(_hoveredCardId, stack.StackKey, StringComparison.Ordinal);

        using ID2D1RoundedRectangleGeometry cardClip = _d2dFactory!.CreateRoundedRectangleGeometry(
            new RoundedRectangle(ToRectF(cardRect), 12f, 12f));
        var layerParams = new LayerParameters
        {
            ContentBounds = cardRect,
            GeometricMask = cardClip,
            MaskAntialiasMode = AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1.0f,
            LayerOptions = LayerOptions.None
        };

        _renderTarget.PushLayer(layerParams, null);
        try
        {
            _renderTarget.FillRectangle(cardRect, _cardBgBrush!);

            ID2D1Bitmap? bmp = GetOrLoadThumbnailBitmap(primary);
            if (bmp is not null)
            {
                Vortice.Mathematics.Size bmpSize = bmp.Size;
                float scale = Math.Max(w / Math.Max(1f, bmpSize.Width), mainH / Math.Max(1f, bmpSize.Height));
                float srcVisW = w / scale;
                float srcVisH = mainH / scale;
                float srcX = Math.Max(0f, (bmpSize.Width - srcVisW) / 2f);
                float srcY = Math.Max(0f, (bmpSize.Height - srcVisH) / 2f);

                _renderTarget.DrawBitmap(
                    bmp,
                    cardRect,
                    1.0f,
                    BitmapInterpolationMode.Linear,
                    new RawRectF(srcX, srcY, srcX + srcVisW, srcY + srcVisH));
            }

            // Top-left stack session badge
            string sessionLabel = $"连拍 · {stack.SourceApp}";
            float pillW = Math.Clamp(sessionLabel.Length * 7.2f + 18f, 64f, w - 70f);
            var pillRect = new RawRectF(x + 8f, y + 6f, x + 8f + pillW, y + 24f);
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(pillRect), 9f, 9f), _overlayPillBrush!);
            _renderTarget.DrawText(sessionLabel, _microFormat!, new Rect(pillRect.Left + 8f, pillRect.Top + 3f, pillW - 12f, 14f), _textBrush!);

            // Top-right ×N badge (always visible on collapsed stacks)
            string countText = $"×{stack.Entries.Count}";
            float countW = stack.Entries.Count >= 10 ? 38f : 32f;
            var countRect = new RawRectF(x + w - countW - 8f, y + 6f, x + w - 8f, y + 26f);
            _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(countRect), 10f, 10f), _indigoBrush!);
            _renderTarget.DrawText(countText, _smallFormat!, new Rect(countRect.Left + 7f, countRect.Top + 2.5f, countW - 10f, 16f), _whiteBrush!);

            // Bottom hover micro-action capsule: [一键步骤图 | 展开]
            if (isHovered)
            {
                const float capW = 148f;
                const float capH = 24f;
                float capX = x + (w - capW) / 2f;
                float capY = y + mainH - capH - 8f;
                var capRect = new RawRectF(capX, capY, capX + capW, capY + capH);
                _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(capRect), 12f, 12f), _capsuleBgBrush!);

                var rSteps = new RawRectF(capX + 5f, capY + 3f, capX + 95f, capY + 21f);
                var rExpand = new RawRectF(capX + 99f, capY + 3f, capX + 143f, capY + 21f);

                _hitRegions.Add(new HitRegion(HitKind.StackQuickStepsBtn, rSteps, stack.StackKey));
                _hitRegions.Add(new HitRegion(HitKind.StackCard, rExpand, stack.StackKey));

                _renderTarget.FillRoundedRectangle(
                    new RoundedRectangle(ToRectF(rSteps), 9f, 9f),
                    _hoveredKind == HitKind.StackQuickStepsBtn ? _blueBrush! : _indigoBrush!);
                if (_hoveredKind == HitKind.StackCard)
                {
                    _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(rExpand), 9f, 9f), _btnHoverBrush!);
                }

                _renderTarget.DrawText("一键步骤图", _microFormat!, new Rect(rSteps.Left + 13f, rSteps.Top + 2.5f, 72f, 14f), _whiteBrush!);
                _renderTarget.DrawText("展开", _microFormat!, new Rect(rExpand.Left + 9f, rExpand.Top + 2.5f, 30f, 14f), _textBrush!);
            }
        }
        finally
        {
            _renderTarget.PopLayer();
        }

        _renderTarget.DrawRoundedRectangle(
            new RoundedRectangle(ToRectF(cardRect), 12f, 12f),
            isHovered ? _cardHoverBorderBrush! : _outerBorderBrush!,
            1f,
            null!);
    }

    private void DrawExpandedStackGroup(VaultCardDisplayItem stack, float x, float y, float w, float totalH)
    {
        var headerCollapseRect = new RawRectF(x, y, x + w - 82f, y + StackExpandedHeaderHeight);
        var quickStepsRect = new RawRectF(x + w - 78f, y + 2f, x + w, y + StackExpandedHeaderHeight - 2f);

        _hitRegions.Add(new HitRegion(HitKind.StackHeaderCollapseBtn, headerCollapseRect, stack.StackKey));
        _hitRegions.Add(new HitRegion(HitKind.StackQuickStepsBtn, quickStepsRect, stack.StackKey));

        _renderTarget!.FillRoundedRectangle(
            new RoundedRectangle(ToRectF(headerCollapseRect), 8f, 8f),
            _hoveredKind == HitKind.StackHeaderCollapseBtn && string.Equals(_hoveredCardId, stack.StackKey, StringComparison.Ordinal)
                ? _btnHoverBrush!
                : _searchBgBrush!);
        _renderTarget.DrawText(
            $"▾ {stack.SourceApp} 连拍 ×{stack.Entries.Count} · 收起",
            _smallFormat!,
            new Rect(headerCollapseRect.Left + 8f, headerCollapseRect.Top + 5f, headerCollapseRect.Right - headerCollapseRect.Left - 12f, 16f),
            _blueTextBrush!);

        _renderTarget.FillRoundedRectangle(
            new RoundedRectangle(ToRectF(quickStepsRect), 8f, 8f),
            _hoveredKind == HitKind.StackQuickStepsBtn && string.Equals(_hoveredCardId, stack.StackKey, StringComparison.Ordinal)
                ? _blueBrush!
                : _indigoBrush!);
        _renderTarget.DrawText(
            "一键步骤图",
            _microFormat!,
            new Rect(quickStepsRect.Left + 10f, quickStepsRect.Top + 4f, 62f, 14f),
            _whiteBrush!);

        // Subtle left accent line indicating group membership
        float bodyTop = y + StackExpandedHeaderHeight + 6f;
        _renderTarget.DrawLine(
            new Vector2(x + 2f, bodyTop),
            new Vector2(x + 2f, y + totalH - 4f),
            _cardHoverBorderBrush!,
            2f,
            null);

        float curY = bodyTop;
        for (int i = 0; i < stack.Entries.Count; i++)
        {
            CaptureIndexEntry child = stack.Entries[i];
            float childH = ComputeCardHeight(child);
            DrawCard(child, x + 8f, curY, w - 8f, childH);
            curY += childH + CardGap;
        }
    }

    private float ComputeCardHeight(CaptureIndexEntry entry)
    {
        float imgW = Math.Max(1f, entry.ThumbWidth > 0 ? entry.ThumbWidth : entry.Width);
        float imgH = Math.Max(1f, entry.ThumbHeight > 0 ? entry.ThumbHeight : entry.Height);
        float previewH = Math.Clamp(CardWidth * (imgH / imgW), CardMinImgHeight, CardMaxImgHeight);
        float snippetH = HasSearchSnippet(entry) ? OcrSnippetHeight : 0f;
        return previewH + snippetH;
    }

    private bool HasSearchSnippet(CaptureIndexEntry entry) =>
        !string.IsNullOrEmpty(_searchQuery) &&
        !string.IsNullOrEmpty(entry.OcrText) &&
        entry.OcrText.Contains(_searchQuery.Trim(), StringComparison.OrdinalIgnoreCase);

    private void DrawCard(CaptureIndexEntry entry, float x, float y, float w, float h)
    {
        var cardRect = new RawRectF(x, y, x + w, y + h);
        _hitRegions.Add(new HitRegion(HitKind.Card, cardRect, entry.Id));

        bool isSelected = _selectedIds.Contains(entry.Id);
        bool isHovered = string.Equals(_hoveredCardId, entry.Id, StringComparison.Ordinal);

        // Clip entire card to 12px rounded rectangle (rounded-xl)
        using ID2D1RoundedRectangleGeometry cardClip = _d2dFactory!.CreateRoundedRectangleGeometry(
            new RoundedRectangle(ToRectF(cardRect), 12f, 12f));
        var layerParams = new LayerParameters
        {
            ContentBounds = cardRect,
            GeometricMask = cardClip,
            MaskAntialiasMode = AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1.0f,
            LayerOptions = LayerOptions.None
        };

        _renderTarget!.PushLayer(layerParams, null);
        try
        {
            _renderTarget.FillRectangle(cardRect, _cardBgBrush!);

            bool hasSnippet = HasSearchSnippet(entry);
            float imgH = hasSnippet ? h - OcrSnippetHeight : h;

            ID2D1Bitmap? bmp = GetOrLoadThumbnailBitmap(entry);
            if (bmp is not null)
            {
                Vortice.Mathematics.Size bmpSize = bmp.Size;
                // Aspect-fill (object-cover) centered inside imgH
                float scale = Math.Max(w / Math.Max(1f, bmpSize.Width), imgH / Math.Max(1f, bmpSize.Height));
                float srcVisW = w / scale;
                float srcVisH = imgH / scale;
                float srcX = Math.Max(0f, (bmpSize.Width - srcVisW) / 2f);
                float srcY = Math.Max(0f, (bmpSize.Height - srcVisH) / 2f);

                _renderTarget.DrawBitmap(
                    bmp,
                    new RawRectF(x, y, x + w, y + imgH),
                    1.0f,
                    BitmapInterpolationMode.Linear,
                    new RawRectF(srcX, srcY, srcX + srcVisW, srcY + srcVisH));
            }

            if (hasSnippet)
            {
                var snipRect = new RawRectF(x, y + imgH, x + w, y + h);
                _renderTarget.FillRectangle(snipRect, _snippetBgBrush!);
                _renderTarget.DrawLine(new Vector2(x, y + imgH + 0.5f), new Vector2(x + w, y + imgH + 0.5f), _dividerBrush!, 1f, null);
                string snippet = BuildOcrSnippet(entry.OcrText, _searchQuery.Trim());
                _renderTarget.DrawText(snippet, _monoMicroFormat!, new Rect(x + 8f, y + imgH + 3.5f, w - 16f, 14f), _textBrush!);
            }

            // Top-left checkbox (16x16) + time/source pill
            var checkRect = new RawRectF(x + 6f, y + 6f, x + 22f, y + 22f);
            if (isSelected || isHovered)
            {
                _hitRegions.Add(new HitRegion(HitKind.CardSelectCheckBtn, checkRect, entry.Id));
                _renderTarget.FillRoundedRectangle(
                    new RoundedRectangle(ToRectF(checkRect), 4f, 4f),
                    isSelected ? _blueBrush! : _overlayPillBrush!);
                _renderTarget.DrawRoundedRectangle(
                    new RoundedRectangle(ToRectF(checkRect), 4f, 4f),
                    isSelected ? _blueTextBrush! : _cardHoverBorderBrush!,
                    1f,
                    null!);
                if (isSelected)
                {
                    _renderTarget.DrawText("✓", _microFormat!, new Rect(checkRect.Left + 3.5f, checkRect.Top + 1.5f, 12f, 14f), _whiteBrush!);
                }
            }

            if (isHovered)
            {
                string srcName = string.IsNullOrEmpty(entry.SourceApp)
                    ? (entry.SourceKind == VaultSourceKind.Clipboard ? "Clipboard" : "Desktop")
                    : entry.SourceApp;
                string badgeText = $"{FormatRelativeTime(entry.CreatedAt)} · {srcName}";
                float pillW = Math.Clamp(badgeText.Length * 7.2f + 16f, 64f, w - 68f);
                var pillRect = new RawRectF(x + 28f, y + 6f, x + 28f + pillW, y + 24f);
                _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(pillRect), 9f, 9f), _overlayPillBrush!);
                _renderTarget.DrawText(badgeText, _microFormat!, new Rect(pillRect.Left + 8f, pillRect.Top + 3f, pillW - 12f, 14f), _textBrush!);
            }

            // Top-right Star button (24x24 circle)
            if (entry.IsStarred || isHovered)
            {
                var starRect = new RawRectF(x + w - 30f, y + 6f, x + w - 6f, y + 30f);
                _hitRegions.Add(new HitRegion(HitKind.CardStarBtn, starRect, entry.Id));
                _renderTarget.FillRoundedRectangle(
                    new RoundedRectangle(ToRectF(starRect), 12f, 12f),
                    entry.IsStarred ? _amberSoftBrush! : _overlayPillBrush!);
                _renderTarget.DrawText(
                    "★",
                    _smallFormat!,
                    new Rect(starRect.Left + 6.5f, starRect.Top + 4.5f, 14f, 16f),
                    entry.IsStarred ? _amberBrush! : _textBrush!);
            }

            // Bottom hover micro-action capsule: [贴图 | OCR | ✨装裱 | 复制]
            if (isHovered)
            {
                const float capW = 196f;
                const float capH = 24f;
                float capX = x + (w - capW) / 2f;
                float capY = y + imgH - capH - 8f;
                var capRect = new RawRectF(capX, capY, capX + capW, capY + capH);
                _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(capRect), 12f, 12f), _capsuleBgBrush!);

                var rPin = new RawRectF(capX + 5f, capY + 3f, capX + 41f, capY + 21f);
                var rOcr = new RawRectF(capX + 44f, capY + 3f, capX + 82f, capY + 21f);
                var rClean = new RawRectF(capX + 85f, capY + 3f, capX + 143f, capY + 21f);
                var rCopy = new RawRectF(capX + 147f, capY + 3f, capX + 190f, capY + 21f);

                _hitRegions.Add(new HitRegion(HitKind.CardActionPinBtn, rPin, entry.Id));
                _hitRegions.Add(new HitRegion(HitKind.CardActionOcrBtn, rOcr, entry.Id));
                _hitRegions.Add(new HitRegion(HitKind.CardActionCleanShareBtn, rClean, entry.Id));
                _hitRegions.Add(new HitRegion(HitKind.CardActionCopyBtn, rCopy, entry.Id));

                if (_hoveredKind == HitKind.CardActionPinBtn)
                    _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(rPin), 9f, 9f), _btnHoverBrush!);
                if (_hoveredKind == HitKind.CardActionOcrBtn)
                    _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(rOcr), 9f, 9f), _btnHoverBrush!);
                if (_hoveredKind == HitKind.CardActionCleanShareBtn)
                    _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(rClean), 9f, 9f), _blueSoftBrush!);

                _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(rCopy), 9f, 9f), _blueBrush!);

                _renderTarget.DrawText("贴图", _microFormat!, new Rect(rPin.Left + 7f, rPin.Top + 2.5f, 30f, 14f), _textBrush!);
                _renderTarget.DrawText("OCR", _microFormat!, new Rect(rOcr.Left + 8f, rOcr.Top + 2.5f, 30f, 14f), _textBrush!);
                _renderTarget.DrawText("✨装裱", _microFormat!, new Rect(rClean.Left + 6f, rClean.Top + 2.5f, 48f, 14f), _blueTextBrush!);
                _renderTarget.DrawText("复制", _microFormat!, new Rect(rCopy.Left + 10f, rCopy.Top + 2.5f, 30f, 14f), _whiteBrush!);
            }
        }
        finally
        {
            _renderTarget.PopLayer();
        }

        // Outer card border (2px blue when selected, 1px blue-400/50 on hover, else white/8%)
        ID2D1SolidColorBrush borderBrush = isSelected
            ? _cardSelectedBorderBrush!
            : (isHovered ? _cardHoverBorderBrush! : _outerBorderBrush!);
        _renderTarget.DrawRoundedRectangle(
            new RoundedRectangle(ToRectF(cardRect), 12f, 12f),
            borderBrush,
            isSelected ? 2.0f : 1.0f,
            null!);
    }

    private void DrawMultiSelectBar(float dipW, float y)
    {
        var bar = new RawRectF(0f, y, dipW, y + MultiSelectBarHeight);
        _renderTarget!.FillRectangle(bar, _blueSoftBrush!);
        _renderTarget.DrawLine(new Vector2(0f, y + 0.5f), new Vector2(dipW, y + 0.5f), _cardHoverBorderBrush!, 1f, null);

        _renderTarget.DrawText($"已选 {_selectedIds.Count} 张", _smallFormat!, new Rect(10f, y + 11f, 64f, 16f), _blueTextBrush!);

        var clearRect = new RawRectF(dipW - 42f, y + 7f, dipW - 8f, y + 31f);
        var vertRect = new RawRectF(clearRect.Left - 66f, y + 7f, clearRect.Left - 4f, y + 31f);
        var horizRect = new RawRectF(vertRect.Left - 66f, y + 7f, vertRect.Left - 4f, y + 31f);

        _hitRegions.Add(new HitRegion(HitKind.StitchHorizBtn, horizRect));
        _hitRegions.Add(new HitRegion(HitKind.StitchVertBtn, vertRect));
        _hitRegions.Add(new HitRegion(HitKind.StitchClearBtn, clearRect));

        _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(horizRect), 6f, 6f), _blueBrush!);
        _renderTarget.DrawText("横向对比", _smallFormat!, new Rect(horizRect.Left + 8f, horizRect.Top + 4.5f, 54f, 16f), _whiteBrush!);

        _renderTarget.FillRoundedRectangle(new RoundedRectangle(ToRectF(vertRect), 6f, 6f), _indigoBrush!);
        _renderTarget.DrawText("纵向步骤", _smallFormat!, new Rect(vertRect.Left + 8f, vertRect.Top + 4.5f, 54f, 16f), _whiteBrush!);

        _renderTarget.DrawText("取消", _smallFormat!, new Rect(clearRect.Left + 6f, clearRect.Top + 4.5f, 28f, 16f), _mutedBrush!);
    }

    private void DrawFooter(float dipW, float y)
    {
        _renderTarget!.DrawLine(new Vector2(0f, y + 0.5f), new Vector2(dipW, y + 0.5f), _dividerBrush!, 1f, null);

        int unstarred = _store.GetUnstarredCount();
        _renderTarget.DrawText(
            $"{unstarred} / {VaultStore.MaxUnstarredCount} 张 · Ctrl+点击多选拼图",
            _microFormat!,
            new Rect(12f, y + 7.5f, dipW - 86f, 14f),
            _mutedBrush!);

        var clearRect = new RawRectF(dipW - 72f, y + 3f, dipW - 8f, y + FooterHeight - 3f);
        _hitRegions.Add(new HitRegion(HitKind.ClearUnstarredBtn, clearRect));
        _renderTarget.DrawText(
            "清空未星标",
            _microFormat!,
            new Rect(clearRect.Left + 4f, y + 7.5f, 60f, 14f),
            _hoveredKind == HitKind.ClearUnstarredBtn ? _roseBrush! : _mutedBrush!);
    }

    private void DrawUndoBanner(float dipW, float bottomY, string label, float ratio)
    {
        var bar = new RawRectF(10f, bottomY - UndoBarHeight - 8f, dipW - 10f, bottomY - 8f);
        _renderTarget!.FillRoundedRectangle(new RoundedRectangle(ToRectF(bar), 10f, 10f), _capsuleBgBrush!);

        float barW = bar.Right - bar.Left;
        _renderTarget.FillRectangle(new RawRectF(bar.Left + 6f, bar.Bottom - 2.5f, bar.Left + 6f + (barW - 12f) * ratio, bar.Bottom), _blueBrush!);
        _renderTarget.DrawText(label, _smallFormat!, new Rect(bar.Left + 12f, bar.Top + 10f, barW - 64f, 16f), _textBrush!);

        var undoBtn = new RawRectF(bar.Right - 48f, bar.Top + 6f, bar.Right - 8f, bar.Bottom - 7f);
        _hitRegions.Add(new HitRegion(HitKind.UndoBtn, undoBtn));
        _renderTarget.DrawText("撤销", _smallFormat!, new Rect(undoBtn.Left + 8f, undoBtn.Top + 3.5f, 32f, 16f), _blueTextBrush!);
    }

    private void DrawToast(float dipW, float bottomY)
    {
        var toast = new RawRectF(26f, bottomY - 40f, dipW - 26f, bottomY - 12f);
        _renderTarget!.FillRoundedRectangle(new RoundedRectangle(ToRectF(toast), 14f, 14f), _capsuleBgBrush!);
        _renderTarget.DrawRoundedRectangle(new RoundedRectangle(ToRectF(toast), 14f, 14f), _outerBorderBrush!, 1f, null!);
        _renderTarget.DrawText(_toastText, _microFormat!, new Rect(toast.Left + 12f, toast.Top + 7f, toast.Right - toast.Left - 24f, 16f), _textBrush!);
    }

    private void DrawEyeOffIcon(float cx, float cy, ID2D1SolidColorBrush brush)
    {
        _renderTarget!.DrawEllipse(new Ellipse(new Vector2(cx, cy), 5.5f, 3.6f), brush, 1.4f, null);
        _renderTarget.DrawEllipse(new Ellipse(new Vector2(cx, cy), 1.8f, 1.8f), brush, 1.4f, null);
        _renderTarget.DrawLine(new Vector2(cx - 6f, cy - 5.5f), new Vector2(cx + 6f, cy + 5.5f), brush, 1.5f, null);
    }

    private void DrawPinIcon(float cx, float cy, ID2D1SolidColorBrush brush)
    {
        _renderTarget!.DrawLine(new Vector2(cx - 4f, cy - 5f), new Vector2(cx + 4f, cy - 5f), brush, 1.5f, null);
        _renderTarget.DrawLine(new Vector2(cx - 2.5f, cy - 5f), new Vector2(cx - 3.5f, cy + 1f), brush, 1.4f, null);
        _renderTarget.DrawLine(new Vector2(cx + 2.5f, cy - 5f), new Vector2(cx + 3.5f, cy + 1f), brush, 1.4f, null);
        _renderTarget.DrawLine(new Vector2(cx - 5f, cy + 1f), new Vector2(cx + 5f, cy + 1f), brush, 1.5f, null);
        _renderTarget.DrawLine(new Vector2(cx, cy + 1f), new Vector2(cx, cy + 6.5f), brush, 1.5f, null);
    }

    private void DrawSettingsIcon(float cx, float cy, ID2D1SolidColorBrush brush)
    {
        _renderTarget!.DrawLine(new Vector2(cx - 5.5f, cy - 4f), new Vector2(cx + 5.5f, cy - 4f), brush, 1.4f, null);
        _renderTarget.FillEllipse(new Ellipse(new Vector2(cx - 2f, cy - 4f), 1.8f, 1.8f), brush);
        _renderTarget.DrawLine(new Vector2(cx - 5.5f, cy), new Vector2(cx + 5.5f, cy), brush, 1.4f, null);
        _renderTarget.FillEllipse(new Ellipse(new Vector2(cx + 2.5f, cy), 1.8f, 1.8f), brush);
        _renderTarget.DrawLine(new Vector2(cx - 5.5f, cy + 4f), new Vector2(cx + 5.5f, cy + 4f), brush, 1.4f, null);
        _renderTarget.FillEllipse(new Ellipse(new Vector2(cx - 1f, cy + 4f), 1.8f, 1.8f), brush);
    }

    private static string BuildOcrSnippet(string ocrText, string query)
    {
        string clean = ocrText.Replace('\r', ' ').Replace('\n', ' ');
        int idx = clean.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return clean.Length > 36 ? clean[..36] + "..." : clean;
        int start = Math.Max(0, idx - 10);
        int len = Math.Min(clean.Length - start, query.Length + 24);
        string sub = clean.Substring(start, len);
        return (start > 0 ? "..." : string.Empty) + sub + (start + len < clean.Length ? "..." : string.Empty);
    }

    private ID2D1Bitmap? GetOrLoadThumbnailBitmap(CaptureIndexEntry entry)
    {
        if (_renderTarget is null) return null;
        if (_thumbCache.TryGetValue(entry.Id, out ID2D1Bitmap? existing))
        {
            return existing;
        }

        string path = _store.GetThumbnailPath(entry);
        if (!File.Exists(path))
        {
            path = _store.GetRawImagePath(entry);
        }

        if (!VaultStore.DecodePngToBgra(path, out byte[] bgra, out int w, out int h))
        {
            return null;
        }

        fixed (byte* pData = bgra)
        {
            var props = new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96f, 96f);
            ID2D1Bitmap bmp = _renderTarget.CreateBitmap(new SizeI(w, h), (nint)pData, (uint)(w * 4), props);
            _thumbCache[entry.Id] = bmp;
            return bmp;
        }
    }

    private void ReleaseAllThumbnailBitmaps()
    {
        foreach (ID2D1Bitmap bmp in _thumbCache.Values)
        {
            bmp.Dispose();
        }
        _thumbCache.Clear();
    }

    private void CreateDirect2DResources()
    {
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory>();
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();

        _bodyFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 12.0f, "zh-CN");
        _smallFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.0f, "zh-CN");
        _microFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 10.0f, "zh-CN");
        _monoMicroFormat = _dwriteFactory.CreateTextFormat("Consolas", null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 10.0f, "en-US");

        RecreateRenderTarget();
    }

    private void RecreateRenderTarget()
    {
        ReleaseAllThumbnailBitmaps();
        DisposeRenderTargetResources();

        if (_d2dFactory is null || _hwnd == 0) return;

        int w = Math.Max(1, _clientPixelW > 0 ? _clientPixelW : LogicalWidth);
        int h = Math.Max(1, _clientPixelH > 0 ? _clientPixelH : 640);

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
        _acrylicBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(24 / 255f, 24 / 255f, 28 / 255f, 0.78f));
        _outerBorderBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.09f));
        _topHairlineBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.08f));
        _dividerBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.08f));
        _searchBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.06f));
        _cardBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.25f));
        _cardHoverBorderBrush = _renderTarget.CreateSolidColorBrush(new Color4(96 / 255f, 165 / 255f, 250 / 255f, 0.50f));
        _cardSelectedBorderBrush = _renderTarget.CreateSolidColorBrush(new Color4(59 / 255f, 130 / 255f, 246 / 255f, 1.0f));
        _blueBrush = _renderTarget.CreateSolidColorBrush(new Color4(59 / 255f, 130 / 255f, 246 / 255f, 1.0f));
        _blueSoftBrush = _renderTarget.CreateSolidColorBrush(new Color4(59 / 255f, 130 / 255f, 246 / 255f, 0.20f));
        _blueTextBrush = _renderTarget.CreateSolidColorBrush(new Color4(96 / 255f, 165 / 255f, 250 / 255f, 1.0f));
        _indigoBrush = _renderTarget.CreateSolidColorBrush(new Color4(99 / 255f, 102 / 255f, 241 / 255f, 1.0f));
        _amberBrush = _renderTarget.CreateSolidColorBrush(new Color4(251 / 255f, 191 / 255f, 36 / 255f, 1.0f));
        _amberSoftBrush = _renderTarget.CreateSolidColorBrush(new Color4(245 / 255f, 158 / 255f, 11 / 255f, 0.20f));
        _purpleBrush = _renderTarget.CreateSolidColorBrush(new Color4(192 / 255f, 132 / 255f, 252 / 255f, 1.0f));
        _purpleSoftBrush = _renderTarget.CreateSolidColorBrush(new Color4(168 / 255f, 85 / 255f, 247 / 255f, 0.20f));
        _purpleTextBrush = _renderTarget.CreateSolidColorBrush(new Color4(216 / 255f, 180 / 255f, 254 / 255f, 1.0f));
        _purpleBorderBrush = _renderTarget.CreateSolidColorBrush(new Color4(192 / 255f, 132 / 255f, 252 / 255f, 0.25f));
        _roseBrush = _renderTarget.CreateSolidColorBrush(new Color4(251 / 255f, 113 / 255f, 133 / 255f, 1.0f));
        _textBrush = _renderTarget.CreateSolidColorBrush(new Color4(244 / 255f, 244 / 255f, 245 / 255f, 1.0f));
        _mutedBrush = _renderTarget.CreateSolidColorBrush(new Color4(161 / 255f, 161 / 255f, 170 / 255f, 1.0f));
        _whiteBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 1.0f));
        _overlayPillBrush = _renderTarget.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.62f));
        _capsuleBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(12 / 255f, 12 / 255f, 16 / 255f, 0.84f));
        _snippetBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.58f));
        _btnHoverBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.12f));
    }

    private void ResizeRenderTarget()
    {
        if (_renderTarget is not null && _clientPixelW > 0 && _clientPixelH > 0)
        {
            _renderTarget.Resize(new SizeI(_clientPixelW, _clientPixelH));
        }
    }

    private static RectangleF ToRectF(RawRectF r) =>
        new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    private static string FormatRelativeTime(DateTimeOffset dt)
    {
        TimeSpan diff = DateTimeOffset.Now - dt;
        if (diff.TotalSeconds < 60) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}分钟前";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}小时前";
        return $"{(int)diff.TotalDays}天前";
    }

    private void DisposeRenderTargetResources()
    {
        _btnHoverBrush?.Dispose();
        _snippetBgBrush?.Dispose();
        _capsuleBgBrush?.Dispose();
        _overlayPillBrush?.Dispose();
        _whiteBrush?.Dispose();
        _mutedBrush?.Dispose();
        _textBrush?.Dispose();
        _roseBrush?.Dispose();
        _purpleBorderBrush?.Dispose();
        _purpleTextBrush?.Dispose();
        _purpleSoftBrush?.Dispose();
        _purpleBrush?.Dispose();
        _amberSoftBrush?.Dispose();
        _amberBrush?.Dispose();
        _indigoBrush?.Dispose();
        _blueTextBrush?.Dispose();
        _blueSoftBrush?.Dispose();
        _blueBrush?.Dispose();
        _cardSelectedBorderBrush?.Dispose();
        _cardHoverBorderBrush?.Dispose();
        _cardBgBrush?.Dispose();
        _searchBgBrush?.Dispose();
        _dividerBrush?.Dispose();
        _topHairlineBrush?.Dispose();
        _outerBorderBrush?.Dispose();
        _acrylicBgBrush?.Dispose();
        _renderTarget?.Dispose();
        _renderTarget = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isVisible = false;

        _store.ItemsChanged -= OnStoreItemsChanged;
        _store.UndoStateChanged -= OnStoreUndoChanged;

        if (_hwnd != 0)
        {
            Win32.KillTimer(_hwnd, UndoRefreshTimerId);
            Win32.DestroyWindow(_hwnd);
            _hwnd = 0;
        }

        ReleaseAllThumbnailBitmaps();
        DisposeRenderTargetResources();

        _monoMicroFormat?.Dispose();
        _microFormat?.Dispose();
        _smallFormat?.Dispose();
        _bodyFormat?.Dispose();
        _dwriteFactory?.Dispose();
        _d2dFactory?.Dispose();
    }
}
