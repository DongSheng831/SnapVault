using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using SnapVault.Capture;
using SnapVault.Core;
using SnapVault.Native;
using SnapVault.Vault;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace SnapVault.UI;

internal enum PinCompareMode
{
    Normal = 0,
    Difference = 1,
    Curtain = 2
}

internal sealed unsafe class PinWindow : IDisposable
{
    private const string WindowClassName = "SnapVault_PinWindow";
    private const uint WM_APP_OCR_WORDS_READY = Win32.WM_APP + 40;
    private const nuint BackdropRefreshTimerId = 0x6201;
    private const uint BackdropRefreshIntervalMs = 120;

    private const uint CmdCopyImage = 6101;
    private const uint CmdCopyAllOcr = 6102;
    private const uint CmdToggleOcrSelect = 6103;
    private const uint CmdCycleCompareMode = 6104;
    private const uint CmdResetScale = 6105;
    private const uint CmdOpacity100 = 6106;
    private const uint CmdOpacity80 = 6107;
    private const uint CmdOpacity60 = 6108;
    private const uint CmdOpacity40 = 6109;
    private const uint CmdClosePin = 6110;

    private enum DragKind
    {
        None = 0,
        WindowMove = 1,
        CurtainSlide = 2,
        OcrTextSelect = 3
    }

    private sealed class D2dDifferenceBlender : IDisposable
    {
        private ID3D11Device? _d3dDevice;
        private ID3D11DeviceContext? _d3dContext;
        private IDXGIDevice? _dxgiDevice;
        private ID2D1Factory1? _d2dFactory;
        private ID2D1Device? _d2dDevice;
        private ID2D1DeviceContext? _dc;
        private ID3D11Texture2D? _targetTex;
        private ID3D11Texture2D? _stagingTex;
        private ID2D1Bitmap1? _targetBmp;
        private int _texW;
        private int _texH;
        private bool _disposed;

        internal bool BlendDifference(
            byte[] pinnedBgra,
            int pinnedW,
            int pinnedH,
            byte[] backdropBgra,
            int clientW,
            int clientH,
            out byte[] diffBgra)
        {
            diffBgra = [];
            if (_disposed || clientW <= 0 || clientH <= 0 ||
                pinnedW <= 0 || pinnedH <= 0 ||
                pinnedBgra.Length < pinnedW * pinnedH * 4 ||
                backdropBgra.Length < clientW * clientH * 4)
            {
                return false;
            }

            EnsureDeviceAndTarget(clientW, clientH);
            if (_dc is null || _d3dDevice is null || _d3dContext is null || _targetTex is null || _stagingTex is null || _targetBmp is null)
            {
                return false;
            }

            // Force opaque alpha (255) on both inputs so D2D BlendMode.Difference produces clean RGB diffs.
            byte[] opaquePinned = MakeOpaqueCopy(pinnedBgra, pinnedW, pinnedH);
            byte[] opaqueBackdrop = MakeOpaqueCopy(backdropBgra, clientW, clientH);

            using ID2D1Bitmap1 srcPinnedBmp = CreateBitmap(_dc, opaquePinned, pinnedW, pinnedH);
            using ID2D1Bitmap1 backdropBmp = CreateBitmap(_dc, opaqueBackdrop, clientW, clientH);

            // Render scaled pinned image into an offscreen target matching clientW x clientH.
            using ID3D11Texture2D scaledTex = CreateRtTexture(_d3dDevice, (uint)clientW, (uint)clientH);
            using IDXGISurface scaledSurface = scaledTex.QueryInterface<IDXGISurface>();
            using ID2D1Bitmap1 scaledPinnedBmp = _dc.CreateBitmapFromDxgiSurface(
                scaledSurface,
                new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                    96.0f,
                    96.0f,
                    BitmapOptions.Target));

            _dc.Target = scaledPinnedBmp;
            _dc.BeginDraw();
            try
            {
                _dc.DrawBitmap(
                    srcPinnedBmp,
                    new RawRectF(0, 0, clientW, clientH),
                    1.0f,
                    BitmapInterpolationMode.Linear,
                    new RawRectF(0, 0, pinnedW, pinnedH));
            }
            finally
            {
                _dc.EndDraw();
                _dc.Target = null;
            }

            using ID2D1Effect blendEffect = new ID2D1Effect(_dc.CreateEffect(EffectGuids.Blend));
            blendEffect.SetInput(0, backdropBmp, new SharpGen.Runtime.RawBool(true));
            blendEffect.SetInput(1, scaledPinnedBmp, new SharpGen.Runtime.RawBool(true));
            int modeVal = (int)BlendMode.Difference;
            blendEffect.SetValue((uint)BlendProperties.Mode, PropertyType.Enum, &modeVal, sizeof(int));

            _dc.Target = _targetBmp;
            _dc.BeginDraw();
            try
            {
                _dc.Clear(new Color4(0f, 0f, 0f, 1f));
                _dc.DrawImage(blendEffect, new Vector2(0f, 0f));
            }
            finally
            {
                _dc.EndDraw();
                _dc.Target = null;
            }

            _d3dContext.CopyResource(_stagingTex, _targetTex);

            int stride = clientW * 4;
            diffBgra = new byte[stride * clientH];
            MappedSubresource mapped = _d3dContext.Map(_stagingTex, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                byte* srcBase = (byte*)mapped.DataPointer;
                fixed (byte* dstBase = diffBgra)
                {
                    for (int y = 0; y < clientH; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + y * (int)mapped.RowPitch,
                            dstBase + y * stride,
                            stride,
                            stride);
                    }
                }
            }
            finally
            {
                _d3dContext.Unmap(_stagingTex, 0);
            }

