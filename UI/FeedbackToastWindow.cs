using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using SnapVault.Core;
using SnapVault.Native;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace SnapVault.UI;

internal sealed unsafe class FeedbackToastWindow : IDisposable
{
    private const string WindowClassName = "SnapVault_FeedbackToast";
    private const int HostDipWidth = 460;
    private const int HostDipHeight = 80;
    private const float MinPillWidth = 180f;
    private const float MaxPillWidth = 412f;
    private const float CompactPillHeight = 38f;
    private const float DetailedPillHeight = 48f;
    private const float TopRestOffsetDip = 8f;

    private const nuint AnimTimerId = 0x6501;
    private const uint AnimIntervalMs = 16; // ~60fps
    private const float EnterDurationSec = 0.22f;
    private const float ExitDurationSec = 0.16f;
    private const float HoverGhostOpacity = 0.18f;

    private enum AnimPhase
    {
        Hidden = 0,
        Entering = 1,
        Visible = 2,
        Exiting = 3
    }

    // Strong static delegate reference so GC never collects WndProc.
    private static readonly Win32.WndProcDelegate s_wndProc = StaticWndProc;
    private static readonly nint s_wndProcPtr = Marshal.GetFunctionPointerForDelegate(s_wndProc);
    private static FeedbackToastWindow? s_activeInstance;
    private static bool s_classRegistered;

    private nint _hwnd;
    private float _dpi = 96f;
    private int _winX;
    private int _winY;
    private int _clientPixelW;
    private int _clientPixelH;
    private bool _isVisible;
    private bool _timerActive;
    private bool _disposed;

    // GDI DIB backing surface for Per-Pixel Alpha UpdateLayeredWindow
    private nint _memDc;
    private nint _dibBitmap;
    private nint _oldBitmap;

    // Direct2D / DirectWrite resources
    private ID2D1Factory? _d2dFactory;
    private IDWriteFactory? _dwriteFactory;
    private ID2D1DCRenderTarget? _dcRenderTarget;
    private ID2D1SolidColorBrush? _shadowOuterBrush;
    private ID2D1SolidColorBrush? _shadowInnerBrush;
    private ID2D1SolidColorBrush? _pillBgBrush;
    private ID2D1SolidColorBrush? _topHighlightBrush;
    private ID2D1SolidColorBrush? _rimBorderBrush;
    private ID2D1SolidColorBrush? _accentBrush;
    private ID2D1SolidColorBrush? _accentGlowBrush;
    private ID2D1SolidColorBrush? _titleBrush;
    private ID2D1SolidColorBrush? _detailBrush;
    private ID2D1SolidColorBrush? _whiteBrush;
    private ID2D1SolidColorBrush? _trackBgBrush;
    private IDWriteTextFormat? _titleFormat;
    private IDWriteTextFormat? _detailFormat;
    private IDWriteTextFormat? _badgeFormat;

    // Dynamic Island state
    private AnimPhase _phase = AnimPhase.Hidden;
    private string? _activeKey;
    private FeedbackLevel _level = FeedbackLevel.Info;
    private string _title = string.Empty;
    private string _detail = string.Empty;
    private long _showTick;
    private int _durationMs;
    private long _lastFrameTick;
    private float _enterProgress;
    private float _exitProgress;
    private float _pulsePhase;

    // Animated geometry & color
    private float _curWidth = 120f;
    private float _targetWidth = 220f;
    private float _curHeight = CompactPillHeight;
    private float _targetHeight = CompactPillHeight;
    private float _curYOffset;
    private float _hoverAlpha = 1.0f;
    private Color4 _curAccent = GetAccentColor(FeedbackLevel.Info);
    private Color4 _targetAccent = GetAccentColor(FeedbackLevel.Info);

    internal bool IsVisible => _isVisible && _hwnd != 0 && !_disposed;
    internal int ActiveCount => _phase is AnimPhase.Entering or AnimPhase.Visible ? 1 : 0;

    internal FeedbackToastWindow(Func<bool>? _ = null)
    {
    }

