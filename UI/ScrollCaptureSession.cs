using System.Drawing;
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

internal sealed record ScrollCaptureResult(
    bool Confirmed,
    Win32.RECT RegionScreen,
    byte[]? BgraPixels,
    int Width,
    int Height,
    int FrameCount,
    int StickyTop,
    int StickyBottom);

internal sealed unsafe class ScrollCaptureSession : IDisposable
{
    private const string BorderClassName = "SnapVault_ScrollBorder";
    private const string PanelClassName = "SnapVault_ScrollPanel";
    private const nuint CaptureTimerId = 0x6401;
    private const uint AutoIntervalMs = 320;
    private const uint ManualIntervalMs = 120;
    private const int PanelDipW = 344;
    private const int PanelDipH = 38;

    // Strong static delegates so GC never collects WndProcs.
    private static readonly Win32.WndProcDelegate s_borderWndProc = StaticBorderWndProc;
    private static readonly nint s_borderWndProcPtr = Marshal.GetFunctionPointerForDelegate(s_borderWndProc);
    private static readonly Win32.WndProcDelegate s_panelWndProc = StaticPanelWndProc;
    private static readonly nint s_panelWndProcPtr = Marshal.GetFunctionPointerForDelegate(s_panelWndProc);
    private static ScrollCaptureSession? s_activeInstance;
    private static bool s_classesRegistered;

    private readonly DxgiCapturer _capturer;
    private readonly Win32.RECT _region;
    private readonly Action<ScrollCaptureResult> _onCompleted;
    private readonly ScrollStitcher _stitcher;

    private nint _borderHwnd;
    private nint _panelHwnd;
    private float _panelDpi = 96f;
    private int _panelPixelW;
    private int _panelPixelH;
    private bool _autoScroll = true;
    private int _wheelDelta;
    private int _noMovementStreak;
    private int _overlapFailStreak;
    private string _statusHint = string.Empty;
    private bool _hasLoggedFirstStitch;
    private bool _finished;
    private bool _disposed;

    // Panel Direct2D resources
    private ID2D1Factory? _d2dFactory;
    private IDWriteFactory? _dwriteFactory;
    private ID2D1HwndRenderTarget? _panelRt;
    private ID2D1SolidColorBrush? _bgBrush;
    private ID2D1SolidColorBrush? _borderBrush;
    private ID2D1SolidColorBrush? _textBrush;
    private ID2D1SolidColorBrush? _blueBrush;
    private ID2D1SolidColorBrush? _amberBrush;
    private ID2D1SolidColorBrush? _greenBrush;
    private ID2D1SolidColorBrush? _roseBrush;
    private ID2D1SolidColorBrush? _whiteBrush;
    private IDWriteTextFormat? _textFormat;

    private RawRectF _modeBtnRect;
    private RawRectF _doneBtnRect;
    private RawRectF _cancelBtnRect;

    internal bool IsActive => !_finished && !_disposed && _panelHwnd != 0;

    internal ScrollCaptureSession(
        DxgiCapturer capturer,
        Win32.RECT regionScreen,
        Action<ScrollCaptureResult> onCompleted)
    {
        _capturer = capturer;
        _region = regionScreen;
        _onCompleted = onCompleted;
        _stitcher = new ScrollStitcher(regionScreen.Width, regionScreen.Height);
        _wheelDelta = regionScreen.Height < 220 ? -60 : (regionScreen.Height < 380 ? -120 : -180);
    }

    internal void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Ensure the just-closed CaptureOverlayWindow is completely composited out before Frame 0.
        Win32.DwmFlush();
        Thread.Sleep(40);
        Win32.DwmFlush();

        CreateWindows();

        // Capture initial frame immediately before any auto-scroll wheel event
        ScrollStitchStepResult initStep = CaptureAndStitchFrame(forceFresh: true);

        Win32.ShowWindow(_borderHwnd, Win32.SW_SHOWNOACTIVATE);
        Win32.SetWindowPos(_borderHwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);

