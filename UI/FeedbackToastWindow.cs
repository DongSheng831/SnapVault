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
    private const int LogicalWidth = 300;
    private const int MaxActiveToasts = 2;
    private const float OuterPad = 6f;
    private const float CardGap = 5f;
    private const byte NormalAlpha = 235;
    private const byte HoverGhostAlpha = 48;
    private const nuint RefreshTimerId = 0x6501;
    private const uint RefreshIntervalMs = 50;

    private sealed class ToastEntry
    {
        public string? Key { get; init; }
        public FeedbackLevel Level { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
        public long CreatedTick { get; set; }
        public int DurationMs { get; set; }
        public float CardHeightDip { get; set; }
    }

    // Strong static delegate reference so GC never collects WndProc.
    private static readonly Win32.WndProcDelegate s_wndProc = StaticWndProc;
    private static readonly nint s_wndProcPtr = Marshal.GetFunctionPointerForDelegate(s_wndProc);
    private static FeedbackToastWindow? s_activeInstance;
    private static bool s_classRegistered;

    private readonly Func<bool>? _isRightEdgeOccupied;
    private readonly List<ToastEntry> _items = [];

    private nint _hwnd;
    private float _dpi = 96f;
    private int _clientPixelW;
    private int _clientPixelH;
    private bool _isVisible;
    private bool _timerActive;
    private byte _currentAlpha = NormalAlpha;
    private bool _disposed;

    // Direct2D / DirectWrite resources
    private ID2D1Factory? _d2dFactory;
    private IDWriteFactory? _dwriteFactory;
    private ID2D1HwndRenderTarget? _renderTarget;
    private ID2D1SolidColorBrush? _acrylicBgBrush;
    private ID2D1SolidColorBrush? _cardBgBrush;
    private ID2D1SolidColorBrush? _borderBrush;
    private ID2D1SolidColorBrush? _titleBrush;
    private ID2D1SolidColorBrush? _detailBrush;
    private ID2D1SolidColorBrush? _whiteBrush;
    private ID2D1SolidColorBrush? _trackBgBrush;
    private ID2D1SolidColorBrush? _infoBrush;
    private ID2D1SolidColorBrush? _successBrush;
    private ID2D1SolidColorBrush? _warningBrush;
    private ID2D1SolidColorBrush? _errorBrush;
    private ID2D1SolidColorBrush? _stealthBrush;
    private IDWriteTextFormat? _titleFormat;
    private IDWriteTextFormat? _detailFormat;
    private IDWriteTextFormat? _badgeFormat;

    internal bool IsVisible => _isVisible && _hwnd != 0 && !_disposed;
    internal int ActiveCount => _items.Count;

    internal FeedbackToastWindow(Func<bool>? isRightEdgeOccupied = null)
    {
        _isRightEdgeOccupied = isRightEdgeOccupied;
    }

    internal void ShowToast(
        FeedbackLevel level,
        string title,
        string detail = "",
        int durationMs = 2600,
        string? key = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        MemoryTrimmer.CancelScheduledTrim();
        long now = Environment.TickCount64;
        string cleanDetail = detail ?? string.Empty;
        float cardH = ComputeCardHeight(cleanDetail);

        ToastEntry? existing = null;
        if (!string.IsNullOrEmpty(key))
        {
            for (int i = 0; i < _items.Count; i++)
            {
                if (string.Equals(_items[i].Key, key, StringComparison.Ordinal))
                {
                    existing = _items[i];
                    break;
                }
            }
        }

        if (existing is not null)
        {
            existing.Level = level;
            existing.Title = title;
            existing.Detail = cleanDetail;
            existing.CreatedTick = now;
            existing.DurationMs = durationMs;
            existing.CardHeightDip = cardH;
        }
        else
        {
            while (_items.Count >= MaxActiveToasts)
            {
                int removeIdx = -1;
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].DurationMs >= 0)
                    {
                        removeIdx = i;
                        break;
                    }
                }
                _items.RemoveAt(removeIdx >= 0 ? removeIdx : 0);
            }

            _items.Add(new ToastEntry
            {
                Key = key,
                Level = level,
                Title = title,
                Detail = cleanDetail,
                CreatedTick = now,
                DurationMs = durationMs,
                CardHeightDip = cardH
            });
        }

        EnsureWindowCreated();
        UpdatePlacementAndShow();
        EnsureTimerRunning();
        Win32.InvalidateRect(_hwnd, null, false);
    }

    internal void DismissByKey(string key)
    {
        if (_disposed || string.IsNullOrEmpty(key))
        {
            return;
        }

        bool removed = false;
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_items[i].Key, key, StringComparison.Ordinal))
            {
                _items.RemoveAt(i);
                removed = true;
            }
        }

        if (!removed)
        {
            return;
        }

        if (_items.Count == 0)
        {
            HideWindow();
        }
        else if (_hwnd != 0)
        {
            UpdatePlacementAndShow();
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private float ComputeCardHeight(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return 38f;
        }

        if (detail.Contains('\n') || detail.Length > 26)
        {
            return 58f;
        }

        return 48f;
    }

    private float ComputeTotalDipHeight()
    {
        if (_items.Count == 0)
        {
            return 56f;
        }

        float total = OuterPad * 2f;
        for (int i = 0; i < _items.Count; i++)
        {
            total += _items[i].CardHeightDip;
            if (i > 0)
            {
                total += CardGap;
            }
        }
        return total;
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
            "SnapVault Feedback",
            Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN,
            0, 0, LogicalWidth, 56,
            0, 0, hInstance, 0);

        if (_hwnd == 0)
        {
            s_activeInstance = null;
            throw new InvalidOperationException($"Failed to create FeedbackToastWindow (error {Marshal.GetLastWin32Error()}).");
        }

        uint dpiVal = Win32.GetDpiForWindow(_hwnd);
        _dpi = dpiVal >= 96 ? dpiVal : 96f;

        DwmBackdrop.EnableAcrylic(_hwnd, darkMode: true, roundedCorners: true);
        Win32.SetLayeredWindowAttributes(_hwnd, 0, NormalAlpha, Win32.LWA_ALPHA);
        _currentAlpha = NormalAlpha;
        Win32.SetWindowDisplayAffinity(_hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
        CreateDirect2DResources();
    }

    private void UpdatePlacementAndShow()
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

        int pixelW = Math.Max(240, (int)MathF.Round(LogicalWidth * scale));
        int pixelH = Math.Max(42, (int)MathF.Round(ComputeTotalDipHeight() * scale));
        int margin = (int)MathF.Round(12f * scale);

        // Top-center placement so it never blocks bottom-right app buttons, tray, or scrollbars.
        int x = work.Left + Math.Max(margin, (work.Width - pixelW) / 2);
        int y = work.Top + margin;

        bool sizeChanged = pixelW != _clientPixelW || pixelH != _clientPixelH;
        _clientPixelW = pixelW;
        _clientPixelH = pixelH;

        Win32.SetWindowPos(
            _hwnd,
            Win32.HWND_TOPMOST,
            x, y, pixelW, pixelH,
            Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);

        if (sizeChanged)
        {
            ResizeRenderTarget();
        }

        UpdateHoverGhostOpacity();

        if (!_isVisible)
        {
            _isVisible = true;
            Win32.ShowWindow(_hwnd, Win32.SW_SHOWNOACTIVATE);
        }
    }

    private void UpdateHoverGhostOpacity()
    {
        if (_hwnd == 0) return;

        bool nearCursor = false;
        if (Win32.GetCursorPos(out Win32.POINT curPt) && Win32.GetWindowRect(_hwnd, out Win32.RECT winRect))
        {
            const int pad = 8;
            nearCursor = curPt.X >= winRect.Left - pad &&
                         curPt.X <= winRect.Right + pad &&
                         curPt.Y >= winRect.Top - pad &&
                         curPt.Y <= winRect.Bottom + pad;
        }

        byte targetAlpha = nearCursor ? HoverGhostAlpha : NormalAlpha;
        if (targetAlpha != _currentAlpha)
        {
            _currentAlpha = targetAlpha;
            Win32.SetLayeredWindowAttributes(_hwnd, 0, targetAlpha, Win32.LWA_ALPHA);
        }
    }

    private void EnsureTimerRunning()
    {
        if (_hwnd != 0 && !_timerActive)
        {
            Win32.SetTimer(_hwnd, RefreshTimerId, RefreshIntervalMs, 0);
            _timerActive = true;
        }
    }

    private void HideWindow()
    {
        if (_hwnd == 0) return;

        if (_timerActive)
        {
            Win32.KillTimer(_hwnd, RefreshTimerId);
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
        if (_items.Count == 0)
        {
            HideWindow();
            return;
        }

        long now = Environment.TickCount64;
        bool anyExpired = false;
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            ToastEntry item = _items[i];
            if (item.DurationMs >= 0 && now - item.CreatedTick >= item.DurationMs)
            {
                _items.RemoveAt(i);
                anyExpired = true;
            }
        }

        if (_items.Count == 0)
        {
            HideWindow();
            return;
        }

        if (anyExpired)
        {
            UpdatePlacementAndShow();
        }
        else
        {
            UpdateHoverGhostOpacity();
        }

        Win32.InvalidateRect(_hwnd, null, false);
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

            case 0x0084: // WM_NCHITTEST -> HTTRANSPARENT for full click-through
                return -1;

            case Win32.WM_SIZE:
                _clientPixelW = (int)(lParam.ToInt64() & 0xFFFF);
                _clientPixelH = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                ResizeRenderTarget();
                return 0;

            case Win32.WM_DPICHANGED:
                _dpi = (float)(wParam & 0xFFFF);
                if (_isVisible)
                {
                    UpdatePlacementAndShow();
                    Win32.InvalidateRect(hWnd, null, false);
                }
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

            case Win32.WM_TIMER:
                if (wParam == RefreshTimerId)
                {
                    OnTimerTick();
                }
                return 0;

            case Win32.WM_DESTROY:
                if (_timerActive)
                {
                    Win32.KillTimer(hWnd, RefreshTimerId);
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

    private float ToDip(int px) => px * 96f / Math.Max(96f, _dpi);

    private void Render()
    {
        if (_renderTarget is null || _clientPixelW <= 0 || _clientPixelH <= 0)
        {
            return;
        }

        float dipW = ToDip(_clientPixelW);
        float dipH = ToDip(_clientPixelH);
        long now = Environment.TickCount64;

        _renderTarget.BeginDraw();
        try
        {
            _renderTarget.Clear(new Color4(0f, 0f, 0f, 0f));

            // Unified Win11 Acrylic glass host
            _renderTarget.FillRectangle(new RawRectF(0f, 0f, dipW, dipH), _acrylicBgBrush!);
            _renderTarget.DrawRoundedRectangle(
                new RoundedRectangle(new RectangleF(0.5f, 0.5f, dipW - 1f, dipH - 1f), 10f, 10f),
                _borderBrush!,
                1f,
                null!);

            float curY = OuterPad;
            float cardW = dipW - OuterPad * 2f;

            for (int i = 0; i < _items.Count; i++)
            {
                ToastEntry item = _items[i];
                float cardH = item.CardHeightDip;
                var cardRect = new RectangleF(OuterPad, curY, cardW, cardH);

                _renderTarget.FillRoundedRectangle(new RoundedRectangle(cardRect, 8f, 8f), _cardBgBrush!);
                _renderTarget.DrawRoundedRectangle(new RoundedRectangle(cardRect, 8f, 8f), _borderBrush!, 0.8f, null!);

                ID2D1SolidColorBrush accentBrush = GetLevelBrush(item.Level);
                string badgeGlyph = GetLevelGlyph(item.Level);

                // Left 3.5px accent bar
                var accentBar = new RectangleF(cardRect.Left + 4f, cardRect.Top + 6f, 3.0f, cardH - 12f);
                _renderTarget.FillRoundedRectangle(new RoundedRectangle(accentBar, 1.5f, 1.5f), accentBrush);

                // Semantic circle badge
                float badgeCx = cardRect.Left + 19f;
                float badgeCy = cardRect.Top + (string.IsNullOrWhiteSpace(item.Detail) ? cardH * 0.5f : 16f);
                _renderTarget.FillEllipse(new Ellipse(new Vector2(badgeCx, badgeCy), 7.5f, 7.5f), accentBrush);
                _renderTarget.DrawText(
                    badgeGlyph,
                    _badgeFormat!,
                    new Rect(badgeCx - 6f, badgeCy - 6.5f, 12f, 13f),
                    _whiteBrush!);

                float textLeft = cardRect.Left + 32f;
                float textWidth = Math.Max(80f, cardRect.Right - textLeft - 8f);

                if (string.IsNullOrWhiteSpace(item.Detail))
                {
                    _renderTarget.DrawText(
                        item.Title,
                        _titleFormat!,
                        new Rect(textLeft, cardRect.Top + (cardH - 18f) * 0.5f, textWidth, 18f),
                        _titleBrush!);
                }
                else
                {
                    _renderTarget.DrawText(
                        item.Title,
                        _titleFormat!,
                        new Rect(textLeft, cardRect.Top + 6f, textWidth, 16f),
                        _titleBrush!);
                    _renderTarget.DrawText(
                        item.Detail,
                        _detailFormat!,
                        new Rect(textLeft, cardRect.Top + 23f, textWidth, cardH - 27f),
                        _detailBrush!);
                }

                // Bottom 2px countdown progress bar (omit for sticky durationMs < 0)
                if (item.DurationMs > 0)
                {
                    float remainRatio = Math.Clamp(1f - (now - item.CreatedTick) / (float)item.DurationMs, 0f, 1f);
                    float barX = cardRect.Left + 6f;
                    float barY = cardRect.Bottom - 3f;
                    float barW = Math.Max(0f, cardRect.Width - 12f);
                    _renderTarget.FillRectangle(new RawRectF(barX, barY, barX + barW, barY + 2f), _trackBgBrush!);
                    if (remainRatio > 0f)
                    {
                        _renderTarget.FillRectangle(new RawRectF(barX, barY, barX + barW * remainRatio, barY + 2f), accentBrush);
                    }
                }

                curY += cardH + CardGap;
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

    private ID2D1SolidColorBrush GetLevelBrush(FeedbackLevel level) => level switch
    {
        FeedbackLevel.Success => _successBrush!,
        FeedbackLevel.Warning => _warningBrush!,
        FeedbackLevel.Error => _errorBrush!,
        FeedbackLevel.Stealth => _stealthBrush!,
        _ => _infoBrush!
    };

    private static string GetLevelGlyph(FeedbackLevel level) => level switch
    {
        FeedbackLevel.Success => "✓",
        FeedbackLevel.Warning => "!",
        FeedbackLevel.Error => "✕",
        FeedbackLevel.Stealth => "◉",
        _ => "i"
    };

    private void CreateDirect2DResources()
    {
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory>();
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();

        _titleFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.SemiBold, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 12.0f, "zh-CN");
        _titleFormat.WordWrapping = WordWrapping.NoWrap;
        _detailFormat = _dwriteFactory.CreateTextFormat("Microsoft YaHei UI", null, FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 11.0f, "zh-CN");
        _badgeFormat = _dwriteFactory.CreateTextFormat("Segoe UI", null, FontWeight.Bold, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 10.0f, "en-US");
        _badgeFormat.TextAlignment = TextAlignment.Center;

        RecreateRenderTarget();
    }

    private void RecreateRenderTarget()
    {
        DisposeRenderTargetResources();
        if (_d2dFactory is null || _hwnd == 0) return;

        int w = Math.Max(1, _clientPixelW > 0 ? _clientPixelW : LogicalWidth);
        int h = Math.Max(1, _clientPixelH > 0 ? _clientPixelH : 72);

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
        _acrylicBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(21 / 255f, 23 / 255f, 30 / 255f, 0.84f));
        _cardBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.045f));
        _borderBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.10f));
        _titleBrush = _renderTarget.CreateSolidColorBrush(new Color4(244 / 255f, 244 / 255f, 245 / 255f, 1.0f));
        _detailBrush = _renderTarget.CreateSolidColorBrush(new Color4(161 / 255f, 161 / 255f, 170 / 255f, 1.0f));
        _whiteBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.96f));
        _trackBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.10f));
        _infoBrush = _renderTarget.CreateSolidColorBrush(new Color4(56 / 255f, 189 / 255f, 248 / 255f, 1.0f));
        _successBrush = _renderTarget.CreateSolidColorBrush(new Color4(16 / 255f, 185 / 255f, 129 / 255f, 1.0f));
        _warningBrush = _renderTarget.CreateSolidColorBrush(new Color4(245 / 255f, 158 / 255f, 11 / 255f, 1.0f));
        _errorBrush = _renderTarget.CreateSolidColorBrush(new Color4(244 / 255f, 63 / 255f, 94 / 255f, 1.0f));
        _stealthBrush = _renderTarget.CreateSolidColorBrush(new Color4(168 / 255f, 85 / 255f, 247 / 255f, 1.0f));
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
        _stealthBrush?.Dispose();
        _errorBrush?.Dispose();
        _warningBrush?.Dispose();
        _successBrush?.Dispose();
        _infoBrush?.Dispose();
        _trackBgBrush?.Dispose();
        _whiteBrush?.Dispose();
        _detailBrush?.Dispose();
        _titleBrush?.Dispose();
        _borderBrush?.Dispose();
        _cardBgBrush?.Dispose();
        _acrylicBgBrush?.Dispose();
        _renderTarget?.Dispose();
        _renderTarget = null;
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
                Win32.KillTimer(_hwnd, RefreshTimerId);
                _timerActive = false;
            }
            Win32.DestroyWindow(_hwnd);
            _hwnd = 0;
        }

        DisposeRenderTargetResources();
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
            toast = new FeedbackToastWindow(() => true);
            toast.ShowToast(FeedbackLevel.Success, "截图完成", "1280×720 · 3.2ms · 已复制剪贴板", 2500, "smoke-1");
            toast.ShowToast(FeedbackLevel.Info, "离线 OCR 提取", "已提取 142 字", 2500, "smoke-2");
            toast.ShowToast(FeedbackLevel.Stealth, "无痕模式", "新截图仅进剪贴板不落盘", 2500, "smoke-3");
            toast.Render();
            int countBeforeDismiss = toast.ActiveCount;
            toast.DismissByKey("smoke-3");
            toast.Render();
            int countAfterDismiss = toast.ActiveCount;
            nint exStyle = Win32.GetWindowLongPtrW(toast._hwnd, Win32.GWL_EXSTYLE);
            bool clickThrough = (exStyle & (nint)Win32.WS_EX_LAYERED) != 0 && (exStyle & (nint)Win32.WS_EX_TRANSPARENT) != 0;
            bool ok = toast.IsVisible && countBeforeDismiss == 2 && countAfterDismiss == 1 && clickThrough;
            detail = $"Toast {toast._clientPixelW}x{toast._clientPixelH}, Count={countBeforeDismiss}->{countAfterDismiss}, ClickThrough={clickThrough}";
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
