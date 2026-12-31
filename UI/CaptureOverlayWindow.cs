using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using SnapVault.Capture;
using SnapVault.Core;
using SnapVault.Native;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace SnapVault.UI;

internal enum CaptureMode
{
    Standard = 0,
    SilentOcr = 1
}

internal enum CaptureCompletionAction
{
    Cancel = 0,
    Copy = 1,
    Pin = 2,
    Ocr = 3,
    SilentOcr = 4,
    ScrollCapture = 5
}

internal sealed record CaptureOverlayResult(
    bool Confirmed,
    Win32.RECT SelectionBoundsScreen,
    string PickedHexColor,
    byte[]? CroppedBgraPixels,
    int CropWidth,
    int CropHeight,
    byte[]? RawCroppedBgraPixels = null,
    int RawWidth = 0,
    int RawHeight = 0,
    IReadOnlyList<VectorAnnotation>? Annotations = null,
    bool CleanShareEnabled = false,
    CleanShareStyle? CleanShareStyle = null,
    CaptureCompletionAction Action = CaptureCompletionAction.Copy);

internal sealed unsafe class CaptureOverlayWindow : IDisposable
{
    private const string WindowClassName = "SnapVault_CaptureOverlay";
    private const uint WM_APP_OCR_COMPLETE = Win32.WM_APP + 10;
    private const nuint ScrollAnimTimerId = 0x5201;
    private const int MaxPreviewChunkHeight = 8192;

    // Magnifier proportions aligned with docs/snapvault.html: 136x116 card, 124x84 (31x21 @ 4x) viewport.
    private const int MagnifierSourceWidth = 31;
    private const int MagnifierSourceHeight = 21;
    private const int MagnifierViewportWidth = 124;
    private const int MagnifierViewportHeight = 84;
    private const int MagnifierCardWidth = 136;
    private const int MagnifierCardHeight = 116;
    private const int HandleHitRadius = 7;

    private enum OverlayState
    {
        Hovering,
        PendingClickOrDrag,
        DraggingNewSelection,
        Selected,
        MovingSelection,
        ResizingSelection,
        DrawingAnnotation,
        PendingMaskOrMoveSelection,
        DraggingFoldCut
    }

    private enum ResizeHandle
    {
        None = 0,
        TopLeft,
        Top,
        TopRight,
        Right,
        BottomRight,
        Bottom,
        BottomLeft,
        Left
    }

    private enum ToolbarAction
    {
        Rect,
        Arrow,
        Mosaic,
        NumberBubble,
        Spotlight,
        FoldCut,
        SmartRedact,
        CleanShare,
        Undo,
        Pin,
        Ocr,
        ScrollCapture,
        Confirm
    }

    private readonly record struct ToolbarButtonHit(
        ToolbarAction Action,
        RawRectF Bounds,
        string Tooltip);

    private enum UndoKind
    {
        AddSingle,
        AddBatch,
        ToggleRedaction
    }

    private sealed class UndoEntry
    {
        public UndoKind Kind { get; init; }
        public VectorAnnotation? Single { get; init; }
        public List<VectorAnnotation>? Batch { get; init; }
        public bool PreviousActive { get; init; }
        public bool PreviousRedactionApplied { get; init; }
    }

    // Strong static delegate reference so GC never collects WndProc.
    private static readonly Win32.WndProcDelegate s_wndProc = StaticWndProc;
    private static readonly nint s_wndProcPtr = Marshal.GetFunctionPointerForDelegate(s_wndProc);
    private static CaptureOverlayWindow? s_activeInstance;
    private static bool s_classRegistered;

    private readonly CapturedScreen _screen;
    private readonly WindowDetector _detector;
    private readonly Action<CaptureOverlayResult> _onCompleted;
    private readonly CaptureMode _mode;
    private readonly bool _isStealthMode;
    private readonly bool _isSecondaryEdit;
    private readonly bool _isScrollablePreview;
    private readonly bool _ownsScreen;
    private readonly byte[]? _previewRawBgra;
    private readonly int _previewRawW;
    private readonly int _previewRawH;
    private readonly Win32.RECT _previewSourceRegionScreen;

    private nint _hwnd;
    private float _uiScale = 1.0f;
    private bool _closed;
    private bool _disposed;

    // Direct2D / DirectWrite resources
    private ID2D1Factory? _d2dFactory;
    private IDWriteFactory? _dwriteFactory;
    private ID2D1HwndRenderTarget? _renderTarget;
    private ID2D1Bitmap? _screenBitmap;
    private ID2D1StrokeStyle? _stealthDashStyle;
    private ID2D1SolidColorBrush? _dimBrush;
    private ID2D1SolidColorBrush? _borderBrush;
    private ID2D1SolidColorBrush? _handleBorderBrush;
    private ID2D1SolidColorBrush? _whiteBrush;
    private ID2D1SolidColorBrush? _blackBrush;
    private ID2D1SolidColorBrush? _acrylicBgBrush;
    private ID2D1SolidColorBrush? _acrylicBorderBrush;
    private ID2D1SolidColorBrush? _badgeBgBrush;
    private ID2D1SolidColorBrush? _textBrush;
    private ID2D1SolidColorBrush? _mutedTextBrush;
    private ID2D1SolidColorBrush? _magHexBrush;
    private ID2D1SolidColorBrush? _magBoxFillBrush;
    private ID2D1SolidColorBrush? _toolbarHoverBrush;
    private ID2D1SolidColorBrush? _toolbarActiveBrush;
    private ID2D1SolidColorBrush? _accentTextBrush;
    private ID2D1SolidColorBrush? _spotlightIconBrush;
    private ID2D1SolidColorBrush? _spotlightHoverBrush;
    private ID2D1SolidColorBrush? _cleanShareActiveBrush;
    private ID2D1SolidColorBrush? _cleanShareIconBrush;
    private ID2D1SolidColorBrush? _pinPillBgBrush;
    private ID2D1SolidColorBrush? _pinPillHoverBrush;
    private ID2D1SolidColorBrush? _pinPillTextBrush;
    private ID2D1SolidColorBrush? _ocrPillBgBrush;
    private ID2D1SolidColorBrush? _ocrPillHoverBrush;
    private ID2D1SolidColorBrush? _ocrPillTextBrush;
    private ID2D1SolidColorBrush? _confirmBgBrush;
    private ID2D1SolidColorBrush? _confirmHoverBrush;
    private ID2D1SolidColorBrush? _dividerBrush;
    private ID2D1SolidColorBrush? _amberDotBrush;
    private ID2D1SolidColorBrush? _amberGlowBrush;
    private ID2D1SolidColorBrush? _greenDotBrush;
    private ID2D1SolidColorBrush? _shadowBrush;
    private IDWriteTextFormat? _uiTextFormat;
    private IDWriteTextFormat? _bannerTextFormat;
    private IDWriteTextFormat? _monoTextFormat;
    private IDWriteTextFormat? _magMonoFormat;
    private IDWriteTextFormat? _tooltipTextFormat;
    private IDWriteTextFormat? _pillTextFormat;
    private IDWriteTextFormat? _iconTextFormat;

    // Selection & drag state
    private OverlayState _state = OverlayState.Hovering;
    private Win32.POINT _cursorScreen;
    private Win32.POINT _downScreen;
    private Win32.RECT _hoveredSnapRect;
    private string _hoveredSnapLabel = "桌面屏幕";
    private Win32.RECT _selectionRect;
    private Win32.RECT _dragOriginRect;
    private ResizeHandle _activeHandle;
    private string _copiedHexNotice = string.Empty;
    private long _copiedNoticeExpireTick;

    // Annotation & toolbar state
    private AnnotationTool _activeTool = AnnotationTool.None;
    private string _activeColorHex = "#EF4444";
    private readonly List<VectorAnnotation> _annotations = [];
    private VectorAnnotation? _draftAnnotation;
    private readonly Stack<UndoEntry> _undoStack = new();
    private readonly MosaicBitmapCache _mosaicCache = new();
    private readonly CleanShareStyle _cleanShareStyle = new();
    private RawRectF _toolbarBounds;
    private readonly List<ToolbarButtonHit> _toolbarButtons = [];
    private ToolbarAction? _hoveredToolbarAction;
    private string _pendingMaskToggleId = string.Empty;
    private string? _hoveredInactiveMaskId;
    private string _toastMessage = string.Empty;
    private long _toastExpireTick;
    private long _lastBubbleTick;
    private Win32.POINT _lastBubblePt;

    // Fold-Cut (Ctrl+vertical drag) & offscreen preview cache
    private float _foldDraftDisplayY1;
    private float _foldDraftDisplayY2;
    private ID2D1BitmapRenderTarget? _foldSourceRt;
    private int _foldSourceW;
    private int _foldSourceH;
    private ID2D1BitmapRenderTarget? _foldComposedRt;
    private int _foldComposedW;
    private int _foldComposedH;
    private bool _foldPreviewDirty = true;

    // Scrollable preview & edit state (for tall scroll captures & Vault secondary edit)
    private readonly List<(int StartY, int Height, ID2D1Bitmap Bitmap)> _previewChunks = [];
    private float _scrollOffsetY;
    private float _targetScrollOffsetY;
    private bool _scrollTimerActive;

    // Async OCR smart redaction state
    private readonly object _ocrLock = new();
    private int _ocrGeneration;
    private CancellationTokenSource? _ocrCts;
    private bool _ocrScanning;
    private List<RedactionMatch> _pendingScanResult = [];
    private List<RedactionMatch> _detectedRedactions = [];
    private bool _redactionApplied;

    internal bool IsOpen => _hwnd != 0 && !_closed && !_disposed;
    internal bool IsSecondaryEdit => _isSecondaryEdit;
    internal bool IsScrollablePreview => _isScrollablePreview;

    internal CaptureOverlayWindow(
        CapturedScreen screen,
        WindowDetector detector,
        Action<CaptureOverlayResult> onCompleted,
        CaptureMode mode = CaptureMode.Standard,
        bool isStealthMode = false,
        IReadOnlyList<VectorAnnotation>? initialAnnotations = null,
        bool isSecondaryEdit = false,
        bool ownsScreen = false,
        bool isScrollablePreview = false,
        byte[]? previewRawBgra = null,
        int previewRawW = 0,
        int previewRawH = 0,
        Win32.RECT previewSourceRegionScreen = default)
    {
        _screen = screen;
        _detector = detector;
        _onCompleted = onCompleted;
        _mode = mode;
        _isStealthMode = isStealthMode;
        _isSecondaryEdit = isSecondaryEdit;
        _isScrollablePreview = isScrollablePreview;
        _ownsScreen = ownsScreen;
        _previewRawBgra = previewRawBgra;
        _previewRawW = previewRawW;
        _previewRawH = previewRawH;
        _previewSourceRegionScreen = previewSourceRegionScreen;

        if (initialAnnotations is not null)
        {
            for (int i = 0; i < initialAnnotations.Count; i++)
            {
                _annotations.Add(initialAnnotations[i].Clone());
            }
        }

        Win32.GetCursorPos(out _cursorScreen);
        _hoveredSnapRect = _detector.HitTest(_cursorScreen.X, _cursorScreen.Y, out _hoveredSnapLabel);
    }

    internal static CaptureOverlayWindow CreateForScrollCapturePreview(
        byte[] rawBgra,
        int rawW,
        int rawH,
        Win32.RECT sourceRegionScreen,
        bool isStealthMode,
        Action<CaptureOverlayResult> onCompleted)
    {
        return CreateScrollablePreviewInternal(
            rawBgra,
            rawW,
            rawH,
            sourceRegionScreen,
            initialAnnotations: null,
            cleanShareStyle: null,
            cleanShareEnabled: false,
            isStealthMode: isStealthMode,
            isSecondaryEdit: false,
            onCompleted: onCompleted);
    }

    internal static CaptureOverlayWindow CreateForSecondaryEdit(
        CaptureIndexEntry entry,
        byte[] rawBgra,
        int rawW,
        int rawH,
        Action<CaptureOverlayResult> onCompleted)
    {
        var style = new CleanShareStyle();
        if (entry.CleanShare is not null)
        {
            style.Enabled = entry.CleanShareEnabled;
            style.Padding = entry.CleanShare.Padding;
            style.CornerRadius = entry.CleanShare.CornerRadius;
            style.ShadowBlurRadius = entry.CleanShare.ShadowBlurRadius;
            style.ShadowOffsetY = entry.CleanShare.ShadowOffsetY;
            style.ShadowOpacity = entry.CleanShare.ShadowOpacity;
            style.ThemeIndex = entry.CleanShare.ThemeIndex;
        }
        else
        {
            style.Enabled = entry.CleanShareEnabled;
        }

        return CreateScrollablePreviewInternal(
            rawBgra,
            rawW,
            rawH,
            new Win32.RECT(entry.ScreenX, entry.ScreenY, entry.ScreenX + rawW, entry.ScreenY + rawH),
            initialAnnotations: entry.Annotations,
            cleanShareStyle: style,
            cleanShareEnabled: entry.CleanShareEnabled,
            isStealthMode: false,
            isSecondaryEdit: true,
            onCompleted: onCompleted);
    }

    private static CaptureOverlayWindow CreateScrollablePreviewInternal(
        byte[] rawBgra,
        int rawW,
        int rawH,
        Win32.RECT sourceRegionScreen,
        IReadOnlyList<VectorAnnotation>? initialAnnotations,
        CleanShareStyle? cleanShareStyle,
        bool cleanShareEnabled,
        bool isStealthMode,
        bool isSecondaryEdit,
        Action<CaptureOverlayResult> onCompleted)
    {
        Win32.GetCursorPos(out Win32.POINT pt);
        nint hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = (uint)sizeof(Win32.MONITORINFO) };
        Win32.RECT monRect = Win32.GetMonitorInfoW(hMon, ref mi)
            ? mi.rcMonitor
            : new Win32.RECT(0, 0, 1920, 1080);

        byte[] bgStub = new byte[Math.Max(1, monRect.Width) * 4];
        var screen = new CapturedScreen(
            monRect,
            bgStub,
            [new MonitorCaptureInfo("ScrollablePreview", monRect, Format.B8G8R8A8_UNorm, false, 1.0f, 1000f, ModeRotation.Identity)],
            0);

        byte[] rawCopy = new byte[rawW * rawH * 4];
        Buffer.BlockCopy(rawBgra, 0, rawCopy, 0, Math.Min(rawBgra.Length, rawCopy.Length));

        var detector = new WindowDetector();
        var overlay = new CaptureOverlayWindow(
            screen,
            detector,
            onCompleted,
            CaptureMode.Standard,
            isStealthMode: isStealthMode,
            initialAnnotations: initialAnnotations,
            isSecondaryEdit: isSecondaryEdit,
            ownsScreen: true,
            isScrollablePreview: true,
            previewRawBgra: rawCopy,
            previewRawW: rawW,
            previewRawH: rawH,
            previewSourceRegionScreen: sourceRegionScreen);

        overlay._selectionRect = new Win32.RECT(0, 0, rawW, rawH);
        overlay._state = OverlayState.Selected;
        overlay._redactionApplied = overlay._annotations.Any(a => a.Kind == AnnotationKind.RedactMask && a.IsActive);
        if (cleanShareStyle is not null)
        {
            overlay._cleanShareStyle.Enabled = cleanShareEnabled;
            overlay._cleanShareStyle.Padding = cleanShareStyle.Padding;
            overlay._cleanShareStyle.CornerRadius = cleanShareStyle.CornerRadius;
            overlay._cleanShareStyle.ShadowBlurRadius = cleanShareStyle.ShadowBlurRadius;
            overlay._cleanShareStyle.ShadowOffsetY = cleanShareStyle.ShadowOffsetY;
            overlay._cleanShareStyle.ShadowOpacity = cleanShareStyle.ShadowOpacity;
            overlay._cleanShareStyle.ThemeIndex = cleanShareStyle.ThemeIndex;
        }
        else
        {
            overlay._cleanShareStyle.Enabled = cleanShareEnabled;
        }