        Win32.ShowWindow(_panelHwnd, Win32.SW_SHOWNOACTIVATE);
        Win32.SetWindowPos(_panelHwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
        Win32.InvalidateRect(_panelHwnd, null, false);

        int cx = _region.Left + _region.Width / 2;
        int cy = _region.Top + _region.Height / 2;
        Win32.SetCursorPos(cx, cy);

        // Bring target window under _region to foreground without clicking so wheel events reach it reliably.
        nint ptHwnd = Win32.WindowFromPoint(new Win32.POINT { X = cx, Y = cy });
        nint rootHwnd = ptHwnd != 0 ? Win32.GetAncestor(ptHwnd, Win32.GA_ROOT) : 0;
        if (rootHwnd != 0)
        {
            Win32.GetWindowThreadProcessId(rootHwnd, out uint targetPid);
            if (targetPid != Win32.GetCurrentProcessId())
            {
                Win32.SetForegroundWindow(rootHwnd);
            }
        }

        if (_autoScroll)
        {
            SendMouseWheelDown(_wheelDelta);
        }

        Win32.SetTimer(_panelHwnd, CaptureTimerId, _autoScroll ? AutoIntervalMs : ManualIntervalMs, 0);
        DiagnosticsLog.Info(
            "ScrollCapture",
            $"Start: region={_region.Width}x{_region.Height} at ({_region.Left},{_region.Top}), wheelDelta={_wheelDelta}, initStatus={initStep.Status}, targetRoot=0x{rootHwnd:X}");
        ActionFeedbackHub.Notify(
            FeedbackLevel.Info,
            "滚动长截图已开始",
            "自动向下滚动拼接 · Enter 完成 / Esc 取消",
            key: "scroll-capture");
    }

