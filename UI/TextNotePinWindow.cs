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

internal sealed unsafe class TextNotePinWindow : IDisposable
{
    private const string WindowClassName = "SnapVault_TextNotePin";
    private const float HeaderHeight = 30f;
    private const float BodyPadX = 12f;
    private const float BodyPadY = 10f;

    private const uint CmdCopyText = 6301;
    private const uint CmdTintSlate = 6302;
    private const uint CmdTintAmber = 6303;
    private const uint CmdTintBlue = 6304;
    private const uint CmdTintEmerald = 6305;
    private const uint CmdResetFontSize = 6306;
    private const uint CmdOpacity100 = 6307;
    private const uint CmdOpacity80 = 6308;
    private const uint CmdOpacity60 = 6309;
    private const uint CmdCloseNote = 6310;

    // Strong static delegate reference so GC never collects WndProc.
    private static readonly Win32.WndProcDelegate s_wndProc = StaticWndProc;
    private static readonly nint s_wndProcPtr = Marshal.GetFunctionPointerForDelegate(s_wndProc);
    private static readonly Dictionary<nint, TextNotePinWindow> s_instances = new();
    private static readonly object s_instancesLock = new();
    private static TextNotePinWindow? s_creatingInstance;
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

    private readonly string _text;
    private nint _hwnd;
    private float _dpi = 96f;
    private int _winX;
    private int _winY;
    private int _clientPixelW;
    private int _clientPixelH;
    private float _dipW = 280f;
    private float _dipH = 160f;
    private float _fontSize = 12.5f;
    private float _opacity = 1.0f;
    private int _tintIndex; // 0: Slate, 1: Amber, 2: Blue, 3: Emerald
    private float _scrollY;
    private float _maxScrollY;
    private bool _closed;
    private bool _disposed;

    // Drag state
    private bool _isDragging;
    private Win32.POINT _dragStartScreenPt;
    private int _dragOrigWinX;
    private int _dragOrigWinY;

    // Header hit rects (DIP)
    private readonly RawRectF[] _tintDotRects = new RawRectF[4];
    private RawRectF _copyBtnRect;
    private RawRectF _closeBtnRect;
    private string _toastText = string.Empty;
    private long _toastExpireTick;

    // Direct2D / DirectWrite resources
    private ID2D1Factory? _d2dFactory;
    private IDWriteFactory? _dwriteFactory;
    private ID2D1HwndRenderTarget? _renderTarget;
    private ID2D1SolidColorBrush? _acrylicBaseBrush;
    private ID2D1SolidColorBrush? _headerBgBrush;
    private ID2D1SolidColorBrush? _dividerBrush;
    private ID2D1SolidColorBrush? _textBrush;
    private ID2D1SolidColorBrush? _mutedBrush;
    private ID2D1SolidColorBrush? _whiteBrush;
    private ID2D1SolidColorBrush? _tintOverlayBrush;
    private ID2D1SolidColorBrush? _slateDotBrush;
    private ID2D1SolidColorBrush? _amberDotBrush;
    private ID2D1SolidColorBrush? _blueDotBrush;
    private ID2D1SolidColorBrush? _emeraldDotBrush;
    private ID2D1SolidColorBrush? _toastBgBrush;
    private IDWriteTextFormat? _headerFormat;
    private IDWriteTextFormat? _bodyFormat;
    private IDWriteTextLayout? _bodyLayout;

    internal float FontSize => _fontSize;
    internal int TintIndex => _tintIndex;
    internal float Opacity => _opacity;
    internal bool IsDragging => _isDragging;

    internal TextNotePinWindow(string text, int tintIndex = 0)
    {
        _text = string.IsNullOrEmpty(text) ? "空便签" : text.Replace("\r\n", "\n");
        _tintIndex = Math.Clamp(tintIndex, 0, 3);
        ComputeInitialPlacement();
    }

    internal static void DisposeAll()
    {
        List<TextNotePinWindow> snapshot;
        lock (s_instancesLock)
        {
            snapshot = [.. s_instances.Values];
        }

        foreach (TextNotePinWindow note in snapshot)
        {
            note.Dispose();
        }
    }

    internal void Show()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        MemoryTrimmer.CancelScheduledTrim();

