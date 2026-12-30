using System.Diagnostics;
using System.Runtime.InteropServices;
using SnapVault.Native;

namespace SnapVault.Capture;

internal sealed class CachedWindow
{
    internal nint Hwnd { get; }
    internal Win32.RECT Bounds { get; }
    internal IReadOnlyList<Win32.RECT> ControlRects { get; }
    internal string Title { get; }

    internal CachedWindow(nint hwnd, Win32.RECT bounds, IReadOnlyList<Win32.RECT> controlRects, string title = "")
    {
        Hwnd = hwnd;
        Bounds = bounds;
        ControlRects = controlRects;
        Title = title;
    }
}

internal sealed class WindowSnapSnapshot
{
    internal Win32.RECT VirtualBounds { get; }
    internal IReadOnlyList<Win32.RECT> MonitorRects { get; }
    internal IReadOnlyList<CachedWindow> Windows { get; }
    internal int TotalControlRects { get; }
    internal int UiaControlRects { get; }
    internal double SyncElapsedMs { get; }
    internal double UiaElapsedMs { get; }

    internal WindowSnapSnapshot(
        Win32.RECT virtualBounds,
        IReadOnlyList<Win32.RECT> monitorRects,
        IReadOnlyList<CachedWindow> windows,
        int totalControlRects,
        int uiaControlRects,
        double syncElapsedMs,
        double uiaElapsedMs)
    {
        VirtualBounds = virtualBounds;
        MonitorRects = monitorRects;
        Windows = windows;
        TotalControlRects = totalControlRects;
        UiaControlRects = uiaControlRects;
        SyncElapsedMs = syncElapsedMs;
        UiaElapsedMs = uiaElapsedMs;
    }
}

internal sealed unsafe class WindowDetector
{
    private const int UIA_BoundingRectanglePropertyId = 30001;
    private const int UIA_IsOffscreenPropertyId = 30022;
    private const int TreeScope_Element = 0x1;
    private const int TreeScope_Children = 0x2;
    private const int AutomationElementMode_Full = 1;

    private static readonly Guid CLSID_CUIAutomation8 = new("e22ad333-b25f-460c-83d0-0581107395c9");
    private static readonly Guid CLSID_CUIAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");
    private static readonly Guid IID_IUIAutomation = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");

    // Strong instance references so GC never collects Win32 callback delegates.
    private readonly Win32.EnumWindowsProc _enumTopLevelProc;
    private readonly Win32.EnumWindowsProc _enumChildProc;
    private readonly nint _enumTopLevelPtr;
    private readonly nint _enumChildPtr;

    private WindowSnapSnapshot? _snapshot;
    private int _generation;

    // Temporary state used only on the synchronous CaptureSnapshot call.
    private Win32.RECT _enumVirtualBounds;
    private uint _enumExcludePid;
    private List<CachedWindow>? _enumWindows;
    private Win32.RECT _enumCurrentParentBounds;
    private List<Win32.RECT>? _enumCurrentChildren;

    internal WindowSnapSnapshot? CurrentSnapshot => Volatile.Read(ref _snapshot);

    internal WindowDetector()
    {
        _enumTopLevelProc = EnumTopLevelCallback;
        _enumChildProc = EnumChildCallback;
        _enumTopLevelPtr = Marshal.GetFunctionPointerForDelegate(_enumTopLevelProc);
        _enumChildPtr = Marshal.GetFunctionPointerForDelegate(_enumChildProc);
    }