    private void CreateWindows()
    {
        nint hInstance = Win32.GetModuleHandleW(null);
        EnsureClassesRegistered(hInstance);
        s_activeInstance = this;

        // 1. Click-through highlight border around the capture region
        const int borderPad = 3;
        int bx = _region.Left - borderPad;
        int by = _region.Top - borderPad;
        int bw = _region.Width + borderPad * 2;
        int bh = _region.Height + borderPad * 2;

        _borderHwnd = Win32.CreateWindowExW(
            Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TRANSPARENT,
            BorderClassName,
            "SnapVault Scroll Border",
            Win32.WS_POPUP,
            bx, by, bw, bh,
            0, 0, hInstance, 0);

        if (_borderHwnd != 0)
        {
            Win32.SetWindowDisplayAffinity(_borderHwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
            nint outer = Win32.CreateRectRgn(0, 0, bw, bh);
            nint inner = Win32.CreateRectRgn(borderPad, borderPad, bw - borderPad, bh - borderPad);
            if (outer != 0 && inner != 0)
            {
                Win32.CombineRgn(outer, outer, inner, Win32.RGN_DIFF);
                if (Win32.SetWindowRgn(_borderHwnd, outer, true) == 0)
                {
                    Win32.DeleteObject(outer);
                }
            }
            else if (outer != 0)
            {
                Win32.DeleteObject(outer);
            }
            if (inner != 0)
            {
                Win32.DeleteObject(inner);
            }
        }

        // 2. Clickable Acrylic floating control pill positioned outside _region
        Win32.GetCursorPos(out Win32.POINT pt);
        nint hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = (uint)sizeof(Win32.MONITORINFO) };
        Win32.RECT work = Win32.GetMonitorInfoW(hMon, ref mi) ? mi.rcWork : new Win32.RECT(0, 0, 1920, 1040);

        _panelPixelW = PanelDipW;
        _panelPixelH = PanelDipH;

        try
        {
            _panelHwnd = Win32.CreateWindowExW(
                Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE,
                PanelClassName,
                "SnapVault Scroll Control",
                Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN,
                work.Left + 8, work.Top + 8, _panelPixelW, _panelPixelH,
                0, 0, hInstance, 0);

            if (_panelHwnd == 0)
            {
                throw new InvalidOperationException($"Failed to create ScrollCaptureSession panel (error {Marshal.GetLastWin32Error()}).");
            }

            uint dpi = Win32.GetDpiForWindow(_panelHwnd);
            _panelDpi = dpi >= 96 ? dpi : 96f;
            float scale = _panelDpi / 96f;
            _panelPixelW = (int)MathF.Round(PanelDipW * scale);
            _panelPixelH = (int)MathF.Round(PanelDipH * scale);

            const int gap = 10;
            const int margin = 8;
            int minX = work.Left + margin;
            int maxX = Math.Max(minX, work.Right - _panelPixelW - margin);
            int minY = work.Top + margin;
            int maxY = Math.Max(minY, work.Bottom - _panelPixelH - margin);
            int centeredX = Math.Clamp(_region.Left + (_region.Width - _panelPixelW) / 2, minX, maxX);
            int centeredY = Math.Clamp(_region.Top + (_region.Height - _panelPixelH) / 2, minY, maxY);

            int px, py;
            if (_region.Bottom + gap + _panelPixelH <= work.Bottom - margin)
            {
                px = centeredX;
                py = _region.Bottom + gap;
            }
            else if (_region.Top - gap - _panelPixelH >= work.Top + margin)
            {
                px = centeredX;
                py = _region.Top - gap - _panelPixelH;
            }
            else if (_region.Right + gap + _panelPixelW <= work.Right - margin)
            {
                px = _region.Right + gap;
                py = centeredY;
            }
            else if (_region.Left - gap - _panelPixelW >= work.Left + margin)
            {
                px = _region.Left - gap - _panelPixelW;
                py = centeredY;
            }
            else
            {
                px = centeredX;
                py = Math.Clamp(_region.Bottom - _panelPixelH - margin, minY, maxY);
            }

            Win32.SetWindowPos(_panelHwnd, Win32.HWND_TOPMOST, px, py, _panelPixelW, _panelPixelH, Win32.SWP_NOACTIVATE);

            DwmBackdrop.EnableAcrylic(_panelHwnd, darkMode: true, roundedCorners: true);
            Win32.SetWindowDisplayAffinity(_panelHwnd, Win32.WDA_EXCLUDEFROMCAPTURE);

            CreatePanelResources();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static void EnsureClassesRegistered(nint hInstance)
    {
        if (s_classesRegistered) return;

        fixed (char* borderCls = BorderClassName)
        fixed (char* panelCls = PanelClassName)
        {
            var wcBorder = new Win32.WNDCLASSEXW
            {
                cbSize = (uint)sizeof(Win32.WNDCLASSEXW),
                lpfnWndProc = s_borderWndProcPtr,
                hInstance = hInstance,
                lpszClassName = borderCls
            };
            Win32.RegisterClassExW(&wcBorder);

            var wcPanel = new Win32.WNDCLASSEXW
            {
                cbSize = (uint)sizeof(Win32.WNDCLASSEXW),
                lpfnWndProc = s_panelWndProcPtr,
                hInstance = hInstance,
                hCursor = Win32.LoadCursorW(0, Win32.IDC_ARROW),
                lpszClassName = panelCls
            };
            Win32.RegisterClassExW(&wcPanel);
            s_classesRegistered = true;
        }
    }

    private static nint StaticBorderWndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            if (msg == Win32.WM_PAINT)
            {
                Win32.BeginPaint(hWnd, out Win32.PAINTSTRUCT ps);
                try
                {
                    Win32.GetClientRect(hWnd, out Win32.RECT rc);
                    nint blueBrush = CreateSolidBrush(0x00F6823Bu); // #3B82F6 in COLORREF (0x00BBGGRR)
                    try
                    {
                        if (blueBrush != 0)
                        {
                            FillRect(ps.hdc, ref rc, blueBrush);
                        }
                    }
                    finally
                    {
                        if (blueBrush != 0) Win32.DeleteObject(blueBrush);
                    }
                }
                finally
                {
                    Win32.EndPaint(hWnd, ref ps);
                }
                return 0;
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("ScrollCapture", $"StaticBorderWndProc(msg=0x{msg:X})", ex);
        }

        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static nint StaticPanelWndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            ScrollCaptureSession? inst = s_activeInstance;
            if (inst is not null && (inst._panelHwnd == 0 || inst._panelHwnd == hWnd))
            {
                return inst.HandlePanelMessage(hWnd, msg, wParam, lParam);
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("ScrollCapture", $"StaticPanelWndProc(msg=0x{msg:X})", ex);
        }
        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private nint HandlePanelMessage(nint hWnd, uint msg, nuint wParam, nint lParam)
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
                    RenderPanel();
                }
                finally
                {
                    Win32.EndPaint(hWnd, ref ps);
                }
                return 0;
            }