        EnsureWindowCreated();
        RebuildBodyLayoutAndAdaptHeight();

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetWindowPos(
            _hwnd,
            Win32.HWND_TOPMOST,
            _winX,
            _winY,
            _clientPixelW,
            _clientPixelH,
            Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void ComputeInitialPlacement()
    {
        Win32.GetCursorPos(out Win32.POINT pt);
        nint hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = (uint)sizeof(Win32.MONITORINFO) };
        Win32.RECT work = Win32.GetMonitorInfoW(hMon, ref mi)
            ? mi.rcWork
            : new Win32.RECT(0, 0, 1920, 1040);

        int lineCount = 1;
        int maxLineLen = 0;
        int curLen = 0;
        for (int i = 0; i < _text.Length; i++)
        {
            if (_text[i] == '\n')
            {
                lineCount++;
                if (curLen > maxLineLen) maxLineLen = curLen;
                curLen = 0;
            }
            else
            {
                curLen++;
            }
        }
        if (curLen > maxLineLen) maxLineLen = curLen;

        _dipW = Math.Clamp(maxLineLen * 7.8f + 44f, 260f, 440f);
        _dipH = Math.Clamp(HeaderHeight + BodyPadY * 2 + lineCount * 20f, 120f, 480f);

        int offset = (ActiveCount % 5) * 24;
        _clientPixelW = (int)MathF.Round(_dipW);
        _clientPixelH = (int)MathF.Round(_dipH);
        _winX = Math.Clamp(work.Left + 140 + offset, work.Left + 12, Math.Max(work.Left + 12, work.Right - _clientPixelW - 12));
        _winY = Math.Clamp(work.Top + 120 + offset, work.Top + 12, Math.Max(work.Top + 12, work.Bottom - _clientPixelH - 12));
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
                "SnapVault Note",
                Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN,
                _winX,
                _winY,
                _clientPixelW,
                _clientPixelH,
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
            throw new InvalidOperationException($"Failed to create TextNotePinWindow (error {Marshal.GetLastWin32Error()}).");
        }

        lock (s_instancesLock)
        {
            s_instances[_hwnd] = this;
        }

        uint dpiVal = Win32.GetDpiForWindow(_hwnd);
        _dpi = dpiVal >= 96 ? dpiVal : 96f;
        float scale = _dpi / 96f;
        _clientPixelW = (int)MathF.Round(_dipW * scale);
        _clientPixelH = (int)MathF.Round(_dipH * scale);