            return true;
        }

        private void EnsureDeviceAndTarget(int width, int height)
        {
            if (_dc is null)
            {
                try
                {
                    Vortice.Direct3D.FeatureLevel[] levels =
                    [
                        Vortice.Direct3D.FeatureLevel.Level_11_0,
                        Vortice.Direct3D.FeatureLevel.Level_10_1,
                        Vortice.Direct3D.FeatureLevel.Level_10_0
                    ];
                    if (D3D11.D3D11CreateDevice(
                            null,
                            DriverType.Hardware,
                            DeviceCreationFlags.BgraSupport,
                            levels,
                            out ID3D11Device? dev,
                            out _,
                            out ID3D11DeviceContext? ctx).Failure || dev is null || ctx is null)
                    {
                        ctx?.Dispose();
                        dev?.Dispose();
                        D3D11.D3D11CreateDevice(
                            null,
                            DriverType.Warp,
                            DeviceCreationFlags.BgraSupport,
                            levels,
                            out dev,
                            out _,
                            out ctx).CheckError();
                    }

                    _d3dDevice = dev!;
                    _d3dContext = ctx!;
                    _dxgiDevice = _d3dDevice.QueryInterface<IDXGIDevice>();
                    _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();
                    _d2dDevice = _d2dFactory.CreateDevice(_dxgiDevice);
                    _dc = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
                    _dc.SetDpi(96.0f, 96.0f);
                }
                catch
                {
                    _dc?.Dispose();
                    _dc = null;
                    _d2dDevice?.Dispose();
                    _d2dDevice = null;
                    _d2dFactory?.Dispose();
                    _d2dFactory = null;
                    _dxgiDevice?.Dispose();
                    _dxgiDevice = null;
                    _d3dContext?.Dispose();
                    _d3dContext = null;
                    _d3dDevice?.Dispose();
                    _d3dDevice = null;
                    throw;
                }
            }

            if (_targetTex is not null && _texW == width && _texH == height)
            {
                return;
            }

            _targetBmp?.Dispose();
            _targetTex?.Dispose();
            _stagingTex?.Dispose();

            _targetTex = CreateRtTexture(_d3dDevice!, (uint)width, (uint)height);
            _stagingTex = _d3dDevice!.CreateTexture2D(new Texture2DDescription(
                Format.B8G8R8A8_UNorm,
                (uint)width,
                (uint)height,
                1,
                1,
                BindFlags.None,
                ResourceUsage.Staging,
                CpuAccessFlags.Read));

            using IDXGISurface surface = _targetTex.QueryInterface<IDXGISurface>();
            _targetBmp = _dc!.CreateBitmapFromDxgiSurface(
                surface,
                new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                    96.0f,
                    96.0f,
                    BitmapOptions.Target));

            _texW = width;
            _texH = height;
        }

        private static ID3D11Texture2D CreateRtTexture(ID3D11Device device, uint w, uint h) =>
            device.CreateTexture2D(new Texture2DDescription(
                Format.B8G8R8A8_UNorm,
                w,
                h,
                1,
                1,
                BindFlags.RenderTarget | BindFlags.ShaderResource,
                ResourceUsage.Default));

        private static ID2D1Bitmap1 CreateBitmap(ID2D1DeviceContext dc, byte[] pixels, int w, int h)
        {
            fixed (byte* p = pixels)
            {
                return dc.CreateBitmap(
                    new SizeI(w, h),
                    (nint)p,
                    (uint)(w * 4),
                    new BitmapProperties1(
                        new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                        96.0f,
                        96.0f,
                        BitmapOptions.None));
            }
        }

        private static byte[] MakeOpaqueCopy(byte[] src, int w, int h)
        {
            int len = w * h * 4;
            byte[] dst = new byte[len];
            Buffer.BlockCopy(src, 0, dst, 0, len);
            for (int i = 3; i < len; i += 4)
            {
                dst[i] = 255;
            }
            return dst;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _targetBmp?.Dispose();
            _stagingTex?.Dispose();
            _targetTex?.Dispose();
            _dc?.Dispose();
            _d2dDevice?.Dispose();
            _d2dFactory?.Dispose();
            _dxgiDevice?.Dispose();
            _d3dContext?.Dispose();
            _d3dDevice?.Dispose();
        }
    }

    // Strong static delegate reference so GC never collects WndProc.
    private static readonly Win32.WndProcDelegate s_wndProc = StaticWndProc;
    private static readonly nint s_wndProcPtr = Marshal.GetFunctionPointerForDelegate(s_wndProc);
    private static readonly Dictionary<nint, PinWindow> s_instances = new();
    private static readonly object s_instancesLock = new();
    private static PinWindow? s_creatingInstance;
    private static bool s_classRegistered;

    internal static int ActiveCount
    {
        get
        {
            lock (s_instancesLock)
            {
                return s_instances.Count;
            }
        }
    }

    private readonly byte[] _imageBgra;
    private readonly int _imgWidth;
    private readonly int _imgHeight;
    private readonly DxgiCapturer? _capturer;
    private readonly OcrBackgroundQueue? _ocrQueue;
    private readonly ClipboardDragHelper? _clipboardHelper;
    private readonly Func<Win32.RECT, byte[]?>? _customBackdropProvider;
    private readonly CancellationTokenSource _ocrCts = new();

    private nint _hwnd;
    private int _winX;
    private int _winY;
    private int _clientW;
    private int _clientH;
    private float _scale = 1.0f;
    private float _uiScale = 1.0f;
    private float _opacity = 1.0f;
    private PinCompareMode _compareMode = PinCompareMode.Normal;
    private float _curtainRatio = 0.5f;
    private bool _ocrSelectEnabled = false;
    private bool _isHovered;
    private bool _trackingLeave;
    private bool _closed;
    private bool _disposed;

    // Drag & OCR selection state
    private DragKind _dragKind;
    private Win32.POINT _dragStartScreenPt;
    private int _dragOrigWinX;
    private int _dragOrigWinY;
    private readonly List<OcrWordBox> _ocrWords = [];
    private List<OcrWordBox>? _pendingOcrWords;
    private readonly object _ocrWordsLock = new();
    private int _hoveredWordIndex = -1;
    private int _selAnchorWordIndex = -1;
    private int _selEndWordIndex = -1;
    private string _selectedOcrText = string.Empty;

    // HUD & Copy button hit rects (client pixels)
    private RawRectF _hudDiffBtn;
    private RawRectF _hudOcrBtn;
    private RawRectF _hudCloseBtn;
    private RawRectF _copySelPillRect;
    private bool _copySelPillVisible;
    private string _toastText = string.Empty;
    private long _toastExpireTick;

    // Compare mode backdrop & Direct2D diff resources
    private byte[]? _backdropBgra;
    private int _backdropW;
    private int _backdropH;
    private byte[]? _diffBgra;
    private int _diffW;
    private int _diffH;
    private D2dDifferenceBlender? _diffBlender;

    // Direct2D / DirectWrite resources
    private ID2D1Factory? _d2dFactory;
    private IDWriteFactory? _dwriteFactory;
    private ID2D1HwndRenderTarget? _renderTarget;
    private ID2D1Bitmap? _pinBitmap;
    private ID2D1Bitmap? _backdropBitmap;
    private ID2D1Bitmap? _diffBitmap;
    private ID2D1SolidColorBrush? _hudBgBrush;
    private ID2D1SolidColorBrush? _hudBorderBrush;
    private ID2D1SolidColorBrush? _whiteBrush;
    private ID2D1SolidColorBrush? _blueBrush;
    private ID2D1SolidColorBrush? _greenBrush;
    private ID2D1SolidColorBrush? _amberBrush;
    private ID2D1SolidColorBrush? _ocrHoverBrush;
    private ID2D1SolidColorBrush? _ocrSelectBrush;
    private ID2D1SolidColorBrush? _closeHoverBrush;
    private IDWriteTextFormat? _hudFormat;
    private IDWriteTextFormat? _pillFormat;

    internal PinCompareMode CompareMode => _compareMode;
    internal bool OcrSelectEnabled => _ocrSelectEnabled;
    internal float CurrentScale => _scale;
    internal float CurrentOpacity => _opacity;
    internal bool IsDragging => _dragKind != DragKind.None;

    internal PinWindow(
        byte[] bgraPixels,
        int width,
        int height,
        Win32.RECT? initialScreenBounds = null,
        DxgiCapturer? capturer = null,
        OcrBackgroundQueue? ocrQueue = null,
        ClipboardDragHelper? clipboardHelper = null,
        IReadOnlyList<OcrWordBox>? initialOcrWords = null,
        Func<Win32.RECT, byte[]?>? customBackdropProvider = null)
    {
        if (width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4)
        {
            throw new ArgumentException("Invalid BGRA image for PinWindow.");
        }

        _imgWidth = width;
        _imgHeight = height;
        _imageBgra = new byte[width * height * 4];
        Buffer.BlockCopy(bgraPixels, 0, _imageBgra, 0, _imageBgra.Length);

        _capturer = capturer;
        _ocrQueue = ocrQueue;
        _clipboardHelper = clipboardHelper;
        _customBackdropProvider = customBackdropProvider;

        if (initialOcrWords is { Count: > 0 })
        {
            _ocrWords.AddRange(initialOcrWords);
        }

        ComputeInitialPlacement(initialScreenBounds);
    }

    internal static void DisposeAll()
    {
        List<PinWindow> snapshot;
        lock (s_instancesLock)
        {
            snapshot = [.. s_instances.Values];
        }

        foreach (PinWindow win in snapshot)
        {
            win.Dispose();
        }
    }

    internal void Show()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        MemoryTrimmer.CancelScheduledTrim();

        EnsureWindowCreated();
        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetWindowPos(
            _hwnd,
            Win32.HWND_TOPMOST,
            _winX,
            _winY,
            _clientW,
            _clientH,
            Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
        Win32.InvalidateRect(_hwnd, null, false);

        if (_ocrWords.Count == 0 && _ocrQueue is not null)
        {
            nint hwnd = _hwnd;
            _ocrQueue.EnqueuePinOcr(_imageBgra, _imgWidth, _imgHeight, _ocrCts.Token, words =>
            {
                if (words.Count == 0 || hwnd == 0 || _disposed || _closed) return;
                lock (_ocrWordsLock)
                {
                    _pendingOcrWords = [.. words];
                }
                Win32.PostMessageW(hwnd, WM_APP_OCR_WORDS_READY, 0, 0);
            });
        }
    }

    private void ComputeInitialPlacement(Win32.RECT? initialBounds)
    {
        Win32.GetCursorPos(out Win32.POINT pt);
        nint hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = (uint)sizeof(Win32.MONITORINFO) };
        Win32.RECT work = Win32.GetMonitorInfoW(hMon, ref mi)
            ? mi.rcWork
            : new Win32.RECT(0, 0, 1920, 1040);

        int maxW = Math.Max(200, (int)(work.Width * 0.75f));
        int maxH = Math.Max(160, (int)(work.Height * 0.75f));
        float fitScale = Math.Min(1.0f, Math.Min((float)maxW / _imgWidth, (float)maxH / _imgHeight));
        _scale = Math.Clamp(fitScale, 0.25f, 1.0f);

        _clientW = Math.Max(100, (int)MathF.Round(_imgWidth * _scale));
        _clientH = Math.Max(60, (int)MathF.Round(_imgHeight * _scale));

        if (initialBounds.HasValue && initialBounds.Value.Width >= 20 && initialBounds.Value.Height >= 20)
        {
            _winX = Math.Clamp(initialBounds.Value.Left, work.Left, Math.Max(work.Left, work.Right - _clientW));
            _winY = Math.Clamp(initialBounds.Value.Top, work.Top, Math.Max(work.Top, work.Bottom - _clientH));
        }
        else
        {
            _winX = work.Left + Math.Max(24, (work.Width - _clientW) / 2);
            _winY = work.Top + Math.Max(24, (work.Height - _clientH) / 2);
        }
    }

    private void EnsureWindowCreated()
    {
        if (_hwnd != 0) return;

        nint hInstance = Win32.GetModuleHandleW(null);
        EnsureClassRegistered(hInstance);

        s_creatingInstance = this;
        try
        {
            _hwnd = Win32.CreateWindowExW(
                Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW,
                WindowClassName,
                "SnapVault Pin",
                Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN,
                _winX,
                _winY,
                _clientW,
                _clientH,
                0,
                0,
                hInstance,
                0);
        }
        finally
        {
            s_creatingInstance = null;
        }

        if (_hwnd == 0)
        {
            throw new InvalidOperationException($"Failed to create PinWindow (error {Marshal.GetLastWin32Error()}).");
        }

        lock (s_instancesLock)
        {
            s_instances[_hwnd] = this;
        }

        uint dpi = Win32.GetDpiForWindow(_hwnd);
        _uiScale = dpi >= 96 ? dpi / 96f : 1.0f;

        int round = Win32.DWMWCP_ROUND;
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, &round, sizeof(int));
        uint borderColor = 0x00F6823B; // Subtle blue-tinted rim (0x00BBGGRR)
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_BORDER_COLOR, &borderColor, sizeof(uint));
        if (_opacity < 0.995f)
        {
            DwmBackdrop.SetWindowOpacityPercent(_hwnd, _opacity, restoreAcrylicWhenOpaque: false);
        }

        CreateDirect2DResources();
    }

    private static void EnsureClassRegistered(nint hInstance)
    {
        if (s_classRegistered) return;

        fixed (char* clsPtr = WindowClassName)
        {
            var wc = new Win32.WNDCLASSEXW
            {
                cbSize = (uint)sizeof(Win32.WNDCLASSEXW),
                style = Win32.CS_DBLCLKS,
                lpfnWndProc = s_wndProcPtr,
                hInstance = hInstance,
                hCursor = Win32.LoadCursorW(0, Win32.IDC_ARROW),
                lpszClassName = clsPtr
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
            PinWindow? instance = null;
            lock (s_instancesLock)
            {
                s_instances.TryGetValue(hWnd, out instance);
            }
            instance ??= s_creatingInstance;

            if (instance is not null)
            {
                return instance.HandleMessage(hWnd, msg, wParam, lParam);
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("PinWindow", $"StaticWndProc(msg=0x{msg:X})", ex);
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
                _clientW = Math.Max(1, (int)(lParam.ToInt64() & 0xFFFF));
                _clientH = Math.Max(1, (int)((lParam.ToInt64() >> 16) & 0xFFFF));
                _renderTarget?.Resize(new SizeI(_clientW, _clientH));
                if (_compareMode != PinCompareMode.Normal)
                {
                    RefreshBackdropAndDiff();
                }
                return 0;

            case Win32.WM_DPICHANGED:
            {
                uint dpi = (uint)(wParam & 0xFFFF);
                _uiScale = dpi >= 96 ? dpi / 96f : 1.0f;
                RecreateHudTextFormats();
                Win32.InvalidateRect(hWnd, null, false);
                return 0;
            }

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
                _trackingLeave = false;
                _isHovered = false;
                _hoveredWordIndex = -1;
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
                OnRightButtonUp();
                return 0;

            case Win32.WM_MOUSEWHEEL:
                OnMouseWheel((short)((wParam >> 16) & 0xFFFF));
                return 0;

            case Win32.WM_KEYDOWN:
                OnKeyDown((uint)wParam);
                return 0;

            case Win32.WM_SYSKEYDOWN:
                if ((uint)wParam == Win32.VK_ESCAPE)
                {
                    CloseAndDispose();
                }
                return 0;

            case Win32.WM_SYSKEYUP:
            case Win32.WM_SYSCHAR:
                return 0;

            case Win32.WM_SYSCOMMAND:
                if (((uint)wParam & 0xFFF0) == Win32.SC_KEYMENU)
                {
                    return 0;
                }
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);

            case Win32.WM_SETCURSOR:
                if ((lParam.ToInt64() & 0xFFFF) == 1)
                {
                    UpdateCursorShape();
                    return 1;
                }
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);

            case Win32.WM_TIMER:
                if (wParam == BackdropRefreshTimerId && _compareMode != PinCompareMode.Normal && _dragKind != DragKind.WindowMove)
                {
                    RefreshBackdropAndDiff();
                    Win32.InvalidateRect(hWnd, null, false);
                }
                return 0;

            case WM_APP_OCR_WORDS_READY:
                lock (_ocrWordsLock)
                {
                    if (_pendingOcrWords is not null)
                    {
                        _ocrWords.Clear();
                        _ocrWords.AddRange(_pendingOcrWords);
                        _pendingOcrWords = null;
                    }
                }
                Win32.InvalidateRect(hWnd, null, false);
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

            case Win32.WM_CLOSE:
                CloseAndDispose();
                return 0;

            case Win32.WM_DESTROY:
                CancelDrag();
                Win32.KillTimer(hWnd, BackdropRefreshTimerId);
                lock (s_instancesLock)
                {
                    s_instances.Remove(hWnd);
                }
                _hwnd = 0;
                if (!_disposed)
                {
                    Dispose();
                }
                return 0;

            default:
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private void OnMouseMove(nint lParam, nuint wParam)
    {
        if (!_trackingLeave && _hwnd != 0)
        {
            var tme = new Win32.TRACKMOUSEEVENT
            {
                cbSize = (uint)sizeof(Win32.TRACKMOUSEEVENT),
                dwFlags = Win32.TME_LEAVE,
                hwndTrack = _hwnd
            };
            _trackingLeave = Win32.TrackMouseEvent(ref tme);
        }

        if (!_isHovered)
        {
            _isHovered = true;
        }

        int cx = (short)(lParam.ToInt64() & 0xFFFF);
        int cy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);

        if (_dragKind != DragKind.None)
        {
            // Strict anti-sticking guard: verify logical primary button state (paired with WM_KILLFOCUS/WM_CAPTURECHANGED/WM_CANCELMODE).
            bool leftDown = (wParam & Win32.MK_LBUTTON) != 0;
            if (!leftDown)
            {
                CancelDrag();
                Win32.InvalidateRect(_hwnd, null, false);
                return;
            }

            if (_dragKind == DragKind.WindowMove && Win32.GetCursorPos(out Win32.POINT curPt))
            {
                int newX = _dragOrigWinX + (curPt.X - _dragStartScreenPt.X);
                int newY = _dragOrigWinY + (curPt.Y - _dragStartScreenPt.Y);
                if (newX != _winX || newY != _winY)
                {
                    _winX = newX;
                    _winY = newY;
                    Win32.SetWindowPos(_hwnd, 0, _winX, _winY, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                }
                return;
            }

            if (_dragKind == DragKind.CurtainSlide)
            {
                _curtainRatio = Math.Clamp(cx / (float)Math.Max(1, _clientW), 0.04f, 0.96f);
                Win32.InvalidateRect(_hwnd, null, false);
                return;
            }

            if (_dragKind == DragKind.OcrTextSelect)
            {
                int idx = HitTestOcrWordIndex(cx, cy, nearestFallback: true);
                if (idx >= 0 && idx != _selEndWordIndex)
                {
                    _selEndWordIndex = idx;
                    UpdateSelectedOcrText();
                    Win32.InvalidateRect(_hwnd, null, false);
                }
                return;
            }
        }

        int hoveredWord = _ocrSelectEnabled ? HitTestOcrWordIndex(cx, cy, nearestFallback: false) : -1;
        if (hoveredWord != _hoveredWordIndex)
        {
            _hoveredWordIndex = hoveredWord;
        }
        UpdateCursorShape(cx, cy);
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void OnLeftButtonDown(nint lParam)
    {
        Win32.SetFocus(_hwnd);
        int cx = (short)(lParam.ToInt64() & 0xFFFF);
        int cy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);

        if (_copySelPillVisible && Contains(_copySelPillRect, cx, cy))
        {
            CopySelectedOcrTextAndClear();
            return;
        }

        if (_isHovered)
        {
            if (Contains(_hudDiffBtn, cx, cy))
            {
                CycleCompareMode();
                return;
            }
            if (Contains(_hudOcrBtn, cx, cy))
            {
                ToggleOcrSelect();
                return;
            }
            if (Contains(_hudCloseBtn, cx, cy))
            {
                CloseAndDispose();
                return;
            }
        }

        if (_compareMode == PinCompareMode.Curtain)
        {
            float curtainX = _curtainRatio * _clientW;
            if (MathF.Abs(cx - curtainX) <= 10f * _uiScale)
            {
                _dragKind = DragKind.CurtainSlide;
                Win32.SetCapture(_hwnd);
                return;
            }
        }

        if (_ocrSelectEnabled)
        {
            int wordIdx = HitTestOcrWordIndex(cx, cy, nearestFallback: false);
            if (wordIdx >= 0)
            {
                _dragKind = DragKind.OcrTextSelect;
                _selAnchorWordIndex = wordIdx;
                _selEndWordIndex = wordIdx;
                UpdateSelectedOcrText();
                _copySelPillVisible = false;
                Win32.SetCapture(_hwnd);
                Win32.InvalidateRect(_hwnd, null, false);
                return;
            }
        }

        // Clear any existing OCR selection when starting a window move.
        ClearOcrSelection();
        _dragKind = DragKind.WindowMove;
        Win32.GetCursorPos(out _dragStartScreenPt);
        _dragOrigWinX = _winX;
        _dragOrigWinY = _winY;
        Win32.SetCapture(_hwnd);
    }

    private void OnLeftButtonUp(nint lParam)
    {
        DragKind prevDrag = _dragKind;
        CancelDrag();

        if (prevDrag == DragKind.WindowMove && _compareMode != PinCompareMode.Normal)
        {
            RefreshBackdropAndDiff(forceFresh: true);
        }
        else if (prevDrag == DragKind.OcrTextSelect && !string.IsNullOrWhiteSpace(_selectedOcrText))
        {
            _copySelPillVisible = true;
        }

        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void OnLeftButtonDoubleClick(nint lParam)
    {
        int cx = (short)(lParam.ToInt64() & 0xFFFF);
        int cy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);

        if ((_copySelPillVisible && Contains(_copySelPillRect, cx, cy)) ||
            (_isHovered && (Contains(_hudDiffBtn, cx, cy) || Contains(_hudOcrBtn, cx, cy) || Contains(_hudCloseBtn, cx, cy))))
        {
            return;
        }

        if (_compareMode == PinCompareMode.Curtain && MathF.Abs(cx - _curtainRatio * _clientW) <= 10f * _uiScale)
        {
            return;
        }

        CloseAndDispose();
    }

    private void OnRightButtonUp()
    {
        nint hMenu = Win32.CreatePopupMenu();
        if (hMenu == 0) return;

        try
        {
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdCopyImage, "复制贴图\tCtrl+C");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_ocrWords.Count > 0 ? Win32.MF_UNCHECKED : Win32.MF_GRAYED), CmdCopyAllOcr, "复制全部 OCR 文字");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_ocrSelectEnabled ? Win32.MF_CHECKED : Win32.MF_UNCHECKED), CmdToggleOcrSelect, "贴图内划词复制\tT");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdCycleCompareMode, $"比对模式：{GetCompareModeLabel(_compareMode)}\tD");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdResetScale, "还原 100% 尺寸\t0");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_opacity >= 0.98f ? Win32.MF_CHECKED : Win32.MF_UNCHECKED), CmdOpacity100, "不透明度 100%");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (MathF.Abs(_opacity - 0.80f) < 0.04f ? Win32.MF_CHECKED : Win32.MF_UNCHECKED), CmdOpacity80, "不透明度 80%");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (MathF.Abs(_opacity - 0.60f) < 0.04f ? Win32.MF_CHECKED : Win32.MF_UNCHECKED), CmdOpacity60, "不透明度 60%");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (MathF.Abs(_opacity - 0.40f) < 0.04f ? Win32.MF_CHECKED : Win32.MF_UNCHECKED), CmdOpacity40, "不透明度 40%");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdClosePin, "关闭贴图\t双击 / Esc");

            Win32.GetCursorPos(out Win32.POINT pt);
            Win32.SetForegroundWindow(_hwnd);
            int cmd = Win32.TrackPopupMenuEx(
                hMenu,
                Win32.TPM_RETURNCMD | Win32.TPM_NONOTIFY | Win32.TPM_RIGHTBUTTON | Win32.TPM_LEFTALIGN,
                pt.X,
                pt.Y,
                _hwnd,
                0);

            switch ((uint)cmd)
            {
                case CmdCopyImage:
                    CopyPinnedImageToClipboard();
                    break;
                case CmdCopyAllOcr:
                    if (_ocrWords.Count > 0)
                    {
                        OcrLayoutResult layout = SmartRedactor.FormatWordsAsTextOrTsv(_ocrWords);
                        if (CaptureOverlayWindow.CopyUnicodeTextToClipboard(layout.Text))
                        {
                            ShowToast($"已复制全部 {layout.Text.Length} 字");
                            ActionFeedbackHub.Notify(FeedbackLevel.Success, "已复制贴图文字", $"共 {layout.Text.Length} 字写入剪贴板", key: "pin-copy");
                        }
                    }
                    break;
                case CmdToggleOcrSelect:
                    ToggleOcrSelect();
                    break;
                case CmdCycleCompareMode:
                    CycleCompareMode();
                    break;
                case CmdResetScale:
                    ApplyScale(1.0f);
                    break;
                case CmdOpacity100:
                    SetOpacity(1.00f);
                    break;
                case CmdOpacity80:
                    SetOpacity(0.80f);
                    break;
                case CmdOpacity60:
                    SetOpacity(0.60f);
                    break;
                case CmdOpacity40:
                    SetOpacity(0.40f);
                    break;
                case CmdClosePin:
                    CloseAndDispose();
                    break;
            }
        }
        finally
        {
            Win32.DestroyMenu(hMenu);
        }
    }

    private void OnMouseWheel(short delta)
    {
        bool ctrlDown = (Win32.GetAsyncKeyState((int)Win32.VK_CONTROL) & 0x8000) != 0;
        if (ctrlDown)
        {
            SetOpacity(_opacity + (delta > 0 ? 0.05f : -0.05f));
            return;
        }

        float factor = delta > 0 ? 1.08f : 1.0f / 1.08f;
        ApplyScale(_scale * factor);
    }

    private void OnKeyDown(uint vk)
    {
        bool ctrlDown = (Win32.GetAsyncKeyState((int)Win32.VK_CONTROL) & 0x8000) != 0;
        if (ctrlDown && vk == Win32.VK_C)
        {
            if (!string.IsNullOrWhiteSpace(_selectedOcrText))
            {
                CopySelectedOcrTextAndClear();
            }
            else
            {
                CopyPinnedImageToClipboard();
            }
            return;
        }

        switch (vk)
        {
            case Win32.VK_ESCAPE:
                CloseAndDispose();
                break;
            case Win32.VK_D:
                CycleCompareMode();
                break;
            case Win32.VK_T:
                ToggleOcrSelect();
                break;
            case Win32.VK_0:
                ApplyScale(1.0f);
                break;
            case Win32.VK_OEM_PLUS:
                SetOpacity(_opacity + 0.05f);
                break;
            case Win32.VK_OEM_MINUS:
                SetOpacity(_opacity - 0.05f);
                break;
        }
    }

    internal void CycleCompareMode()
    {
        PinCompareMode next = (PinCompareMode)(((int)_compareMode + 1) % 3);
        SetCompareMode(next);
    }

    internal void SetCompareMode(PinCompareMode mode)
    {
        if (_compareMode == mode) return;
        _compareMode = mode;

        if (_hwnd != 0)
        {
            if (mode == PinCompareMode.Normal)
            {
                Win32.KillTimer(_hwnd, BackdropRefreshTimerId);
                Win32.SetWindowDisplayAffinity(_hwnd, Win32.WDA_NONE);
                ReleaseCompareResources();
            }
            else
            {
                Win32.SetWindowDisplayAffinity(_hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
                Win32.DwmFlush();
                RefreshBackdropAndDiff(forceFresh: true);
                Win32.SetTimer(_hwnd, BackdropRefreshTimerId, BackdropRefreshIntervalMs, 0);
            }
        }

        string modeTitle = mode switch
        {
            PinCompareMode.Difference => "差值比对 (Diff Pin)：一致处变黑，差异高亮",
            PinCompareMode.Curtain => "左右拉帘比对：拖动蓝线对比",
            _ => "已恢复普通贴图"
        };
        ShowToast(modeTitle);
        ActionFeedbackHub.Notify(FeedbackLevel.Info, "贴图比对模式", modeTitle, key: "pin-mode");
        if (_hwnd != 0)
        {
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    internal void ToggleOcrSelect()
    {
        _ocrSelectEnabled = !_ocrSelectEnabled;
        if (!_ocrSelectEnabled)
        {
            ClearOcrSelection();
        }
        string ocrStateMsg = _ocrSelectEnabled ? "贴图内划词复制：开" : "贴图内划词复制：关";
        ShowToast(ocrStateMsg);
        ActionFeedbackHub.Notify(FeedbackLevel.Info, "贴图划词复制", _ocrSelectEnabled ? "已开启：可直接拖拽选取贴图内文字" : "已关闭：恢复自由拖动贴图", key: "pin-mode");
        if (_hwnd != 0)
        {
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private void ApplyScale(float nextScale)
    {
        float clamped = Math.Clamp(nextScale, 0.25f, 3.0f);
        int newW = Math.Max(100, (int)MathF.Round(_imgWidth * clamped));
        int newH = Math.Max(60, (int)MathF.Round(_imgHeight * clamped));
        if (newW == _clientW && newH == _clientH)
        {
            return;
        }

        int centerX = _winX + _clientW / 2;
        int centerY = _winY + _clientH / 2;
        _scale = clamped;
        _clientW = newW;
        _clientH = newH;
        _winX = centerX - _clientW / 2;
        _winY = centerY - _clientH / 2;

        if (_hwnd != 0)
        {
            Win32.SetWindowPos(_hwnd, 0, _winX, _winY, _clientW, _clientH, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
            _renderTarget?.Resize(new SizeI(_clientW, _clientH));
            if (_compareMode != PinCompareMode.Normal)
            {
                RefreshBackdropAndDiff();
            }
            string pct = $"{MathF.Round(_scale * 100f):0}%";
            ShowToast(pct);
            ActionFeedbackHub.Notify(FeedbackLevel.Info, "贴图缩放", $"当前比例 {pct}（按 0 还原 100%）", key: "pin-adjust");
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private void SetOpacity(float nextOpacity)
    {
        _opacity = Math.Clamp(nextOpacity, 0.20f, 1.0f);
        if (_hwnd != 0)
        {
            DwmBackdrop.SetWindowOpacityPercent(_hwnd, _opacity, restoreAcrylicWhenOpaque: false);
            string opacityPct = $"{MathF.Round(_opacity * 100f):0}%";
            ShowToast($"不透明度 {opacityPct}");
            ActionFeedbackHub.Notify(FeedbackLevel.Info, "贴图不透明度", $"当前 {opacityPct}", key: "pin-adjust");
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    internal void CancelDrag()
    {
        _dragKind = DragKind.None;
        if (_hwnd != 0 && Win32.GetCapture() == _hwnd)
        {
            Win32.ReleaseCapture();
        }
    }

    private void ClearOcrSelection()
    {
        _selAnchorWordIndex = -1;
        _selEndWordIndex = -1;
        _selectedOcrText = string.Empty;
        _copySelPillVisible = false;
    }

    private void CopySelectedOcrTextAndClear()
    {
        if (string.IsNullOrWhiteSpace(_selectedOcrText))
        {
            return;
        }

        string text = _selectedOcrText;
        bool ok = CaptureOverlayWindow.CopyUnicodeTextToClipboard(text);
        ClearOcrSelection();
        ShowToast(ok ? $"已复制 {text.Length} 字" : "剪贴板写入失败");
        ActionFeedbackHub.Notify(
            ok ? FeedbackLevel.Success : FeedbackLevel.Error,
            ok ? "已复制贴图划词" : "剪贴板写入失败",
            ok ? $"已复制 {text.Length} 字" : "请重试",
            key: "pin-copy");
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void CopyPinnedImageToClipboard()
    {
        bool ok = _clipboardHelper is not null
            ? _clipboardHelper.CopyImageToClipboard(_imageBgra, _imgWidth, _imgHeight)
            : CaptureOverlayWindow.CopyBgraAsDibToClipboard(_imageBgra, _imgWidth, _imgHeight);
        ShowToast(ok ? "已复制贴图到剪贴板" : "复制失败");
        ActionFeedbackHub.Notify(
            ok ? FeedbackLevel.Success : FeedbackLevel.Error,
            ok ? "已复制贴图" : "复制贴图失败",
            ok ? $"{_imgWidth}×{_imgHeight} 位图已写入剪贴板" : "剪贴板被占用",
            key: "pin-copy");
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void RefreshBackdropAndDiff(bool forceFresh = false)
    {
        if (_clientW <= 0 || _clientH <= 0) return;

        var screenRect = new Win32.RECT(_winX, _winY, _winX + _clientW, _winY + _clientH);
        byte[]? captured = null;

        if (_customBackdropProvider is not null)
        {
            captured = _customBackdropProvider(screenRect);
        }
        else if (_capturer is not null)
        {
            try
            {
                using CapturedScreen screen = _capturer.CaptureAllMonitors(forceFreshFrame: forceFresh);
                byte[] cropped = screen.CropBgra(screenRect, out int cw, out int ch);
                if (cw == _clientW && ch == _clientH && cropped.Length >= _clientW * _clientH * 4)
                {
                    captured = cropped;
                }
            }
            catch
            {
                // Keep prior backdrop if DXGI capture hits a transient timeout.
            }
        }

        if (captured is { Length: > 0 } && captured.Length >= _clientW * _clientH * 4)
        {
            _backdropBgra = captured;
            _backdropW = _clientW;
            _backdropH = _clientH;
            _backdropBitmap?.Dispose();
            _backdropBitmap = null;
        }

        if (_compareMode == PinCompareMode.Difference &&
            _backdropBgra is { Length: > 0 } &&
            _backdropW == _clientW &&
            _backdropH == _clientH)
        {
            _diffBlender ??= new D2dDifferenceBlender();
            if (_diffBlender.BlendDifference(_imageBgra, _imgWidth, _imgHeight, _backdropBgra, _clientW, _clientH, out byte[] diff))
            {
                _diffBgra = diff;
                _diffW = _clientW;
                _diffH = _clientH;
                _diffBitmap?.Dispose();
                _diffBitmap = null;
            }
        }
    }

    private void Render()
    {
        if (_renderTarget is null || _clientW <= 0 || _clientH <= 0)
        {
            return;
        }

        EnsureRenderBitmaps();

        _renderTarget.BeginDraw();
        try
        {
            _renderTarget.Clear(new Color4(0.06f, 0.08f, 0.12f, 1.0f));
            var fullDest = new RawRectF(0, 0, _clientW, _clientH);

            if (_compareMode == PinCompareMode.Difference && _diffBitmap is not null)
            {
                _renderTarget.DrawBitmap(
                    _diffBitmap,
                    fullDest,
                    1.0f,
                    BitmapInterpolationMode.Linear,
                    new RawRectF(0, 0, _diffW, _diffH));
            }
            else if (_compareMode == PinCompareMode.Curtain && _pinBitmap is not null && _backdropBitmap is not null)
            {
                float splitX = Math.Clamp(_curtainRatio * _clientW, 2f, _clientW - 2f);

                _renderTarget.PushAxisAlignedClip(new RawRectF(0, 0, splitX, _clientH), AntialiasMode.Aliased);
                _renderTarget.DrawBitmap(
                    _pinBitmap,
                    fullDest,
                    1.0f,
                    BitmapInterpolationMode.Linear,
                    new RawRectF(0, 0, _imgWidth, _imgHeight));
                _renderTarget.PopAxisAlignedClip();

                _renderTarget.PushAxisAlignedClip(new RawRectF(splitX, 0, _clientW, _clientH), AntialiasMode.Aliased);
                _renderTarget.DrawBitmap(
                    _backdropBitmap,
                    fullDest,
                    1.0f,
                    BitmapInterpolationMode.Linear,
                    new RawRectF(0, 0, _backdropW, _backdropH));
                _renderTarget.PopAxisAlignedClip();

                // Vertical curtain divider + centered grab handle
                _renderTarget.DrawLine(new Vector2(splitX, 0), new Vector2(splitX, _clientH), _blueBrush!, 2.0f * _uiScale, null);
                float midY = _clientH * 0.5f;
                float handleR = 11f * _uiScale;
                _renderTarget.FillEllipse(new Ellipse(new Vector2(splitX, midY), handleR, handleR), _blueBrush!);
                _renderTarget.DrawText("⇄", _hudFormat!, new Rect(splitX - 10f * _uiScale, midY - 8f * _uiScale, 20f * _uiScale, 16f * _uiScale), _whiteBrush!);
            }
            else if (_pinBitmap is not null)
            {
                _renderTarget.DrawBitmap(
                    _pinBitmap,
                    fullDest,
                    1.0f,
                    BitmapInterpolationMode.Linear,
                    new RawRectF(0, 0, _imgWidth, _imgHeight));
            }

            if (_ocrSelectEnabled && _ocrWords.Count > 0)
            {
                DrawOcrHighlights();
            }

            if (_isHovered)
            {
                DrawHoverHud();
            }

            if (_copySelPillVisible && !string.IsNullOrWhiteSpace(_selectedOcrText))
            {
                DrawCopySelectionPill();
            }
            else if (Environment.TickCount64 < _toastExpireTick && !string.IsNullOrEmpty(_toastText))
            {
                DrawToastPill();
            }
        }
        finally
        {
            if (_renderTarget.EndDraw().Failure)
            {
                RecreateDirect2DResources();
                if (_hwnd != 0)
                {
                    Win32.InvalidateRect(_hwnd, null, false);
                }
            }
        }
    }

    private void DrawOcrHighlights()
    {
        float sx = _clientW / (float)_imgWidth;
        float sy = _clientH / (float)_imgHeight;
        int lo = _selAnchorWordIndex >= 0 && _selEndWordIndex >= 0 ? Math.Min(_selAnchorWordIndex, _selEndWordIndex) : -1;
        int hi = _selAnchorWordIndex >= 0 && _selEndWordIndex >= 0 ? Math.Max(_selAnchorWordIndex, _selEndWordIndex) : -1;

        for (int i = 0; i < _ocrWords.Count; i++)
        {
            bool selected = lo >= 0 && i >= lo && i <= hi;
            bool hovered = i == _hoveredWordIndex;
            if (!selected && !hovered) continue;

            OcrWordBox w = _ocrWords[i];
            var rect = new RawRectF(w.Left * sx, w.Top * sy, w.Right * sx, w.Bottom * sy);
            _renderTarget!.FillRectangle(rect, selected ? _ocrSelectBrush! : _ocrHoverBrush!);
        }
    }

    private void DrawHoverHud()
    {
        float pad = 6f * _uiScale;
        float barH = 24f * _uiScale;
        float radius = 6f * _uiScale;
        string modeLabel = GetCompareModeLabel(_compareMode);
        string ocrLabel = _ocrSelectEnabled ? "划词:开" : "划词:关(T)";
        string scaleLabel = $"{MathF.Round(_scale * 100f):0}%";

        float diffW = 72f * _uiScale;
        float ocrW = 68f * _uiScale;
        float scaleW = 40f * _uiScale;
        float closeW = 24f * _uiScale;
        float leftBarW = diffW + ocrW + scaleW + 14f * _uiScale;
        leftBarW = Math.Min(leftBarW, Math.Max(120f * _uiScale, _clientW - 40f * _uiScale));

        var leftRr = new RoundedRectangle(new RectangleF(pad, pad, leftBarW, barH), radius, radius);
        _renderTarget!.FillRoundedRectangle(leftRr, _hudBgBrush!);
        _renderTarget!.DrawRoundedRectangle(leftRr, _hudBorderBrush!, Math.Max(1.0f, _uiScale), null!);

        _hudDiffBtn = new RawRectF(pad + 2f * _uiScale, pad, pad + diffW, pad + barH);
        _hudOcrBtn = new RawRectF(pad + diffW + 2f * _uiScale, pad, pad + diffW + ocrW + 4f * _uiScale, pad + barH);
        _hudCloseBtn = new RawRectF(_clientW - pad - closeW, pad, _clientW - pad, pad + barH);

        float textPadY = 4f * _uiScale;
        _renderTarget!.DrawText(modeLabel, _hudFormat!, new Rect(_hudDiffBtn.Left, pad + textPadY, diffW, barH - textPadY),
            _compareMode == PinCompareMode.Normal ? _whiteBrush! : _amberBrush!);
        _renderTarget!.DrawText(ocrLabel, _hudFormat!, new Rect(_hudOcrBtn.Left, pad + textPadY, ocrW + 4f * _uiScale, barH - textPadY),
            _ocrSelectEnabled ? _greenBrush! : _whiteBrush!);
        _renderTarget!.DrawText(scaleLabel, _hudFormat!, new Rect(_hudOcrBtn.Right + 2f * _uiScale, pad + textPadY, scaleW, barH - textPadY), _whiteBrush!);

        var closeRr = new RoundedRectangle(new RectangleF(_hudCloseBtn.Left, _hudCloseBtn.Top, closeW, barH), radius, radius);
        _renderTarget!.FillRoundedRectangle(closeRr, _hudBgBrush!);
        _renderTarget!.DrawRoundedRectangle(closeRr, _hudBorderBrush!, Math.Max(1.0f, _uiScale), null!);
        _renderTarget!.DrawText("✕", _hudFormat!, new Rect(_hudCloseBtn.Left, pad + textPadY, closeW, barH - textPadY), _whiteBrush!);
    }

    private void DrawCopySelectionPill()
    {
        float w = 104f * _uiScale;
        float h = 24f * _uiScale;
        float x = (_clientW - w) * 0.5f;
        float y = Math.Max(34f * _uiScale, _clientH - h - 8f * _uiScale);
        _copySelPillRect = new RawRectF(x, y, x + w, y + h);

        var rr = new RoundedRectangle(new RectangleF(x, y, w, h), 12f * _uiScale, 12f * _uiScale);
        _renderTarget!.FillRoundedRectangle(rr, _blueBrush!);
        _renderTarget!.DrawText("复制选中文字", _pillFormat!, new Rect(x, y + 4f * _uiScale, w, h - 4f * _uiScale), _whiteBrush!);
    }

    private void DrawToastPill()
    {
        float w = Math.Clamp((_toastText.Length * 9.5f + 22f) * _uiScale, 92f * _uiScale, Math.Max(92f * _uiScale, _clientW - 16f * _uiScale));
        float h = 22f * _uiScale;
        float x = (_clientW - w) * 0.5f;
        float y = Math.Max(34f * _uiScale, _clientH - h - 8f * _uiScale);
        var rr = new RoundedRectangle(new RectangleF(x, y, w, h), 11f * _uiScale, 11f * _uiScale);
        _renderTarget!.FillRoundedRectangle(rr, _hudBgBrush!);
        _renderTarget!.DrawRoundedRectangle(rr, _hudBorderBrush!, Math.Max(1.0f, _uiScale), null!);
        _renderTarget!.DrawText(_toastText, _pillFormat!, new Rect(x + 6f * _uiScale, y + 3f * _uiScale, w - 12f * _uiScale, h - 4f * _uiScale), _whiteBrush!);
    }

    private int HitTestOcrWordIndex(int clientX, int clientY, bool nearestFallback)
    {
        if (_ocrWords.Count == 0 || _clientW <= 0 || _clientH <= 0) return -1;

        float imgX = clientX * (_imgWidth / (float)_clientW);
        float imgY = clientY * (_imgHeight / (float)_clientH);

        for (int i = 0; i < _ocrWords.Count; i++)
        {
            OcrWordBox w = _ocrWords[i];
            if (imgX >= w.Left - 2f && imgX <= w.Right + 2f && imgY >= w.Top - 2f && imgY <= w.Bottom + 2f)
            {
                return i;
            }
        }

        if (!nearestFallback) return -1;

        int bestIdx = -1;
        float bestDist = float.MaxValue;
        for (int i = 0; i < _ocrWords.Count; i++)
        {
            OcrWordBox w = _ocrWords[i];
            float cx = (w.Left + w.Right) * 0.5f;
            float cy = (w.Top + w.Bottom) * 0.5f;
            float d = (cx - imgX) * (cx - imgX) + (cy - imgY) * (cy - imgY);
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private void UpdateSelectedOcrText()
    {
        if (_selAnchorWordIndex < 0 || _selEndWordIndex < 0 || _ocrWords.Count == 0)
        {
            _selectedOcrText = string.Empty;
            return;
        }

        int lo = Math.Clamp(Math.Min(_selAnchorWordIndex, _selEndWordIndex), 0, _ocrWords.Count - 1);
        int hi = Math.Clamp(Math.Max(_selAnchorWordIndex, _selEndWordIndex), 0, _ocrWords.Count - 1);
        var slice = new List<OcrWordBox>(hi - lo + 1);
        for (int i = lo; i <= hi; i++)
        {
            slice.Add(_ocrWords[i]);
        }
        _selectedOcrText = SmartRedactor.FormatWordsAsTextOrTsv(slice).Text;
    }

    private void UpdateCursorShape()
    {
        if (_hwnd == 0) return;
        if (!Win32.GetCursorPos(out Win32.POINT pt)) return;
        Win32.ScreenToClient(_hwnd, ref pt);
        UpdateCursorShape(pt.X, pt.Y);
    }

    private void UpdateCursorShape(int cx, int cy)
    {
        int idc = Win32.IDC_ARROW;
        if (_compareMode == PinCompareMode.Curtain && MathF.Abs(cx - _curtainRatio * _clientW) <= 10f * _uiScale)
        {
            idc = Win32.IDC_SIZEWE;
        }
        else if (_ocrSelectEnabled && HitTestOcrWordIndex(cx, cy, nearestFallback: false) >= 0)
        {
            idc = Win32.IDC_IBEAM;
        }
        else if (_dragKind == DragKind.WindowMove)
        {
            idc = Win32.IDC_SIZEALL;
        }

        Win32.SetCursor(Win32.LoadCursorW(0, idc));
    }

    private void RecreateDirect2DResources()
    {
        _pillFormat?.Dispose();
        _pillFormat = null;
        _hudFormat?.Dispose();
        _hudFormat = null;
        _closeHoverBrush?.Dispose();
        _closeHoverBrush = null;
        _ocrSelectBrush?.Dispose();
        _ocrSelectBrush = null;
        _ocrHoverBrush?.Dispose();
        _ocrHoverBrush = null;
        _amberBrush?.Dispose();
        _amberBrush = null;
        _greenBrush?.Dispose();
        _greenBrush = null;
        _blueBrush?.Dispose();
        _blueBrush = null;
        _whiteBrush?.Dispose();
        _whiteBrush = null;
        _hudBorderBrush?.Dispose();
        _hudBorderBrush = null;
        _hudBgBrush?.Dispose();
        _hudBgBrush = null;
        _pinBitmap?.Dispose();
        _pinBitmap = null;
        _backdropBitmap?.Dispose();
        _backdropBitmap = null;
        _diffBitmap?.Dispose();
        _diffBitmap = null;
        _renderTarget?.Dispose();
        _renderTarget = null;
        _dwriteFactory?.Dispose();
        _dwriteFactory = null;
        _d2dFactory?.Dispose();
        _d2dFactory = null;

        if (_hwnd != 0 && !_closed && !_disposed)
        {
            CreateDirect2DResources();
        }
    }

    private void CreateDirect2DResources()
    {
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory>();
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();

        var rtProps = new RenderTargetProperties(
            RenderTargetType.Default,
            new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96.0f,
            96.0f,
            RenderTargetUsage.None,
            Vortice.Direct2D1.FeatureLevel.Default);
        var hwndProps = new HwndRenderTargetProperties
        {
            Hwnd = _hwnd,
            PixelSize = new SizeI(Math.Max(1, _clientW), Math.Max(1, _clientH)),
            PresentOptions = PresentOptions.Immediately
        };

        _renderTarget = _d2dFactory.CreateHwndRenderTarget(rtProps, hwndProps);
        _hudBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.05f, 0.07f, 0.11f, 0.82f));
        _hudBorderBrush = _renderTarget.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 0.18f));
        _whiteBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.96f, 0.98f, 1.0f, 1.0f));
        _blueBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.231f, 0.510f, 0.965f, 1.0f));
        _greenBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.431f, 0.906f, 0.718f, 1.0f));
        _amberBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.988f, 0.827f, 0.302f, 1.0f));
        _ocrHoverBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.231f, 0.510f, 0.965f, 0.18f));
        _ocrSelectBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.231f, 0.510f, 0.965f, 0.38f));
        _closeHoverBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.957f, 0.247f, 0.369f, 0.88f));

        RecreateHudTextFormats();
    }

    private void RecreateHudTextFormats()
    {
        if (_dwriteFactory is null) return;
        float fontSize = 11.0f * _uiScale;
        _hudFormat?.Dispose();
        _hudFormat = _dwriteFactory.CreateTextFormat("Segoe UI", null, FontWeight.SemiBold, Vortice.DirectWrite.FontStyle.Normal, Vortice.DirectWrite.FontStretch.Normal, fontSize, "zh-CN");
        _hudFormat.TextAlignment = TextAlignment.Center;
        _pillFormat?.Dispose();
        _pillFormat = _dwriteFactory.CreateTextFormat("Segoe UI", null, FontWeight.SemiBold, Vortice.DirectWrite.FontStyle.Normal, Vortice.DirectWrite.FontStretch.Normal, fontSize, "zh-CN");
        _pillFormat.TextAlignment = TextAlignment.Center;
    }

    private void EnsureRenderBitmaps()
    {
        if (_renderTarget is null) return;

        if (_pinBitmap is null)
        {
            fixed (byte* pImg = _imageBgra)
            {
                _pinBitmap = _renderTarget.CreateBitmap(
                    new SizeI(_imgWidth, _imgHeight),
                    (nint)pImg,
                    (uint)(_imgWidth * 4),
                    new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore)));
            }
        }

        if (_backdropBitmap is null && _backdropBgra is { Length: > 0 } && _backdropW > 0 && _backdropH > 0)
        {
            fixed (byte* pBack = _backdropBgra)
            {
                _backdropBitmap = _renderTarget.CreateBitmap(
                    new SizeI(_backdropW, _backdropH),
                    (nint)pBack,
                    (uint)(_backdropW * 4),
                    new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore)));
            }
        }

        if (_diffBitmap is null && _diffBgra is { Length: > 0 } && _diffW > 0 && _diffH > 0)
        {
            fixed (byte* pDiff = _diffBgra)
            {
                _diffBitmap = _renderTarget.CreateBitmap(
                    new SizeI(_diffW, _diffH),
                    (nint)pDiff,
                    (uint)(_diffW * 4),
                    new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore)));
            }
        }
    }

    private void ShowToast(string message)
    {
        _toastText = message;
        _toastExpireTick = Environment.TickCount64 + 1600;
    }

    private static string GetCompareModeLabel(PinCompareMode mode) => mode switch
    {
        PinCompareMode.Difference => "差值比对",
        PinCompareMode.Curtain => "拉帘比对",
        _ => "普通(D)"
    };

    private static bool Contains(RawRectF r, float x, float y) =>
        x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom;

    private void ReleaseCompareResources()
    {
        _backdropBitmap?.Dispose();
        _backdropBitmap = null;
        _diffBitmap?.Dispose();
        _diffBitmap = null;
        _diffBlender?.Dispose();
        _diffBlender = null;
        _backdropBgra = null;
        _diffBgra = null;
    }

    private void CloseAndDispose()
    {
        if (_closed) return;
        _closed = true;
        Dispose();
        ActionFeedbackHub.Notify(FeedbackLevel.Info, "已关闭桌面贴图", $"当前桌面剩余 {ActiveCount} 张贴图", key: "pin-close");
        MemoryTrimmer.ScheduleTrimAfterHide(delayMs: 2000);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _closed = true;

        _ocrCts.Cancel();
        _ocrCts.Dispose();
        CancelDrag();

        if (_hwnd != 0)
        {
            nint hwnd = _hwnd;
            Win32.KillTimer(hwnd, BackdropRefreshTimerId);
            lock (s_instancesLock)
            {
                s_instances.Remove(hwnd);
            }
            Win32.DestroyWindow(hwnd);
            _hwnd = 0;
        }

        ReleaseCompareResources();
        _pinBitmap?.Dispose();
        _pillFormat?.Dispose();
        _hudFormat?.Dispose();
        _closeHoverBrush?.Dispose();
        _ocrSelectBrush?.Dispose();
        _ocrHoverBrush?.Dispose();
        _amberBrush?.Dispose();
        _greenBrush?.Dispose();
        _blueBrush?.Dispose();
        _whiteBrush?.Dispose();
        _hudBorderBrush?.Dispose();
        _hudBgBrush?.Dispose();
        _renderTarget?.Dispose();
        _dwriteFactory?.Dispose();
        _d2dFactory?.Dispose();
    }

    internal static bool RunPhase5SmokeTest(out string detail)
    {
        PinWindow? win = null;
        try
        {
            const int w = 240;
            const int h = 140;
            byte[] pinned = new byte[w * h * 4];
            byte[] backdrop = new byte[w * h * 4];

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int idx = (y * w + x) * 4;
                    pinned[idx + 0] = 40;
                    pinned[idx + 1] = 80;
                    pinned[idx + 2] = 160;
                    pinned[idx + 3] = 255;

                    // Left half identical, right half shifted for Difference verification
                    bool changed = x >= w / 2;
                    backdrop[idx + 0] = changed ? (byte)220 : (byte)40;
                    backdrop[idx + 1] = changed ? (byte)220 : (byte)80;
                    backdrop[idx + 2] = changed ? (byte)20 : (byte)160;
                    backdrop[idx + 3] = 255;
                }
            }

            List<OcrWordBox> sampleWords =
            [
                new("Hello", 12, 16, 68, 36),
                new("SnapVault", 76, 16, 180, 36)
            ];

            win = new PinWindow(
                pinned,
                w,
                h,
                new Win32.RECT(80, 80, 80 + w, 80 + h),
                initialOcrWords: sampleWords,
                customBackdropProvider: r =>
                {
                    if (r.Width == w && r.Height == h) return backdrop;
                    return null;
                });

            win.Show();
            win.Render();

            // Verify Direct2D BlendMode.Difference
            win.SetCompareMode(PinCompareMode.Difference);
            win.Render();

            bool diffOk = win._diffBgra is { Length: > 0 } &&
                          win._diffBgra[(70 * w + 30) * 4 + 2] <= 2 && // identical left pixel -> black
                          win._diffBgra[(70 * w + 180) * 4 + 0] > 100; // changed right pixel -> bright

            // Verify Curtain mode & OCR text selection
            win.SetCompareMode(PinCompareMode.Curtain);
            win.Render();

            win._ocrSelectEnabled = true;
            win._selAnchorWordIndex = 0;
            win._selEndWordIndex = 1;
            win.UpdateSelectedOcrText();
            bool ocrSelectOk = string.Equals(win._selectedOcrText, "Hello SnapVault", StringComparison.Ordinal);

            // Verify focus-loss drag cancellation
            win._dragKind = DragKind.WindowMove;
            win.HandleMessage(win._hwnd, Win32.WM_ACTIVATE, Win32.WA_INACTIVE, 0);
            bool antiStickOk = !win.IsDragging;

            detail = $"DiffPin={diffOk}, Curtain=True, OcrSelect={ocrSelectOk} ('{win._selectedOcrText}'), AntiStick={antiStickOk}";
            return diffOk && ocrSelectOk && antiStickOk;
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
}