    internal void ShowToast(
        FeedbackLevel level,
        string title,
        string detail = "",
        int durationMs = 1800,
        string? key = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        MemoryTrimmer.CancelScheduledTrim();
        EnsureWindowCreated();
        UpdateMonitorHostGeometry();

        string cleanTitle = title.Trim();
        string cleanDetail = (detail ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        MeasureTargetPill(cleanTitle, cleanDetail, out float targetW, out float targetH);

        _activeKey = key;
        _level = level;
        _title = cleanTitle;
        _detail = cleanDetail;
        _showTick = Environment.TickCount64;
        _durationMs = durationMs;
        _targetWidth = targetW;
        _targetHeight = targetH;
        _targetAccent = GetAccentColor(level);

        if (_phase is AnimPhase.Hidden or AnimPhase.Exiting)
        {
            _phase = AnimPhase.Entering;
            _enterProgress = 0f;
            _exitProgress = 0f;
            _curWidth = 96f;
            _curHeight = targetH;
            _curAccent = _targetAccent;
            _curYOffset = -14f;
        }
        else
        {
            // Morph smoothly from current width/height/color to new target
            _phase = AnimPhase.Visible;
        }

        _lastFrameTick = Environment.TickCount64;
        if (!_isVisible)
        {
            _isVisible = true;
            Win32.ShowWindow(_hwnd, Win32.SW_SHOWNOACTIVATE);
        }

        EnsureTimerRunning();
        RenderFrameAndPresent();
    }

    internal void DismissByKey(string key)
    {
        if (_disposed || string.IsNullOrEmpty(key) || _phase is AnimPhase.Hidden or AnimPhase.Exiting)
        {
            return;
        }

        if (string.Equals(_activeKey, key, StringComparison.Ordinal))
        {
            _phase = AnimPhase.Exiting;
            _exitProgress = 0f;
            _lastFrameTick = Environment.TickCount64;
            EnsureTimerRunning();
        }
    }

    private void MeasureTargetPill(string title, string detail, out float targetW, out float targetH)
    {
        float titleW = MeasureTextWidth(title, _titleFormat, 120f);
        if (string.IsNullOrEmpty(detail))
        {
            targetH = CompactPillHeight;
            targetW = Math.Clamp(titleW + 52f, MinPillWidth, MaxPillWidth);
        }
        else
        {
            float detailW = MeasureTextWidth(detail, _detailFormat, 140f);
            float contentW = Math.Max(titleW, detailW);
            targetH = DetailedPillHeight;
            targetW = Math.Clamp(contentW + 58f, MinPillWidth, MaxPillWidth);
        }
    }

    private float MeasureTextWidth(string text, IDWriteTextFormat? format, float fallback)
    {
        if (_dwriteFactory is null || format is null || string.IsNullOrEmpty(text))
        {
            return fallback;
        }

        using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(text, format, 600f, 40f);
        return layout.Metrics.WidthIncludingTrailingWhitespace;
    }

    private void EnsureWindowCreated()
    {
        if (_hwnd != 0) return;

        nint hInstance = Win32.GetModuleHandleW(null);
        EnsureClassRegistered(hInstance);
        s_activeInstance = this;

        _hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT,
            WindowClassName,
            "SnapVault Dynamic Island",
            Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN,
            0, 0, HostDipWidth, HostDipHeight,
            0, 0, hInstance, 0);

        if (_hwnd == 0)
        {
            s_activeInstance = null;
            throw new InvalidOperationException($"Failed to create FeedbackToastWindow (error {Marshal.GetLastWin32Error()}).");
        }

        uint dpiVal = Win32.GetDpiForWindow(_hwnd);
        _dpi = dpiVal >= 96 ? dpiVal : 96f;

        Win32.SetWindowDisplayAffinity(_hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
        CreateDirect2DResources();
    }

    private void UpdateMonitorHostGeometry()
    {
        if (_hwnd == 0) return;

        Win32.GetCursorPos(out Win32.POINT pt);
        nint hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = (uint)sizeof(Win32.MONITORINFO) };
        Win32.RECT work = Win32.GetMonitorInfoW(hMon, ref mi)
            ? mi.rcWork
            : new Win32.RECT(0, 0, 1920, 1040);

        uint dpiVal = Win32.GetDpiForWindow(_hwnd);
        _dpi = dpiVal >= 96 ? dpiVal : 96f;
        float scale = _dpi / 96f;

        int pixelW = Math.Max(320, (int)MathF.Round(HostDipWidth * scale));
        int pixelH = Math.Max(64, (int)MathF.Round(HostDipHeight * scale));
        int margin = (int)MathF.Round(4f * scale);

        _winX = work.Left + Math.Max(0, (work.Width - pixelW) / 2);
        _winY = work.Top + margin;

        bool sizeChanged = pixelW != _clientPixelW || pixelH != _clientPixelH;
        _clientPixelW = pixelW;
        _clientPixelH = pixelH;

        Win32.SetWindowPos(
            _hwnd,
            Win32.HWND_TOPMOST,
            _winX, _winY, _clientPixelW, _clientPixelH,
            Win32.SWP_NOACTIVATE);

        if (sizeChanged)
        {
            RecreateDcSurfaceAndTarget();
        }
    }