        Win32.GetCursorPos(out Win32.POINT pt);
        nint hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = (uint)sizeof(Win32.MONITORINFO) };
        Win32.RECT work = Win32.GetMonitorInfoW(hMon, ref mi)
            ? mi.rcWork
            : new Win32.RECT(0, 0, 1920, 1040);
        int margin = (int)MathF.Round(12f * scale);
        _winX = Math.Clamp(_winX, work.Left + margin, Math.Max(work.Left + margin, work.Right - _clientPixelW - margin));
        _winY = Math.Clamp(_winY, work.Top + margin, Math.Max(work.Top + margin, work.Bottom - _clientPixelH - margin));

        DwmBackdrop.EnableAcrylic(_hwnd, darkMode: true, roundedCorners: true);
        if (_opacity < 0.995f)
        {
            DwmBackdrop.SetWindowOpacityPercent(_hwnd, _opacity, restoreAcrylicWhenOpaque: true);
        }
        ApplyTintBorderColor();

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
            TextNotePinWindow? instance = null;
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
            DiagnosticsLog.Error("TextNotePin", $"StaticWndProc(msg=0x{msg:X})", ex);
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
                _clientPixelW = Math.Max(1, (int)(lParam.ToInt64() & 0xFFFF));
                _clientPixelH = Math.Max(1, (int)((lParam.ToInt64() >> 16) & 0xFFFF));
                _renderTarget?.Resize(new SizeI(_clientPixelW, _clientPixelH));
                return 0;

            case Win32.WM_DPICHANGED:
                _dpi = (float)(wParam & 0xFFFF);
                if (_dpi < 96f) _dpi = 96f;
                _renderTarget?.SetDpi(_dpi, _dpi);
                RebuildBodyLayoutAndAdaptHeight();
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
                OnMouseMove(wParam);
                return 0;

            case Win32.WM_LBUTTONDOWN:
                OnLeftButtonDown(lParam);
                return 0;

            case Win32.WM_LBUTTONUP:
                CancelDrag();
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

    private void OnMouseMove(nuint wParam)
    {
        if (!_isDragging) return;

        // Strict anti-sticking guard: verify logical primary button state (paired with WM_KILLFOCUS/WM_CAPTURECHANGED/WM_CANCELMODE).
        bool leftDown = (wParam & Win32.MK_LBUTTON) != 0;
        if (!leftDown)
        {
            CancelDrag();
            return;
        }

        if (Win32.GetCursorPos(out Win32.POINT curPt))
        {
            int nx = _dragOrigWinX + (curPt.X - _dragStartScreenPt.X);
            int ny = _dragOrigWinY + (curPt.Y - _dragStartScreenPt.Y);
            if (nx != _winX || ny != _winY)
            {
                _winX = nx;
                _winY = ny;
                Win32.SetWindowPos(_hwnd, 0, _winX, _winY, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
            }
        }
    }

    private void OnLeftButtonDown(nint lParam)
    {
        Win32.SetFocus(_hwnd);
        GetClientDipPoint(lParam, out float x, out float y);

        for (int i = 0; i < _tintDotRects.Length; i++)
        {
            if (Contains(_tintDotRects[i], x, y))
            {
                SetTintIndex(i);
                return;
            }
        }

        if (Contains(_copyBtnRect, x, y))
        {
            CopyTextToClipboard();
            return;
        }

        if (Contains(_closeBtnRect, x, y))
        {
            CloseAndDispose();
            return;
        }

        _isDragging = true;
        Win32.GetCursorPos(out _dragStartScreenPt);
        _dragOrigWinX = _winX;
        _dragOrigWinY = _winY;
        Win32.SetCapture(_hwnd);
    }

    private void OnLeftButtonDoubleClick(nint lParam)
    {
        GetClientDipPoint(lParam, out float x, out float y);
        for (int i = 0; i < _tintDotRects.Length; i++)
        {
            if (Contains(_tintDotRects[i], x, y)) return;
        }
        if (Contains(_copyBtnRect, x, y) || Contains(_closeBtnRect, x, y))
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
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdCopyText, "复制文字\tCtrl+C");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_tintIndex == 0 ? Win32.MF_CHECKED : Win32.MF_UNCHECKED), CmdTintSlate, "主题：默认灰 (Slate)");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_tintIndex == 1 ? Win32.MF_CHECKED : Win32.MF_UNCHECKED), CmdTintAmber, "主题：琥珀 (Amber)");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_tintIndex == 2 ? Win32.MF_CHECKED : Win32.MF_UNCHECKED), CmdTintBlue, "主题：海蓝 (Blue)");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_tintIndex == 3 ? Win32.MF_CHECKED : Win32.MF_UNCHECKED), CmdTintEmerald, "主题：翡翠 (Emerald)");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdResetFontSize, "还原字号 (12.5px)");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_opacity >= 0.98f ? Win32.MF_CHECKED : Win32.MF_UNCHECKED), CmdOpacity100, "不透明度 100%");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (MathF.Abs(_opacity - 0.80f) < 0.04f ? Win32.MF_CHECKED : Win32.MF_UNCHECKED), CmdOpacity80, "不透明度 80%");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (MathF.Abs(_opacity - 0.60f) < 0.04f ? Win32.MF_CHECKED : Win32.MF_UNCHECKED), CmdOpacity60, "不透明度 60%");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, 0, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, CmdCloseNote, "关闭便签\tEsc");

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
                case CmdCopyText:
                    CopyTextToClipboard();
                    break;
                case CmdTintSlate:
                    SetTintIndex(0);
                    break;
                case CmdTintAmber:
                    SetTintIndex(1);
                    break;
                case CmdTintBlue:
                    SetTintIndex(2);
                    break;
                case CmdTintEmerald:
                    SetTintIndex(3);
                    break;
                case CmdResetFontSize:
                    SetFontSize(12.5f);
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
                case CmdCloseNote:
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

        bool shiftDown = (Win32.GetAsyncKeyState((int)Win32.VK_SHIFT) & 0x8000) != 0;
        if (!shiftDown && _maxScrollY > 0f)
        {
            _scrollY = Math.Clamp(_scrollY - (delta > 0 ? 28f : -28f), 0f, _maxScrollY);
            Win32.InvalidateRect(_hwnd, null, false);
            return;
        }

        SetFontSize(_fontSize + (delta > 0 ? 1.0f : -1.0f));
    }

    private void SetOpacity(float nextOpacity)
    {
        _opacity = Math.Clamp(nextOpacity, 0.30f, 1.0f);
        if (_hwnd != 0)
        {
            DwmBackdrop.SetWindowOpacityPercent(_hwnd, _opacity, restoreAcrylicWhenOpaque: true);
            string opacityPct = $"{MathF.Round(_opacity * 100f):0}%";
            ShowToast($"不透明度 {opacityPct}");
            ActionFeedbackHub.Notify(FeedbackLevel.Info, "便签不透明度", $"当前 {opacityPct}", key: "note-adjust");
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private void OnKeyDown(uint vk)
    {
        bool ctrlDown = (Win32.GetAsyncKeyState((int)Win32.VK_CONTROL) & 0x8000) != 0;
        if (ctrlDown && vk == Win32.VK_C)
        {
            CopyTextToClipboard();
            return;
        }

        switch (vk)
        {
            case Win32.VK_ESCAPE:
                CloseAndDispose();
                break;
            case Win32.VK_DOWN:
            case Win32.VK_NEXT:
                _scrollY = Math.Clamp(_scrollY + 28f, 0f, _maxScrollY);
                Win32.InvalidateRect(_hwnd, null, false);
                break;
            case Win32.VK_UP:
            case Win32.VK_PRIOR:
                _scrollY = Math.Clamp(_scrollY - 28f, 0f, _maxScrollY);
                Win32.InvalidateRect(_hwnd, null, false);
                break;
            case Win32.VK_OEM_PLUS:
                SetFontSize(_fontSize + 1.0f);
                break;
            case Win32.VK_OEM_MINUS:
                SetFontSize(_fontSize - 1.0f);
                break;
        }
    }

    internal void SetTintIndex(int index)
    {
        _tintIndex = Math.Clamp(index, 0, 3);
        if (_tintOverlayBrush is not null)
        {
            _tintOverlayBrush.Color = GetTintOverlayColor(_tintIndex);
        }
        ApplyTintBorderColor();
        string tintName = _tintIndex switch
        {
            1 => "暖琥珀",
            2 => "海蔚蓝",
            3 => "翡翠绿",
            _ => "极简灰"
        };
        ActionFeedbackHub.Notify(FeedbackLevel.Info, "便签配色已切换", tintName, key: "note-adjust");
        if (_hwnd != 0)
        {
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    internal void SetFontSize(float nextSize)
    {
        float clamped = Math.Clamp(nextSize, 10f, 28f);
        if (MathF.Abs(clamped - _fontSize) < 0.01f) return;
        _fontSize = clamped;

        RebuildBodyLayoutAndAdaptHeight();
        ShowToast($"字号 {_fontSize:0}px");
        ActionFeedbackHub.Notify(FeedbackLevel.Info, "便签字号", $"当前 {_fontSize:0}px", key: "note-adjust");
        if (_hwnd != 0)
        {
            Win32.InvalidateRect(_hwnd, null, false);
        }
    }

    private void RebuildBodyLayoutAndAdaptHeight()
    {
        if (_dwriteFactory is null) return;

        _bodyFormat?.Dispose();
        _bodyFormat = _dwriteFactory.CreateTextFormat(
            "Segoe UI",
            null,
            FontWeight.Normal,
            Vortice.DirectWrite.FontStyle.Normal,
            FontStretch.Normal,
            _fontSize,
            "zh-CN");

        float maxTextW = Math.Max(120f, _dipW - BodyPadX * 2f);
        _bodyLayout?.Dispose();
        _bodyLayout = _dwriteFactory.CreateTextLayout(_text, _bodyFormat, maxTextW, 4096f);

        var metrics = _bodyLayout.Metrics;
        float desiredH = Math.Clamp(HeaderHeight + BodyPadY * 2f + metrics.Height + 6f, 120f, 560f);
        float contentH = metrics.Height + BodyPadY * 2f;
        float viewportH = Math.Max(40f, desiredH - HeaderHeight);
        _maxScrollY = Math.Max(0f, contentH - viewportH);
        _scrollY = Math.Clamp(_scrollY, 0f, _maxScrollY);

        if (MathF.Abs(desiredH - _dipH) >= 2f)
        {
            _dipH = desiredH;
            float scale = Math.Max(96f, _dpi) / 96f;
            _clientPixelW = Math.Max(160, (int)MathF.Round(_dipW * scale));
            _clientPixelH = Math.Max(96, (int)MathF.Round(_dipH * scale));
            if (_hwnd != 0)
            {
                Win32.SetWindowPos(_hwnd, 0, _winX, _winY, _clientPixelW, _clientPixelH, Win32.SWP_NOMOVE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                _renderTarget?.Resize(new SizeI(_clientPixelW, _clientPixelH));
            }
        }
    }

    private void Render()
    {
        if (_renderTarget is null || _dipW <= 0 || _dipH <= 0) return;

        _renderTarget.BeginDraw();
        try
        {
            // Translucent dark base so Win11 DWM Acrylic shines through cleanly
            _renderTarget.Clear(new Color4(0f, 0f, 0f, 0f));
            _renderTarget.FillRectangle(new RawRectF(0, 0, _dipW, _dipH), _acrylicBaseBrush!);
            _renderTarget.FillRectangle(new RawRectF(0, HeaderHeight, _dipW, _dipH), _tintOverlayBrush!);

            // Header bar
            _renderTarget.FillRectangle(new RawRectF(0, 0, _dipW, HeaderHeight), _headerBgBrush!);
            _renderTarget.DrawLine(new Vector2(0, HeaderHeight), new Vector2(_dipW, HeaderHeight), _dividerBrush!, 1.0f, null);

            // 4 tint color dots on left
            float dotX = 12f;
            float dotCy = HeaderHeight * 0.5f;
            ID2D1SolidColorBrush[] dotBrushes = [_slateDotBrush!, _amberDotBrush!, _blueDotBrush!, _emeraldDotBrush!];
            for (int i = 0; i < 4; i++)
            {
                _tintDotRects[i] = new RawRectF(dotX - 6f, dotCy - 6f, dotX + 6f, dotCy + 6f);
                _renderTarget.FillEllipse(new Ellipse(new Vector2(dotX, dotCy), 4.5f, 4.5f), dotBrushes[i]);
                if (i == _tintIndex)
                {
                    _renderTarget.DrawEllipse(new Ellipse(new Vector2(dotX, dotCy), 6.2f, 6.2f), _whiteBrush!, 1.2f, null);
                }
                dotX += 15f;
            }

            _renderTarget.DrawText(
                $"毛玻璃便签 · {_fontSize:0}px",
                _headerFormat!,
                new Rect(dotX + 4f, 6f, Math.Max(40f, _dipW - dotX - 58f), 18f),
                _mutedBrush!);

            _copyBtnRect = new RawRectF(_dipW - 50f, 4f, _dipW - 28f, HeaderHeight - 4f);
            _closeBtnRect = new RawRectF(_dipW - 26f, 4f, _dipW - 4f, HeaderHeight - 4f);
            _renderTarget.DrawText("复制", _headerFormat!, new Rect(_copyBtnRect.Left, 7f, 24f, 16f), _mutedBrush!);
            _renderTarget.DrawText("✕", _headerFormat!, new Rect(_closeBtnRect.Left + 2f, 7f, 18f, 16f), _mutedBrush!);

            // Body text clipped below header
            if (_bodyLayout is not null)
            {
                _renderTarget.PushAxisAlignedClip(new RawRectF(0, HeaderHeight, _dipW, _dipH), AntialiasMode.Aliased);
                _renderTarget.DrawTextLayout(new Vector2(BodyPadX, HeaderHeight + BodyPadY - _scrollY), _bodyLayout, _textBrush!);
                _renderTarget.PopAxisAlignedClip();
            }

            if (Environment.TickCount64 < _toastExpireTick && !string.IsNullOrEmpty(_toastText))
            {
                float tw = Math.Clamp(_toastText.Length * 9f + 20f, 80f, _dipW - 24f);
                float tx = (_dipW - tw) * 0.5f;
                float ty = _dipH - 28f;
                var rr = new RoundedRectangle(new RectangleF(tx, ty, tw, 20f), 10f, 10f);
                _renderTarget.FillRoundedRectangle(rr, _toastBgBrush!);
                _renderTarget.DrawText(_toastText, _headerFormat!, new Rect(tx + 8f, ty + 2f, tw - 16f, 16f), _whiteBrush!);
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

    private void RecreateDirect2DResources()
    {
        _bodyLayout?.Dispose();
        _bodyLayout = null;
        _bodyFormat?.Dispose();
        _bodyFormat = null;
        _headerFormat?.Dispose();
        _headerFormat = null;
        _toastBgBrush?.Dispose();
        _toastBgBrush = null;
        _emeraldDotBrush?.Dispose();
        _emeraldDotBrush = null;
        _blueDotBrush?.Dispose();
        _blueDotBrush = null;
        _amberDotBrush?.Dispose();
        _amberDotBrush = null;
        _slateDotBrush?.Dispose();
        _slateDotBrush = null;
        _tintOverlayBrush?.Dispose();
        _tintOverlayBrush = null;
        _whiteBrush?.Dispose();
        _whiteBrush = null;
        _mutedBrush?.Dispose();
        _mutedBrush = null;
        _textBrush?.Dispose();
        _textBrush = null;
        _dividerBrush?.Dispose();
        _dividerBrush = null;
        _headerBgBrush?.Dispose();
        _headerBgBrush = null;
        _acrylicBaseBrush?.Dispose();
        _acrylicBaseBrush = null;
        _renderTarget?.Dispose();
        _renderTarget = null;
        _dwriteFactory?.Dispose();
        _dwriteFactory = null;
        _d2dFactory?.Dispose();
        _d2dFactory = null;

        if (_hwnd != 0 && !_closed && !_disposed)
        {
            CreateDirect2DResources();
            RebuildBodyLayoutAndAdaptHeight();
        }
    }

    private void CreateDirect2DResources()
    {
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory>();
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();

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
            PixelSize = new SizeI(Math.Max(1, _clientPixelW), Math.Max(1, _clientPixelH)),
            PresentOptions = PresentOptions.Immediately
        };

        _renderTarget = _d2dFactory.CreateHwndRenderTarget(rtProps, hwndProps);
        _acrylicBaseBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.082f, 0.098f, 0.137f, 0.68f));
        _headerBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 0.045f));
        _dividerBrush = _renderTarget.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 0.10f));
        _textBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.945f, 0.961f, 0.976f, 1.0f));
        _mutedBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.580f, 0.639f, 0.722f, 1.0f));
        _whiteBrush = _renderTarget.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 0.92f));
        _tintOverlayBrush = _renderTarget.CreateSolidColorBrush(GetTintOverlayColor(_tintIndex));
        _slateDotBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.580f, 0.639f, 0.722f, 1.0f));
        _amberDotBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.984f, 0.749f, 0.141f, 1.0f));
        _blueDotBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.376f, 0.647f, 0.980f, 1.0f));
        _emeraldDotBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.204f, 0.827f, 0.600f, 1.0f));
        _toastBgBrush = _renderTarget.CreateSolidColorBrush(new Color4(0.04f, 0.06f, 0.10f, 0.86f));

        _headerFormat = _dwriteFactory.CreateTextFormat("Segoe UI", null, FontWeight.Medium, Vortice.DirectWrite.FontStyle.Normal, Vortice.DirectWrite.FontStretch.Normal, 10.5f, "zh-CN");
    }

    private void ApplyTintBorderColor()
    {
        if (_hwnd == 0) return;
        uint borderBgr = _tintIndex switch
        {
            1 => 0x001E78B4u, // Amber
            2 => 0x00D87A3Bu, // Blue
            3 => 0x006CA322u, // Emerald
            _ => 0x004A3B33u  // Slate
        };
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_BORDER_COLOR, &borderBgr, sizeof(uint));
    }

    private static Color4 GetTintOverlayColor(int index) => index switch
    {
        1 => new Color4(0.961f, 0.620f, 0.043f, 0.14f), // Amber
        2 => new Color4(0.231f, 0.510f, 0.965f, 0.14f), // Blue
        3 => new Color4(0.063f, 0.725f, 0.506f, 0.14f), // Emerald
        _ => new Color4(0f, 0f, 0f, 0f)                 // Neutral slate
    };

    private void CopyTextToClipboard()
    {
        bool ok = CaptureOverlayWindow.CopyUnicodeTextToClipboard(_text);
        ShowToast(ok ? "已复制便签文字" : "复制失败");
        ActionFeedbackHub.Notify(
            ok ? FeedbackLevel.Success : FeedbackLevel.Error,
            ok ? "已复制便签文字" : "复制失败",
            ok ? $"共 {_text.Length} 字写入剪贴板" : "剪贴板被占用",
            key: "note-copy");
        Win32.InvalidateRect(_hwnd, null, false);
    }

    private void ShowToast(string msg)
    {
        _toastText = msg;
        _toastExpireTick = Environment.TickCount64 + 1400;
    }

    private void GetClientDipPoint(nint lParam, out float x, out float y)
    {
        int px = (short)(lParam.ToInt64() & 0xFFFF);
        int py = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        float scale = Math.Max(96f, _dpi) / 96f;
        x = px / scale;
        y = py / scale;
    }

    private static bool Contains(RawRectF r, float x, float y) =>
        x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom;

    internal void CancelDrag()
    {
        _isDragging = false;
        if (_hwnd != 0 && Win32.GetCapture() == _hwnd)
        {
            Win32.ReleaseCapture();
        }
    }

    private void CloseAndDispose()
    {
        if (_closed) return;
        _closed = true;
        Dispose();
        ActionFeedbackHub.Notify(FeedbackLevel.Info, "已关闭桌面便签", $"当前桌面剩余 {ActiveCount} 个便签", key: "note-close");
        MemoryTrimmer.ScheduleTrimAfterHide(delayMs: 2000);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _closed = true;

        CancelDrag();

        if (_hwnd != 0)
        {
            nint hwnd = _hwnd;
            lock (s_instancesLock)
            {
                s_instances.Remove(hwnd);
            }
            Win32.DestroyWindow(hwnd);
            _hwnd = 0;
        }

        _bodyLayout?.Dispose();
        _bodyFormat?.Dispose();
        _headerFormat?.Dispose();
        _toastBgBrush?.Dispose();
        _emeraldDotBrush?.Dispose();
        _blueDotBrush?.Dispose();
        _amberDotBrush?.Dispose();
        _slateDotBrush?.Dispose();
        _tintOverlayBrush?.Dispose();
        _whiteBrush?.Dispose();
        _mutedBrush?.Dispose();
        _textBrush?.Dispose();
        _dividerBrush?.Dispose();
        _headerBgBrush?.Dispose();
        _acrylicBaseBrush?.Dispose();
        _renderTarget?.Dispose();
        _dwriteFactory?.Dispose();
        _d2dFactory?.Dispose();
    }

    internal static bool RunPhase5SmokeTest(out string detail)
    {
        TextNotePinWindow? note = null;
        try
        {
            note = new TextNotePinWindow("SnapVault Phase 5 Acrylic Note\nLine 2: TSV & Diff Pin ready", tintIndex: 0);
            note.Show();
            note.Render();

            note.SetTintIndex(2);
            note.SetFontSize(16f);
            note.Render();

            note._isDragging = true;
            note.HandleMessage(note._hwnd, Win32.WM_KILLFOCUS, 0, 0);

            bool ok = note.TintIndex == 2 &&
                      MathF.Abs(note.FontSize - 16f) < 0.01f &&
                      !note.IsDragging &&
                      note._clientPixelW > 0 &&
                      note._clientPixelH > 0;
            detail = $"Size={note._clientPixelW}x{note._clientPixelH}, Tint={note.TintIndex}, Font={note.FontSize:0}px, AntiStick={!note.IsDragging}";
            return ok;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
        finally
        {
            note?.Dispose();
        }
    }
}