            case Win32.WM_LBUTTONDOWN:
                OnPanelClick(lParam);
                return 0;

            case Win32.WM_TIMER:
                if (wParam == CaptureTimerId && !_finished)
                {
                    OnCaptureTimerTick();
                }
                return 0;

            case Win32.WM_CLOSE:
                Finish(confirmed: false);
                return 0;

            case Win32.WM_DESTROY:
                Win32.KillTimer(hWnd, CaptureTimerId);
                _panelHwnd = 0;
                if (ReferenceEquals(s_activeInstance, this))
                {
                    s_activeInstance = null;
                }
                return 0;

            default:
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private void OnPanelClick(nint lParam)
    {
        int px = (short)(lParam.ToInt64() & 0xFFFF);
        int py = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        float scale = Math.Max(96f, _panelDpi) / 96f;
        float x = px / scale;
        float y = py / scale;

        if (Contains(_modeBtnRect, x, y))
        {
            _autoScroll = !_autoScroll;
            _noMovementStreak = 0;
            Win32.SetTimer(_panelHwnd, CaptureTimerId, _autoScroll ? AutoIntervalMs : ManualIntervalMs, 0);
            ActionFeedbackHub.Notify(
                FeedbackLevel.Info,
                _autoScroll ? "已切换：自动滚动拼接" : "已切换：手动滚动拼接",
                _autoScroll ? "程序将自动向下滚动" : "请手动滚动目标窗口，完成后点「完成」",
                key: "scroll-capture");
            Win32.InvalidateRect(_panelHwnd, null, false);
            return;
        }

        if (Contains(_doneBtnRect, x, y))
        {
            Finish(confirmed: true);
            return;
        }

        if (Contains(_cancelBtnRect, x, y))
        {
            Finish(confirmed: false);
        }
    }