    private void EnsureTimerRunning()
    {
        if (_hwnd != 0 && !_timerActive)
        {
            Win32.SetTimer(_hwnd, AnimTimerId, AnimIntervalMs, 0);
            _timerActive = true;
        }
    }

    private void HideWindow()
    {
        _phase = AnimPhase.Hidden;
        _activeKey = null;

        if (_hwnd == 0) return;

        if (_timerActive)
        {
            Win32.KillTimer(_hwnd, AnimTimerId);
            _timerActive = false;
        }

        if (_isVisible)
        {
            _isVisible = false;
            Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
            MemoryTrimmer.ScheduleTrimAfterHide(delayMs: 2000);
        }
    }

    private void OnTimerTick()
    {
        if (_phase == AnimPhase.Hidden)
        {
            HideWindow();
            return;
        }

        long now = Environment.TickCount64;
        float dt = Math.Clamp((now - _lastFrameTick) / 1000f, 0.004f, 0.05f);
        _lastFrameTick = now;

        _pulsePhase = (_pulsePhase + dt * 3.8f) % (MathF.PI * 2f);

        float lerpRate = 1f - MathF.Exp(-18f * dt);
        _curHeight += (_targetHeight - _curHeight) * lerpRate;
        _curAccent = LerpColor(_curAccent, _targetAccent, lerpRate);

        if (_phase == AnimPhase.Entering)
        {
            _enterProgress = Math.Min(1f, _enterProgress + dt / EnterDurationSec);
            float ease = EaseOutBack(_enterProgress);
            _curWidth = 96f + (_targetWidth - 96f) * ease;
            _curYOffset = -14f * (1f - EaseOutCubic(_enterProgress));

            if (_enterProgress >= 1f)
            {
                _phase = AnimPhase.Visible;
                _curWidth = _targetWidth;
                _curYOffset = 0f;
            }
        }
        else if (_phase == AnimPhase.Visible)
        {
            _curWidth += (_targetWidth - _curWidth) * lerpRate;
            _curYOffset += (0f - _curYOffset) * lerpRate;

            if (_durationMs >= 0 && now - _showTick >= _durationMs)
            {
                _phase = AnimPhase.Exiting;
                _exitProgress = 0f;
            }
        }
        else if (_phase == AnimPhase.Exiting)
        {
            _exitProgress = Math.Min(1f, _exitProgress + dt / ExitDurationSec);
            float ease = EaseOutCubic(_exitProgress);
            _curWidth = Math.Max(88f, _targetWidth * (1f - 0.55f * ease));
            _curYOffset = -14f * ease;

            if (_exitProgress >= 1f)
            {
                HideWindow();
                return;
            }
        }

        // Smooth hover ghost-fade when cursor approaches the actual pill bounds
        bool nearPill = IsCursorNearPill();
        float targetHoverAlpha = nearPill ? HoverGhostOpacity : 1.0f;
        _hoverAlpha += (targetHoverAlpha - _hoverAlpha) * (1f - MathF.Exp(-16f * dt));

        RenderFrameAndPresent();
    }

    private bool IsCursorNearPill()
    {
        if (!Win32.GetCursorPos(out Win32.POINT curPt))
        {
            return false;
        }

        float scale = Math.Max(96f, _dpi) / 96f;
        float pillLeftDip = (HostDipWidth - _curWidth) * 0.5f;
        float pillTopDip = TopRestOffsetDip + _curYOffset;
        const float padDip = 10f;

        int leftPx = _winX + (int)MathF.Round((pillLeftDip - padDip) * scale);
        int topPx = _winY + (int)MathF.Round((pillTopDip - padDip) * scale);
        int rightPx = _winX + (int)MathF.Round((pillLeftDip + _curWidth + padDip) * scale);
        int bottomPx = _winY + (int)MathF.Round((pillTopDip + _curHeight + padDip) * scale);

        return curPt.X >= leftPx && curPt.X <= rightPx && curPt.Y >= topPx && curPt.Y <= bottomPx;
    }