    internal WindowSnapSnapshot CaptureSnapshot(
        Win32.RECT virtualBounds,
        IReadOnlyList<Win32.RECT> monitorRects,
        uint excludeProcessId,
        int uiaBudgetMs = 40,
        bool waitForUia = false)
    {
        int generation = Interlocked.Increment(ref _generation);
        var sw = Stopwatch.StartNew();

        var windows = new List<CachedWindow>(32);
        _enumVirtualBounds = virtualBounds;
        _enumExcludePid = excludeProcessId;
        _enumWindows = windows;

        try
        {
            Win32.EnumWindows(_enumTopLevelPtr, 0);
        }
        finally
        {
            _enumWindows = null;
        }

        // Enumerate Win32 child controls for the top 6 visible windows.
        int totalControls = 0;
        int maxChildWin = Math.Min(windows.Count, 6);
        for (int i = 0; i < maxChildWin; i++)
        {
            CachedWindow win = windows[i];
            var children = new List<Win32.RECT>(32);
            _enumCurrentParentBounds = win.Bounds;
            _enumCurrentChildren = children;
            try
            {
                Win32.EnumChildWindows(win.Hwnd, _enumChildPtr, 0);
            }
            finally
            {
                _enumCurrentChildren = null;
            }

            if (children.Count > 0)
            {
                windows[i] = new CachedWindow(win.Hwnd, win.Bounds, children, win.Title);
                totalControls += children.Count;
            }
        }

        sw.Stop();
        var initial = new WindowSnapSnapshot(
            virtualBounds,
            monitorRects,
            windows,
            totalControls,
            uiaControlRects: 0,
            syncElapsedMs: sw.Elapsed.TotalMilliseconds,
            uiaElapsedMs: 0);

        Volatile.Write(ref _snapshot, initial);

        if (uiaBudgetMs > 0 && windows.Count > 0)
        {
            Task uiaTask = Task.Run(() => EnrichWithUia(generation, initial, uiaBudgetMs));
            if (waitForUia)
            {
                uiaTask.Wait(uiaBudgetMs + 250);
            }
        }

        return Volatile.Read(ref _snapshot) ?? initial;
    }

    internal Win32.RECT HitTest(int screenX, int screenY) =>
        HitTest(screenX, screenY, out _);

    internal Win32.RECT HitTest(int screenX, int screenY, out string label)
    {
        WindowSnapSnapshot? snap = Volatile.Read(ref _snapshot);
        if (snap is null)
        {
            label = "桌面屏幕";
            return default;
        }

        IReadOnlyList<CachedWindow> windows = snap.Windows;
        for (int i = 0; i < windows.Count; i++)
        {
            CachedWindow win = windows[i];
            if (!win.Bounds.Contains(screenX, screenY))
            {
                continue;
            }

            Win32.RECT best = win.Bounds;
            long bestArea = win.Bounds.Area;
            bool hitControl = false;

            IReadOnlyList<Win32.RECT> controls = win.ControlRects;
            for (int j = 0; j < controls.Count; j++)
            {
                Win32.RECT rc = controls[j];
                if (rc.Contains(screenX, screenY))
                {
                    long area = rc.Area;
                    if (area > 0 && area < bestArea)
                    {
                        best = rc;
                        bestArea = area;
                        hitControl = true;
                    }
                }
            }

            string shortTitle = TrimTitle(win.Title);
            label = hitControl
                ? (string.IsNullOrEmpty(shortTitle) ? "控件区域" : $"{shortTitle} · 控件")
                : (string.IsNullOrEmpty(shortTitle) ? "窗口区域" : shortTitle);
            return best;
        }

        IReadOnlyList<Win32.RECT> monitors = snap.MonitorRects;
        for (int i = 0; i < monitors.Count; i++)
        {
            if (monitors[i].Contains(screenX, screenY))
            {
                label = "桌面屏幕";
                return monitors[i];
            }
        }

        label = "桌面屏幕";
        return snap.VirtualBounds;
    }