    private void OnCaptureTimerTick()
    {
        if ((Win32.GetAsyncKeyState((int)Win32.VK_ESCAPE) & 0x8000) != 0)
        {
            Finish(confirmed: false);
            return;
        }

        if ((Win32.GetAsyncKeyState((int)Win32.VK_RETURN) & 0x8000) != 0 ||
            (Win32.GetAsyncKeyState((int)Win32.VK_SPACE) & 0x8000) != 0)
        {
            Finish(confirmed: true);
            return;
        }

        bool cursorInsideRegion = Win32.GetCursorPos(out Win32.POINT cur) && _region.Contains(cur.X, cur.Y);
        if (_autoScroll && !cursorInsideRegion)
        {
            ScrollStitchStepResult passiveStep = CaptureAndStitchFrame(forceFresh: true);
            if (passiveStep.Status == ScrollStitchStatus.MaxHeightReached)
            {
                Finish(confirmed: true);
                return;
            }

            bool overPanel = _panelHwnd != 0 &&
                             Win32.GetWindowRect(_panelHwnd, out Win32.RECT panelRc) &&
                             panelRc.Contains(cur.X, cur.Y);
            _statusHint = overPanel ? string.Empty : "移回选区继续";
            Win32.InvalidateRect(_panelHwnd, null, false);
            return;
        }

        ScrollStitchStepResult step = CaptureAndStitchFrame(forceFresh: true);
        if (step.Status == ScrollStitchStatus.MaxHeightReached)
        {
            Finish(confirmed: true);
            return;
        }

        if (step.Status == ScrollStitchStatus.Stitched)
        {
            _noMovementStreak = 0;
            _overlapFailStreak = 0;
            _statusHint = string.Empty;

            if (!_hasLoggedFirstStitch || step.FrameCount % 5 == 0)
            {
                _hasLoggedFirstStitch = true;
                DiagnosticsLog.Info(
                    "ScrollCapture",
                    $"Stitched: frames={step.FrameCount}, dy={step.DeltaY}, totalH={step.TotalHeight}, stickyTop={step.StickyTop}, stickyBot={step.StickyBottom}, err={step.MatchError:F2}");
            }

            if (_autoScroll)
            {
                if (step.DeltaY > _region.Height * 0.55 && Math.Abs(_wheelDelta) > 60)
                {
                    _wheelDelta = -Math.Max(60, Math.Abs(_wheelDelta) * 2 / 3);
                }
                SendMouseWheelDown(_wheelDelta);
            }
        }
        else if (step.Status == ScrollStitchStatus.NoMovement)
        {
            if (_autoScroll)
            {
                if (Math.Abs(_wheelDelta) < 120)
                {
                    _wheelDelta = -120;
                    DiagnosticsLog.Info("ScrollCapture", $"NoMovement with small delta; bumping wheelDelta={_wheelDelta}");
                    SendMouseWheelDown(_wheelDelta);
                }
                else
                {
                    _noMovementStreak++;
                    if (_noMovementStreak >= 5)
                    {
                        DiagnosticsLog.Info("ScrollCapture", $"Reached bottom after {_noMovementStreak} NoMovement ticks (frames={_stitcher.FrameCount}, totalH={_stitcher.TotalHeight})");
                        Finish(confirmed: true);
                        return;
                    }
                    SendMouseWheelDown(_wheelDelta);
                }
            }
        }
        else if (step.Status == ScrollStitchStatus.OverlapNotFound)
        {
            _overlapFailStreak++;
            DiagnosticsLog.Info(
                "ScrollCapture",
                $"OverlapNotFound streak={_overlapFailStreak}: err={step.MatchError:F2}, wheelDelta={_wheelDelta}, frames={step.FrameCount}");

            if (_autoScroll)
            {
                if (_overlapFailStreak >= 4)
                {
                    _autoScroll = false;
                    _noMovementStreak = 0;
                    _statusHint = "请慢速手动滚动";
                    Win32.SetTimer(_panelHwnd, CaptureTimerId, ManualIntervalMs, 0);
                    ActionFeedbackHub.Notify(
                        FeedbackLevel.Warning,
                        "自动滚动步幅过大，已切为手动",
                        "请慢速滚动目标窗口，完成后按 Enter 或点「完成」",
                        key: "scroll-capture");
                }
                else
                {
                    SendMouseWheelDown(Math.Abs(_wheelDelta));
                    _wheelDelta = -Math.Max(30, Math.Abs(_wheelDelta) / 2);
                    _statusHint = "自动减速中…";
                }
            }
            else
            {
                _statusHint = "滚太快，请略回滚";
            }
        }

        Win32.InvalidateRect(_panelHwnd, null, false);
    }