        return overlay;
    }

    internal void Show()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        nint hInstance = Win32.GetModuleHandleW(null);
        EnsureWindowClassRegistered(hInstance);

        Win32.RECT vb = _screen.VirtualBounds;
        s_activeInstance = this;

        _hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW,
            WindowClassName,
            "SnapVault Capture Overlay",
            Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN,
            vb.Left,
            vb.Top,
            vb.Width,
            vb.Height,
            0,
            0,
            hInstance,
            0);

        if (_hwnd == 0)
        {
            s_activeInstance = null;
            throw new InvalidOperationException($"Failed to create capture overlay window (error {Marshal.GetLastWin32Error()}).");
        }

        int disableTransitions = 1;
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_TRANSITIONS_FORCEDISABLED, &disableTransitions, sizeof(int));
        int doNotRound = Win32.DWMWCP_DONOTROUND;
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, &doNotRound, sizeof(int));

        CreateDirect2DResources();

        if (_state == OverlayState.Selected)
        {
            StartSelectionOcrScan();
        }

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetWindowPos(
            _hwnd,
            Win32.HWND_TOPMOST,
            vb.Left,
            vb.Top,
            vb.Width,
            vb.Height,
            Win32.SWP_SHOWWINDOW);
        Win32.SetForegroundWindow(_hwnd);
        Win32.SetFocus(_hwnd);
        Win32.InvalidateRect(_hwnd, null, false);
        Win32.UpdateWindow(_hwnd);
        DiagnosticsLog.Info("CaptureOverlay", $"Show: hwnd=0x{_hwnd:X}, bounds={vb.Left},{vb.Top},{vb.Width}x{vb.Height}, state={_state}");
    }

    internal static bool RunRenderSmokeTest(CapturedScreen screen, WindowDetector detector, out string detail)
    {
        CaptureOverlayWindow? overlay = null;
        try
        {
            overlay = new CaptureOverlayWindow(screen, detector, _ => { });
            nint hInstance = Win32.GetModuleHandleW(null);
            EnsureWindowClassRegistered(hInstance);

            Win32.RECT vb = screen.VirtualBounds;
            s_activeInstance = overlay;
            overlay._hwnd = Win32.CreateWindowExW(
                Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE,
                WindowClassName,
                "SnapVault SmokeTest Overlay",
                Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN,
                vb.Left,
                vb.Top,
                vb.Width,
                vb.Height,
                0,
                0,
                hInstance,
                0);

            if (overlay._hwnd == 0)
            {
                detail = $"CreateWindowExW failed ({Marshal.GetLastWin32Error()}).";
                return false;
            }

            overlay.CreateDirect2DResources();
            overlay._state = OverlayState.Hovering;
            overlay.Render();

            detail = $"D2D HwndRenderTarget {vb.Width}x{vb.Height} rendered frozen bitmap + mask + 136x116 magnifier + top banner cleanly.";
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
        finally
        {
            overlay?.Dispose();
        }
    }

    internal static bool RunPhase3RenderSmokeTest(CapturedScreen screen, WindowDetector detector, out string detail)
    {
        CaptureOverlayWindow? overlay = null;
        try
        {
            overlay = new CaptureOverlayWindow(screen, detector, _ => { });
            nint hInstance = Win32.GetModuleHandleW(null);
            EnsureWindowClassRegistered(hInstance);

            Win32.RECT vb = screen.VirtualBounds;
            s_activeInstance = overlay;
            overlay._hwnd = Win32.CreateWindowExW(
                Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE,
                WindowClassName,
                "SnapVault Phase3 SmokeTest Overlay",
                Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN,
                vb.Left,
                vb.Top,
                vb.Width,
                vb.Height,
                0,
                0,
                hInstance,
                0);

            if (overlay._hwnd == 0)
            {
                detail = $"CreateWindowExW failed ({Marshal.GetLastWin32Error()}).";
                return false;
            }

            overlay.CreateDirect2DResources();

            // Verify drag-selection state machine from Hovering and from full-screen Selected state.
            static nint MakeLParam(int x, int y) => (nint)(((y & 0xFFFF) << 16) | (x & 0xFFFF));
            overlay._state = OverlayState.Hovering;
            overlay.HandleMessage(overlay._hwnd, Win32.WM_LBUTTONDOWN, Win32.MK_LBUTTON, MakeLParam(60, 50));
            overlay.HandleMessage(overlay._hwnd, Win32.WM_MOUSEMOVE, Win32.MK_LBUTTON, MakeLParam(260, 210));
            overlay.HandleMessage(overlay._hwnd, Win32.WM_LBUTTONUP, 0, MakeLParam(260, 210));
            if (overlay._state != OverlayState.Selected || overlay._selectionRect.Width < 200 || overlay._selectionRect.Height < 160)
            {
                detail = $"Drag selection from Hovering failed (state={overlay._state}, rect={overlay._selectionRect.Width}x{overlay._selectionRect.Height}).";
                return false;
            }

            overlay._selectionRect = vb;
            overlay._state = OverlayState.Selected;
            overlay._activeTool = AnnotationTool.None;
            overlay.HandleMessage(overlay._hwnd, Win32.WM_LBUTTONDOWN, Win32.MK_LBUTTON, MakeLParam(80, 70));
            overlay.HandleMessage(overlay._hwnd, Win32.WM_MOUSEMOVE, Win32.MK_LBUTTON, MakeLParam(240, 190));
            overlay.HandleMessage(overlay._hwnd, Win32.WM_LBUTTONUP, 0, MakeLParam(240, 190));
            if (overlay._state != OverlayState.Selected || overlay._selectionRect.Width < 160 || overlay._selectionRect.Width >= vb.Width)
            {
                detail = $"Re-drag selection from full-screen Selected failed (state={overlay._state}, rect={overlay._selectionRect.Width}x{overlay._selectionRect.Height}).";
                return false;
            }

            overlay._annotations.Clear();
            overlay._undoStack.Clear();

            int selW = Math.Min(480, Math.Max(160, vb.Width / 2));
            int selH = Math.Min(300, Math.Max(120, vb.Height / 2));
            overlay._selectionRect = new Win32.RECT(vb.Left + 40, vb.Top + 40, vb.Left + 40 + selW, vb.Top + 40 + selH);
            if (overlay.HitTestResizeHandle(overlay._selectionRect, overlay._selectionRect.Left + 30, overlay._selectionRect.Top) != ResizeHandle.Top)
            {
                detail = "Full-edge resize hit-test failed on top border off-midpoint.";
                return false;
            }
            overlay._state = OverlayState.Selected;
            overlay._activeTool = AnnotationTool.Spotlight;
            overlay._cleanShareStyle.Enabled = true;

            overlay._detectedRedactions.Add(new RedactionMatch(SensitiveCategory.Phone, 20, 20, 140, 42));
            overlay._annotations.Add(new VectorAnnotation { Kind = AnnotationKind.Spotlight, X1 = 15, Y1 = 15, X2 = 220, Y2 = 130, DimOpacity = 0.58f });
            overlay._annotations.Add(new VectorAnnotation { Kind = AnnotationKind.Rectangle, X1 = 30, Y1 = 30, X2 = 180, Y2 = 110, ColorHex = "#EF4444" });
            overlay._annotations.Add(new VectorAnnotation { Kind = AnnotationKind.Arrow, X1 = 200, Y1 = 80, X2 = 310, Y2 = 140, ColorHex = "#EF4444" });
            overlay._annotations.Add(new VectorAnnotation { Kind = AnnotationKind.Mosaic, X1 = 40, Y1 = 150, X2 = 160, Y2 = 195, BlockSize = 8 });
            overlay._annotations.Add(new VectorAnnotation { Kind = AnnotationKind.NumberBubble, X1 = 210, Y1 = 45, Number = 1, ColorHex = "#EF4444" });
            overlay._annotations.Add(new VectorAnnotation { Kind = AnnotationKind.RedactMask, X1 = 20, Y1 = 20, X2 = 140, Y2 = 42, BlockSize = 5, CornerRadius = 4.0f, SensitiveKind = SensitiveCategory.Phone });

            overlay._foldPreviewDirty = true;
            overlay.Render();

            // Verify Fold-Cut offscreen preview & CleanShareComposer height reduction + multi-segment fold & Ctrl+Z undo
            overlay._annotations.Add(new VectorAnnotation { Kind = AnnotationKind.FoldCut, X1 = 0, X2 = selW, Y1 = 50, Y2 = 90, IsActive = true });
            overlay._annotations.Add(new VectorAnnotation { Kind = AnnotationKind.FoldCut, X1 = 0, X2 = selW, Y1 = 120, Y2 = 150, IsActive = true });
            overlay._foldPreviewDirty = true;
            overlay.Render();

            byte[] testSrc = new byte[selW * selH * 4];
            Array.Fill(testSrc, (byte)0x90);
            CompositeImageResult foldOut = CleanShareComposer.Compose(testSrc, selW, selH, overlay._annotations, null);
            if (foldOut.Height != selH - 70)
            {
                detail = $"Multi-segment FoldCut Compose height mismatch: expected {selH - 70}, got {foldOut.Height}.";
                return false;
            }

            // Verify scrollable preview mode on a tall (600x2400) image + mouse wheel scroll + step-by-step undo
            byte[] tallSrc = new byte[600 * 2400 * 4];
            Array.Fill(tallSrc, (byte)0x88);
            using CaptureOverlayWindow tallOverlay = CreateForScrollCapturePreview(
                tallSrc,
                600,
                2400,
                new Win32.RECT(100, 100, 700, 400),
                isStealthMode: false,
                _ => { });
            tallOverlay._hwnd = Win32.CreateWindowExW(
                Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE,
                WindowClassName,
                "SnapVault ScrollPreview SmokeTest",
                Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN,
                vb.Left,
                vb.Top,
                vb.Width,
                vb.Height,
                0,
                0,
                hInstance,
                0);
            if (tallOverlay._hwnd == 0)
            {
                detail = "ScrollPreview SmokeTest CreateWindowExW failed.";
                return false;
            }
            tallOverlay.CreateDirect2DResources();
            tallOverlay._annotations.Add(new VectorAnnotation { Kind = AnnotationKind.FoldCut, X1 = 0, X2 = 600, Y1 = 200, Y2 = 400, IsActive = true });
            tallOverlay._undoStack.Push(new UndoEntry { Kind = UndoKind.AddSingle, Single = tallOverlay._annotations[^1] });
            tallOverlay._annotations.Add(new VectorAnnotation { Kind = AnnotationKind.FoldCut, X1 = 0, X2 = 600, Y1 = 800, Y2 = 1000, IsActive = true });
            tallOverlay._undoStack.Push(new UndoEntry { Kind = UndoKind.AddSingle, Single = tallOverlay._annotations[^1] });
            tallOverlay.OnMouseWheel(unchecked((nuint)(uint)(-120 << 16)));
            tallOverlay.Render();
            tallOverlay.PerformUndo(allowFallbackFoldUndo: true);
            if (tallOverlay.GetActiveFoldLayout().RemovedHeight != 200)
            {
                detail = $"ScrollPreview step undo failed (removed={tallOverlay.GetActiveFoldLayout().RemovedHeight}).";
                return false;
            }

            detail = $"D2D Phase3 overlay rendered {selW}x{selH} (folded->{foldOut.Height}) + toolbar ({overlay._toolbarButtons.Count} buttons) + 8 vector annotations + scrollable 600x2400 preview.";
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
        finally
        {
            overlay?.Dispose();
        }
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
                hCursor = Win32.LoadCursorW(0, Win32.IDC_CROSS),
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
            CaptureOverlayWindow? instance = s_activeInstance;
            if (instance is not null && (instance._hwnd == 0 || instance._hwnd == hWnd))
            {
                return instance.HandleMessage(hWnd, msg, wParam, lParam);
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("CaptureOverlay", $"StaticWndProc(msg=0x{msg:X})", ex);
            if (s_activeInstance is { _closed: false } active)
            {
                try { active.CancelAndClose(); } catch { }
            }
        }
        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private nint HandleMessage(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case Win32.WM_ERASEBKGND:
                return 1;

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

            case Win32.WM_SETCURSOR:
                UpdateCursorShape();
                return 1;

            case Win32.WM_MOUSEACTIVATE:
                return Win32.MA_ACTIVATE;

            case Win32.WM_SIZE:
            {
                int w = (int)(lParam.ToInt64() & 0xFFFF);
                int h = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (_renderTarget is not null && w > 0 && h > 0)
                {
                    _renderTarget.Resize(new SizeI(w, h));
                }
                return 0;
            }

            case Win32.WM_MOUSEMOVE:
                OnMouseMove(lParam, wParam);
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
                OnMouseWheel(wParam);
                return 0;

            case Win32.WM_TIMER:
                if (wParam == ScrollAnimTimerId)
                {
                    OnScrollAnimationTick();
                    return 0;
                }
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);

            case Win32.WM_KEYDOWN:
                OnKeyDown((uint)wParam);
                if ((uint)wParam == Win32.VK_CONTROL && _state == OverlayState.Selected)
                {
                    UpdateCursorShape();
                }
                return 0;

            case Win32.WM_KEYUP:
                if ((uint)wParam == Win32.VK_CONTROL && _state == OverlayState.Selected)
                {
                    UpdateCursorShape();
                }
                return 0;

            case Win32.WM_SYSKEYDOWN:
            {
                uint vk = (uint)wParam;
                if (vk is not (Win32.VK_MENU or Win32.VK_LMENU or Win32.VK_RMENU))
                {
                    OnKeyDown(vk);
                }
                return 0;
            }

            case Win32.WM_SYSKEYUP:
            case Win32.WM_SYSCHAR:
                return 0;

            case Win32.WM_SYSCOMMAND:
                if ((wParam & 0xFFF0) == Win32.SC_KEYMENU)
                {
                    return 0;
                }
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);

            case Win32.WM_DPICHANGED:
                UpdateUiScale();
                RecreateTextFormats();
                Win32.InvalidateRect(_hwnd, null, false);
                return 0;

            case WM_APP_OCR_COMPLETE:
                OnOcrScanComplete((int)wParam);
                return 0;

            case Win32.WM_KILLFOCUS:
            case Win32.WM_CAPTURECHANGED:
            case Win32.WM_CANCELMODE:
                CancelActiveDragIfAny();
                return 0;

            case Win32.WM_CLOSE:
                CancelAndClose();
                return 0;

            case Win32.WM_DESTROY:
                if (_scrollTimerActive && hWnd != 0)
                {
                    Win32.KillTimer(hWnd, ScrollAnimTimerId);
                    _scrollTimerActive = false;
                }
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

    private void OnMouseMove(nint lParam, nuint wParam)
    {
        Win32.POINT pt = ClientToScreen(lParam);
        _cursorScreen = ClampToVirtualBounds(pt);

        bool leftDown = (wParam & Win32.MK_LBUTTON) != 0;

        if (!leftDown && _state is OverlayState.PendingClickOrDrag
            or OverlayState.DraggingNewSelection
            or OverlayState.MovingSelection
            or OverlayState.ResizingSelection
            or OverlayState.DrawingAnnotation
            or OverlayState.PendingMaskOrMoveSelection
            or OverlayState.DraggingFoldCut)
        {
            CancelActiveDragIfAny();
        }

        switch (_state)
        {
            case OverlayState.Hovering:
                _hoveredSnapRect = _detector.HitTest(_cursorScreen.X, _cursorScreen.Y, out _hoveredSnapLabel);
                break;

            case OverlayState.PendingClickOrDrag:
            {
                int dx = Math.Abs(_cursorScreen.X - _downScreen.X);
                int dy = Math.Abs(_cursorScreen.Y - _downScreen.Y);
                if (dx >= 4 || dy >= 4)
                {
                    _state = OverlayState.DraggingNewSelection;
                    _selectionRect = NormalizeSelection(_downScreen, _cursorScreen);
                }
                break;
            }

            case OverlayState.DraggingNewSelection:
                _selectionRect = NormalizeSelection(_downScreen, _cursorScreen);
                break;

            case OverlayState.PendingMaskOrMoveSelection:
            {
                int dx = _cursorScreen.X - _downScreen.X;
                int dy = _cursorScreen.Y - _downScreen.Y;
                if (Math.Abs(dx) >= 4 || Math.Abs(dy) >= 4)
                {
                    _pendingMaskToggleId = string.Empty;
                    _state = OverlayState.MovingSelection;
                    _selectionRect = ClampMovedRect(_dragOriginRect, dx, dy, _screen.VirtualBounds);
                }
                break;
            }

            case OverlayState.MovingSelection:
            {
                int dx = _cursorScreen.X - _downScreen.X;
                int dy = _cursorScreen.Y - _downScreen.Y;
                _selectionRect = ClampMovedRect(_dragOriginRect, dx, dy, _screen.VirtualBounds);
                break;
            }

            case OverlayState.ResizingSelection:
            {
                int dx = _cursorScreen.X - _downScreen.X;
                int dy = _cursorScreen.Y - _downScreen.Y;
                _selectionRect = ResizeRect(_dragOriginRect, _activeHandle, dx, dy, _screen.VirtualBounds);
                break;
            }

            case OverlayState.DrawingAnnotation:
                if (_draftAnnotation is not null)
                {
                    FoldCutLayout foldLayout = GetActiveFoldLayout();
                    GetRawSelectionRelativePoint(_cursorScreen, foldLayout, out float rx, out float ry);
                    _draftAnnotation.X2 = rx;
                    _draftAnnotation.Y2 = ry;
                    _foldPreviewDirty = true;
                }
                break;

            case OverlayState.DraggingFoldCut:
            {
                FoldCutLayout foldLayout = GetActiveFoldLayout();
                if (_isScrollablePreview)
                {
                    Win32.RECT vp = ComputeScrollableViewportRect(foldLayout, out float zoom, out float maxScrollY);
                    float localRelY = Math.Clamp(_cursorScreen.Y - vp.Top, 0f, vp.Height);
                    if (maxScrollY > 0.5f)
                    {
                        float edgeBand = 24f * _uiScale;
                        if (localRelY < edgeBand && _targetScrollOffsetY > 0f)
                        {
                            ScrollByDelta(-24f);
                        }
                        else if (localRelY > vp.Height - edgeBand && _targetScrollOffsetY < maxScrollY)
                        {
                            ScrollByDelta(24f);
                        }
                    }
                    _foldDraftDisplayY2 = Math.Clamp((localRelY + _scrollOffsetY) / zoom, 0f, foldLayout.FoldedHeight);
                }
                else
                {
                    Win32.RECT displayRect = GetDisplaySelectionRect(foldLayout);
                    _foldDraftDisplayY2 = Math.Clamp(_cursorScreen.Y - displayRect.Top, 0f, displayRect.Height);
                }
                break;
            }

            case OverlayState.Selected:
                UpdateHoverState();
                break;
        }

        UpdateCursorShape();
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void OnLeftButtonDown(nint lParam)
    {
        Win32.POINT pt = ClampToVirtualBounds(ClientToScreen(lParam));
        _cursorScreen = pt;
        _downScreen = pt;

        if (_state == OverlayState.Selected)
        {
            if (HitTestToolbarButton(pt, out ToolbarAction toolbarAction))
            {
                HandleToolbarClick(toolbarAction);
                return;
            }

            FoldCutLayout foldLayout = GetActiveFoldLayout();
            Win32.RECT displayRect = GetDisplaySelectionRect(foldLayout);

            if (!_isSecondaryEdit && !_isScrollablePreview)
            {
                ResizeHandle handle = HitTestResizeHandle(displayRect, pt.X, pt.Y);
                if (handle != ResizeHandle.None)
                {
                    _activeHandle = handle;
                    _dragOriginRect = _selectionRect;
                    _state = OverlayState.ResizingSelection;
                    Win32.SetCapture(_hwnd);
                    Win32.InvalidateRect(_hwnd, null, false);
                    return;
                }
            }

            if (displayRect.Contains(pt.X, pt.Y))
            {
                bool ctrlDown = (Win32.GetAsyncKeyState((int)Win32.VK_CONTROL) & 0x8000) != 0;
                if (ctrlDown || _activeTool == AnnotationTool.FoldCut)
                {
                    float startY = _isScrollablePreview
                        ? GetScrollableContentDisplayY(pt, foldLayout)
                        : Math.Clamp(pt.Y - displayRect.Top, 0f, displayRect.Height);
                    _foldDraftDisplayY1 = startY;
                    _foldDraftDisplayY2 = startY;
                    _state = OverlayState.DraggingFoldCut;
                    Win32.SetCapture(_hwnd);
                    Win32.InvalidateRect(_hwnd, null, false);
                    return;
                }

                GetRawSelectionRelativePoint(pt, foldLayout, out float rx, out float ry);

                // Click any redaction block to toggle individually regardless of active tool (docs/snapvault.html parity).
                VectorAnnotation? hitMask = HitTestRedactMask(rx, ry, foldLayout);
                if (hitMask is not null)
                {
                    if (_isSecondaryEdit || _isScrollablePreview)
                    {
                        ToggleRedactMaskById(hitMask.Id);
                        return;
                    }
                    _pendingMaskToggleId = hitMask.Id;
                    _dragOriginRect = _selectionRect;
                    _state = OverlayState.PendingMaskOrMoveSelection;
                    Win32.SetCapture(_hwnd);
                    Win32.InvalidateRect(_hwnd, null, false);
                    return;
                }

                if (_activeTool == AnnotationTool.NumberBubble)
                {
                    var bubble = new VectorAnnotation
                    {
                        Kind = AnnotationKind.NumberBubble,
                        X1 = rx,
                        Y1 = ry,
                        X2 = rx,
                        Y2 = ry,
                        ColorHex = _activeColorHex,
                        Number = GetNextBubbleNumber()
                    };
                    _annotations.Add(bubble);
                    _undoStack.Push(new UndoEntry { Kind = UndoKind.AddSingle, Single = bubble });
                    _foldPreviewDirty = true;
                    _lastBubbleTick = Environment.TickCount64;
                    _lastBubblePt = pt;
                    Win32.InvalidateRect(_hwnd, null, false);
                    return;
                }

                if (_activeTool != AnnotationTool.None)
                {
                    _draftAnnotation = CreateDraftAnnotation(_activeTool, rx, ry);
                    _foldPreviewDirty = true;
                    _state = OverlayState.DrawingAnnotation;
                    Win32.SetCapture(_hwnd);
                    Win32.InvalidateRect(_hwnd, null, false);
                    return;
                }

                if (_isSecondaryEdit || _isScrollablePreview)
                {
                    return;
                }

                bool fillsVirtualBounds =
                    _selectionRect.Width >= _screen.VirtualBounds.Width - 2 &&
                    _selectionRect.Height >= _screen.VirtualBounds.Height - 2;
                if (!fillsVirtualBounds)
                {
                    _dragOriginRect = _selectionRect;
                    _state = OverlayState.MovingSelection;
                    Win32.SetCapture(_hwnd);
                    Win32.InvalidateRect(_hwnd, null, false);
                    return;
                }
            }
        }

        if (_isSecondaryEdit || _isScrollablePreview)
        {
            return;
        }

        _state = OverlayState.PendingClickOrDrag;
        Win32.SetCapture(_hwnd);
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void OnLeftButtonUp(nint lParam)
    {
        Win32.POINT pt = ClampToVirtualBounds(ClientToScreen(lParam));
        _cursorScreen = pt;

        switch (_state)
        {
            case OverlayState.PendingClickOrDrag:
            {
                Win32.RECT snapped = _detector.HitTest(_downScreen.X, _downScreen.Y, out _);
                if (snapped.Width >= 8 && snapped.Height >= 8)
                {
                    if (_mode == CaptureMode.SilentOcr)
                    {
                        _selectionRect = snapped;
                        ConfirmSelection(CaptureCompletionAction.SilentOcr);
                        return;
                    }
                    EnterSelectedState(snapped, clearAnnotations: true);
                }
                else
                {
                    _state = OverlayState.Hovering;
                }
                break;
            }

            case OverlayState.DraggingNewSelection:
            {
                Win32.RECT rect = NormalizeSelection(_downScreen, pt);
                if (rect.Width >= 4 && rect.Height >= 4)
                {
                    if (_mode == CaptureMode.SilentOcr)
                    {
                        _selectionRect = rect;
                        ConfirmSelection(CaptureCompletionAction.SilentOcr);
                        return;
                    }
                    EnterSelectedState(rect, clearAnnotations: true);
                }
                else
                {
                    _state = OverlayState.Hovering;
                }
                break;
            }

            case OverlayState.PendingMaskOrMoveSelection:
                if (!string.IsNullOrEmpty(_pendingMaskToggleId))
                {
                    ToggleRedactMaskById(_pendingMaskToggleId);
                    _pendingMaskToggleId = string.Empty;
                }
                _state = OverlayState.Selected;
                break;

            case OverlayState.MovingSelection:
            case OverlayState.ResizingSelection:
            {
                bool wasResizing = _state == OverlayState.ResizingSelection;
                bool wasMoving = _state == OverlayState.MovingSelection;
                _activeHandle = ResizeHandle.None;
                if (_selectionRect.Width >= 4 && _selectionRect.Height >= 4)
                {
                    bool changed = _selectionRect.Left != _dragOriginRect.Left ||
                                   _selectionRect.Top != _dragOriginRect.Top ||
                                   _selectionRect.Right != _dragOriginRect.Right ||
                                   _selectionRect.Bottom != _dragOriginRect.Bottom;
                    _state = OverlayState.Selected;
                    if (changed)
                    {
                        if (wasResizing)
                        {
                            int dLeft = _dragOriginRect.Left - _selectionRect.Left;
                            int dTop = _dragOriginRect.Top - _selectionRect.Top;
                            if (dLeft != 0 || dTop != 0)
                            {
                                for (int i = 0; i < _annotations.Count; i++)
                                {
                                    VectorAnnotation ann = _annotations[i];
                                    ann.X1 += dLeft;
                                    ann.X2 += dLeft;
                                    ann.Y1 += dTop;
                                    ann.Y2 += dTop;
                                }
                            }
                        }
                        else if (wasMoving)
                        {
                            _annotations.RemoveAll(a => a.Kind == AnnotationKind.RedactMask);
                            _redactionApplied = false;
                        }

                        _mosaicCache.Clear();
                        _foldPreviewDirty = true;
                        StartSelectionOcrScan();
                    }
                }
                else
                {
                    _state = OverlayState.Hovering;
                }
                break;
            }

            case OverlayState.DrawingAnnotation:
                CommitDraftAnnotation();
                _state = OverlayState.Selected;
                break;

            case OverlayState.DraggingFoldCut:
                CommitFoldCutDraft();
                _state = OverlayState.Selected;
                break;
        }

        if (!_closed && Win32.GetCapture() == _hwnd)
        {
            Win32.ReleaseCapture();
        }

        UpdateHoverState();
        UpdateCursorShape();
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void OnLeftButtonDoubleClick(nint lParam)
    {
        Win32.POINT pt = ClampToVirtualBounds(ClientToScreen(lParam));
        _cursorScreen = pt;

        if (_state == OverlayState.Selected)
        {
            if (HitTestToolbarButton(pt, out _))
            {
                return;
            }

            FoldCutLayout foldLayout = GetActiveFoldLayout();
            GetRawSelectionRelativePoint(pt, foldLayout, out float rx, out float ry);
            if (HitTestRedactMask(rx, ry, foldLayout) is not null)
            {
                return;
            }

            // If first click of dblclick just dropped a NumberBubble, undo that accidental bubble before confirming.
            if (_activeTool == AnnotationTool.NumberBubble &&
                Environment.TickCount64 - _lastBubbleTick <= 450 &&
                Math.Abs(pt.X - _lastBubblePt.X) <= 6 &&
                Math.Abs(pt.Y - _lastBubblePt.Y) <= 6 &&
                _undoStack.Count > 0 &&
                _undoStack.Peek().Kind == UndoKind.AddSingle &&
                _undoStack.Peek().Single?.Kind == AnnotationKind.NumberBubble)
            {
                PerformUndo();
            }

            if (_selectionRect.Width >= 4 && _selectionRect.Height >= 4)
            {
                ConfirmSelection(CaptureCompletionAction.Copy);
            }
            return;
        }

        Win32.RECT snapped = _detector.HitTest(pt.X, pt.Y, out _);
        if (snapped.Width >= 4 && snapped.Height >= 4)
        {
            _selectionRect = snapped;
            ConfirmSelection(_mode == CaptureMode.SilentOcr ? CaptureCompletionAction.SilentOcr : CaptureCompletionAction.Copy);
        }
    }

    private void OnRightButtonUp(nint lParam)
    {
        Win32.POINT pt = ClampToVirtualBounds(ClientToScreen(lParam));
        if (_state == OverlayState.Selected &&
            HitTestToolbarButton(pt, out ToolbarAction action) &&
            action == ToolbarAction.CleanShare)
        {
            CycleCleanShareTheme();
            return;
        }

        CancelActiveDragIfAny();

        if (_undoStack.Count > 0)
        {
            PerformUndo();
            return;
        }

        if (_state == OverlayState.Selected)
        {
            if (_isSecondaryEdit || _isScrollablePreview)
            {
                CancelAndClose();
                return;
            }
            ResetToHovering();
            return;
        }

        CancelAndClose();
    }

    private void OnKeyDown(uint vk)
    {
        bool ctrlDown = (Win32.GetAsyncKeyState((int)Win32.VK_CONTROL) & 0x8000) != 0;

        if (ctrlDown && vk == Win32.VK_Z)
        {
            PerformUndo(allowFallbackFoldUndo: true);
            return;
        }

        if (ctrlDown && vk == Win32.VK_C && _state == OverlayState.Selected)
        {
            ConfirmSelection(CaptureCompletionAction.Copy);
            return;
        }

        switch (vk)
        {
            case Win32.VK_ESCAPE:
                CancelAndClose();
                break;

            case Win32.VK_RETURN:
            case Win32.VK_SPACE:
                if (_state == OverlayState.Selected && _selectionRect.Width >= 2 && _selectionRect.Height >= 2)
                {
                    ConfirmSelection(CaptureCompletionAction.Copy);
                }
                else if (_hoveredSnapRect.Width >= 2 && _hoveredSnapRect.Height >= 2)
                {
                    _selectionRect = _hoveredSnapRect;
                    ConfirmSelection(_mode == CaptureMode.SilentOcr ? CaptureCompletionAction.SilentOcr : CaptureCompletionAction.Copy);
                }
                break;

            case Win32.VK_R:
            case Win32.VK_1:
                if (_state == OverlayState.Selected) ToggleTool(AnnotationTool.Rectangle, "矩形标注");
                break;

            case Win32.VK_A:
            case Win32.VK_2:
                if (_state == OverlayState.Selected) ToggleTool(AnnotationTool.Arrow, "箭头标注");
                break;

            case Win32.VK_M:
            case Win32.VK_3:
                if (_state == OverlayState.Selected) ToggleTool(AnnotationTool.Mosaic, "马赛克涂抹");
                break;

            case Win32.VK_N:
            case Win32.VK_4:
                if (_state == OverlayState.Selected) ToggleTool(AnnotationTool.NumberBubble, "序号气泡");
                break;

            case Win32.VK_L:
            case Win32.VK_5:
                if (_state == OverlayState.Selected) ToggleTool(AnnotationTool.Spotlight, "聚光灯聚焦");
                break;

            case Win32.VK_X:
            case Win32.VK_6:
                if (_state == OverlayState.Selected) ToggleTool(AnnotationTool.FoldCut, "一刀折叠（上下拖选裁掉中间段）");
                break;

            case Win32.VK_S:
                if (_state == OverlayState.Selected) ApplyOrToggleSmartRedaction();
                break;

            case Win32.VK_F:
                if (_state == OverlayState.Selected) ToggleCleanShare();
                break;

            case Win32.VK_T:
                if (_state == OverlayState.Selected) CycleCleanShareTheme();
                break;

            case Win32.VK_P:
                if (_state == OverlayState.Selected && _selectionRect.Width >= 2 && _selectionRect.Height >= 2)
                {
                    ConfirmSelection(CaptureCompletionAction.Pin);
                }
                break;

            case Win32.VK_O:
                if (_state == OverlayState.Selected && _selectionRect.Width >= 2 && _selectionRect.Height >= 2)
                {
                    ConfirmSelection(CaptureCompletionAction.Ocr);
                }
                break;

            case Win32.VK_G:
                if (!_isSecondaryEdit && !_isScrollablePreview && _state == OverlayState.Selected && _selectionRect.Width >= 16 && _selectionRect.Height >= 24)
                {
                    ConfirmSelection(CaptureCompletionAction.ScrollCapture);
                }
                break;

            case Win32.VK_C:
            {
                string hex = GetCursorHexColor();
                if (CopyUnicodeTextToClipboard(hex))
                {
                    _copiedHexNotice = $"已复制 {hex}";
                    _copiedNoticeExpireTick = Environment.TickCount64 + 1200;
                    ShowToast($"已复制色值 {hex}");
                    ActionFeedbackHub.Notify(FeedbackLevel.Success, "已复制色值", $"{hex} 已写入剪贴板", key: "color-pick");
                    Win32.InvalidateRect(_hwnd, null, false);
                }
                break;
            }

            case Win32.VK_PRIOR:
            case Win32.VK_NEXT:
                if (_isScrollablePreview)
                {
                    FoldCutLayout fl = GetActiveFoldLayout();
                    Win32.RECT vp = ComputeScrollableViewportRect(fl, out _, out float maxScrollY);
                    if (maxScrollY > 0.5f)
                    {
                        float pageDelta = Math.Max(120f, vp.Height * 0.8f) * (vk == Win32.VK_PRIOR ? -1f : 1f);
                        ScrollByDelta(pageDelta);
                    }
                }
                break;

            case Win32.VK_LEFT:
            case Win32.VK_RIGHT:
            case Win32.VK_UP:
            case Win32.VK_DOWN:
                if (_isScrollablePreview && vk is Win32.VK_UP or Win32.VK_DOWN)
                {
                    FoldCutLayout fl = GetActiveFoldLayout();
                    ComputeScrollableViewportRect(fl, out _, out float maxScrollY);
                    if (maxScrollY > 0.5f)
                    {
                        float step = (Win32.GetAsyncKeyState((int)Win32.VK_SHIFT) & 0x8000) != 0 ? 180f : 64f;
                        ScrollByDelta(vk == Win32.VK_UP ? -step : step);
                        break;
                    }
                }
                if (_state == OverlayState.Selected && !_isSecondaryEdit && !_isScrollablePreview)
                {
                    int step = (Win32.GetAsyncKeyState((int)Win32.VK_SHIFT) & 0x8000) != 0 ? 10 : 1;
                    int dx = vk == Win32.VK_LEFT ? -step : (vk == Win32.VK_RIGHT ? step : 0);
                    int dy = vk == Win32.VK_UP ? -step : (vk == Win32.VK_DOWN ? step : 0);
                    _selectionRect = ClampMovedRect(_selectionRect, dx, dy, _screen.VirtualBounds);
                    _mosaicCache.Clear();
                    _foldPreviewDirty = true;
                    StartSelectionOcrScan();
                    Win32.InvalidateRect(_hwnd, null, false);
                }
                break;
        }
    }

    private void EnterSelectedState(Win32.RECT rect, bool clearAnnotations)
    {
        _selectionRect = rect;
        _state = OverlayState.Selected;
        _activeTool = AnnotationTool.None;
        _mosaicCache.Clear();
        _foldPreviewDirty = true;

        if (clearAnnotations)
        {
            _annotations.Clear();
            _undoStack.Clear();
            _draftAnnotation = null;
            _redactionApplied = false;
        }

        StartSelectionOcrScan();
        DiagnosticsLog.Info("CaptureOverlay", $"Selected: {rect.Width}x{rect.Height} at ({rect.Left},{rect.Top})");
    }

    private void ResetToHovering()
    {
        CancelOcrScan();
        _selectionRect = default;
        _annotations.Clear();
        _undoStack.Clear();
        _draftAnnotation = null;
        _detectedRedactions.Clear();
        _redactionApplied = false;
        _activeTool = AnnotationTool.None;
        _hoveredToolbarAction = null;
        _hoveredInactiveMaskId = null;
        _mosaicCache.Clear();
        _foldPreviewDirty = true;
        _state = OverlayState.Hovering;
        _hoveredSnapRect = _detector.HitTest(_cursorScreen.X, _cursorScreen.Y, out _hoveredSnapLabel);
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void StartSelectionOcrScan()
    {
        CancelOcrScan();
        byte[] crop;
        int w;
        int h;
        if (_isScrollablePreview)
        {
            if (_previewRawBgra is null || _previewRawW < 16 || _previewRawH < 16 || _previewRawH > 6000)
            {
                return;
            }
            crop = _previewRawBgra;
            w = _previewRawW;
            h = _previewRawH;
        }
        else
        {
            if (_selectionRect.Width < 16 || _selectionRect.Height < 16)
            {
                return;
            }
            crop = _screen.CropBgra(_selectionRect, out w, out h);
        }

        int gen = Interlocked.Increment(ref _ocrGeneration);
        var cts = new CancellationTokenSource();
        _ocrCts = cts;
        _ocrScanning = true;
        _detectedRedactions.Clear();

        nint hwnd = _hwnd;
        CancellationToken ct = cts.Token;

        SmartRedactor.RunBackgroundScan(crop, w, h, ct, scan =>
        {
            if (Volatile.Read(ref _ocrGeneration) != gen)
            {
                return;
            }

            lock (_ocrLock)
            {
                _pendingScanResult = new List<RedactionMatch>(scan.Matches);
            }

            if (hwnd != 0 && !_closed && !_disposed)
            {
                Win32.PostMessageW(hwnd, WM_APP_OCR_COMPLETE, (nuint)gen, 0);
            }
        });
    }

    private void CancelOcrScan()
    {
        Interlocked.Increment(ref _ocrGeneration);
        _ocrCts?.Cancel();
        _ocrCts?.Dispose();
        _ocrCts = null;
        _ocrScanning = false;
    }

    private void OnOcrScanComplete(int generation)
    {
        if (generation != Volatile.Read(ref _ocrGeneration))
        {
            return;
        }

        lock (_ocrLock)
        {
            _detectedRedactions = new List<RedactionMatch>(_pendingScanResult);
        }
        _ocrScanning = false;
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void HandleToolbarClick(ToolbarAction action)
    {
        switch (action)
        {
            case ToolbarAction.Rect:
                ToggleTool(AnnotationTool.Rectangle, "矩形标注");
                break;
            case ToolbarAction.Arrow:
                ToggleTool(AnnotationTool.Arrow, "箭头标注");
                break;
            case ToolbarAction.Mosaic:
                ToggleTool(AnnotationTool.Mosaic, "马赛克涂抹");
                break;
            case ToolbarAction.NumberBubble:
                ToggleTool(AnnotationTool.NumberBubble, "序号气泡");
                break;
            case ToolbarAction.Spotlight:
                ToggleTool(AnnotationTool.Spotlight, "聚光灯聚焦");
                break;
            case ToolbarAction.FoldCut:
                ToggleTool(AnnotationTool.FoldCut, "一刀折叠（上下拖选裁掉中间段）");
                break;
            case ToolbarAction.SmartRedact:
                ApplyOrToggleSmartRedaction();
                break;
            case ToolbarAction.CleanShare:
                ToggleCleanShare();
                break;
            case ToolbarAction.Undo:
                PerformUndo();
                break;
            case ToolbarAction.Pin:
                ConfirmSelection(CaptureCompletionAction.Pin);
                break;
            case ToolbarAction.Ocr:
                ConfirmSelection(CaptureCompletionAction.Ocr);
                break;
            case ToolbarAction.ScrollCapture:
                ConfirmSelection(CaptureCompletionAction.ScrollCapture);
                break;
            case ToolbarAction.Confirm:
                ConfirmSelection(CaptureCompletionAction.Copy);
                break;
        }
    }

    private void ToggleTool(AnnotationTool tool, string displayName)
    {
        _activeTool = _activeTool == tool ? AnnotationTool.None : tool;
        ShowToast(_activeTool == AnnotationTool.None ? $"已切换为移动选区模式" : $"已切换：{displayName}");
        UpdateCursorShape();
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void ApplyOrToggleSmartRedaction()
    {
        bool hasAnyMasks = _annotations.Any(a => a.Kind == AnnotationKind.RedactMask);
        if (hasAnyMasks)
        {
            bool anyActive = _annotations.Any(a => a.Kind == AnnotationKind.RedactMask && a.IsActive);
            bool nextActive = !anyActive;
            for (int i = 0; i < _annotations.Count; i++)
            {
                if (_annotations[i].Kind == AnnotationKind.RedactMask)
                {
                    _annotations[i].IsActive = nextActive;
                }
            }
            _redactionApplied = nextActive;
            _foldPreviewDirty = true;
            ShowToast(nextActive ? "已恢复全部脱敏遮罩" : "已暂隐全部脱敏遮罩（点击遮罩块可单独恢复）");
            Win32.InvalidateRect(_hwnd, null, false);
            return;
        }

        if (_detectedRedactions.Count == 0)
        {
            ShowToast(_ocrScanning ? "正在识别敏感信息…" : "当前选区内未检测到敏感字段");
            Win32.InvalidateRect(_hwnd, null, false);
            return;
        }

        List<VectorAnnotation> masks = SmartRedactor.ToVectorAnnotations(_detectedRedactions);
        _annotations.AddRange(masks);
        _undoStack.Push(new UndoEntry
        {
            Kind = UndoKind.AddBatch,
            Batch = masks,
            PreviousRedactionApplied = _redactionApplied
        });
        _redactionApplied = true;
        _foldPreviewDirty = true;
        ShowToast($"已自动脱敏 {masks.Count} 处敏感信息（点击任意遮罩块可单独取消）");
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void ToggleRedactMaskById(string maskId)
    {
        for (int i = _annotations.Count - 1; i >= 0; i--)
        {
            VectorAnnotation ann = _annotations[i];
            if (ann.Kind == AnnotationKind.RedactMask && string.Equals(ann.Id, maskId, StringComparison.Ordinal))
            {
                bool prev = ann.IsActive;
                ann.IsActive = !prev;
                _undoStack.Push(new UndoEntry
                {
                    Kind = UndoKind.ToggleRedaction,
                    Single = ann,
                    PreviousActive = prev
                });
                _redactionApplied = _annotations.Any(a => a.Kind == AnnotationKind.RedactMask && a.IsActive);
                _foldPreviewDirty = true;
                ShowToast(ann.IsActive ? "已恢复该处脱敏" : "已取消该处脱敏（再次点击可恢复）");
                Win32.InvalidateRect(_hwnd, null, false);
                return;
            }
        }
    }

    private void ToggleCleanShare()
    {
        _cleanShareStyle.Enabled = !_cleanShareStyle.Enabled;
        string theme = CleanShareComposer.GetThemeDisplayName(_cleanShareStyle.ThemeIndex);
        ShowToast(_cleanShareStyle.Enabled
            ? $"✨ 已开启极简装裱 ({theme} · 右键/T 换色)"
            : "已关闭极简装裱");
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void CycleCleanShareTheme()
    {
        _cleanShareStyle.ThemeIndex = (_cleanShareStyle.ThemeIndex + 1) % 3;
        _cleanShareStyle.Enabled = true;
        string theme = CleanShareComposer.GetThemeDisplayName(_cleanShareStyle.ThemeIndex);
        ShowToast($"✨ 极简装裱配色：{theme}");
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void PerformUndo(bool allowFallbackFoldUndo = false)
    {
        if (_undoStack.Count == 0)
        {
            if (allowFallbackFoldUndo)
            {
                for (int i = _annotations.Count - 1; i >= 0; i--)
                {
                    if (_annotations[i].IsActive && _annotations[i].Kind == AnnotationKind.FoldCut)
                    {
                        _annotations.RemoveAt(i);
                        _foldPreviewDirty = true;
                        ClampScrollOffset();
                        ShowToast("已撤销上一段折叠");
                        Win32.InvalidateRect(_hwnd, null, false);
                        return;
                    }
                }
            }
            return;
        }

        UndoEntry entry = _undoStack.Pop();
        switch (entry.Kind)
        {
            case UndoKind.AddSingle when entry.Single is not null:
                _annotations.Remove(entry.Single);
                break;

            case UndoKind.AddBatch when entry.Batch is not null:
                for (int i = 0; i < entry.Batch.Count; i++)
                {
                    _annotations.Remove(entry.Batch[i]);
                }
                _redactionApplied = entry.PreviousRedactionApplied;
                break;

            case UndoKind.ToggleRedaction when entry.Single is not null:
                entry.Single.IsActive = entry.PreviousActive;
                _redactionApplied = _annotations.Any(a => a.Kind == AnnotationKind.RedactMask && a.IsActive);
                break;
        }

        _foldPreviewDirty = true;
        ClampScrollOffset();
        ShowToast("已撤销");
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private VectorAnnotation CreateDraftAnnotation(AnnotationTool tool, float rx, float ry)
    {
        return tool switch
        {
            AnnotationTool.Rectangle => new VectorAnnotation
            {
                Kind = AnnotationKind.Rectangle,
                X1 = rx,
                Y1 = ry,
                X2 = rx,
                Y2 = ry,
                ColorHex = _activeColorHex,
                StrokeWidth = 2.5f
            },
            AnnotationTool.Arrow => new VectorAnnotation
            {
                Kind = AnnotationKind.Arrow,
                X1 = rx,
                Y1 = ry,
                X2 = rx,
                Y2 = ry,
                ColorHex = _activeColorHex,
                StrokeWidth = 2.5f
            },
            AnnotationTool.Mosaic => new VectorAnnotation
            {
                Kind = AnnotationKind.Mosaic,
                X1 = rx,
                Y1 = ry,
                X2 = rx,
                Y2 = ry,
                BlockSize = 8,
                CornerRadius = 3.0f
            },
            AnnotationTool.Spotlight => new VectorAnnotation
            {
                Kind = AnnotationKind.Spotlight,
                X1 = rx,
                Y1 = ry,
                X2 = rx,
                Y2 = ry,
                DimOpacity = 0.58f
            },
            _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, null)
        };
    }

    private void CommitDraftAnnotation()
    {
        if (_draftAnnotation is null)
        {
            return;
        }

        VectorAnnotation ann = _draftAnnotation;
        _draftAnnotation = null;

        bool valid = ann.Kind == AnnotationKind.Arrow
            ? MathF.Sqrt((ann.X2 - ann.X1) * (ann.X2 - ann.X1) + (ann.Y2 - ann.Y1) * (ann.Y2 - ann.Y1)) >= 4f
            : MathF.Abs(ann.X2 - ann.X1) >= 4f && MathF.Abs(ann.Y2 - ann.Y1) >= 4f;

        if (!valid)
        {
            return;
        }

        _annotations.Add(ann);
        _undoStack.Push(new UndoEntry { Kind = UndoKind.AddSingle, Single = ann });
        _foldPreviewDirty = true;
    }

    private void CommitFoldCutDraft()
    {
        FoldCutLayout currentLayout = GetActiveFoldLayout();
        if (!FoldCutEngine.TryCreateFoldCut(
                currentLayout,
                _foldDraftDisplayY1,
                _foldDraftDisplayY2,
                out float rawY1,
                out float rawY2,
                out int removedPx,
                out string? rejectReason))
        {
            if (!string.IsNullOrEmpty(rejectReason))
            {
                ShowToast(rejectReason);
            }
            return;
        }

        int width = _isScrollablePreview ? _previewRawW : _selectionRect.Width;
        var foldAnn = new VectorAnnotation
        {
            Kind = AnnotationKind.FoldCut,
            X1 = 0f,
            X2 = width,
            Y1 = rawY1,
            Y2 = rawY2,
            IsActive = true
        };
        _annotations.Add(foldAnn);
        _undoStack.Push(new UndoEntry { Kind = UndoKind.AddSingle, Single = foldAnn });
        _foldPreviewDirty = true;
        ClampScrollOffset();

        ShowToast($"已折叠 -{removedPx}px（可继续拖选下一段 · Ctrl+Z 逐段撤销）");
        ActionFeedbackHub.Notify(
            FeedbackLevel.Info,
            "已一刀折叠",
            $"裁剪并吸合 -{removedPx}px · Ctrl+Z 可逐段撤销",
            key: "fold-cut");
    }

    private int GetNextBubbleNumber()
    {
        int max = 0;
        for (int i = 0; i < _annotations.Count; i++)
        {
            if (_annotations[i].Kind == AnnotationKind.NumberBubble && _annotations[i].Number > max)
            {
                max = _annotations[i].Number;
            }
        }
        return max + 1;
    }

    private VectorAnnotation? HitTestRedactMask(float relX, float relY, FoldCutLayout? foldLayout = null)
    {
        if (foldLayout is { HasFolds: true } && !foldLayout.TryRawYToDisplayY(relY, out _))
        {
            return null;
        }

        for (int i = _annotations.Count - 1; i >= 0; i--)
        {
            VectorAnnotation ann = _annotations[i];
            if (ann.Kind == AnnotationKind.RedactMask && ann.ContainsPoint(relX, relY, pad: 3f))
            {
                return ann;
            }
        }
        return null;
    }

    private void UpdateHoverState()
    {
        if (_state != OverlayState.Selected)
        {
            _hoveredToolbarAction = null;
            _hoveredInactiveMaskId = null;
            return;
        }

        if (HitTestToolbarButton(_cursorScreen, out ToolbarAction action))
        {
            _hoveredToolbarAction = action;
            _hoveredInactiveMaskId = null;
            return;
        }

        _hoveredToolbarAction = null;
        FoldCutLayout foldLayout = GetActiveFoldLayout();
        Win32.RECT displayRect = GetDisplaySelectionRect(foldLayout);
        if (displayRect.Contains(_cursorScreen.X, _cursorScreen.Y))
        {
            GetRawSelectionRelativePoint(_cursorScreen, foldLayout, out float rx, out float ry);
            VectorAnnotation? mask = HitTestRedactMask(rx, ry, foldLayout);
            string? nextMaskId = mask is { IsActive: false } ? mask.Id : null;
            if (!string.Equals(_hoveredInactiveMaskId, nextMaskId, StringComparison.Ordinal))
            {
                _hoveredInactiveMaskId = nextMaskId;
                _foldPreviewDirty = true;
            }
        }
        else if (_hoveredInactiveMaskId is not null)
        {
            _hoveredInactiveMaskId = null;
            _foldPreviewDirty = true;
        }
    }

    private bool HitTestToolbarButton(Win32.POINT screenPt, out ToolbarAction action)
    {
        float lx = screenPt.X - _screen.VirtualBounds.Left;
        float ly = screenPt.Y - _screen.VirtualBounds.Top;

        for (int i = 0; i < _toolbarButtons.Count; i++)
        {
            RawRectF b = _toolbarButtons[i].Bounds;
            if (lx >= b.Left && lx <= b.Right && ly >= b.Top && ly <= b.Bottom)
            {
                action = _toolbarButtons[i].Action;
                return true;
            }
        }

        action = default;
        return false;
    }

    private FoldCutLayout GetActiveFoldLayout() =>
        FoldCutEngine.BuildLayout(_isScrollablePreview ? _previewRawH : _selectionRect.Height, _annotations);

    private Win32.RECT GetDisplaySelectionRect(FoldCutLayout foldLayout)
    {
        if (_isScrollablePreview)
        {
            Win32.RECT localVp = ComputeScrollableViewportRect(foldLayout, out _, out _);
            return new Win32.RECT(
                _screen.VirtualBounds.Left + localVp.Left,
                _screen.VirtualBounds.Top + localVp.Top,
                _screen.VirtualBounds.Left + localVp.Right,
                _screen.VirtualBounds.Top + localVp.Bottom);
        }

        return foldLayout.HasFolds
            ? new Win32.RECT(
                _selectionRect.Left,
                _selectionRect.Top,
                _selectionRect.Right,
                _selectionRect.Top + foldLayout.FoldedHeight)
            : _selectionRect;
    }

    private void GetRawSelectionRelativePoint(Win32.POINT screenPt, FoldCutLayout foldLayout, out float rx, out float ry)
    {
        if (_isScrollablePreview)
        {
            Win32.RECT vp = ComputeScrollableViewportRect(foldLayout, out float zoom, out _);
            float lx = screenPt.X - _screen.VirtualBounds.Left;
            float ly = screenPt.Y - _screen.VirtualBounds.Top;
            rx = Math.Clamp((lx - vp.Left) / zoom, 0f, _previewRawW);
            float dispY = Math.Clamp((ly - vp.Top + _scrollOffsetY) / zoom, 0f, foldLayout.FoldedHeight);
            ry = foldLayout.DisplayYToRawY(dispY);
            return;
        }

        Win32.RECT displayRect = GetDisplaySelectionRect(foldLayout);
        rx = Math.Clamp(screenPt.X - displayRect.Left, 0f, displayRect.Width);
        float dY = Math.Clamp(screenPt.Y - displayRect.Top, 0f, displayRect.Height);
        ry = foldLayout.DisplayYToRawY(dY);
    }

    private float GetScrollableContentDisplayY(Win32.POINT screenPt, FoldCutLayout foldLayout)
    {
        Win32.RECT vp = ComputeScrollableViewportRect(foldLayout, out float zoom, out _);
        float ly = screenPt.Y - _screen.VirtualBounds.Top;
        return Math.Clamp((ly - vp.Top + _scrollOffsetY) / zoom, 0f, foldLayout.FoldedHeight);
    }

    private Win32.RECT ComputeScrollableViewportRect(FoldCutLayout foldLayout, out float zoom, out float maxScrollY)
    {
        float s = _uiScale;
        int monW = Math.Max(320, _screen.Width);
        int monH = Math.Max(240, _screen.Height);
        float topSafe = 54f * s;
        float bottomSafe = 60f * s;
        float maxVpW = Math.Max(160f, monW - 48f * s);
        float maxVpH = Math.Min(monH * 0.85f, Math.Max(160f, monH - topSafe - bottomSafe));

        int rawW = Math.Max(1, _previewRawW);
        int foldedH = Math.Max(1, foldLayout.FoldedHeight);
        zoom = Math.Min(1.0f, maxVpW / rawW);

        float dispW = Math.Max(16f, rawW * zoom);
        float totalDispH = foldedH * zoom;
        float vpH = Math.Min(totalDispH, maxVpH);
        maxScrollY = Math.Max(0f, totalDispH - vpH);

        int left = (int)MathF.Round((monW - dispW) * 0.5f);
        float availH = Math.Max(vpH, monH - topSafe - bottomSafe);
        int top = (int)MathF.Round(topSafe + (availH - vpH) * 0.5f);
        int right = left + Math.Max(1, (int)MathF.Round(dispW));
        int bottom = top + Math.Max(1, (int)MathF.Round(vpH));
        return new Win32.RECT(left, top, right, bottom);
    }

    private void OnMouseWheel(nuint wParam)
    {
        if (!_isScrollablePreview)
        {
            return;
        }

        short wheelDelta = (short)((wParam >> 16) & 0xFFFF);
        if (wheelDelta == 0)
        {
            return;
        }

        float deltaPx = -(wheelDelta / 120f) * 96f * _uiScale;
        ScrollByDelta(deltaPx);
    }

    private void ScrollByDelta(float deltaPx)
    {
        FoldCutLayout fl = GetActiveFoldLayout();
        ComputeScrollableViewportRect(fl, out _, out float maxScrollY);
        if (maxScrollY <= 0.5f)
        {
            _scrollOffsetY = 0f;
            _targetScrollOffsetY = 0f;
            return;
        }

        _targetScrollOffsetY = Math.Clamp(_targetScrollOffsetY + deltaPx, 0f, maxScrollY);
        if (_hwnd != 0 && !_scrollTimerActive)
        {
            Win32.SetTimer(_hwnd, ScrollAnimTimerId, 16, 0);
            _scrollTimerActive = true;
        }
        else if (_hwnd == 0)
        {
            _scrollOffsetY = _targetScrollOffsetY;
        }
    }

    private void OnScrollAnimationTick()
    {
        if (!_isScrollablePreview)
        {
            if (_scrollTimerActive && _hwnd != 0)
            {
                Win32.KillTimer(_hwnd, ScrollAnimTimerId);
                _scrollTimerActive = false;
            }
            return;
        }

        float diff = _targetScrollOffsetY - _scrollOffsetY;
        if (MathF.Abs(diff) <= 0.6f)
        {
            _scrollOffsetY = _targetScrollOffsetY;
            if (_scrollTimerActive && _hwnd != 0)
            {
                Win32.KillTimer(_hwnd, ScrollAnimTimerId);
                _scrollTimerActive = false;
            }
        }
        else
        {
            _scrollOffsetY += diff * 0.35f;
        }

        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void ClampScrollOffset()
    {
        if (!_isScrollablePreview) return;
        FoldCutLayout fl = GetActiveFoldLayout();
        ComputeScrollableViewportRect(fl, out _, out float maxScrollY);
        _scrollOffsetY = Math.Clamp(_scrollOffsetY, 0f, maxScrollY);
        _targetScrollOffsetY = Math.Clamp(_targetScrollOffsetY, 0f, maxScrollY);
    }

    private void RenderScrollablePreview()
    {
        if (_renderTarget is null || _d2dFactory is null || _dwriteFactory is null)
        {
            return;
        }

        FoldCutLayout foldLayout = GetActiveFoldLayout();
        Win32.RECT vp = ComputeScrollableViewportRect(foldLayout, out float zoom, out float maxScrollY);
        _scrollOffsetY = Math.Clamp(_scrollOffsetY, 0f, maxScrollY);
        _targetScrollOffsetY = Math.Clamp(_targetScrollOffsetY, 0f, maxScrollY);

        var screenRect = new Win32.RECT(
            _screen.VirtualBounds.Left + vp.Left,
            _screen.VirtualBounds.Top + vp.Top,
            _screen.VirtualBounds.Left + vp.Right,
            _screen.VirtualBounds.Top + vp.Bottom);

        _renderTarget.BeginDraw();
        try
        {
            _renderTarget.Clear(new Color4(0.067f, 0.082f, 0.125f, 1.0f));

            float s = _uiScale;
            var shadowRect = new RawRectF(vp.Left - 4f * s, vp.Top + 4f * s, vp.Right + 4f * s, vp.Bottom + 10f * s);
            _renderTarget.FillRectangle(shadowRect, _shadowBrush!);

            var vpClipRect = new RawRectF(vp.Left, vp.Top, vp.Right, vp.Bottom);
            _renderTarget.PushAxisAlignedClip(vpClipRect, AntialiasMode.PerPrimitive);
            try
            {
                float viewTopRawDisp = _scrollOffsetY / zoom;
                float viewBotRawDisp = (_scrollOffsetY + vp.Height) / zoom;

                // Draw kept segments from chunked GPU bitmaps
                for (int si = 0; si < foldLayout.Segments.Count; si++)
                {
                    KeepSegment seg = foldLayout.Segments[si];
                    if (seg.DisplayEnd < viewTopRawDisp - 2f || seg.DisplayStart > viewBotRawDisp + 2f)
                    {
                        continue;
                    }

                    for (int ci = 0; ci < _previewChunks.Count; ci++)
                    {
                        var chunk = _previewChunks[ci];
                        float chunkTop = chunk.StartY;
                        float chunkBot = chunk.StartY + chunk.Height;
                        float oTop = Math.Max(seg.RawStart, chunkTop);
                        float oBot = Math.Min(seg.RawEnd, chunkBot);
                        if (oBot <= oTop) continue;

                        float dispTop = seg.DisplayStart + (oTop - seg.RawStart);
                        float dispBot = seg.DisplayStart + (oBot - seg.RawStart);
                        var srcRect = new RawRectF(0f, oTop - chunkTop, _previewRawW, oBot - chunkTop);
                        var dstRect = new RawRectF(
                            vp.Left,
                            vp.Top + dispTop * zoom - _scrollOffsetY,
                            vp.Left + _previewRawW * zoom,
                            vp.Top + dispBot * zoom - _scrollOffsetY);

                        _renderTarget.DrawBitmap(
                            chunk.Bitmap,
                            dstRect,
                            1.0f,
                            zoom < 0.999f ? BitmapInterpolationMode.Linear : BitmapInterpolationMode.NearestNeighbor,
                            srcRect);
                    }
                }

                // Draw annotations inside scrollable viewport (with zoom + scroll transform)
                Matrix3x2 prevTransform = _renderTarget.Transform;
                _renderTarget.Transform = Matrix3x2.CreateScale(zoom, zoom) *
                                          Matrix3x2.CreateTranslation(vp.Left, vp.Top - _scrollOffsetY) *
                                          prevTransform;
                try
                {
                    if (_previewRawBgra is not null && !foldLayout.HasFolds)
                    {
                        AnnotationRenderer.DrawAnnotations(
                            _d2dFactory,
                            _renderTarget,
                            _dwriteFactory,
                            _previewRawBgra,
                            _previewRawW,
                            _previewRawH,
                            _previewRawW * 4,
                            sourceOriginX: 0,
                            sourceOriginY: 0,
                            drawOriginX: 0f,
                            drawOriginY: 0f,
                            selectionWidth: _previewRawW,
                            selectionHeight: _previewRawH,
                            _annotations,
                            _draftAnnotation,
                            isLivePreview: true,
                            hoveredInactiveMaskId: _hoveredInactiveMaskId,
                            cache: _mosaicCache,
                            uiScale: _uiScale / Math.Max(0.25f, zoom));
                    }
                    else if (_previewRawBgra is not null && foldLayout.HasFolds)
                    {
                        // Render non-bubble annotations in mapped segment strips + mapped bubbles
                        for (int i = 0; i < _annotations.Count; i++)
                        {
                            VectorAnnotation ann = _annotations[i];
                            if (!ann.IsActive || ann.Kind == AnnotationKind.FoldCut || ann.Kind == AnnotationKind.NumberBubble)
                            {
                                continue;
                            }
                            if (foldLayout.TryRawYToDisplayY(ann.Y1, out float dy1) &&
                                foldLayout.TryRawYToDisplayY(ann.Y2, out float dy2))
                            {
                                VectorAnnotation mapped = ann.Clone();
                                mapped.Y1 = dy1;
                                mapped.Y2 = dy2;
                                AnnotationRenderer.DrawAnnotations(
                                    _d2dFactory,
                                    _renderTarget,
                                    _dwriteFactory,
                                    _previewRawBgra,
                                    _previewRawW,
                                    _previewRawH,
                                    _previewRawW * 4,
                                    0, 0, 0f, 0f,
                                    _previewRawW,
                                    foldLayout.FoldedHeight,
                                    [mapped],
                                    null,
                                    isLivePreview: true,
                                    hoveredInactiveMaskId: _hoveredInactiveMaskId,
                                    cache: null,
                                    uiScale: _uiScale / Math.Max(0.25f, zoom),
                                    skipNumberBubbles: true);
                            }
                        }

                        AnnotationRenderer.DrawMappedNumberBubbles(
                            _renderTarget,
                            _dwriteFactory,
                            _annotations,
                            drawOriginX: 0f,
                            drawOriginY: 0f,
                            foldLayout,
                            isLivePreview: true,
                            uiScale: _uiScale / Math.Max(0.25f, zoom));
                    }

                    for (int i = 0; i < foldLayout.SeamDisplayYs.Count; i++)
                    {
                        float seamY = foldLayout.SeamDisplayYs[i];
                        if (seamY >= viewTopRawDisp - 8f && seamY <= viewBotRawDisp + 8f)
                        {
                            FoldCutEngine.DrawWavyCrease(_d2dFactory, _renderTarget, 0f, seamY, _previewRawW);
                        }
                    }
                }
                finally
                {
                    _renderTarget.Transform = prevTransform;
                }

                // Draft fold band overlay in viewport coordinates
                if (_state == OverlayState.DraggingFoldCut)
                {
                    float dTop = Math.Min(_foldDraftDisplayY1, _foldDraftDisplayY2);
                    float dBot = Math.Max(_foldDraftDisplayY1, _foldDraftDisplayY2);
                    float bandTop = vp.Top + dTop * zoom - _scrollOffsetY;
                    float bandBottom = vp.Top + dBot * zoom - _scrollOffsetY;
                    if (bandBottom - bandTop >= 2f)
                    {
                        FoldCutEngine.DrawFoldDraftBand(_renderTarget, vp.Left, bandTop, vp.Right, bandBottom, _uiScale);
                        int cutPx = (int)MathF.Round(dBot - dTop);
                        string cutLabel = $"一刀折叠 -{cutPx}px";
                        float labelW = MeasureTextWidth(cutLabel, _tooltipTextFormat!) + 16f * s;
                        float labelH = 22f * s;
                        if (vp.Width >= labelW + 8f && bandBottom - bandTop >= labelH + 4f)
                        {
                            float lx = vp.Left + (vp.Width - labelW) * 0.5f;
                            float ly = bandTop + (bandBottom - bandTop - labelH) * 0.5f;
                            var pillRr = new RoundedRectangle(new RectangleF(lx, ly, labelW, labelH), 11f * s, 11f * s);
                            _renderTarget.FillRoundedRectangle(pillRr, _badgeBgBrush!);
                            _renderTarget.DrawText(cutLabel, _tooltipTextFormat!, new Rect(lx + 8f * s, ly + 3f * s, labelW - 12f * s, labelH - 4f * s), _whiteBrush!);
                        }
                    }
                }
            }
            finally
            {
                _renderTarget.PopAxisAlignedClip();
            }

            var borderRect = new RawRectF(vp.Left + 0.5f, vp.Top + 0.5f, vp.Right - 0.5f, vp.Bottom - 0.5f);
            _renderTarget.DrawRectangle(borderRect, _borderBrush!, 2.0f, _stealthDashStyle);

            // Subtle right-edge scrollbar pill when scrollable
            if (maxScrollY > 0.5f)
            {
                float totalDispH = foldLayout.FoldedHeight * zoom;
                float thumbH = Math.Max(28f * s, vp.Height * (vp.Height / Math.Max(1f, totalDispH)));
                float ratio = _scrollOffsetY / maxScrollY;
                float thumbY = vp.Top + 4f * s + (vp.Height - 8f * s - thumbH) * ratio;
                var thumbRr = new RoundedRectangle(
                    new RectangleF(vp.Right - 8f * s, thumbY, 4f * s, thumbH),
                    2f * s,
                    2f * s);
                _renderTarget.FillRoundedRectangle(thumbRr, _whiteBrush!);
            }

            DrawDimensionOrSnapBadge(vp, screenRect, hasSelection: true, foldLayout);
            DrawTopBanner(hasSelection: true);
            DrawFloatingToolbar(vp);
        }
        finally
        {
            if (_renderTarget.EndDraw().Failure)
            {
                RecreateDirect2DResources();
                Win32.InvalidateRect(_hwnd, null, false);
            }
        }
    }

    private void ShowToast(string message)
    {
        _toastMessage = message;
        _toastExpireTick = Environment.TickCount64 + 1800;
    }

    private void CancelActiveDragIfAny()
    {
        if (Win32.GetCapture() == _hwnd)
        {
            Win32.ReleaseCapture();
        }

        if (_state is OverlayState.PendingClickOrDrag or OverlayState.DraggingNewSelection)
        {
            _state = OverlayState.Hovering;
            Win32.InvalidateRect(_hwnd, null, false);
        }
        else if (_state is OverlayState.MovingSelection or OverlayState.ResizingSelection or OverlayState.PendingMaskOrMoveSelection)
        {
            _activeHandle = ResizeHandle.None;
            _pendingMaskToggleId = string.Empty;
            _state = _selectionRect.Width >= 4 && _selectionRect.Height >= 4
                ? OverlayState.Selected
                : OverlayState.Hovering;
            Win32.InvalidateRect(_hwnd, null, false);
        }
        else if (_state is OverlayState.DrawingAnnotation or OverlayState.DraggingFoldCut)
        {
            _draftAnnotation = null;
            _state = OverlayState.Selected;
            _foldPreviewDirty = true;
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private string GetCursorHexColor()
    {
        if (!_isScrollablePreview)
        {
            return _screen.FormatHexColor(_cursorScreen.X, _cursorScreen.Y);
        }

        if (_previewRawBgra is null || _previewRawW <= 0 || _previewRawH <= 0)
        {
            return "#000000";
        }

        FoldCutLayout foldLayout = GetActiveFoldLayout();
        Win32.RECT vp = ComputeScrollableViewportRect(foldLayout, out float zoom, out _);
        float lx = _cursorScreen.X - _screen.VirtualBounds.Left;
        float ly = _cursorScreen.Y - _screen.VirtualBounds.Top;
        if (vp.Width <= 0 || vp.Height <= 0 || lx < vp.Left || lx >= vp.Right || ly < vp.Top || ly >= vp.Bottom)
        {
            return "#000000";
        }

        float safeZoom = Math.Max(0.05f, zoom);
        int rawX = Math.Clamp((int)MathF.Floor((lx - vp.Left) / safeZoom), 0, _previewRawW - 1);
        float dispY = (_scrollOffsetY + (ly - vp.Top)) / safeZoom;
        int rawY = Math.Clamp((int)MathF.Floor(foldLayout.DisplayYToRawY(dispY)), 0, _previewRawH - 1);
        long offset = ((long)rawY * _previewRawW + rawX) * 4;
        if (offset < 0 || offset + 2 >= _previewRawBgra.Length)
        {
            return "#000000";
        }

        byte b = _previewRawBgra[offset + 0];
        byte g = _previewRawBgra[offset + 1];
        byte r = _previewRawBgra[offset + 2];
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    private void ConfirmSelection(CaptureCompletionAction action)
    {
        if (_closed) return;
        _closed = true;

        CancelOcrScan();

        Win32.RECT target = _isScrollablePreview ? _previewSourceRegionScreen : _selectionRect;
        byte[] rawCropped;
        int rawW;
        int rawH;
        if (_isScrollablePreview && _previewRawBgra is not null && _previewRawW > 0 && _previewRawH > 0)
        {
            rawCropped = _previewRawBgra;
            rawW = _previewRawW;
            rawH = _previewRawH;
        }
        else
        {
            rawCropped = _screen.CropBgra(target, out rawW, out rawH);
        }
        string hex = GetCursorHexColor();

        var clonedAnnotations = new List<VectorAnnotation>(_annotations.Count);
        for (int i = 0; i < _annotations.Count; i++)
        {
            clonedAnnotations.Add(_annotations[i].Clone());
        }

        CompositeImageResult exported;
        if (action is CaptureCompletionAction.Ocr or CaptureCompletionAction.SilentOcr)
        {
            exported = new CompositeImageResult(rawCropped, rawW, rawH);
        }
        else
        {
            CleanShareStyle? cleanShare = _cleanShareStyle.Enabled ? _cleanShareStyle.Clone() : null;
            exported = rawW > 0 && rawH > 0
                ? CleanShareComposer.Compose(rawCropped, rawW, rawH, clonedAnnotations, cleanShare)
                : new CompositeImageResult([], 0, 0);
        }

        CloseWindowOnly();
        DiagnosticsLog.Info("CaptureOverlay", $"Confirm: action={action}, rect={target.Width}x{target.Height}");
        _onCompleted(new CaptureOverlayResult(
            Confirmed: exported.Width > 0 && exported.Height > 0,
            SelectionBoundsScreen: target,
            PickedHexColor: hex,
            CroppedBgraPixels: exported.BgraPixels,
            CropWidth: exported.Width,
            CropHeight: exported.Height,
            RawCroppedBgraPixels: rawCropped,
            RawWidth: rawW,
            RawHeight: rawH,
            Annotations: clonedAnnotations,
            CleanShareEnabled: _cleanShareStyle.Enabled,
            CleanShareStyle: _cleanShareStyle.Clone(),
            Action: action));
    }

    private void CancelAndClose()
    {
        if (_closed) return;
        _closed = true;

        CancelOcrScan();
        string hex = GetCursorHexColor();
        CloseWindowOnly();
        DiagnosticsLog.Info("CaptureOverlay", "Cancelled and closed");
        _onCompleted(new CaptureOverlayResult(
            Confirmed: false,
            SelectionBoundsScreen: default,
            PickedHexColor: hex,
            CroppedBgraPixels: null,
            CropWidth: 0,
            CropHeight: 0,
            Action: CaptureCompletionAction.Cancel));
    }

    private void CloseWindowOnly()
    {
        if (_scrollTimerActive && _hwnd != 0)
        {
            Win32.KillTimer(_hwnd, ScrollAnimTimerId);
            _scrollTimerActive = false;
        }

        if (Win32.GetCapture() == _hwnd)
        {
            Win32.ReleaseCapture();
        }

        if (_hwnd != 0)
        {
            Win32.DestroyWindow(_hwnd);
            _hwnd = 0;
        }
    }

    private void UpdateCursorShape()
    {
        int idc = Win32.IDC_CROSS;
        if (_state == OverlayState.DraggingFoldCut)
        {
            idc = Win32.IDC_SIZENS;
        }
        else if (_state == OverlayState.Selected)
        {
            if (HitTestToolbarButton(_cursorScreen, out _))
            {
                idc = Win32.IDC_HAND;
            }
            else
            {
                FoldCutLayout foldLayout = GetActiveFoldLayout();
                Win32.RECT displayRect = GetDisplaySelectionRect(foldLayout);
                if (!_isSecondaryEdit && !_isScrollablePreview)
                {
                    ResizeHandle handle = HitTestResizeHandle(displayRect, _cursorScreen.X, _cursorScreen.Y);
                    if (handle != ResizeHandle.None)
                    {
                        idc = handle switch
                        {
                            ResizeHandle.TopLeft or ResizeHandle.BottomRight => Win32.IDC_SIZENWSE,
                            ResizeHandle.TopRight or ResizeHandle.BottomLeft => Win32.IDC_SIZENESW,
                            ResizeHandle.Top or ResizeHandle.Bottom => Win32.IDC_SIZENS,
                            ResizeHandle.Left or ResizeHandle.Right => Win32.IDC_SIZEWE,
                            _ => Win32.IDC_CROSS
                        };
                        Win32.SetCursor(Win32.LoadCursorW(0, idc));
                        return;
                    }
                }

                if (displayRect.Contains(_cursorScreen.X, _cursorScreen.Y))
                {
                    bool ctrlDown = (Win32.GetAsyncKeyState((int)Win32.VK_CONTROL) & 0x8000) != 0;
                    if (ctrlDown || _activeTool == AnnotationTool.FoldCut)
                    {
                        idc = Win32.IDC_SIZENS;
                    }
                    else
                    {
                        GetRawSelectionRelativePoint(_cursorScreen, foldLayout, out float rx, out float ry);
                        if (HitTestRedactMask(rx, ry, foldLayout) is not null)
                        {
                            idc = Win32.IDC_HAND;
                        }
                        else if (_activeTool != AnnotationTool.None)
                        {
                            idc = Win32.IDC_CROSS;
                        }
                        else
                        {
                            idc = _isScrollablePreview ? Win32.IDC_ARROW : Win32.IDC_SIZEALL;
                        }
                    }
                }
            }
        }
        else if (_state == OverlayState.MovingSelection)
        {
            idc = Win32.IDC_SIZEALL;
        }
        else if (_state == OverlayState.DraggingFoldCut)
        {
            idc = Win32.IDC_SIZENS;
        }

        Win32.SetCursor(Win32.LoadCursorW(0, idc));
    }

    private void UpdateUiScale()
    {
        uint dpi = _hwnd != 0 ? Win32.GetDpiForWindow(_hwnd) : 96u;
        _uiScale = dpi >= 96 ? dpi / 96f : 1.0f;
    }

    private void RecreateTextFormats()
    {
        if (_dwriteFactory is null)
        {
            return;
        }

        _iconTextFormat?.Dispose();
        _pillTextFormat?.Dispose();
        _tooltipTextFormat?.Dispose();
        _magMonoFormat?.Dispose();
        _monoTextFormat?.Dispose();
        _bannerTextFormat?.Dispose();
        _uiTextFormat?.Dispose();

        float s = _uiScale;
        _uiTextFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.0f * s, "zh-CN");
        _bannerTextFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.0f * s, "zh-CN");
        _bannerTextFormat.TextAlignment = TextAlignment.Center;
        _bannerTextFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _monoTextFormat = _dwriteFactory.CreateTextFormat("Consolas", null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.0f * s, "en-US");
        _magMonoFormat = _dwriteFactory.CreateTextFormat("Consolas", null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 10.0f * s, "en-US");
        _tooltipTextFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.0f * s, "zh-CN");
        _pillTextFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 11.5f * s, "zh-CN");
        _pillTextFormat.TextAlignment = TextAlignment.Center;
        _pillTextFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _iconTextFormat = _dwriteFactory.CreateTextFormat("Segoe UI", null, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, 10.0f * s, "en-US");
        _iconTextFormat.TextAlignment = TextAlignment.Center;
        _iconTextFormat.ParagraphAlignment = ParagraphAlignment.Center;
    }

    private float MeasureTextWidth(string text, IDWriteTextFormat format)
    {
        if (_dwriteFactory is null || string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(text, format, 4096f, 256f);
        return layout.Metrics.WidthIncludingTrailingWhitespace;
    }

    private void CreateDirect2DResources()
    {
        UpdateUiScale();
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory>();
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();

        var rtProps = new RenderTargetProperties(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore));
        var hwndProps = new HwndRenderTargetProperties
        {
            Hwnd = _hwnd,
            PixelSize = new SizeI(_screen.Width, _screen.Height),
            PresentOptions = PresentOptions.Immediately
        };

        _renderTarget = _d2dFactory.CreateHwndRenderTarget(rtProps, hwndProps);
        _renderTarget.SetDpi(96.0f, 96.0f);

        if (_isScrollablePreview && _previewRawBgra is not null && _previewRawW > 0 && _previewRawH > 0)
        {
            var bmpProps = new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore), 96.0f, 96.0f);
            int stride = _previewRawW * 4;
            fixed (byte* pRaw = _previewRawBgra)
            {
                for (int y = 0; y < _previewRawH; y += MaxPreviewChunkHeight)
                {
                    int ch = Math.Min(MaxPreviewChunkHeight, _previewRawH - y);
                    ID2D1Bitmap chunkBmp = _renderTarget.CreateBitmap(
                        new SizeI(_previewRawW, ch),
                        (nint)(pRaw + (long)y * stride),
                        (uint)stride,
                        bmpProps);
                    _previewChunks.Add((y, ch, chunkBmp));
                }
            }
        }
        else if (_screen.Width > 0 && _screen.Height > 0 &&
                 _screen.BgraPixels.Length >= (long)_screen.Stride * _screen.Height)
        {
            fixed (byte* pPixels = _screen.BgraPixels)
            {
                var bmpProps = new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore), 96.0f, 96.0f);
                _screenBitmap = _renderTarget.CreateBitmap(
                    new SizeI(_screen.Width, _screen.Height),
                    (nint)pPixels,
                    (uint)_screen.Stride,
                    bmpProps);
            }
        }

        if (_isStealthMode)
        {
            var dashProps = new StrokeStyleProperties { DashStyle = DashStyle.Custom };
            _stealthDashStyle = _d2dFactory.CreateStrokeStyle(dashProps, [6.0f, 4.0f]);
        }

        // Global dim rgba(0, 0, 0, 0.48) matching docs/snapvault.html
        _dimBrush = _renderTarget.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.48f));

        // Border color: purple #C084FC (stealth), emerald #10B981 (silent OCR), blue #3B82F6 (standard)
        Color4 borderColor = _isStealthMode
            ? new Color4(0.753f, 0.518f, 0.988f, 1.0f)
            : (_mode == CaptureMode.SilentOcr
                ? new Color4(0.063f, 0.725f, 0.506f, 1.0f)
                : new Color4(0.231f, 0.510f, 0.965f, 1.0f));
        _borderBrush = _renderTarget.CreateSolidColorBrush(borderColor);
        _handleBorderBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.231f, 0.510f, 0.965f, 1.0f));

        _whiteBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 1.0f));
        _blackBrush = _renderTarget.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.9f));

        // Win11 dark acrylic surface tokens from docs/snapvault.html
        _acrylicBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.094f, 0.094f, 0.110f, 0.86f));   // rgba(24,24,28,0.86)
        _acrylicBorderBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.10f));          // rgba(255,255,255,0.10)
        _badgeBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.059f, 0.090f, 0.165f, 0.88f));    // rgba(15,23,42,0.88)
        _textBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.957f, 0.957f, 0.965f, 1.0f));        // #F4F4F5
        _mutedTextBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.631f, 0.631f, 0.667f, 1.0f));   // #A1A1AA
        _magHexBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.376f, 0.647f, 0.980f, 1.0f));      // #60A5FA
        _magBoxFillBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.376f, 0.647f, 0.980f, 0.20f));

        _toolbarHoverBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.10f));
        _toolbarActiveBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.231f, 0.510f, 0.965f, 0.25f));
        _accentTextBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.376f, 0.647f, 0.980f, 1.0f));  // #60A5FA
        _spotlightIconBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.984f, 0.749f, 0.141f, 1.0f)); // #FBBF24
        _spotlightHoverBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.961f, 0.620f, 0.043f, 0.22f));
        _cleanShareActiveBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.388f, 0.400f, 0.945f, 0.30f));
        _cleanShareIconBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.647f, 0.706f, 0.988f, 1.0f)); // #A5B4FC
        _pinPillBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.961f, 0.620f, 0.043f, 0.20f));
        _pinPillHoverBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.961f, 0.620f, 0.043f, 0.30f));
        _pinPillTextBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.988f, 0.827f, 0.302f, 1.0f)); // #FCD34D
        _ocrPillBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.063f, 0.725f, 0.506f, 0.20f));
        _ocrPillHoverBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.063f, 0.725f, 0.506f, 0.30f));
        _ocrPillTextBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.431f, 0.906f, 0.718f, 1.0f)); // #6EE7B7
        _confirmBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.231f, 0.510f, 0.965f, 1.0f));  // #3B82F6
        _confirmHoverBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.145f, 0.388f, 0.922f, 1.0f)); // #2563EB
        _dividerBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.15f));
        _amberDotBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.984f, 0.749f, 0.141f, 1.0f));    // #FBBF24
        _amberGlowBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.984f, 0.749f, 0.141f, 0.28f));
        _greenDotBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.063f, 0.725f, 0.506f, 1.0f));    // #10B981
        _shadowBrush = _renderTarget.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.42f));

        RecreateTextFormats();
    }

    private void Render()
    {
        if (_renderTarget is null || _d2dFactory is null || _dwriteFactory is null)
        {
            return;
        }

        if (_isScrollablePreview)
        {
            RenderScrollablePreview();
            return;
        }

        if (_screenBitmap is null)
        {
            return;
        }

        bool hasSelection = _state is OverlayState.DraggingNewSelection
            or OverlayState.Selected
            or OverlayState.MovingSelection
            or OverlayState.ResizingSelection
            or OverlayState.DrawingAnnotation
            or OverlayState.PendingMaskOrMoveSelection
            or OverlayState.DraggingFoldCut;

        FoldCutLayout foldLayout = hasSelection && _state != OverlayState.DraggingNewSelection
            ? GetActiveFoldLayout()
            : FoldCutLayout.Empty(0);

        if (foldLayout.HasFolds)
        {
            EnsureFoldPreviewRendered(foldLayout);
        }

        _renderTarget.BeginDraw();
        try
        {
            // 1. Frozen multi-monitor desktop frame
            var fullRect = new RawRectF(0, 0, _screen.Width, _screen.Height);
            _renderTarget.DrawBitmap(_screenBitmap, fullRect, 1.0f, BitmapInterpolationMode.NearestNeighbor, fullRect);

            // 2. Active highlight rectangle in local overlay coordinates
            Win32.RECT activeScreenRect = hasSelection ? GetDisplaySelectionRect(foldLayout) : _hoveredSnapRect;
            Win32.RECT localRect = ScreenToLocal(activeScreenRect);
            localRect = Win32.RECT.Intersect(localRect, new Win32.RECT(0, 0, _screen.Width, _screen.Height));

            // 3. Vector annotations & smart redaction inside selection (or folded offscreen composite)
            if (hasSelection && !localRect.IsEmpty && _state != OverlayState.DraggingNewSelection)
            {
                if (foldLayout.HasFolds && _foldComposedRt is not null)
                {
                    using ID2D1Bitmap composedBmp = _foldComposedRt.Bitmap;
                    var dstRect = new RawRectF(localRect.Left, localRect.Top, localRect.Right, localRect.Bottom);
                    var srcRect = new RawRectF(0f, 0f, localRect.Width, localRect.Height);
                    _renderTarget.DrawBitmap(
                        composedBmp,
                        dstRect,
                        1.0f,
                        BitmapInterpolationMode.NearestNeighbor,
                        srcRect);
                }
                else
                {
                    int srcOriginX = Math.Max(0, _selectionRect.Left - _screen.VirtualBounds.Left);
                    int srcOriginY = Math.Max(0, _selectionRect.Top - _screen.VirtualBounds.Top);
                    AnnotationRenderer.DrawAnnotations(
                        _d2dFactory,
                        _renderTarget,
                        _dwriteFactory,
                        _screen.BgraPixels,
                        _screen.Width,
                        _screen.Height,
                        _screen.Stride,
                        srcOriginX,
                        srcOriginY,
                        localRect.Left,
                        localRect.Top,
                        localRect.Width,
                        localRect.Height,
                        _annotations,
                        _draftAnnotation,
                        isLivePreview: true,
                        hoveredInactiveMaskId: _hoveredInactiveMaskId,
                        cache: _mosaicCache,
                        uiScale: _uiScale);
                }

                if (_state == OverlayState.DraggingFoldCut)
                {
                    float dTop = Math.Clamp(Math.Min(_foldDraftDisplayY1, _foldDraftDisplayY2), 0f, localRect.Height);
                    float dBot = Math.Clamp(Math.Max(_foldDraftDisplayY1, _foldDraftDisplayY2), 0f, localRect.Height);
                    if (dBot - dTop >= 2f)
                    {
                        float bandTop = localRect.Top + dTop;
                        float bandBottom = localRect.Top + dBot;
                        AnnotationRenderer.DrawFoldDraftBand(
                            _renderTarget,
                            localRect.Left,
                            bandTop,
                            localRect.Right,
                            bandBottom,
                            _uiScale);

                        int cutPx = (int)MathF.Round(dBot - dTop);
                        string cutLabel = $"一刀折叠 -{cutPx}px";
                        float s = _uiScale;
                        float labelW = MeasureTextWidth(cutLabel, _tooltipTextFormat!) + 16f * s;
                        float labelH = 22f * s;
                        if (localRect.Width >= labelW + 8f && bandBottom - bandTop >= labelH + 4f)
                        {
                            float lx = localRect.Left + (localRect.Width - labelW) * 0.5f;
                            float ly = bandTop + (bandBottom - bandTop - labelH) * 0.5f;
                            var pillRr = new RoundedRectangle(new RectangleF(lx, ly, labelW, labelH), 11f * s, 11f * s);
                            _renderTarget.FillRoundedRectangle(pillRr, _badgeBgBrush!);
                            _renderTarget.DrawText(cutLabel, _tooltipTextFormat!, new Rect(lx + 8f * s, ly + 3f * s, labelW - 12f * s, labelH - 4f * s), _whiteBrush!);
                        }
                    }
                }
            }

            // 4. Dark dim mask outside active highlight rectangle
            if (localRect.IsEmpty)
            {
                _renderTarget.FillRectangle(fullRect, _dimBrush!);
            }
            else
            {
                if (localRect.Top > 0)
                {
                    _renderTarget.FillRectangle(new RawRectF(0, 0, _screen.Width, localRect.Top), _dimBrush!);
                }
                if (localRect.Bottom < _screen.Height)
                {
                    _renderTarget.FillRectangle(new RawRectF(0, localRect.Bottom, _screen.Width, _screen.Height), _dimBrush!);
                }
                if (localRect.Left > 0)
                {
                    _renderTarget.FillRectangle(new RawRectF(0, localRect.Top, localRect.Left, localRect.Bottom), _dimBrush!);
                }
                if (localRect.Right < _screen.Width)
                {
                    _renderTarget.FillRectangle(new RawRectF(localRect.Right, localRect.Top, _screen.Width, localRect.Bottom), _dimBrush!);
                }

                // 5. Crisp 2px selection border (dashed purple in stealth mode, emerald in silent OCR, blue in standard)
                var borderRect = new RawRectF(localRect.Left + 0.5f, localRect.Top + 0.5f, localRect.Right - 0.5f, localRect.Bottom - 0.5f);
                _renderTarget.DrawRectangle(borderRect, _borderBrush!, 2.0f, _stealthDashStyle);

                if (_state is OverlayState.Selected or OverlayState.DrawingAnnotation or OverlayState.PendingMaskOrMoveSelection or OverlayState.DraggingFoldCut)
                {
                    DrawResizeHandles(localRect);
                }

                DrawDimensionOrSnapBadge(localRect, activeScreenRect, hasSelection, foldLayout);
            }

            // 6. Top minimalist pill banner (matching docs/snapvault.html captureBanner)
            DrawTopBanner(hasSelection);

            // 7. Compact floating annotation toolbar when selection is locked
            if ((_state is OverlayState.Selected or OverlayState.DrawingAnnotation or OverlayState.PendingMaskOrMoveSelection or OverlayState.DraggingFoldCut) &&
                !localRect.IsEmpty)
            {
                DrawFloatingToolbar(localRect);
            }

            // 8. 136x116 pixel magnifier HUD (hidden during annotating/selected state)
            if (_state is OverlayState.Hovering or OverlayState.PendingClickOrDrag or OverlayState.DraggingNewSelection or OverlayState.ResizingSelection)
            {
                DrawMagnifierHud();
            }
        }
        finally
        {
            if (_renderTarget.EndDraw().Failure)
            {
                RecreateDirect2DResources();
                Win32.InvalidateRect(_hwnd, null, false);
            }
        }
    }

    private void EnsureFoldPreviewRendered(FoldCutLayout foldLayout)
    {
        if (_renderTarget is null || _screenBitmap is null || _d2dFactory is null || _dwriteFactory is null)
        {
            return;
        }

        int rawW = Math.Max(1, _selectionRect.Width);
        int rawH = Math.Max(1, _selectionRect.Height);
        int foldedH = Math.Max(1, foldLayout.FoldedHeight);

        bool recreated = false;
        if (_foldSourceRt is null || _foldSourceW != rawW || _foldSourceH != rawH)
        {
            _foldSourceRt?.Dispose();
            _foldSourceRt = _renderTarget.CreateCompatibleRenderTarget(new SizeI(rawW, rawH));
            _foldSourceRt.SetDpi(96.0f, 96.0f);
            _foldSourceW = rawW;
            _foldSourceH = rawH;
            recreated = true;
        }

        if (_foldComposedRt is null || _foldComposedW != rawW || _foldComposedH != foldedH)
        {
            _foldComposedRt?.Dispose();
            _foldComposedRt = _renderTarget.CreateCompatibleRenderTarget(new SizeI(rawW, foldedH));
            _foldComposedRt.SetDpi(96.0f, 96.0f);
            _foldComposedW = rawW;
            _foldComposedH = foldedH;
            recreated = true;
        }

        if (!_foldPreviewDirty && !recreated)
        {
            return;
        }

        int srcOriginX = Math.Clamp(_selectionRect.Left - _screen.VirtualBounds.Left, 0, Math.Max(0, _screen.Width - rawW));
        int srcOriginY = Math.Clamp(_selectionRect.Top - _screen.VirtualBounds.Top, 0, Math.Max(0, _screen.Height - rawH));

        _foldSourceRt.BeginDraw();
        try
        {
            var dstFull = new RawRectF(0f, 0f, rawW, rawH);
            var srcFull = new RawRectF(srcOriginX, srcOriginY, srcOriginX + rawW, srcOriginY + rawH);
            _foldSourceRt.DrawBitmap(_screenBitmap, dstFull, 1.0f, BitmapInterpolationMode.NearestNeighbor, srcFull);

            AnnotationRenderer.DrawAnnotations(
                _d2dFactory,
                _foldSourceRt,
                _dwriteFactory,
                _screen.BgraPixels,
                _screen.Width,
                _screen.Height,
                _screen.Stride,
                srcOriginX,
                srcOriginY,
                drawOriginX: 0f,
                drawOriginY: 0f,
                selectionWidth: rawW,
                selectionHeight: rawH,
                annotations: _annotations,
                draftAnnotation: _draftAnnotation,
                isLivePreview: true,
                hoveredInactiveMaskId: _hoveredInactiveMaskId,
                cache: _mosaicCache,
                uiScale: _uiScale,
                skipNumberBubbles: true);
        }
        finally
        {
            _foldSourceRt.EndDraw();
        }

        using ID2D1Bitmap srcBmp = _foldSourceRt.Bitmap;
        _foldComposedRt.BeginDraw();
        try
        {
            _foldComposedRt.Clear(new Color4(0f, 0f, 0f, 0f));
            FoldCutEngine.RenderFoldedComposite(
                _d2dFactory,
                _foldComposedRt,
                _dwriteFactory,
                srcBmp,
                rawW,
                foldLayout,
                _annotations,
                isLivePreview: true,
                uiScale: _uiScale);
        }
        finally
        {
            _foldComposedRt.EndDraw();
        }

        _foldPreviewDirty = false;
    }

    private void DrawTopBanner(bool hasSelection)
    {
        string text = _isScrollablePreview
            ? (_isSecondaryEdit
                ? "二次编辑预览 · 滚轮上下浏览 · Ctrl+拖选或点剪刀图标连续折叠 · Ctrl+Z 逐段撤销 · 双击/Enter 保存"
                : "长截图预览编辑 · 滚轮上下浏览 · Ctrl+拖选或点剪刀图标连续折叠 · Ctrl+Z 逐段撤销 · 双击/Enter 完成")
            : (_mode == CaptureMode.SilentOcr
                ? "无图秒提字模式：单击表格或文字区域直接提取，不存废图 · 右键退出"
                : (hasSelection
                    ? "Ctrl+纵向拖选可一刀折叠中间区域 · 双击复制 · 右键撤销/退出"
                    : (_isStealthMode
                        ? "无痕截图模式（不落盘）：悬停吸附单击即选 · 双击复制 · 右键撤销/退出"
                        : "悬停自动吸附，单击即选 · 双击画面复制 · 右键撤销/退出")));

        float s = _uiScale;
        Win32.RECT mon = GetMonitorLocalBounds(_cursorScreen);
        float textW = MeasureTextWidth(text, _bannerTextFormat!);
        float estW = Math.Clamp(textW + 28f * s, 200f * s, Math.Max(200f * s, mon.Width - 32f * s));
        float bannerH = 28f * s;
        float radius = 14f * s;
        float bx = mon.Left + (mon.Width - estW) * 0.5f;
        float by = mon.Top + 16f * s;

        var shadowRr = new RoundedRectangle(new RectangleF(bx, by + 3f * s, estW, bannerH), radius, radius);
        _renderTarget!.FillRoundedRectangle(shadowRr, _shadowBrush!);

        var pillRr = new RoundedRectangle(new RectangleF(bx, by, estW, bannerH), radius, radius);
        _renderTarget!.FillRoundedRectangle(pillRr, _acrylicBgBrush!);
        _renderTarget!.DrawRoundedRectangle(pillRr, _acrylicBorderBrush!, 1.0f * s, null!);
        _renderTarget!.DrawText(text, _bannerTextFormat!, new Rect(bx + 10f * s, by, estW - 20f * s, bannerH), _textBrush!);
    }

    private void DrawResizeHandles(Win32.RECT localRect)
    {
        Span<Win32.POINT> pts =
        [
            new Win32.POINT { X = localRect.Left, Y = localRect.Top },
            new Win32.POINT { X = (localRect.Left + localRect.Right) / 2, Y = localRect.Top },
            new Win32.POINT { X = localRect.Right, Y = localRect.Top },
            new Win32.POINT { X = localRect.Right, Y = (localRect.Top + localRect.Bottom) / 2 },
            new Win32.POINT { X = localRect.Right, Y = localRect.Bottom },
            new Win32.POINT { X = (localRect.Left + localRect.Right) / 2, Y = localRect.Bottom },
            new Win32.POINT { X = localRect.Left, Y = localRect.Bottom },
            new Win32.POINT { X = localRect.Left, Y = (localRect.Top + localRect.Bottom) / 2 }
        ];

        float half = 3.5f * _uiScale;
        float strokeW = 1.5f * _uiScale;
        foreach (Win32.POINT p in pts)
        {
            var r = new RawRectF(p.X - half, p.Y - half, p.X + half, p.Y + half);
            _renderTarget!.FillRectangle(r, _whiteBrush!);
            _renderTarget!.DrawRectangle(r, _handleBorderBrush!, strokeW, null);
        }
    }

    private void DrawDimensionOrSnapBadge(Win32.RECT localRect, Win32.RECT activeScreenRect, bool hasSelection, FoldCutLayout foldLayout)
    {
        string text;
        if (!hasSelection)
        {
            text = $"单击选中 · {_hoveredSnapLabel}";
        }
        else if (foldLayout.HasFolds)
        {
            text = _cleanShareStyle.Enabled
                ? $"{activeScreenRect.Width} × {activeScreenRect.Height} · 已折叠 -{foldLayout.RemovedHeight}px · 极简装裱"
                : $"{activeScreenRect.Width} × {activeScreenRect.Height} · 已折叠 -{foldLayout.RemovedHeight}px";
        }
        else
        {
            text = _cleanShareStyle.Enabled
                ? $"{activeScreenRect.Width} × {activeScreenRect.Height} · 极简装裱"
                : $"{activeScreenRect.Width} × {activeScreenRect.Height}";
        }

        float s = _uiScale;
        IDWriteTextFormat fmt = hasSelection ? _monoTextFormat! : _uiTextFormat!;
        Win32.RECT mon = GetMonitorLocalBounds(_cursorScreen);
        float textW = MeasureTextWidth(text, fmt);
        float estW = Math.Clamp(textW + 16f * s, 60f * s, Math.Max(120f * s, mon.Width - 16f * s));
        float badgeH = 20f * s;
        float margin = 4f * s;

        float bx = Math.Clamp(localRect.Left, mon.Left + margin, Math.Max(mon.Left + margin, mon.Right - estW - margin));
        float by = localRect.Top - 26f * s >= mon.Top + 8f * s ? localRect.Top - 26f * s : localRect.Top + 8f * s;

        var rr = new RoundedRectangle(new RectangleF(bx, by, estW, badgeH), 6f * s, 6f * s);
        _renderTarget!.FillRoundedRectangle(rr, _badgeBgBrush!);
        _renderTarget!.DrawText(
            text,
            fmt,
            new Rect(bx + 7f * s, by + 2.5f * s, estW - 14f * s, badgeH - 2f * s),
            _textBrush!);
    }

    private void DrawFloatingToolbar(Win32.RECT localRect)
    {
        ComputeToolbarLayout(localRect, out float[] dividerXs);

        float s = _uiScale;
        var shadowRr = new RoundedRectangle(
            new RectangleF(_toolbarBounds.Left, _toolbarBounds.Top + 4f * s, _toolbarBounds.Right - _toolbarBounds.Left, _toolbarBounds.Bottom - _toolbarBounds.Top),
            12f * s,
            12f * s);
        _renderTarget!.FillRoundedRectangle(shadowRr, _shadowBrush!);

        var barRr = new RoundedRectangle(
            new RectangleF(_toolbarBounds.Left, _toolbarBounds.Top, _toolbarBounds.Right - _toolbarBounds.Left, _toolbarBounds.Bottom - _toolbarBounds.Top),
            12f * s,
            12f * s);
        _renderTarget!.FillRoundedRectangle(barRr, _acrylicBgBrush!);
        _renderTarget!.DrawRoundedRectangle(barRr, _acrylicBorderBrush!, 1.0f * s, null!);

        for (int i = 0; i < dividerXs.Length; i++)
        {
            float dx = dividerXs[i];
            _renderTarget!.DrawLine(
                new Vector2(dx, _toolbarBounds.Top + 10f * s),
                new Vector2(dx, _toolbarBounds.Bottom - 10f * s),
                _dividerBrush!,
                1.0f * s,
                null);
        }

        for (int i = 0; i < _toolbarButtons.Count; i++)
        {
            ToolbarButtonHit btn = _toolbarButtons[i];
            bool isActive = IsToolbarActionActive(btn.Action);
            bool isHovered = _hoveredToolbarAction == btn.Action;
            bool isEnabled = btn.Action != ToolbarAction.Undo || _undoStack.Count > 0;

            var btnRr = new RoundedRectangle(
                new RectangleF(btn.Bounds.Left, btn.Bounds.Top, btn.Bounds.Right - btn.Bounds.Left, btn.Bounds.Bottom - btn.Bounds.Top),
                8f * s,
                8f * s);

            switch (btn.Action)
            {
                case ToolbarAction.Pin:
                    _renderTarget!.FillRoundedRectangle(btnRr, isHovered ? _pinPillHoverBrush! : _pinPillBgBrush!);
                    break;
                case ToolbarAction.Ocr:
                    _renderTarget!.FillRoundedRectangle(btnRr, isHovered ? _ocrPillHoverBrush! : _ocrPillBgBrush!);
                    break;
                case ToolbarAction.ScrollCapture:
                    _renderTarget!.FillRoundedRectangle(btnRr, isHovered ? _pinPillHoverBrush! : _pinPillBgBrush!);
                    break;
                case ToolbarAction.Confirm:
                    _renderTarget!.FillRoundedRectangle(btnRr, isHovered ? _confirmHoverBrush! : _confirmBgBrush!);
                    break;
                case ToolbarAction.Spotlight:
                    if (isActive || isHovered)
                    {
                        _renderTarget!.FillRoundedRectangle(btnRr, _spotlightHoverBrush!);
                    }
                    break;
                case ToolbarAction.CleanShare:
                    if (isActive)
                    {
                        _renderTarget!.FillRoundedRectangle(btnRr, _cleanShareActiveBrush!);
                    }
                    else if (isHovered)
                    {
                        _renderTarget!.FillRoundedRectangle(btnRr, _toolbarHoverBrush!);
                    }
                    break;
                default:
                    if (isActive)
                    {
                        _renderTarget!.FillRoundedRectangle(btnRr, _toolbarActiveBrush!);
                    }
                    else if (isHovered && isEnabled)
                    {
                        _renderTarget!.FillRoundedRectangle(btnRr, _toolbarHoverBrush!);
                    }
                    break;
            }

            DrawToolbarIcon(btn.Action, btn.Bounds, isActive, isEnabled);
        }

        long now = Environment.TickCount64;
        if (_hoveredToolbarAction.HasValue)
        {
            for (int i = 0; i < _toolbarButtons.Count; i++)
            {
                if (_toolbarButtons[i].Action == _hoveredToolbarAction.Value)
                {
                    DrawToolbarTooltip(_toolbarButtons[i]);
                    break;
                }
            }
        }
        else if (now < _toastExpireTick && !string.IsNullOrEmpty(_toastMessage))
        {
            DrawToastPill(_toastMessage);
        }
    }

    private void ComputeToolbarLayout(Win32.RECT localRect, out float[] dividerXs)
    {
        float s = _uiScale;
        float barH = 36f * s;
        float padX = 6f * s;
        float iconW = 28f * s;
        float iconH = 28f * s;
        float pillH = 26f * s;
        float pinW = 40f * s;
        float ocrW = 40f * s;
        float scrollW = 48f * s;
        float confirmW = 44f * s;
        float gap = 2f * s;
        float divW = 9f * s;

        // 9 icon buttons + 2 dividers + Pin + OCR + (ScrollCapture) + Confirm
        float scrollTotal = (_isSecondaryEdit || _isScrollablePreview) ? 0f : (scrollW + gap);
        float totalW = padX * 2 + iconW * 9 + pinW + ocrW + scrollTotal + confirmW + gap * 11 + divW * 2;

        Win32.RECT mon = GetMonitorLocalBounds(_cursorScreen);
        float margin = 12f * s;
        float bx = Math.Clamp(localRect.Right - totalW, mon.Left + margin, Math.Max(mon.Left + margin, mon.Right - totalW - margin));
        float by = localRect.Bottom + barH + 16f * s < mon.Bottom
            ? localRect.Bottom + 10f * s
            : (localRect.Top - barH - 10f * s >= mon.Top + 48f * s
                ? localRect.Top - barH - 10f * s
                : Math.Clamp(localRect.Bottom - barH - margin, mon.Top + 48f * s, mon.Bottom - barH - margin));

        _toolbarBounds = new RawRectF(bx, by, bx + totalW, by + barH);
        _toolbarButtons.Clear();

        float cx = bx + padX;
        float iconY = by + (barH - iconH) * 0.5f;
        float pillY = by + (barH - pillH) * 0.5f;

        void AddIcon(ToolbarAction action, string tip)
        {
            _toolbarButtons.Add(new ToolbarButtonHit(action, new RawRectF(cx, iconY, cx + iconW, iconY + iconH), tip));
            cx += iconW + gap;
        }

        void AddPill(ToolbarAction action, float w, string tip)
        {
            _toolbarButtons.Add(new ToolbarButtonHit(action, new RawRectF(cx, pillY, cx + w, pillY + pillH), tip));
            cx += w + gap;
        }

        AddIcon(ToolbarAction.Rect, "矩形 (R)");
        AddIcon(ToolbarAction.Arrow, "箭头 (A)");
        AddIcon(ToolbarAction.Mosaic, "马赛克 (M)");
        AddIcon(ToolbarAction.NumberBubble, "序号气泡 (N)");
        AddIcon(ToolbarAction.Spotlight, "聚光灯聚焦 (快捷键 L)");
        AddIcon(ToolbarAction.FoldCut, "一刀折叠剪刀 · 上下拖选裁掉中间段 (X / Ctrl+拖拽)");

        float div1 = cx + (divW - gap) * 0.5f;
        cx += divW;

        string redactTip = _detectedRedactions.Count > 0
            ? $"一键智能脱敏 · 发现 {_detectedRedactions.Count} 处敏感信息 (S)"
            : (_ocrScanning ? "正在扫描敏感信息…" : "一键智能脱敏 (S)");
        AddIcon(ToolbarAction.SmartRedact, redactTip);

        string shareTheme = CleanShareComposer.GetThemeDisplayName(_cleanShareStyle.ThemeIndex);
        string shareTip = _cleanShareStyle.Enabled
            ? $"极简装裱 · {shareTheme} (F开关 / 右键换色)"
            : "开启极简装裱（自动加圆角、阴影与留白底板）(F)";
        AddIcon(ToolbarAction.CleanShare, shareTip);

        AddIcon(ToolbarAction.Undo, "撤销 (Ctrl+Z / 右键)");

        float div2 = cx + (divW - gap) * 0.5f;
        cx += divW;

        AddPill(ToolbarAction.Pin, pinW, "钉在桌面贴图 (P)");
        AddPill(ToolbarAction.Ocr, ocrW, "提取文字 OCR (O)");
        if (!_isSecondaryEdit && !_isScrollablePreview)
        {
            AddPill(ToolbarAction.ScrollCapture, scrollW, "滚动长截图 (G)");
        }
        AddPill(ToolbarAction.Confirm, confirmW, "完成并复制 (双击画面 / Enter)");

        dividerXs = [div1, div2];
    }

    private bool IsToolbarActionActive(ToolbarAction action) => action switch
    {
        ToolbarAction.Rect => _activeTool == AnnotationTool.Rectangle,
        ToolbarAction.Arrow => _activeTool == AnnotationTool.Arrow,
        ToolbarAction.Mosaic => _activeTool == AnnotationTool.Mosaic,
        ToolbarAction.NumberBubble => _activeTool == AnnotationTool.NumberBubble,
        ToolbarAction.Spotlight => _activeTool == AnnotationTool.Spotlight,
        ToolbarAction.FoldCut => _activeTool == AnnotationTool.FoldCut,
        ToolbarAction.SmartRedact => _redactionApplied,
        ToolbarAction.CleanShare => _cleanShareStyle.Enabled,
        _ => false
    };

    private void DrawToolbarIcon(ToolbarAction action, RawRectF b, bool isActive, bool isEnabled)
    {
        float cx = (b.Left + b.Right) * 0.5f;
        float cy = (b.Top + b.Bottom) * 0.5f;

        if (action == ToolbarAction.Pin)
        {
            _renderTarget!.DrawText("贴图", _pillTextFormat!, new Rect(b.Left, b.Top, b.Right - b.Left, b.Bottom - b.Top), _pinPillTextBrush!);
            return;
        }
        if (action == ToolbarAction.Ocr)
        {
            _renderTarget!.DrawText("OCR", _pillTextFormat!, new Rect(b.Left, b.Top, b.Right - b.Left, b.Bottom - b.Top), _ocrPillTextBrush!);
            return;
        }
        if (action == ToolbarAction.ScrollCapture)
        {
            _renderTarget!.DrawText("长截图", _pillTextFormat!, new Rect(b.Left, b.Top, b.Right - b.Left, b.Bottom - b.Top), _pinPillTextBrush!);
            return;
        }
        if (action == ToolbarAction.Confirm)
        {
            _renderTarget!.DrawText("完成", _pillTextFormat!, new Rect(b.Left, b.Top, b.Right - b.Left, b.Bottom - b.Top), _whiteBrush!);
            return;
        }

        ID2D1SolidColorBrush brush = action switch
        {
            ToolbarAction.Spotlight => _spotlightIconBrush!,
            ToolbarAction.CleanShare when isActive => _cleanShareIconBrush!,
            _ when !isEnabled => _mutedTextBrush!,
            _ when isActive => _accentTextBrush!,
            _ => _textBrush!
        };

        float s = _uiScale;
        switch (action)
        {
            case ToolbarAction.Rect:
                _renderTarget!.DrawRoundedRectangle(
                    new RoundedRectangle(new RectangleF(cx - 6.8f * s, cy - 5.2f * s, 13.6f * s, 10.4f * s), 1.5f * s, 1.5f * s),
                    brush,
                    1.6f * s,
                    null!);
                break;

            case ToolbarAction.Arrow:
                _renderTarget!.DrawLine(new Vector2(cx - 5.5f * s, cy + 5.5f * s), new Vector2(cx + 5.5f * s, cy - 5.5f * s), brush, 1.7f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx + 5.5f * s, cy - 5.5f * s), new Vector2(cx + 0.2f * s, cy - 5.5f * s), brush, 1.7f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx + 5.5f * s, cy - 5.5f * s), new Vector2(cx + 5.5f * s, cy - 0.2f * s), brush, 1.7f * s, null);
                break;

            case ToolbarAction.Mosaic:
                // 2x2 four-square mosaic icon matching docs/snapvault.html
                _renderTarget!.DrawRectangle(new RawRectF(cx - 6.5f * s, cy - 6.5f * s, cx - 1.2f * s, cy - 1.2f * s), brush, 1.4f * s, null);
                _renderTarget!.DrawRectangle(new RawRectF(cx + 1.2f * s, cy - 6.5f * s, cx + 6.5f * s, cy - 1.2f * s), brush, 1.4f * s, null);
                _renderTarget!.DrawRectangle(new RawRectF(cx - 6.5f * s, cy + 1.2f * s, cx - 1.2f * s, cy + 6.5f * s), brush, 1.4f * s, null);
                _renderTarget!.DrawRectangle(new RawRectF(cx + 1.2f * s, cy + 1.2f * s, cx + 6.5f * s, cy + 6.5f * s), brush, 1.4f * s, null);
                break;

            case ToolbarAction.NumberBubble:
                _renderTarget!.DrawEllipse(new Ellipse(new Vector2(cx, cy), 7.2f * s, 7.2f * s), brush, 1.5f * s, null);
                _renderTarget!.DrawText("1", _iconTextFormat!, new Rect(cx - 7f * s, cy - 7f * s, 14f * s, 14f * s), brush);
                break;

            case ToolbarAction.Spotlight:
            {
                // Sun-ray spotlight icon matching docs/snapvault.html
                _renderTarget!.DrawEllipse(new Ellipse(new Vector2(cx, cy), 3.2f * s, 3.2f * s), brush, 1.6f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx, cy - 7.2f * s), new Vector2(cx, cy - 5.4f * s), brush, 1.5f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx, cy + 5.4f * s), new Vector2(cx, cy + 7.2f * s), brush, 1.5f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx - 7.2f * s, cy), new Vector2(cx - 5.4f * s, cy), brush, 1.5f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx + 5.4f * s, cy), new Vector2(cx + 7.2f * s, cy), brush, 1.5f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx - 5.1f * s, cy - 5.1f * s), new Vector2(cx - 3.9f * s, cy - 3.9f * s), brush, 1.5f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx + 3.9f * s, cy + 3.9f * s), new Vector2(cx + 5.1f * s, cy + 5.1f * s), brush, 1.5f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx + 5.1f * s, cy - 5.1f * s), new Vector2(cx + 3.9f * s, cy - 3.9f * s), brush, 1.5f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx - 3.9f * s, cy + 3.9f * s), new Vector2(cx - 5.1f * s, cy + 5.1f * s), brush, 1.5f * s, null);
                break;
            }

            case ToolbarAction.SmartRedact:
            {
                using ID2D1PathGeometry shield = _d2dFactory!.CreatePathGeometry();
                using (ID2D1GeometrySink sink = shield.Open())
                {
                    sink.BeginFigure(new Vector2(cx, cy - 7.0f * s), FigureBegin.Hollow);
                    sink.AddLine(new Vector2(cx + 6.0f * s, cy - 4.4f * s));
                    sink.AddLine(new Vector2(cx + 5.2f * s, cy + 1.3f * s));
                    sink.AddLine(new Vector2(cx, cy + 7.0f * s));
                    sink.AddLine(new Vector2(cx - 5.2f * s, cy + 1.3f * s));
                    sink.AddLine(new Vector2(cx - 6.0f * s, cy - 4.4f * s));
                    sink.EndFigure(FigureEnd.Closed);
                    sink.Close();
                }
                _renderTarget!.DrawGeometry(shield, brush, 1.5f * s, null);

                if (_detectedRedactions.Count > 0)
                {
                    var dotCenter = new Vector2(b.Right - 5.5f * s, b.Top + 5.5f * s);
                    ID2D1SolidColorBrush dotBrush = _redactionApplied ? _greenDotBrush! : _amberDotBrush!;
                    if (!_redactionApplied)
                    {
                        _renderTarget!.FillEllipse(new Ellipse(dotCenter, 5.2f * s, 5.2f * s), _amberGlowBrush!);
                    }
                    _renderTarget!.FillEllipse(new Ellipse(dotCenter, 3.0f * s, 3.0f * s), dotBrush);
                }
                break;
            }

            case ToolbarAction.CleanShare:
            {
                // 4-point sparkle icon matching docs/snapvault.html
                using ID2D1PathGeometry sparkle = _d2dFactory!.CreatePathGeometry();
                using (ID2D1GeometrySink sink = sparkle.Open())
                {
                    sink.BeginFigure(new Vector2(cx, cy - 7.2f * s), FigureBegin.Hollow);
                    sink.AddLine(new Vector2(cx + 1.8f * s, cy - 1.8f * s));
                    sink.AddLine(new Vector2(cx + 7.2f * s, cy));
                    sink.AddLine(new Vector2(cx + 1.8f * s, cy + 1.8f * s));
                    sink.AddLine(new Vector2(cx, cy + 7.2f * s));
                    sink.AddLine(new Vector2(cx - 1.8f * s, cy + 1.8f * s));
                    sink.AddLine(new Vector2(cx - 7.2f * s, cy));
                    sink.AddLine(new Vector2(cx - 1.8f * s, cy - 1.8f * s));
                    sink.EndFigure(FigureEnd.Closed);
                    sink.Close();
                }
                _renderTarget!.DrawGeometry(sparkle, brush, 1.4f * s, null);
                break;
            }

            case ToolbarAction.Undo:
                _renderTarget!.DrawLine(new Vector2(cx - 5.5f * s, cy - 1.5f * s), new Vector2(cx + 4.5f * s, cy - 1.5f * s), brush, 1.6f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx + 4.5f * s, cy - 1.5f * s), new Vector2(cx + 4.5f * s, cy + 4.5f * s), brush, 1.6f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx + 4.5f * s, cy + 4.5f * s), new Vector2(cx - 2f * s, cy + 4.5f * s), brush, 1.6f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx - 5.5f * s, cy - 1.5f * s), new Vector2(cx - 2f * s, cy - 4.8f * s), brush, 1.6f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx - 5.5f * s, cy - 1.5f * s), new Vector2(cx - 2f * s, cy + 1.8f * s), brush, 1.6f * s, null);
                break;

            case ToolbarAction.FoldCut:
                // Scissors icon for Fold-Cut
                _renderTarget!.DrawEllipse(new Ellipse(new Vector2(cx - 4.2f * s, cy + 4.0f * s), 2.5f * s, 2.5f * s), brush, 1.4f * s, null);
                _renderTarget!.DrawEllipse(new Ellipse(new Vector2(cx + 4.2f * s, cy + 4.0f * s), 2.5f * s, 2.5f * s), brush, 1.4f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx - 2.6f * s, cy + 2.2f * s), new Vector2(cx + 4.5f * s, cy - 6.2f * s), brush, 1.5f * s, null);
                _renderTarget!.DrawLine(new Vector2(cx + 2.6f * s, cy + 2.2f * s), new Vector2(cx - 4.5f * s, cy - 6.2f * s), brush, 1.5f * s, null);
                break;
        }
    }

    private void DrawToolbarTooltip(ToolbarButtonHit btn)
    {
        float s = _uiScale;
        Win32.RECT mon = GetMonitorLocalBounds(_cursorScreen);
        float textW = MeasureTextWidth(btn.Tooltip, _tooltipTextFormat!);
        float estW = Math.Clamp(textW + 20f * s, 60f * s, Math.Max(120f * s, mon.Width - 16f * s));
        float tipH = 24f * s;

        float center = (btn.Bounds.Left + btn.Bounds.Right) * 0.5f;
        float tx = Math.Clamp(center - estW * 0.5f, mon.Left + 8f * s, Math.Max(mon.Left + 8f * s, mon.Right - estW - 8f * s));
        float ty = _toolbarBounds.Bottom + tipH + 8f * s <= mon.Bottom
            ? _toolbarBounds.Bottom + 6f * s
            : _toolbarBounds.Top - tipH - 6f * s;

        var rr = new RoundedRectangle(new RectangleF(tx, ty, estW, tipH), 6f * s, 6f * s);
        _renderTarget!.FillRoundedRectangle(rr, _acrylicBgBrush!);
        _renderTarget!.DrawRoundedRectangle(rr, _acrylicBorderBrush!, 1.0f * s, null!);
        _renderTarget!.DrawText(btn.Tooltip, _tooltipTextFormat!, new Rect(tx + 9f * s, ty + 4f * s, estW - 14f * s, tipH - 4f * s), _textBrush!);
    }

    private void DrawToastPill(string text)
    {
        float s = _uiScale;
        Win32.RECT mon = GetMonitorLocalBounds(_cursorScreen);
        float textW = MeasureTextWidth(text, _tooltipTextFormat!);
        float estW = Math.Clamp(textW + 24f * s, 72f * s, Math.Max(120f * s, mon.Width - 16f * s));
        float tipH = 24f * s;

        float center = (_toolbarBounds.Left + _toolbarBounds.Right) * 0.5f;
        float tx = Math.Clamp(center - estW * 0.5f, mon.Left + 8f * s, Math.Max(mon.Left + 8f * s, mon.Right - estW - 8f * s));
        float ty = _toolbarBounds.Bottom + tipH + 8f * s <= mon.Bottom
            ? _toolbarBounds.Bottom + 6f * s
            : _toolbarBounds.Top - tipH - 6f * s;

        var rr = new RoundedRectangle(new RectangleF(tx, ty, estW, tipH), 12f * s, 12f * s);
        _renderTarget!.FillRoundedRectangle(rr, _acrylicBgBrush!);
        _renderTarget!.DrawRoundedRectangle(rr, _acrylicBorderBrush!, 1.0f * s, null!);
        _renderTarget!.DrawText(text, _tooltipTextFormat!, new Rect(tx + 10f * s, ty + 4f * s, estW - 16f * s, tipH - 4f * s), _textBrush!);
    }

    private void DrawMagnifierHud()
    {
        float s = _uiScale;
        float cardW = MagnifierCardWidth * s;
        float cardH = MagnifierCardHeight * s;
        float vpW = MagnifierViewportWidth * s;
        float vpH = MagnifierViewportHeight * s;

        Win32.RECT monLocal = GetMonitorLocalBounds(_cursorScreen);
        int cursorLocalX = _cursorScreen.X - _screen.VirtualBounds.Left;
        int cursorLocalY = _cursorScreen.Y - _screen.VirtualBounds.Top;

        float hudX = cursorLocalX + 18f * s;
        float hudY = cursorLocalY + 18f * s;
        if (cursorLocalX + 165f * s > monLocal.Right)
        {
            hudX = cursorLocalX - 152f * s;
        }
        if (cursorLocalY + 135f * s > monLocal.Bottom)
        {
            hudY = cursorLocalY - 122f * s;
        }

        hudX = Math.Clamp(hudX, monLocal.Left + 6f * s, Math.Max(monLocal.Left + 6f * s, monLocal.Right - cardW - 6f * s));
        hudY = Math.Clamp(hudY, monLocal.Top + 6f * s, Math.Max(monLocal.Top + 6f * s, monLocal.Bottom - cardH - 6f * s));

        // Card container: 136x116 (scaled), rounded 12px, acrylic glass
        var shadowRr = new RoundedRectangle(new RectangleF(hudX, hudY + 4f * s, cardW, cardH), 12f * s, 12f * s);
        _renderTarget!.FillRoundedRectangle(shadowRr, _shadowBrush!);

        var cardRr = new RoundedRectangle(new RectangleF(hudX, hudY, cardW, cardH), 12f * s, 12f * s);
        _renderTarget!.FillRoundedRectangle(cardRr, _acrylicBgBrush!);
        _renderTarget!.DrawRoundedRectangle(cardRr, _acrylicBorderBrush!, 1.0f * s, null!);

        // Viewport: 124x84 (scaled) at (hudX+6, hudY+6), rounded 8px
        float vpX = hudX + 6f * s;
        float vpY = hudY + 6f * s;
        var destPreview = new RawRectF(vpX, vpY, vpX + vpW, vpY + vpH);

        int halfSrcX = MagnifierSourceWidth / 2;
        int halfSrcY = MagnifierSourceHeight / 2;
        int srcLeft = Math.Clamp(cursorLocalX - halfSrcX, 0, Math.Max(0, _screen.Width - MagnifierSourceWidth));
        int srcTop = Math.Clamp(cursorLocalY - halfSrcY, 0, Math.Max(0, _screen.Height - MagnifierSourceHeight));
        int srcRight = Math.Min(_screen.Width, srcLeft + MagnifierSourceWidth);
        int srcBottom = Math.Min(_screen.Height, srcTop + MagnifierSourceHeight);
        var srcPreview = new RawRectF(srcLeft, srcTop, srcRight, srcBottom);

        using (ID2D1RoundedRectangleGeometry vpClip = _d2dFactory!.CreateRoundedRectangleGeometry(
            new RoundedRectangle(new RectangleF(vpX, vpY, vpW, vpH), 8f * s, 8f * s)))
        {
            var layerParams = new LayerParameters
            {
                ContentBounds = destPreview,
                GeometricMask = vpClip,
                MaskAntialiasMode = AntialiasMode.PerPrimitive,
                MaskTransform = Matrix3x2.Identity,
                Opacity = 1.0f,
                LayerOptions = LayerOptions.None
            };
            _renderTarget!.PushLayer(layerParams, null);
            try
            {
                _renderTarget!.DrawBitmap(_screenBitmap!, destPreview, 1.0f, BitmapInterpolationMode.NearestNeighbor, srcPreview);
            }
            finally
            {
                _renderTarget!.PopLayer();
            }
        }

        // Center 12x12 (scaled) pixel target box (blue-400 border + blue-400/20 fill)
        float boxCx = vpX + vpW * 0.5f;
        float boxCy = vpY + vpH * 0.5f;
        float halfBox = 6f * s;
        var targetBox = new RawRectF(boxCx - halfBox, boxCy - halfBox, boxCx + halfBox, boxCy + halfBox);
        _renderTarget!.FillRectangle(targetBox, _magBoxFillBrush!);
        _renderTarget!.DrawRectangle(targetBox, _magHexBrush!, 1.0f * s, null);

        // Compact single-line footer: coords (left) + HEX (right)
        _screen.GetPixelBgr(_cursorScreen.X, _cursorScreen.Y, out byte r, out byte g, out byte b);
        string hex = $"#{r:X2}{g:X2}{b:X2}";
        bool showCopied = Environment.TickCount64 < _copiedNoticeExpireTick && !string.IsNullOrEmpty(_copiedHexNotice);

        float footerY = vpY + vpH + 5f * s;
        string coords = $"{cursorLocalX}, {cursorLocalY}";
        _renderTarget!.DrawText(coords, _magMonoFormat!, new Rect(vpX + 2f * s, footerY, 68f * s, 16f * s), _mutedTextBrush!);

        string rightText = showCopied ? _copiedHexNotice : hex;
        _renderTarget!.DrawText(rightText, _magMonoFormat!, new Rect(vpX + 68f * s, footerY, 54f * s, 16f * s), _magHexBrush!);
    }

    private Win32.RECT ScreenToLocal(Win32.RECT screenRect) => new(
        screenRect.Left - _screen.VirtualBounds.Left,
        screenRect.Top - _screen.VirtualBounds.Top,
        screenRect.Right - _screen.VirtualBounds.Left,
        screenRect.Bottom - _screen.VirtualBounds.Top);

    private Win32.POINT ClientToScreen(nint lParam)
    {
        int cx = (short)(lParam.ToInt64() & 0xFFFF);
        int cy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        return new Win32.POINT
        {
            X = _screen.VirtualBounds.Left + cx,
            Y = _screen.VirtualBounds.Top + cy
        };
    }

    private Win32.POINT ClampToVirtualBounds(Win32.POINT pt) => new()
    {
        X = Math.Clamp(pt.X, _screen.VirtualBounds.Left, Math.Max(_screen.VirtualBounds.Left, _screen.VirtualBounds.Right - 1)),
        Y = Math.Clamp(pt.Y, _screen.VirtualBounds.Top, Math.Max(_screen.VirtualBounds.Top, _screen.VirtualBounds.Bottom - 1))
    };

    private Win32.RECT GetMonitorLocalBounds(Win32.POINT screenPt)
    {
        foreach (MonitorCaptureInfo mon in _screen.Monitors)
        {
            if (mon.DesktopBounds.Contains(screenPt.X, screenPt.Y))
            {
                return ScreenToLocal(mon.DesktopBounds);
            }
        }
        return new Win32.RECT(0, 0, _screen.Width, _screen.Height);
    }

    private static Win32.RECT NormalizeSelection(Win32.POINT a, Win32.POINT b) => new(
        Math.Min(a.X, b.X),
        Math.Min(a.Y, b.Y),
        Math.Max(a.X, b.X) + 1,
        Math.Max(a.Y, b.Y) + 1);

    private static Win32.RECT ClampMovedRect(Win32.RECT origin, int dx, int dy, Win32.RECT bounds)
    {
        int w = origin.Width;
        int h = origin.Height;
        int left = Math.Clamp(origin.Left + dx, bounds.Left, Math.Max(bounds.Left, bounds.Right - w));
        int top = Math.Clamp(origin.Top + dy, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - h));
        return new Win32.RECT(left, top, left + w, top + h);
    }

    private static Win32.RECT ResizeRect(Win32.RECT origin, ResizeHandle handle, int dx, int dy, Win32.RECT bounds)
    {
        int l = origin.Left;
        int t = origin.Top;
        int r = origin.Right;
        int b = origin.Bottom;

        switch (handle)
        {
            case ResizeHandle.TopLeft: l += dx; t += dy; break;
            case ResizeHandle.Top: t += dy; break;
            case ResizeHandle.TopRight: r += dx; t += dy; break;
            case ResizeHandle.Right: r += dx; break;
            case ResizeHandle.BottomRight: r += dx; b += dy; break;
            case ResizeHandle.Bottom: b += dy; break;
            case ResizeHandle.BottomLeft: l += dx; b += dy; break;
            case ResizeHandle.Left: l += dx; break;
        }

        const int minSize = 8;
        if (r - l < minSize)
        {
            if (handle is ResizeHandle.TopLeft or ResizeHandle.Left or ResizeHandle.BottomLeft) l = r - minSize;
            else r = l + minSize;
        }
        if (b - t < minSize)
        {
            if (handle is ResizeHandle.TopLeft or ResizeHandle.Top or ResizeHandle.TopRight) t = b - minSize;
            else b = t + minSize;
        }

        return Win32.RECT.Intersect(new Win32.RECT(l, t, r, b), bounds);
    }

    private ResizeHandle HitTestResizeHandle(Win32.RECT rect, int x, int y)
    {
        int mx = (rect.Left + rect.Right) / 2;
        int my = (rect.Top + rect.Bottom) / 2;

        if (Near(x, y, rect.Left, rect.Top)) return ResizeHandle.TopLeft;
        if (Near(x, y, rect.Right, rect.Top)) return ResizeHandle.TopRight;
        if (Near(x, y, rect.Right, rect.Bottom)) return ResizeHandle.BottomRight;
        if (Near(x, y, rect.Left, rect.Bottom)) return ResizeHandle.BottomLeft;
        if (Near(x, y, mx, rect.Top)) return ResizeHandle.Top;
        if (Near(x, y, rect.Right, my)) return ResizeHandle.Right;
        if (Near(x, y, mx, rect.Bottom)) return ResizeHandle.Bottom;
        if (Near(x, y, rect.Left, my)) return ResizeHandle.Left;

        // WeChat-style full-edge border resizing within edge tolerance.
        int edgeTol = (int)MathF.Ceiling(5f * _uiScale);
        if (x >= rect.Left - edgeTol && x <= rect.Right + edgeTol)
        {
            if (Math.Abs(y - rect.Top) <= edgeTol) return ResizeHandle.Top;
            if (Math.Abs(y - rect.Bottom) <= edgeTol) return ResizeHandle.Bottom;
        }
        if (y >= rect.Top - edgeTol && y <= rect.Bottom + edgeTol)
        {
            if (Math.Abs(x - rect.Left) <= edgeTol) return ResizeHandle.Left;
            if (Math.Abs(x - rect.Right) <= edgeTol) return ResizeHandle.Right;
        }

        return ResizeHandle.None;
    }

    private bool Near(int x, int y, int tx, int ty)
    {
        int hitRadius = (int)MathF.Ceiling(HandleHitRadius * _uiScale);
        return Math.Abs(x - tx) <= hitRadius && Math.Abs(y - ty) <= hitRadius;
    }

    internal static bool CopyUnicodeTextToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text) || !OpenClipboardWithRetry(0))
        {
            return false;
        }

        try
        {
            Win32.EmptyClipboard();
            nuint bytes = (nuint)((text.Length + 1) * sizeof(char));
            nint hGlobal = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, bytes);
            if (hGlobal == 0) return false;

            nint ptr = Win32.GlobalLock(hGlobal);
            if (ptr == 0)
            {
                Win32.GlobalFree(hGlobal);
                return false;
            }

            try
            {
                char* dst = (char*)ptr;
                for (int i = 0; i < text.Length; i++)
                {
                    dst[i] = text[i];
                }
                dst[text.Length] = '\0';
            }
            finally
            {
                Win32.GlobalUnlock(hGlobal);
            }

            if (Win32.SetClipboardData(Win32.CF_UNICODETEXT, hGlobal) == 0)
            {
                Win32.GlobalFree(hGlobal);
                return false;
            }

            return true;
        }
        finally
        {
            Win32.CloseClipboard();
        }
    }

    internal static bool CopyBgraAsDibToClipboard(byte[] bgraPixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4)
        {
            return false;
        }

        if (!OpenClipboardWithRetry(0))
        {
            return false;
        }

        try
        {
            Win32.EmptyClipboard();
            int headerSize = sizeof(Win32.BITMAPINFOHEADER);
            int stride = width * 4;
            int imageSize = stride * height;
            nint hGlobal = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, (nuint)(headerSize + imageSize));
            if (hGlobal == 0) return false;

            nint ptr = Win32.GlobalLock(hGlobal);
            if (ptr == 0)
            {
                Win32.GlobalFree(hGlobal);
                return false;
            }

            try
            {
                var header = (Win32.BITMAPINFOHEADER*)ptr;
                *header = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint)headerSize,
                    biWidth = width,
                    biHeight = -height, // Top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = Win32.BI_RGB,
                    biSizeImage = (uint)imageSize
                };

                byte* dst = (byte*)ptr + headerSize;
                fixed (byte* src = bgraPixels)
                {
                    Buffer.MemoryCopy(src, dst, imageSize, imageSize);
                }
            }
            finally
            {
                Win32.GlobalUnlock(hGlobal);
            }

            if (Win32.SetClipboardData(Win32.CF_DIB, hGlobal) == 0)
            {
                Win32.GlobalFree(hGlobal);
                return false;
            }

            return true;
        }
        finally
        {
            Win32.CloseClipboard();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _closed = true;

        CancelOcrScan();
        CloseWindowOnly();
        _mosaicCache.Dispose();

        DisposeDirect2DResources();
        if (_ownsScreen)
        {
            _screen.Dispose();
        }
    }

    private void RecreateDirect2DResources()
    {
        DisposeDirect2DResources();
        if (_hwnd != 0 && !_closed && !_disposed)
        {
            CreateDirect2DResources();
        }
    }

    private void DisposeDirect2DResources()
    {
        _iconTextFormat?.Dispose();
        _iconTextFormat = null;
        _pillTextFormat?.Dispose();
        _pillTextFormat = null;
        _tooltipTextFormat?.Dispose();
        _tooltipTextFormat = null;
        _magMonoFormat?.Dispose();
        _magMonoFormat = null;
        _monoTextFormat?.Dispose();
        _monoTextFormat = null;
        _bannerTextFormat?.Dispose();
        _bannerTextFormat = null;
        _uiTextFormat?.Dispose();
        _uiTextFormat = null;
        _shadowBrush?.Dispose();
        _shadowBrush = null;
        _greenDotBrush?.Dispose();
        _greenDotBrush = null;
        _amberGlowBrush?.Dispose();
        _amberGlowBrush = null;
        _amberDotBrush?.Dispose();
        _amberDotBrush = null;
        _dividerBrush?.Dispose();
        _dividerBrush = null;
        _confirmHoverBrush?.Dispose();
        _confirmHoverBrush = null;
        _confirmBgBrush?.Dispose();
        _confirmBgBrush = null;
        _ocrPillTextBrush?.Dispose();
        _ocrPillTextBrush = null;
        _ocrPillHoverBrush?.Dispose();
        _ocrPillHoverBrush = null;
        _ocrPillBgBrush?.Dispose();
        _ocrPillBgBrush = null;
        _pinPillTextBrush?.Dispose();
        _pinPillTextBrush = null;
        _pinPillHoverBrush?.Dispose();
        _pinPillHoverBrush = null;
        _pinPillBgBrush?.Dispose();
        _pinPillBgBrush = null;
        _cleanShareIconBrush?.Dispose();
        _cleanShareIconBrush = null;
        _cleanShareActiveBrush?.Dispose();
        _cleanShareActiveBrush = null;
        _spotlightHoverBrush?.Dispose();
        _spotlightHoverBrush = null;
        _spotlightIconBrush?.Dispose();
        _spotlightIconBrush = null;
        _accentTextBrush?.Dispose();
        _accentTextBrush = null;
        _toolbarActiveBrush?.Dispose();
        _toolbarActiveBrush = null;
        _toolbarHoverBrush?.Dispose();
        _toolbarHoverBrush = null;
        _magBoxFillBrush?.Dispose();
        _magBoxFillBrush = null;
        _magHexBrush?.Dispose();
        _magHexBrush = null;
        _mutedTextBrush?.Dispose();
        _mutedTextBrush = null;
        _textBrush?.Dispose();
        _textBrush = null;
        _badgeBgBrush?.Dispose();
        _badgeBgBrush = null;
        _acrylicBorderBrush?.Dispose();
        _acrylicBorderBrush = null;
        _acrylicBgBrush?.Dispose();
        _acrylicBgBrush = null;
        _blackBrush?.Dispose();
        _blackBrush = null;
        _whiteBrush?.Dispose();
        _whiteBrush = null;
        _handleBorderBrush?.Dispose();
        _handleBorderBrush = null;
        _borderBrush?.Dispose();
        _borderBrush = null;
        _dimBrush?.Dispose();
        _dimBrush = null;
        _stealthDashStyle?.Dispose();
        _stealthDashStyle = null;
        _foldComposedRt?.Dispose();
        _foldComposedRt = null;
        _foldComposedW = 0;
        _foldComposedH = 0;
        _foldSourceRt?.Dispose();
        _foldSourceRt = null;
        _foldSourceW = 0;
        _foldSourceH = 0;
        _foldPreviewDirty = true;
        for (int i = 0; i < _previewChunks.Count; i++)
        {
            _previewChunks[i].Bitmap.Dispose();
        }
        _previewChunks.Clear();
        _screenBitmap?.Dispose();
        _screenBitmap = null;
        _renderTarget?.Dispose();
        _renderTarget = null;
        _dwriteFactory?.Dispose();
        _dwriteFactory = null;
        _d2dFactory?.Dispose();
        _d2dFactory = null;
    }

    private static bool OpenClipboardWithRetry(nint hwnd)
    {
        for (int i = 0; i < 5; i++)
        {
            if (Win32.OpenClipboard(hwnd))
            {
                return true;
            }
            Thread.Sleep(15);
        }
        return false;
    }
}