    private static string TrimTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        string trimmed = title.Trim();
        return trimmed.Length > 20 ? string.Concat(trimmed.AsSpan(0, 19), "…") : trimmed;
    }

    private int EnumTopLevelCallback(nint hWnd, nint lParam)
    {
        List<CachedWindow>? list = _enumWindows;
        if (list is null || list.Count >= 64)
        {
            return 0;
        }

        if (!Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd))
        {
            return 1;
        }

        Win32.GetWindowThreadProcessId(hWnd, out uint pid);
        if (pid == _enumExcludePid)
        {
            return 1;
        }

        nint exStyle = Win32.GetWindowLongPtrW(hWnd, Win32.GWL_EXSTYLE);
        if ((exStyle & (nint)Win32.WS_EX_TRANSPARENT) != 0 &&
            (exStyle & (nint)Win32.WS_EX_LAYERED) != 0)
        {
            return 1;
        }

        int cloaked = 0;
        if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_CLOAKED, &cloaked, sizeof(int)) == 0 && cloaked != 0)
        {
            return 1;
        }

        char* classBuf = stackalloc char[64];
        int classLen = Win32.GetClassNameW(hWnd, classBuf, 64);
        if (classLen > 0)
        {
            ReadOnlySpan<char> className = new(classBuf, classLen);
            if (className.SequenceEqual("Progman") ||
                className.SequenceEqual("WorkerW") ||
                className.SequenceEqual("Shell_TrayWnd"))
            {
                return 1;
            }
        }

        if ((exStyle & (nint)Win32.WS_EX_NOACTIVATE) != 0 &&
            (exStyle & (nint)Win32.WS_EX_TOOLWINDOW) != 0 &&
            cloaked != 0)
        {
            return 1;
        }

        if (!Win32.GetClientRect(hWnd, out Win32.RECT clientRect) ||
            clientRect.Width <= 0 ||
            clientRect.Height <= 0)
        {
            return 1;
        }

        Win32.RECT bounds;
        if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, &bounds, (uint)sizeof(Win32.RECT)) != 0)
        {
            if (!Win32.GetWindowRect(hWnd, out bounds))
            {
                return 1;
            }
        }

        Win32.RECT clipped = Win32.RECT.Intersect(bounds, _enumVirtualBounds);
        if (clipped.Width < 16 || clipped.Height < 16)
        {
            return 1;
        }

        char* titleBuf = stackalloc char[64];
        int titleLen = Win32.GetWindowTextW(hWnd, titleBuf, 64);
        string title = titleLen > 0 ? new string(titleBuf, 0, titleLen).Trim() : string.Empty;

        list.Add(new CachedWindow(hWnd, clipped, Array.Empty<Win32.RECT>(), title));
        return 1;
    }

    private int EnumChildCallback(nint hWnd, nint lParam)
    {
        List<Win32.RECT>? children = _enumCurrentChildren;
        if (children is null || children.Count >= 64)
        {
            return 0;
        }

        if (!Win32.IsWindowVisible(hWnd))
        {
            return 1;
        }

        if (!Win32.GetWindowRect(hWnd, out Win32.RECT raw))
        {
            return 1;
        }

        Win32.RECT clipped = Win32.RECT.Intersect(raw, _enumCurrentParentBounds);
        if (clipped.Width < 12 || clipped.Height < 12)
        {
            return 1;
        }

        children.Add(clipped);
        return 1;
    }

    private void EnrichWithUia(int generation, WindowSnapSnapshot baseSnapshot, int budgetMs)
    {
        if (Volatile.Read(ref _generation) != generation)
        {
            return;
        }

        int coInitHr = Win32.CoInitializeEx(0, Win32.COINIT_MULTITHREADED);
        bool shouldUninit = coInitHr >= 0; // S_OK or S_FALSE

        var sw = Stopwatch.StartNew();
        nint automation = 0;
        nint controlViewCondition = 0;
        nint cacheRequest = 0;

        try
        {
            Guid clsid8 = CLSID_CUIAutomation8;
            Guid iid = IID_IUIAutomation;
            int hr = Win32.CoCreateInstance(ref clsid8, 0, Win32.CLSCTX_INPROC_SERVER, ref iid, out automation);
            if (hr < 0 || automation == 0)
            {
                Guid clsid = CLSID_CUIAutomation;
                hr = Win32.CoCreateInstance(ref clsid, 0, Win32.CLSCTX_INPROC_SERVER, ref iid, out automation);
            }

            if (hr < 0 || automation == 0)
            {
                return;
            }

            if (UiaGetControlViewCondition(automation, out controlViewCondition) < 0 || controlViewCondition == 0)
            {
                return;
            }

            if (UiaCreateCacheRequest(automation, out cacheRequest) < 0 || cacheRequest == 0)
            {
                return;
            }

            UiaCacheRequestAddProperty(cacheRequest, UIA_BoundingRectanglePropertyId);
            UiaCacheRequestAddProperty(cacheRequest, UIA_IsOffscreenPropertyId);
            UiaCacheRequestPutTreeScope(cacheRequest, TreeScope_Element | TreeScope_Children);
            UiaCacheRequestPutTreeFilter(cacheRequest, controlViewCondition);
            UiaCacheRequestPutAutomationElementMode(cacheRequest, AutomationElementMode_Full);

            var enrichedWindows = new List<CachedWindow>(baseSnapshot.Windows);
            int totalUiaRects = 0;
            int totalControls = 0;

            nint foregroundHwnd = Win32.GetForegroundWindow();
            var targetIndices = new List<int>(6);
            for (int i = 0; i < enrichedWindows.Count; i++)
            {
                if (enrichedWindows[i].Hwnd == foregroundHwnd)
                {
                    targetIndices.Add(i);
                    break;
                }
            }
            for (int i = 0; i < enrichedWindows.Count && targetIndices.Count < 5; i++)
            {
                if (!targetIndices.Contains(i))
                {
                    targetIndices.Add(i);
                }
            }

            foreach (int idx in targetIndices)
            {
                if (sw.ElapsedMilliseconds >= budgetMs || totalUiaRects >= 450 || Volatile.Read(ref _generation) != generation)
                {
                    break;
                }

                CachedWindow win = enrichedWindows[idx];
                var uiaRects = new List<Win32.RECT>(48);

                if (UiaElementFromHandleBuildCache(automation, win.Hwnd, cacheRequest, out nint rootElement) >= 0 &&
                    rootElement != 0)
                {
                    try
                    {
                        CollectUiaChildren(
                            rootElement,
                            cacheRequest,
                            win.Bounds,
                            depth: 0,
                            maxDepth: 3,
                            uiaRects,
                            maxRects: 150,
                            sw,
                            budgetMs);
                    }
                    finally
                    {
                        ComRelease(rootElement);
                    }
                }

                if (uiaRects.Count > 0)
                {
                    var merged = new List<Win32.RECT>(win.ControlRects.Count + uiaRects.Count);
                    var seen = new HashSet<(int, int, int, int)>();

                    foreach (Win32.RECT existing in win.ControlRects)
                    {
                        if (seen.Add((existing.Left, existing.Top, existing.Right, existing.Bottom)))
                        {
                            merged.Add(existing);
                        }
                    }

                    foreach (Win32.RECT uiaRect in uiaRects)
                    {
                        if (seen.Add((uiaRect.Left, uiaRect.Top, uiaRect.Right, uiaRect.Bottom)))
                        {
                            merged.Add(uiaRect);
                            totalUiaRects++;
                        }
                    }

                    enrichedWindows[idx] = new CachedWindow(win.Hwnd, win.Bounds, merged, win.Title);
                }
            }

            foreach (CachedWindow w in enrichedWindows)
            {
                totalControls += w.ControlRects.Count;
            }

            if (Volatile.Read(ref _generation) == generation)
            {
                sw.Stop();
                var updated = new WindowSnapSnapshot(
                    baseSnapshot.VirtualBounds,
                    baseSnapshot.MonitorRects,
                    enrichedWindows,
                    totalControls,
                    totalUiaRects,
                    baseSnapshot.SyncElapsedMs,
                    sw.Elapsed.TotalMilliseconds);
                Volatile.Write(ref _snapshot, updated);
            }
        }
        catch
        {
            // Keep synchronous Win32 window/control snapshot if UIA fails on restricted windows.
        }
        finally
        {
            if (cacheRequest != 0) ComRelease(cacheRequest);
            if (controlViewCondition != 0) ComRelease(controlViewCondition);
            if (automation != 0) ComRelease(automation);
            if (shouldUninit) Win32.CoUninitialize();
        }
    }

    private static void CollectUiaChildren(
        nint parentElement,
        nint cacheRequest,
        Win32.RECT windowBounds,
        int depth,
        int maxDepth,
        List<Win32.RECT> output,
        int maxRects,
        Stopwatch sw,
        int budgetMs)
    {
        if (depth >= maxDepth || output.Count >= maxRects || sw.ElapsedMilliseconds >= budgetMs)
        {
            return;
        }

        if (UiaGetCachedChildren(parentElement, out nint childrenArray) < 0 || childrenArray == 0)
        {
            return;
        }

        try
        {
            if (UiaArrayGetLength(childrenArray, out int count) < 0 || count <= 0)
            {
                return;
            }

            int limit = Math.Min(count, 48);
            for (int i = 0; i < limit; i++)
            {
                if (output.Count >= maxRects || sw.ElapsedMilliseconds >= budgetMs)
                {
                    break;
                }

                if (UiaArrayGetElement(childrenArray, i, out nint child) < 0 || child == 0)
                {
                    continue;
                }

                try
                {
                    if (UiaElementGetCachedIsOffscreen(child, out int isOffscreen) >= 0 && isOffscreen != 0)
                    {
                        continue;
                    }

                    if (UiaElementGetCachedBoundingRectangle(child, out Win32.RECT rawRect) >= 0)
                    {
                        Win32.RECT clipped = Win32.RECT.Intersect(rawRect, windowBounds);
                        if (clipped.Width >= 12 && clipped.Height >= 12 &&
                            (clipped.Width < windowBounds.Width - 2 || clipped.Height < windowBounds.Height - 2))
                        {
                            output.Add(clipped);
                        }
                    }

                    if (depth + 1 < maxDepth && output.Count < maxRects && sw.ElapsedMilliseconds < budgetMs)
                    {
                        if (UiaElementBuildUpdatedCache(child, cacheRequest, out nint updatedChild) >= 0 &&
                            updatedChild != 0)
                        {
                            try
                            {
                                CollectUiaChildren(
                                    updatedChild,
                                    cacheRequest,
                                    windowBounds,
                                    depth + 1,
                                    maxDepth,
                                    output,
                                    maxRects,
                                    sw,
                                    budgetMs);
                            }
                            finally
                            {
                                ComRelease(updatedChild);
                            }
                        }
                    }
                }
                finally
                {
                    ComRelease(child);
                }
            }
        }
        finally
        {
            ComRelease(childrenArray);
        }
    }

    // --- Direct AOT-safe COM vtable helpers (verified against Windows SDK 10.0.26100.0 UIAutomationClient.h) ---

    private static nint* GetVtbl(nint comObj) => *(nint**)comObj;

    private static uint ComRelease(nint comObj)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)GetVtbl(comObj)[2];
        return fn(comObj);
    }

    private static int UiaElementFromHandleBuildCache(nint uia, nint hwnd, nint cacheRequest, out nint element)
    {
        nint el = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)GetVtbl(uia)[10];
        int hr = fn(uia, hwnd, cacheRequest, &el);
        element = el;
        return hr;
    }

    private static int UiaGetControlViewCondition(nint uia, out nint condition)
    {
        nint cond = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint*, int>)GetVtbl(uia)[18];
        int hr = fn(uia, &cond);
        condition = cond;
        return hr;
    }

    private static int UiaCreateCacheRequest(nint uia, out nint cacheRequest)
    {
        nint req = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint*, int>)GetVtbl(uia)[20];
        int hr = fn(uia, &req);
        cacheRequest = req;
        return hr;
    }

    private static int UiaCacheRequestAddProperty(nint req, int propertyId)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int, int>)GetVtbl(req)[3];
        return fn(req, propertyId);
    }

    private static int UiaCacheRequestPutTreeScope(nint req, int scope)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int, int>)GetVtbl(req)[7];
        return fn(req, scope);
    }

    private static int UiaCacheRequestPutTreeFilter(nint req, nint condition)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, int>)GetVtbl(req)[9];
        return fn(req, condition);
    }

    private static int UiaCacheRequestPutAutomationElementMode(nint req, int mode)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int, int>)GetVtbl(req)[11];
        return fn(req, mode);
    }

    private static int UiaElementBuildUpdatedCache(nint el, nint req, out nint updated)
    {
        nint upd = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)GetVtbl(el)[9];
        int hr = fn(el, req, &upd);
        updated = upd;
        return hr;
    }

    private static int UiaGetCachedChildren(nint el, out nint children)
    {
        nint arr = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint*, int>)GetVtbl(el)[19];
        int hr = fn(el, &arr);
        children = arr;
        return hr;
    }

    private static int UiaElementGetCachedIsOffscreen(nint el, out int isOffscreen)
    {
        int val = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, int*, int>)GetVtbl(el)[70];
        int hr = fn(el, &val);
        isOffscreen = val;
        return hr;
    }

    private static int UiaElementGetCachedBoundingRectangle(nint el, out Win32.RECT rect)
    {
        Win32.RECT rc = default;
        var fn = (delegate* unmanaged[Stdcall]<nint, Win32.RECT*, int>)GetVtbl(el)[75];
        int hr = fn(el, &rc);
        rect = rc;
        return hr;
    }

    private static int UiaArrayGetLength(nint arr, out int length)
    {
        int len = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, int*, int>)GetVtbl(arr)[3];
        int hr = fn(arr, &len);
        length = len;
        return hr;
    }

    private static int UiaArrayGetElement(nint arr, int index, out nint element)
    {
        nint el = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)GetVtbl(arr)[4];
        int hr = fn(arr, index, &el);
        element = el;
        return hr;
    }
}