    private ScrollStitchStepResult CaptureAndStitchFrame(bool forceFresh)
    {
        try
        {
            using CapturedScreen screen = _capturer.CaptureAllMonitors(forceFreshFrame: forceFresh);
            byte[] crop = screen.CropBgra(_region, out int cw, out int ch);
            if (cw == _stitcher.Width && ch == _stitcher.FrameHeight && crop.Length >= cw * ch * 4)
            {
                return _stitcher.AddFrame(crop);
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Info("ScrollCapture", $"CaptureAndStitchFrame exception: {ex.Message}");
        }
        return new ScrollStitchStepResult(ScrollStitchStatus.OverlapNotFound, 0, _stitcher.StickyTop, _stitcher.StickyBottom, _stitcher.TotalHeight, _stitcher.FrameCount, float.MaxValue);
    }

    private static void SendMouseWheelDown(int delta)
    {
        var input = new Win32.INPUT
        {
            type = Win32.INPUT_MOUSE,
            mi = new Win32.MOUSEINPUT
            {
                dx = 0,
                dy = 0,
                mouseData = unchecked((uint)delta),
                dwFlags = Win32.MOUSEEVENTF_WHEEL,
                time = 0,
                dwExtraInfo = 0
            }
        };
        uint sent = Win32.SendInput(1, &input, sizeof(Win32.INPUT));
        if (sent == 0)
        {
            DiagnosticsLog.Info("ScrollCapture", $"SendInput wheel delta={delta} failed (err={Marshal.GetLastWin32Error()})");
        }
    }

    private void Finish(bool confirmed)
    {
        if (_finished) return;
        _finished = true;

        if (_panelHwnd != 0)
        {
            Win32.KillTimer(_panelHwnd, CaptureTimerId);
        }

        byte[]? finalBgra = null;
        int w = 0;
        int h = 0;
        if (confirmed && _stitcher.BuildFinalImage(out byte[] built, out w, out h))
        {
            finalBgra = built;
        }
        else
        {
            confirmed = false;
        }

        var result = new ScrollCaptureResult(
            confirmed,
            _region,
            finalBgra,
            w,
            h,
            _stitcher.FrameCount,
            _stitcher.StickyTop,
            _stitcher.StickyBottom);

        DiagnosticsLog.Info(
            "ScrollCapture",
            $"Finish: confirmed={confirmed}, size={w}x{h}, frames={_stitcher.FrameCount}, stickyTop={_stitcher.StickyTop}, stickyBot={_stitcher.StickyBottom}");

        Dispose();
        _onCompleted(result);
    }

    private void RenderPanel()
    {
        if (_panelRt is null) return;

        _panelRt.BeginDraw();
        try
        {
            _panelRt.Clear(new Color4(0f, 0f, 0f, 0f));
            var fullRr = new RoundedRectangle(new RectangleF(0.5f, 0.5f, PanelDipW - 1f, PanelDipH - 1f), 10f, 10f);
            _panelRt.FillRoundedRectangle(fullRr, _bgBrush!);
            _panelRt.DrawRoundedRectangle(fullRr, _borderBrush!, 1.0f, null!);

            string stickyNote = _stitcher.StickyTop > 0 ? $" · 吸顶-{_stitcher.StickyTop}px" : string.Empty;
            string status = !string.IsNullOrEmpty(_statusHint)
                ? $"长截图 {_stitcher.TotalHeight}px · {_statusHint}"
                : $"长截图 {_stitcher.TotalHeight}px{stickyNote}";
            _panelRt.DrawText(status, _textFormat!, new Rect(10f, 10f, 168f, 18f), _textBrush!);

            _modeBtnRect = new RawRectF(178f, 7f, 224f, PanelDipH - 7f);
            _doneBtnRect = new RawRectF(230f, 7f, 282f, PanelDipH - 7f);
            _cancelBtnRect = new RawRectF(288f, 7f, 334f, PanelDipH - 7f);

            _panelRt.FillRoundedRectangle(
                new RoundedRectangle(new RectangleF(_modeBtnRect.Left, _modeBtnRect.Top, 46f, 24f), 6f, 6f),
                _autoScroll ? _amberBrush! : _blueBrush!);
            _panelRt.DrawText(_autoScroll ? "自动" : "手动", _textFormat!, new Rect(_modeBtnRect.Left + 10f, 10f, 32f, 18f), _whiteBrush!);

            _panelRt.FillRoundedRectangle(
                new RoundedRectangle(new RectangleF(_doneBtnRect.Left, _doneBtnRect.Top, 52f, 24f), 6f, 6f),
                _greenBrush!);
            _panelRt.DrawText("完成", _textFormat!, new Rect(_doneBtnRect.Left + 12f, 10f, 34f, 18f), _whiteBrush!);

            _panelRt.FillRoundedRectangle(
                new RoundedRectangle(new RectangleF(_cancelBtnRect.Left, _cancelBtnRect.Top, 46f, 24f), 6f, 6f),
                _roseBrush!);
            _panelRt.DrawText("取消", _textFormat!, new Rect(_cancelBtnRect.Left + 10f, 10f, 32f, 18f), _whiteBrush!);
        }
        finally
        {
            _panelRt.EndDraw();
        }
    }

    private void CreatePanelResources()
    {
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory>();
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();

        var rtProps = new RenderTargetProperties(
            RenderTargetType.Default,
            new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            _panelDpi,
            _panelDpi,
            RenderTargetUsage.None,
            Vortice.Direct2D1.FeatureLevel.Default);
        var hwndProps = new HwndRenderTargetProperties
        {
            Hwnd = _panelHwnd,
            PixelSize = new SizeI(_panelPixelW, _panelPixelH),
            PresentOptions = PresentOptions.Immediately
        };

        _panelRt = _d2dFactory.CreateHwndRenderTarget(rtProps, hwndProps);
        _bgBrush = _panelRt.CreateSolidColorBrush(new Color4(0.06f, 0.08f, 0.12f, 0.84f));
        _borderBrush = _panelRt.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 0.18f));
        _textBrush = _panelRt.CreateSolidColorBrush(new Color4(0.945f, 0.961f, 0.976f, 1.0f));
        _blueBrush = _panelRt.CreateSolidColorBrush(new Color4(0.231f, 0.510f, 0.965f, 0.82f));
        _amberBrush = _panelRt.CreateSolidColorBrush(new Color4(0.961f, 0.620f, 0.043f, 0.82f));
        _greenBrush = _panelRt.CreateSolidColorBrush(new Color4(0.063f, 0.725f, 0.506f, 0.90f));
        _roseBrush = _panelRt.CreateSolidColorBrush(new Color4(0.957f, 0.247f, 0.369f, 0.78f));
        _whiteBrush = _panelRt.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 1.0f));
        _textFormat = _dwriteFactory.CreateTextFormat("Segoe UI", null, FontWeight.SemiBold, Vortice.DirectWrite.FontStyle.Normal, Vortice.DirectWrite.FontStretch.Normal, 11.0f, "zh-CN");
    }

    private static bool Contains(RawRectF r, float x, float y) =>
        x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom;

    [DllImport("gdi32.dll")]
    private static extern nint CreateSolidBrush(uint crColor);

    [DllImport("user32.dll")]
    private static extern int FillRect(nint hDC, ref Win32.RECT lprc, nint hbr);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _finished = true;

        if (_panelHwnd != 0)
        {
            Win32.KillTimer(_panelHwnd, CaptureTimerId);
            Win32.DestroyWindow(_panelHwnd);
            _panelHwnd = 0;
        }

        if (_borderHwnd != 0)
        {
            Win32.DestroyWindow(_borderHwnd);
            _borderHwnd = 0;
        }

        if (ReferenceEquals(s_activeInstance, this))
        {
            s_activeInstance = null;
        }

        _textFormat?.Dispose();
        _whiteBrush?.Dispose();
        _roseBrush?.Dispose();
        _greenBrush?.Dispose();
        _amberBrush?.Dispose();
        _blueBrush?.Dispose();
        _textBrush?.Dispose();
        _borderBrush?.Dispose();
        _bgBrush?.Dispose();
        _panelRt?.Dispose();
        _dwriteFactory?.Dispose();
        _d2dFactory?.Dispose();
    }
}