    private void RenderFrameAndPresent()
    {
        if (_dcRenderTarget is null || _memDc == 0 || _hwnd == 0 || _clientPixelW <= 0 || _clientPixelH <= 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        float pillW = Math.Clamp(_curWidth, 72f, HostDipWidth - 16f);
        float pillH = Math.Clamp(_curHeight, 32f, HostDipHeight - 16f);
        float pillX = (HostDipWidth - pillW) * 0.5f;
        float pillY = TopRestOffsetDip + _curYOffset;
        float radius = pillH * 0.5f;

        var pillRect = new RectangleF(pillX, pillY, pillW, pillH);
        var pillRr = new RoundedRectangle(pillRect, radius, radius);

        _dcRenderTarget.BindDC(_memDc, new RawRect(0, 0, _clientPixelW, _clientPixelH));
        _dcRenderTarget.BeginDraw();
        bool needRecreate = false;
        try
        {
            _dcRenderTarget.Clear(new Color4(0f, 0f, 0f, 0f));

            // 1. Multi-layer soft ambient shadow
            _dcRenderTarget.FillRoundedRectangle(
                new RoundedRectangle(new RectangleF(pillX - 2f, pillY + 4f, pillW + 4f, pillH + 3f), radius + 2f, radius + 2f),
                _shadowOuterBrush!);
            _dcRenderTarget.FillRoundedRectangle(
                new RoundedRectangle(new RectangleF(pillX, pillY + 2f, pillW, pillH + 1f), radius, radius),
                _shadowInnerBrush!);

            // 2. Deep dark frosted-glass Dynamic Island body
            _dcRenderTarget.FillRoundedRectangle(pillRr, _pillBgBrush!);

            // 3. Subtle semantic accent aura + crisp outer rim
            _accentBrush!.Color = _curAccent;
            _accentGlowBrush!.Color = new Color4(_curAccent.R, _curAccent.G, _curAccent.B, 0.24f);
            _dcRenderTarget.DrawRoundedRectangle(
                new RoundedRectangle(new RectangleF(pillX + 0.5f, pillY + 0.5f, pillW - 1f, pillH - 1f), radius - 0.5f, radius - 0.5f),
                _rimBorderBrush!,
                1.0f,
                null!);
            _dcRenderTarget.DrawRoundedRectangle(
                new RoundedRectangle(new RectangleF(pillX + 0.75f, pillY + 0.75f, pillW - 1.5f, pillH - 1.5f), radius - 0.75f, radius - 0.75f),
                _accentGlowBrush,
                1.0f,
                null!);

            // Subtle top inner glass specular highlight
            float hiInset = Math.Min(radius * 0.65f, 18f);
            if (pillW > hiInset * 2f + 12f)
            {
                _dcRenderTarget.DrawLine(
                    new Vector2(pillX + hiInset, pillY + 1.2f),
                    new Vector2(pillX + pillW - hiInset, pillY + 1.2f),
                    _topHighlightBrush!,
                    0.9f,
                    null);
            }

            // Clip content smoothly inside the expanding/contracting capsule
            using ID2D1RoundedRectangleGeometry clipGeo = _d2dFactory!.CreateRoundedRectangleGeometry(pillRr);
            var layerParams = new LayerParameters
            {
                ContentBounds = new RawRectF(pillX, pillY, pillX + pillW, pillY + pillH),
                GeometricMask = clipGeo,
                MaskAntialiasMode = AntialiasMode.PerPrimitive,
                MaskTransform = Matrix3x2.Identity,
                Opacity = 1.0f,
                LayerOptions = LayerOptions.None
            };

            _dcRenderTarget.PushLayer(layerParams, null);
            try
            {
                // 4. Left semantic status circle badge (with breathing pulse halo for ongoing tasks)
                float badgeCx = pillX + 20f;
                float badgeCy = pillY + pillH * 0.5f;
                if (_durationMs < 0)
                {
                    float pulse = 0.5f + 0.5f * MathF.Sin(_pulsePhase);
                    _accentGlowBrush.Color = new Color4(_curAccent.R, _curAccent.G, _curAccent.B, 0.16f + 0.24f * pulse);
                    _dcRenderTarget.FillEllipse(new Ellipse(new Vector2(badgeCx, badgeCy), 11.5f + 2.2f * pulse, 11.5f + 2.2f * pulse), _accentGlowBrush);
                }

                _dcRenderTarget.FillEllipse(new Ellipse(new Vector2(badgeCx, badgeCy), 8.5f, 8.5f), _accentBrush);
                _dcRenderTarget.DrawText(
                    GetLevelGlyph(_level),
                    _badgeFormat!,
                    new Rect(badgeCx - 6f, badgeCy - 6.5f, 12f, 13f),
                    _whiteBrush!);

                // 5. Title & optional compact detail
                float textX = pillX + 36f;
                float textW = Math.Max(40f, pillW - 50f);
                if (string.IsNullOrEmpty(_detail))
                {
                    _dcRenderTarget.DrawText(
                        _title,
                        _titleFormat!,
                        new Rect(textX, pillY + (pillH - 17f) * 0.5f, textW, 18f),
                        _titleBrush!);
                }
                else
                {
                    _dcRenderTarget.DrawText(
                        _title,
                        _titleFormat!,
                        new Rect(textX, pillY + 7f, textW, 16f),
                        _titleBrush!);
                    _dcRenderTarget.DrawText(
                        _detail,
                        _detailFormat!,
                        new Rect(textX, pillY + 24f, textW, 15f),
                        _detailBrush!);
                }

                // 6. Centered subtle bottom countdown bar inside pill
                if (_durationMs > 0)
                {
                    float remainRatio = Math.Clamp(1f - (now - _showTick) / (float)_durationMs, 0f, 1f);
                    float trackW = Math.Max(24f, pillW - radius * 1.4f);
                    float trackX = pillX + (pillW - trackW) * 0.5f;
                    float trackY = pillY + pillH - 3.2f;
                    _dcRenderTarget.FillRoundedRectangle(
                        new RoundedRectangle(new RectangleF(trackX, trackY, trackW, 1.8f), 0.9f, 0.9f),
                        _trackBgBrush!);
                    if (remainRatio > 0.01f)
                    {
                        _dcRenderTarget.FillRoundedRectangle(
                            new RoundedRectangle(new RectangleF(trackX, trackY, trackW * remainRatio, 1.8f), 0.9f, 0.9f),
                            _accentBrush);
                    }
                }
            }
            finally
            {
                _dcRenderTarget.PopLayer();
            }
        }
        finally
        {
            if (_dcRenderTarget.EndDraw().Failure)
            {
                needRecreate = true;
            }
        }

        if (needRecreate)
        {
            RecreateDcSurfaceAndTarget();
            return;
        }

        float phaseAlpha = _phase switch
        {
            AnimPhase.Entering => EaseOutCubic(_enterProgress),
            AnimPhase.Exiting => 1f - EaseOutCubic(_exitProgress),
            _ => 1f
        };
        float totalAlpha = Math.Clamp(phaseAlpha * _hoverAlpha, 0f, 1f);
        byte masterAlpha = (byte)Math.Clamp((int)MathF.Round(totalAlpha * 255f), 0, 255);

        var dstPt = new Win32.POINT { X = _winX, Y = _winY };
        var srcPt = new Win32.POINT { X = 0, Y = 0 };
        var wndSize = new Win32.SIZE { cx = _clientPixelW, cy = _clientPixelH };
        var blend = new Win32.BLENDFUNCTION
        {
            BlendOp = Win32.AC_SRC_OVER,
            BlendFlags = 0,
            SourceConstantAlpha = masterAlpha,
            AlphaFormat = Win32.AC_SRC_ALPHA
        };

        Win32.UpdateLayeredWindow(_hwnd, 0, &dstPt, &wndSize, _memDc, &srcPt, 0, &blend, Win32.ULW_ALPHA);
    }

    private static void EnsureClassRegistered(nint hInstance)
    {
        if (s_classRegistered) return;

        fixed (char* classNamePtr = WindowClassName)
        {
            var wc = new Win32.WNDCLASSEXW
            {
                cbSize = (uint)sizeof(Win32.WNDCLASSEXW),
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
            FeedbackToastWindow? instance = s_activeInstance;
            if (instance is not null && (instance._hwnd == 0 || instance._hwnd == hWnd))
            {
                return instance.HandleMessage(hWnd, msg, wParam, lParam);
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("FeedbackToast", $"StaticWndProc(msg=0x{msg:X})", ex);
        }
        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private nint HandleMessage(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case Win32.WM_ERASEBKGND:
                return 1;

            case Win32.WM_MOUSEACTIVATE:
                return 3; // MA_NOACTIVATE

            case Win32.WM_NCHITTEST:
                return -1; // HTTRANSPARENT for full click-through

            case Win32.WM_DPICHANGED:
                _dpi = (float)(wParam & 0xFFFF);
                if (_isVisible)
                {
                    UpdateMonitorHostGeometry();
                    RenderFrameAndPresent();
                }
                return 0;

            case Win32.WM_TIMER:
                if (wParam == AnimTimerId)
                {
                    OnTimerTick();
                }
                return 0;

            case Win32.WM_DESTROY:
                if (_timerActive)
                {
                    Win32.KillTimer(hWnd, AnimTimerId);
                    _timerActive = false;
                }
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

    private void CreateDirect2DResources()
    {
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory>();
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();

        _titleFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.SemiBold, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 12.0f, "zh-CN");
        _titleFormat.WordWrapping = WordWrapping.NoWrap;

        _detailFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 10.5f, "zh-CN");
        _detailFormat.WordWrapping = WordWrapping.NoWrap;

        _badgeFormat = _dwriteFactory.CreateTextFormat("Segoe UI", null, FontWeight.Bold, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 10.0f, "en-US");
        _badgeFormat.TextAlignment = TextAlignment.Center;

        RecreateDcSurfaceAndTarget();
    }

    private void RecreateDcSurfaceAndTarget()
    {
        DisposeDcAndRenderTargetResources();
        if (_d2dFactory is null || _hwnd == 0) return;

        int w = Math.Max(1, _clientPixelW > 0 ? _clientPixelW : HostDipWidth);
        int h = Math.Max(1, _clientPixelH > 0 ? _clientPixelH : HostDipHeight);

        _memDc = Win32.CreateCompatibleDC(0);
        if (_memDc == 0) return;

        var bmi = new Win32.BITMAPINFO
        {
            bmiHeader = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(Win32.BITMAPINFOHEADER),
                biWidth = w,
                biHeight = -h, // Top-down premultiplied BGRA DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = Win32.BI_RGB
            }
        };

        _dibBitmap = Win32.CreateDIBSection(_memDc, ref bmi, Win32.DIB_RGB_COLORS, out _, 0, 0);
        if (_dibBitmap == 0)
        {
            Win32.DeleteDC(_memDc);
            _memDc = 0;
            return;
        }

        _oldBitmap = Win32.SelectObject(_memDc, _dibBitmap);

        var rtProps = new RenderTargetProperties(
            RenderTargetType.Default,
            new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            _dpi,
            _dpi,
            RenderTargetUsage.None,
            Vortice.Direct2D1.FeatureLevel.Default);

        _dcRenderTarget = _d2dFactory.CreateDCRenderTarget(rtProps);
        _shadowOuterBrush = _dcRenderTarget.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.24f));
        _shadowInnerBrush = _dcRenderTarget.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.36f));
        _pillBgBrush = _dcRenderTarget.CreateSolidColorBrush(new Color4(18 / 255f, 20 / 255f, 26 / 255f, 0.92f));
        _topHighlightBrush = _dcRenderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.16f));
        _rimBorderBrush = _dcRenderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.12f));
        _accentBrush = _dcRenderTarget.CreateSolidColorBrush(_curAccent);
        _accentGlowBrush = _dcRenderTarget.CreateSolidColorBrush(new Color4(_curAccent.R, _curAccent.G, _curAccent.B, 0.24f));
        _titleBrush = _dcRenderTarget.CreateSolidColorBrush(new Color4(244 / 255f, 244 / 255f, 245 / 255f, 1.0f));
        _detailBrush = _dcRenderTarget.CreateSolidColorBrush(new Color4(161 / 255f, 161 / 255f, 170 / 255f, 1.0f));
        _whiteBrush = _dcRenderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
        _trackBgBrush = _dcRenderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.10f));
    }

    private void DisposeDcAndRenderTargetResources()
    {
        _trackBgBrush?.Dispose();
        _trackBgBrush = null;
        _whiteBrush?.Dispose();
        _whiteBrush = null;
        _detailBrush?.Dispose();
        _detailBrush = null;
        _titleBrush?.Dispose();
        _titleBrush = null;
        _accentGlowBrush?.Dispose();
        _accentGlowBrush = null;
        _accentBrush?.Dispose();
        _accentBrush = null;
        _rimBorderBrush?.Dispose();
        _rimBorderBrush = null;
        _topHighlightBrush?.Dispose();
        _topHighlightBrush = null;
        _pillBgBrush?.Dispose();
        _pillBgBrush = null;
        _shadowInnerBrush?.Dispose();
        _shadowInnerBrush = null;
        _shadowOuterBrush?.Dispose();
        _shadowOuterBrush = null;
        _dcRenderTarget?.Dispose();
        _dcRenderTarget = null;

        if (_memDc != 0)
        {
            if (_oldBitmap != 0)
            {
                Win32.SelectObject(_memDc, _oldBitmap);
                _oldBitmap = 0;
            }
            if (_dibBitmap != 0)
            {
                Win32.DeleteObject(_dibBitmap);
                _dibBitmap = 0;
            }
            Win32.DeleteDC(_memDc);
            _memDc = 0;
        }
    }

    private static Color4 GetAccentColor(FeedbackLevel level) => level switch
    {
        FeedbackLevel.Success => new Color4(16 / 255f, 185 / 255f, 129 / 255f, 1.0f),
        FeedbackLevel.Warning => new Color4(245 / 255f, 158 / 255f, 11 / 255f, 1.0f),
        FeedbackLevel.Error => new Color4(244 / 255f, 63 / 255f, 94 / 255f, 1.0f),
        FeedbackLevel.Stealth => new Color4(168 / 255f, 85 / 255f, 247 / 255f, 1.0f),
        _ => new Color4(56 / 255f, 189 / 255f, 248 / 255f, 1.0f)
    };

    private static string GetLevelGlyph(FeedbackLevel level) => level switch
    {
        FeedbackLevel.Success => "✓",
        FeedbackLevel.Warning => "!",
        FeedbackLevel.Error => "✕",
        FeedbackLevel.Stealth => "◉",
        _ => "i"
    };

    private static Color4 LerpColor(Color4 a, Color4 b, float t) => new(
        a.R + (b.R - a.R) * t,
        a.G + (b.G - a.G) * t,
        a.B + (b.B - a.B) * t,
        a.A + (b.A - a.A) * t);

    private static float EaseOutCubic(float t)
    {
        float inv = 1f - Math.Clamp(t, 0f, 1f);
        return 1f - inv * inv * inv;
    }

    private static float EaseOutBack(float t)
    {
        const float c1 = 1.35f;
        const float c3 = c1 + 1f;
        float x = Math.Clamp(t, 0f, 1f) - 1f;
        return 1f + c3 * x * x * x + c1 * x * x;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isVisible = false;

        if (_hwnd != 0)
        {
            if (_timerActive)
            {
                Win32.KillTimer(_hwnd, AnimTimerId);
                _timerActive = false;
            }
            Win32.DestroyWindow(_hwnd);
            _hwnd = 0;
        }

        DisposeDcAndRenderTargetResources();
        _badgeFormat?.Dispose();
        _detailFormat?.Dispose();
        _titleFormat?.Dispose();
        _dwriteFactory?.Dispose();
        _d2dFactory?.Dispose();
    }

    internal static bool RunRenderSmokeTest(out string detail)
    {
        FeedbackToastWindow? toast = null;
        try
        {
            toast = new FeedbackToastWindow();
            toast.ShowToast(FeedbackLevel.Info, "正在离线识别文字…", "", -1, "smoke-morph");
            float w1 = toast._targetWidth;
            toast.ShowToast(FeedbackLevel.Success, "离线 OCR 提取", "已提取 142 字并复制剪贴板", 1800, "smoke-morph");
            float w2 = toast._targetWidth;
            toast.OnTimerTick();
            toast.DismissByKey("smoke-morph");

            nint exStyle = Win32.GetWindowLongPtrW(toast._hwnd, Win32.GWL_EXSTYLE);
            bool clickThrough = (exStyle & (nint)Win32.WS_EX_LAYERED) != 0 && (exStyle & (nint)Win32.WS_EX_TRANSPARENT) != 0;
            bool ok = toast.IsVisible && toast._phase == AnimPhase.Exiting && w2 > w1 && clickThrough;
            detail = $"DynamicPill {toast._clientPixelW}x{toast._clientPixelH}, Morph={w1:F0}->{w2:F0}, ClickThrough={clickThrough}";
            return ok;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
        finally
        {
            toast?.Dispose();
        }
    }
}
