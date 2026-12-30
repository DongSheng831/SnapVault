using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using SnapVault.Capture;
using SnapVault.Core;
using SnapVault.Native;

namespace SnapVault.Vault;

internal sealed unsafe class ClipboardDragHelper : IDisposable
{
    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDataObject = new("0000010E-0000-0000-C000-000000000046");
    private static readonly Guid IID_IEnumFORMATETC = new("00000103-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDropSource = new("00000121-0000-0000-C000-000000000046");

    private static readonly nint* s_dataObjVtbl = BuildDataObjectVtbl();
    private static readonly nint* s_enumVtbl = BuildEnumFormatEtcVtbl();
    private static readonly nint* s_dropSourceVtbl = BuildDropSourceVtbl();

    private readonly nint _hostHwnd;
    private readonly VaultStore _vaultStore;
    private readonly AppSettings _settings;
    private readonly uint _cfPng;
    private readonly uint _cfPreferredDropEffect;

    private bool _listenerAttached;
    private uint _lastSelfSeq;
    private string _lastSelfHash = string.Empty;
    private long _lastSelfWriteTick;
    private bool _disposed;

    internal event Action<CaptureIndexEntry>? AutoCaptured;

    internal ClipboardDragHelper(nint hostHwnd, VaultStore vaultStore, AppSettings settings)
    {
        _hostHwnd = hostHwnd;
        _vaultStore = vaultStore;
        _settings = settings;
        _cfPng = Win32.RegisterClipboardFormatW("PNG");
        _cfPreferredDropEffect = Win32.RegisterClipboardFormatW("Preferred DropEffect");

        if (_hostHwnd != 0)
        {
            _listenerAttached = Win32.AddClipboardFormatListener(_hostHwnd);
        }
    }

    internal void HandleClipboardUpdate()
    {
        if (_disposed || _settings.StealthMode || !_settings.ClipboardAutoCapture)
        {
            return;
        }

        uint seq = Win32.GetClipboardSequenceNumber();
        if (seq != 0 && seq == _lastSelfSeq)
        {
            return;
        }

        bool hasPng = _cfPng != 0 && Win32.IsClipboardFormatAvailable(_cfPng);
        bool hasDibV5 = Win32.IsClipboardFormatAvailable(Win32.CF_DIBV5);
        bool hasDib = Win32.IsClipboardFormatAvailable(Win32.CF_DIB);
        if (!hasPng && !hasDibV5 && !hasDib)
        {
            return;
        }

        nint owner = Win32.GetClipboardOwner();
        if (owner != 0 && _lastSelfWriteTick > 0 && Environment.TickCount64 - _lastSelfWriteTick <= 1500)
        {
            Win32.GetWindowThreadProcessId(owner, out uint ownerPid);
            if (ownerPid == Win32.GetCurrentProcessId())
            {
                return;
            }
        }
        if (owner == 0)
        {
            owner = Win32.GetForegroundWindow();
        }
        GetAppInfoFromHwnd(owner, out string sourceApp, out string sourceTitle);

        if (!OpenClipboardWithRetry(_hostHwnd))
        {
            return;
        }

        byte[]? bgra = null;
        int w = 0;
        int h = 0;

        try
        {
            if (hasPng)
            {
                nint hMem = Win32.GetClipboardData(_cfPng);
                if (TryReadGlobalBytes(hMem, out byte[] pngBytes))
                {
                    VaultStore.DecodePngBytesToBgra(pngBytes, out bgra, out w, out h);
                }
            }

            if ((bgra is null || w <= 0 || h <= 0) && hasDibV5)
            {
                nint hMem = Win32.GetClipboardData(Win32.CF_DIBV5);
                if (TryLockGlobal(hMem, out nint ptr, out nuint size))
                {
                    try
                    {
                        TryDecodeDibToBgra((byte*)ptr, size, out bgra, out w, out h);
                    }
                    finally
                    {
                        Win32.GlobalUnlock(hMem);
                    }
                }
            }

            if ((bgra is null || w <= 0 || h <= 0) && hasDib)
            {
                nint hMem = Win32.GetClipboardData(Win32.CF_DIB);
                if (TryLockGlobal(hMem, out nint ptr, out nuint size))
                {
                    try
                    {
                        TryDecodeDibToBgra((byte*)ptr, size, out bgra, out w, out h);
                    }
                    finally
                    {
                        Win32.GlobalUnlock(hMem);
                    }
                }
            }
        }
        finally
        {
            Win32.CloseClipboard();
        }

        if (bgra is { Length: > 0 } && w > 0 && h > 0)
        {
            if (_lastSelfWriteTick > 0 &&
                Environment.TickCount64 - _lastSelfWriteTick <= 3500 &&
                !string.IsNullOrEmpty(_lastSelfHash) &&
                string.Equals(VaultStore.ComputeContentHash(bgra, w, h), _lastSelfHash, StringComparison.Ordinal))
            {
                return;
            }

            int countBefore = _vaultStore.Count;
            CaptureIndexEntry added = _vaultStore.AddItem(
                bgra,
                w,
                h,
                sourceKind: VaultSourceKind.Clipboard,
                sourceApp: string.IsNullOrEmpty(sourceApp) ? "剪贴板" : sourceApp,
                sourceWindowTitle: sourceTitle,
                deduplicateByHash: true,
                runAsyncOcr: true,
                runAsyncPrune: true);
            if (_vaultStore.Count > countBefore)
            {
                AutoCaptured?.Invoke(added);
            }
        }
    }

    internal bool TryReadClipboardImage(out byte[] bgra, out int width, out int height)
    {
        bgra = [];
        width = 0;
        height = 0;

        bool hasPng = _cfPng != 0 && Win32.IsClipboardFormatAvailable(_cfPng);
        bool hasDibV5 = Win32.IsClipboardFormatAvailable(Win32.CF_DIBV5);
        bool hasDib = Win32.IsClipboardFormatAvailable(Win32.CF_DIB);
        if (!hasPng && !hasDibV5 && !hasDib)
        {
            return false;
        }

        if (!OpenClipboardWithRetry(_hostHwnd))
        {
            return false;
        }

        try
        {
            if (hasPng)
            {
                nint hMem = Win32.GetClipboardData(_cfPng);
                if (TryReadGlobalBytes(hMem, out byte[] pngBytes) &&
                    VaultStore.DecodePngBytesToBgra(pngBytes, out bgra, out width, out height) &&
                    width > 0 && height > 0)
                {
                    return true;
                }
            }

            if (hasDibV5)
            {
                nint hMem = Win32.GetClipboardData(Win32.CF_DIBV5);
                if (TryLockGlobal(hMem, out nint ptr, out nuint size))
                {
                    try
                    {
                        if (TryDecodeDibToBgra((byte*)ptr, size, out bgra, out width, out height) &&
                            width > 0 && height > 0)
                        {
                            return true;
                        }
                    }
                    finally
                    {
                        Win32.GlobalUnlock(hMem);
                    }
                }
            }

            if (hasDib)
            {
                nint hMem = Win32.GetClipboardData(Win32.CF_DIB);
                if (TryLockGlobal(hMem, out nint ptr, out nuint size))
                {
                    try
                    {
                        if (TryDecodeDibToBgra((byte*)ptr, size, out bgra, out width, out height) &&
                            width > 0 && height > 0)
                        {
                            return true;
                        }
                    }
                    finally
                    {
                        Win32.GlobalUnlock(hMem);
                    }
                }
            }
        }
        finally
        {
            Win32.CloseClipboard();
        }

        return false;
    }

    internal bool TryReadClipboardText(out string text)
    {
        text = string.Empty;
        if (!Win32.IsClipboardFormatAvailable(Win32.CF_UNICODETEXT))
        {
            return false;
        }

        if (!OpenClipboardWithRetry(_hostHwnd))
        {
            return false;
        }

        try
        {
            nint hMem = Win32.GetClipboardData(Win32.CF_UNICODETEXT);
            if (!TryLockGlobal(hMem, out nint ptr, out nuint size))
            {
                return false;
            }

            try
            {
                int maxChars = (int)Math.Min(size / 2, 65536);
                char* pChars = (char*)ptr;
                int len = 0;
                while (len < maxChars && pChars[len] != '\0')
                {
                    len++;
                }

                if (len > 0)
                {
                    text = new string(pChars, 0, len);
                    return !string.IsNullOrWhiteSpace(text);
                }
            }
            finally
            {
                Win32.GlobalUnlock(hMem);
            }
        }
        finally
        {
            Win32.CloseClipboard();
        }

        return false;
    }

    internal bool CopyImageToClipboard(
        byte[] bgraPixels,
        int width,
        int height,
        string? filePath = null,
        IReadOnlyList<string>? extraFilePaths = null)
    {
        if (width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4)
        {
            return false;
        }

        byte[] dibBytes = BuildDibBytes(bgraPixels, width, height);
        byte[] pngBytes = VaultStore.EncodeBgraToPngBytes(bgraPixels, width, height);

        var fileList = new List<string>();
        if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
        {
            fileList.Add(filePath);
        }
        if (extraFilePaths is not null)
        {
            foreach (string extra in extraFilePaths)
            {
                if (!string.IsNullOrEmpty(extra) && File.Exists(extra) && !fileList.Contains(extra, StringComparer.OrdinalIgnoreCase))
                {
                    fileList.Add(extra);
                }
            }
        }

        byte[]? hDropBytes = fileList.Count > 0 ? BuildHDropBytes(fileList) : null;
        byte[] dropEffectBytes = BitConverter.GetBytes(Win32.DROPEFFECT_COPY);
        string selfHash = VaultStore.ComputeContentHash(bgraPixels, width, height);

        if (!OpenClipboardWithRetry(_hostHwnd))
        {
            return false;
        }

        bool anyWritten = false;
        try
        {
            Win32.EmptyClipboard();

            if (SetClipboardBytes(Win32.CF_DIB, dibBytes))
            {
                anyWritten = true;
            }

            if (_cfPng != 0 && SetClipboardBytes(_cfPng, pngBytes))
            {
                anyWritten = true;
            }

            if (hDropBytes is not null)
            {
                if (SetClipboardBytes(Win32.CF_HDROP, hDropBytes))
                {
                    anyWritten = true;
                }
                if (_cfPreferredDropEffect != 0)
                {
                    SetClipboardBytes(_cfPreferredDropEffect, dropEffectBytes);
                }
            }
        }
        finally
        {
            Win32.CloseClipboard();
            _lastSelfSeq = Win32.GetClipboardSequenceNumber();
            if (anyWritten)
            {
                _lastSelfHash = selfHash;
                _lastSelfWriteTick = Environment.TickCount64;
            }
        }

        return anyWritten;
    }

    internal uint StartDragOut(
        IReadOnlyList<string> filePaths,
        byte[]? primaryBgra,
        int primaryW,
        int primaryH,
        Win32.RECT sourceWindowRect,
        Action<bool>? onCursorOutsideChanged)
    {
        var validPaths = filePaths.Where(p => !string.IsNullOrEmpty(p) && File.Exists(p)).ToList();
        if (validPaths.Count == 0 && (primaryBgra is null || primaryW <= 0 || primaryH <= 0))
        {
            return Win32.DROPEFFECT_NONE;
        }

        DragPayload payload = CreateDragPayload(validPaths, primaryBgra, primaryW, primaryH, _cfPng, _cfPreferredDropEffect);
        nint pDataObj = CreateNativeDataObject(payload);
        nint pDropSource = CreateNativeDropSource(new DropSourceState(sourceWindowRect, onCursorOutsideChanged));

        try
        {
            int hr = Win32.DoDragDrop(pDataObj, pDropSource, Win32.DROPEFFECT_COPY, out uint effect);
            string firstPath = validPaths.Count > 0 ? validPaths[0] : "(none)";
            DiagnosticsLog.Info(
                "DragDrop",
                $"DoDragDrop finished: hr=0x{hr:X8}, effect={effect}, files={validPaths.Count}, firstPath={firstPath}, hasPixels={primaryBgra is { Length: > 0 }}");
            return hr == Win32.DRAGDROP_S_DROP ? effect : Win32.DROPEFFECT_NONE;
        }
        finally
        {
            onCursorOutsideChanged?.Invoke(false);
            ComRelease(pDropSource);
            ComRelease(pDataObj);
        }
    }

    internal static bool RunComDragDataSelfTest(string sampleFilePath, byte[] bgra, int w, int h, out string detail)
    {
        uint cfPng = Win32.RegisterClipboardFormatW("PNG");
        uint cfDropEff = Win32.RegisterClipboardFormatW("Preferred DropEffect");
        DragPayload payload = CreateDragPayload([sampleFilePath], bgra, w, h, cfPng, cfDropEff);
        nint pDataObj = CreateNativeDataObject(payload);
        nint pDropSource = CreateNativeDropSource(new DropSourceState(default, null));

        try
        {
            var fmtHDrop = new Win32.FORMATETC
            {
                cfFormat = (ushort)Win32.CF_HDROP,
                dwAspect = Win32.DVASPECT_CONTENT,
                lindex = -1,
                tymed = Win32.TYMED_HGLOBAL
            };
            var fmtDib = new Win32.FORMATETC
            {
                cfFormat = (ushort)Win32.CF_DIB,
                dwAspect = Win32.DVASPECT_CONTENT,
                lindex = -1,
                tymed = Win32.TYMED_HGLOBAL
            };
            var fmtPng = new Win32.FORMATETC
            {
                cfFormat = (ushort)cfPng,
                dwAspect = Win32.DVASPECT_CONTENT,
                lindex = -1,
                tymed = Win32.TYMED_HGLOBAL
            };

            var qgd = (delegate* unmanaged[Stdcall]<nint, Win32.FORMATETC*, int>)(*(nint**)pDataObj)[5];
            var gd = (delegate* unmanaged[Stdcall]<nint, Win32.FORMATETC*, Win32.STGMEDIUM*, int>)(*(nint**)pDataObj)[3];
            var efe = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)pDataObj)[8];

            bool qOk = qgd(pDataObj, &fmtHDrop) == Win32.S_OK &&
                       qgd(pDataObj, &fmtDib) == Win32.S_OK &&
                       (cfPng == 0 || qgd(pDataObj, &fmtPng) == Win32.S_OK);

            Win32.STGMEDIUM medHDrop = default;
            Win32.STGMEDIUM medDib = default;
            Win32.STGMEDIUM medPng = default;
            bool gOk = gd(pDataObj, &fmtHDrop, &medHDrop) == Win32.S_OK && medHDrop.data != 0 &&
                       gd(pDataObj, &fmtDib, &medDib) == Win32.S_OK && medDib.data != 0 &&
                       (cfPng == 0 || (gd(pDataObj, &fmtPng, &medPng) == Win32.S_OK && medPng.data != 0));

            if (medHDrop.data != 0) Win32.GlobalFree(medHDrop.data);
            if (medDib.data != 0) Win32.GlobalFree(medDib.data);
            if (medPng.data != 0) Win32.GlobalFree(medPng.data);

            int enumCount = 0;
            nint pEnum = 0;
            if (efe(pDataObj, Win32.DATADIR_GET, &pEnum) == Win32.S_OK && pEnum != 0)
            {
                var nextFn = (delegate* unmanaged[Stdcall]<nint, uint, Win32.FORMATETC*, uint*, int>)(*(nint**)pEnum)[3];
                Win32.FORMATETC item = default;
                uint fetched = 0;
                while (nextFn(pEnum, 1, &item, &fetched) == Win32.S_OK && fetched == 1)
                {
                    enumCount++;
                }
                ComRelease(pEnum);
            }

            bool ok = qOk && gOk && enumCount >= 3;
            detail = $"QueryGetData={qOk}, GetData(HDROP+DIB+PNG)={gOk}, EnumFormatEtc={enumCount} formats";
            return ok;
        }
        finally
        {
            ComRelease(pDropSource);
            ComRelease(pDataObj);
        }
    }

    internal static void GetForegroundAppInfo(out string appName, out string windowTitle)
    {
        GetAppInfoFromHwnd(Win32.GetForegroundWindow(), out appName, out windowTitle);
    }

    internal static void GetAppInfoFromHwnd(nint hwnd, out string appName, out string windowTitle)
    {
        appName = string.Empty;
        windowTitle = string.Empty;
        if (hwnd == 0) return;

        char* titleBuf = stackalloc char[256];
        int titleLen = Win32.GetWindowTextW(hwnd, titleBuf, 256);
        if (titleLen > 0)
        {
            windowTitle = new string(titleBuf, 0, titleLen).Trim();
        }

        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return;

        nint hProc = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == 0) return;

        try
        {
            char* pathBuf = stackalloc char[512];
            uint size = 512;
            if (Win32.QueryFullProcessImageNameW(hProc, 0, pathBuf, ref size) && size > 0)
            {
                string exeName = Path.GetFileNameWithoutExtension(new string(pathBuf, 0, (int)size));
                appName = MapFriendlyAppName(exeName);
            }
        }
        finally
        {
            Win32.CloseHandle(hProc);
        }
    }

    private static string MapFriendlyAppName(string exeName) => exeName.ToLowerInvariant() switch
    {
        "chrome" => "Chrome",
        "msedge" => "Edge",
        "firefox" => "Firefox",
        "wechat" or "weixin" => "微信",
        "qq" or "qqnt" => "QQ",
        "code" => "VS Code",
        "devenv" => "Visual Studio",
        "windowsterminal" or "wt" => "Terminal",
        "explorer" => "资源管理器",
        "notepad" => "记事本",
        "feishu" or "lark" => "飞书",
        "dingtalk" => "钉钉",
        "slack" => "Slack",
        "discord" => "Discord",
        _ => exeName
    };

    internal static byte[] BuildDibBytes(byte[] bgraPixels, int width, int height)
    {
        int headerSize = sizeof(Win32.BITMAPINFOHEADER);
        int stride = width * 4;
        int imageSize = stride * height;
        byte[] result = new byte[headerSize + imageSize];

        fixed (byte* pDst = result)
        {
            var header = (Win32.BITMAPINFOHEADER*)pDst;
            *header = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint)headerSize,
                biWidth = width,
                biHeight = height, // Bottom-up DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = Win32.BI_RGB,
                biSizeImage = (uint)imageSize
            };

            byte* dstBase = pDst + headerSize;
            fixed (byte* srcBase = bgraPixels)
            {
                for (int y = 0; y < height; y++)
                {
                    byte* srcRow = srcBase + (height - 1 - y) * stride;
                    byte* dstRow = dstBase + y * stride;
                    Buffer.MemoryCopy(srcRow, dstRow, stride, stride);
                    for (int x = 0; x < width; x++)
                    {
                        dstRow[x * 4 + 3] = 0xFF;
                    }
                }
            }
        }

        return result;
    }

    internal static bool TryDecodeDibToBgra(byte* ptr, nuint size, out byte[] bgra, out int width, out int height)
    {
        bgra = [];
        width = 0;
        height = 0;
        if (ptr == null || size < (nuint)sizeof(Win32.BITMAPINFOHEADER))
        {
            return false;
        }

        var hdr = *(Win32.BITMAPINFOHEADER*)ptr;
        if (hdr.biSize < sizeof(Win32.BITMAPINFOHEADER) || hdr.biWidth <= 0 || hdr.biHeight == 0)
        {
            return false;
        }

        width = hdr.biWidth;
        bool topDown = hdr.biHeight < 0;
        height = Math.Abs(hdr.biHeight);

        if (width > 16384 || height > 16384)
        {
            return false;
        }

        int offset = (int)hdr.biSize;
        if (hdr.biSize == sizeof(Win32.BITMAPINFOHEADER) && hdr.biCompression == Win32.BI_BITFIELDS)
        {
            offset += 12;
        }
        else if (hdr.biClrUsed > 0 && hdr.biBitCount <= 8)
        {
            offset += (int)hdr.biClrUsed * 4;
        }

        if (hdr.biBitCount != 32 && hdr.biBitCount != 24)
        {
            return false;
        }

        int srcBpp = hdr.biBitCount / 8;
        int srcStride = ((width * srcBpp + 3) / 4) * 4;
        if ((nuint)(offset + srcStride * height) > size)
        {
            return false;
        }

        byte* srcBase = ptr + offset;
        bgra = new byte[width * height * 4];
        bool anyNonZeroAlpha = false;

        for (int y = 0; y < height; y++)
        {
            int srcY = topDown ? y : (height - 1 - y);
            byte* srcRow = srcBase + srcY * srcStride;
            int dstRow = y * width * 4;

            if (hdr.biBitCount == 32)
            {
                for (int x = 0; x < width; x++)
                {
                    int s = x * 4;
                    int d = dstRow + s;
                    byte a = srcRow[s + 3];
                    if (a != 0) anyNonZeroAlpha = true;
                    bgra[d + 0] = srcRow[s + 0];
                    bgra[d + 1] = srcRow[s + 1];
                    bgra[d + 2] = srcRow[s + 2];
                    bgra[d + 3] = a;
                }
            }
            else
            {
                for (int x = 0; x < width; x++)
                {
                    int s = x * 3;
                    int d = dstRow + x * 4;
                    bgra[d + 0] = srcRow[s + 0];
                    bgra[d + 1] = srcRow[s + 1];
                    bgra[d + 2] = srcRow[s + 2];
                    bgra[d + 3] = 255;
                }
                anyNonZeroAlpha = true;
            }
        }

        // Many Windows apps write 32-bpp BI_RGB DIBs with alpha=0 for all pixels; force opaque.
        if (!anyNonZeroAlpha)
        {
            for (int i = 3; i < bgra.Length; i += 4)
            {
                bgra[i] = 255;
            }
        }

        return true;
    }

    private static byte[] BuildHDropBytes(IReadOnlyList<string> filePaths)
    {
        var sb = new StringBuilder();
        foreach (string path in filePaths)
        {
            sb.Append(path);
            sb.Append('\0');
        }
        sb.Append('\0');

        byte[] pathBytes = Encoding.Unicode.GetBytes(sb.ToString());
        int headerSize = sizeof(Win32.DROPFILES);
        byte[] buffer = new byte[headerSize + pathBytes.Length];

        fixed (byte* pBuf = buffer)
        {
            var df = (Win32.DROPFILES*)pBuf;
            df->pFiles = (uint)headerSize;
            df->ptX = 0;
            df->ptY = 0;
            df->fNC = 0;
            df->fWide = 1;
        }
        Buffer.BlockCopy(pathBytes, 0, buffer, headerSize, pathBytes.Length);
        return buffer;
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

    private static bool SetClipboardBytes(uint format, byte[] data)
    {
        nint hGlobal = AllocHGlobalFromBytes(data);
        if (hGlobal == 0) return false;
        if (Win32.SetClipboardData(format, hGlobal) == 0)
        {
            Win32.GlobalFree(hGlobal);
            return false;
        }
        return true;
    }

    private static nint AllocHGlobalFromBytes(byte[] data)
    {
        nint hGlobal = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE | Win32.GMEM_ZEROINIT, (nuint)data.Length);
        if (hGlobal == 0) return 0;

        nint ptr = Win32.GlobalLock(hGlobal);
        if (ptr == 0)
        {
            Win32.GlobalFree(hGlobal);
            return 0;
        }

        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
        }
        finally
        {
            Win32.GlobalUnlock(hGlobal);
        }
        return hGlobal;
    }

    private static bool TryLockGlobal(nint hMem, out nint ptr, out nuint size)
    {
        ptr = 0;
        size = 0;
        if (hMem == 0) return false;
        size = Win32.GlobalSize(hMem);
        if (size == 0) return false;
        ptr = Win32.GlobalLock(hMem);
        return ptr != 0;
    }

    private static bool TryReadGlobalBytes(nint hMem, out byte[] bytes)
    {
        bytes = [];
        if (!TryLockGlobal(hMem, out nint ptr, out nuint size))
        {
            return false;
        }
        try
        {
            int len = (int)Math.Min(size, 64 * 1024 * 1024);
            bytes = new byte[len];
            Marshal.Copy(ptr, bytes, 0, len);
            return true;
        }
        finally
        {
            Win32.GlobalUnlock(hMem);
        }
    }

    // ==================== AOT-Safe Manual COM OLE Drag-and-Drop ====================

    private sealed class DragPayload
    {
        public required List<(Win32.FORMATETC Format, byte[] Data)> Entries { get; init; }
    }

    private sealed class DropSourceState(Win32.RECT sourceRect, Action<bool>? onOutsideChanged)
    {
        private bool _lastOutside;

        public void UpdateCursor(Win32.POINT pt)
        {
            if (sourceRect.IsEmpty || onOutsideChanged is null) return;
            bool outside = !sourceRect.Contains(pt.X, pt.Y);
            if (outside != _lastOutside)
            {
                _lastOutside = outside;
                onOutsideChanged(outside);
            }
        }
    }

    private sealed class EnumState(List<Win32.FORMATETC> formats, int index)
    {
        public List<Win32.FORMATETC> Formats { get; } = formats;
        public int Index { get; set; } = index;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeComObject
    {
        public nint* Vtbl;
        public int RefCount;
        public nint StateHandle;
    }

    private static DragPayload CreateDragPayload(
        IReadOnlyList<string> filePaths,
        byte[]? primaryBgra,
        int primaryW,
        int primaryH,
        uint cfPng,
        uint cfPreferredDropEffect)
    {
        var entries = new List<(Win32.FORMATETC, byte[])>(4);

        if (filePaths.Count > 0)
        {
            entries.Add((
                new Win32.FORMATETC
                {
                    cfFormat = (ushort)Win32.CF_HDROP,
                    dwAspect = Win32.DVASPECT_CONTENT,
                    lindex = -1,
                    tymed = Win32.TYMED_HGLOBAL
                },
                BuildHDropBytes(filePaths)));

            if (cfPreferredDropEffect != 0)
            {
                entries.Add((
                    new Win32.FORMATETC
                    {
                        cfFormat = (ushort)cfPreferredDropEffect,
                        dwAspect = Win32.DVASPECT_CONTENT,
                        lindex = -1,
                        tymed = Win32.TYMED_HGLOBAL
                    },
                    BitConverter.GetBytes(Win32.DROPEFFECT_COPY)));
            }
        }

        if (primaryBgra is { Length: > 0 } && primaryW > 0 && primaryH > 0)
        {
            if (cfPng != 0)
            {
                entries.Add((
                    new Win32.FORMATETC
                    {
                        cfFormat = (ushort)cfPng,
                        dwAspect = Win32.DVASPECT_CONTENT,
                        lindex = -1,
                        tymed = Win32.TYMED_HGLOBAL
                    },
                    VaultStore.EncodeBgraToPngBytes(primaryBgra, primaryW, primaryH)));
            }

            entries.Add((
                new Win32.FORMATETC
                {
                    cfFormat = (ushort)Win32.CF_DIB,
                    dwAspect = Win32.DVASPECT_CONTENT,
                    lindex = -1,
                    tymed = Win32.TYMED_HGLOBAL
                },
                BuildDibBytes(primaryBgra, primaryW, primaryH)));
        }

        return new DragPayload { Entries = entries };
    }

    private static nint CreateNativeDataObject(DragPayload payload) =>
        AllocNativeComObject(s_dataObjVtbl, payload);

    private static nint CreateNativeEnumFormatEtc(EnumState state) =>
        AllocNativeComObject(s_enumVtbl, state);

    private static nint CreateNativeDropSource(DropSourceState state) =>
        AllocNativeComObject(s_dropSourceVtbl, state);

    private static nint AllocNativeComObject(nint* vtbl, object state)
    {
        var obj = (NativeComObject*)NativeMemory.AllocZeroed((nuint)sizeof(NativeComObject));
        obj->Vtbl = vtbl;
        obj->RefCount = 1;
        obj->StateHandle = GCHandle.ToIntPtr(GCHandle.Alloc(state));
        return (nint)obj;
    }

    private static void ComRelease(nint obj)
    {
        if (obj == 0) return;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)obj)[2];
        fn(obj);
    }

    private static T GetState<T>(nint pThis) where T : class
    {
        var obj = (NativeComObject*)pThis;
        return (T)GCHandle.FromIntPtr(obj->StateHandle).Target!;
    }

    private static uint NativeAddRef(nint pThis)
    {
        var obj = (NativeComObject*)pThis;
        return (uint)Interlocked.Increment(ref obj->RefCount);
    }

    private static uint NativeRelease(nint pThis)
    {
        var obj = (NativeComObject*)pThis;
        int rc = Interlocked.Decrement(ref obj->RefCount);
        if (rc <= 0)
        {
            if (obj->StateHandle != 0)
            {
                GCHandle.FromIntPtr(obj->StateHandle).Free();
                obj->StateHandle = 0;
            }
            NativeMemory.Free(obj);
            return 0;
        }
        return (uint)rc;
    }

    private static nint* BuildDataObjectVtbl()
    {
        nint* v = (nint*)NativeMemory.Alloc((nuint)(12 * sizeof(nint)));
        v[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&DataObj_QueryInterface;
        v[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Com_AddRef;
        v[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Com_Release;
        v[3] = (nint)(delegate* unmanaged[Stdcall]<nint, Win32.FORMATETC*, Win32.STGMEDIUM*, int>)&DataObj_GetData;
        v[4] = (nint)(delegate* unmanaged[Stdcall]<nint, Win32.FORMATETC*, Win32.STGMEDIUM*, int>)&DataObj_GetDataHere;
        v[5] = (nint)(delegate* unmanaged[Stdcall]<nint, Win32.FORMATETC*, int>)&DataObj_QueryGetData;
        v[6] = (nint)(delegate* unmanaged[Stdcall]<nint, Win32.FORMATETC*, Win32.FORMATETC*, int>)&DataObj_GetCanonicalFormatEtc;
        v[7] = (nint)(delegate* unmanaged[Stdcall]<nint, Win32.FORMATETC*, Win32.STGMEDIUM*, int, int>)&DataObj_SetData;
        v[8] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)&DataObj_EnumFormatEtc;
        v[9] = (nint)(delegate* unmanaged[Stdcall]<nint, Win32.FORMATETC*, uint, nint, uint*, int>)&DataObj_DAdvise;
        v[10] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, int>)&DataObj_DUnadvise;
        v[11] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&DataObj_EnumDAdvise;
        return v;
    }

    private static nint* BuildEnumFormatEtcVtbl()
    {
        nint* v = (nint*)NativeMemory.Alloc((nuint)(7 * sizeof(nint)));
        v[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&Enum_QueryInterface;
        v[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Com_AddRef;
        v[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Com_Release;
        v[3] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, Win32.FORMATETC*, uint*, int>)&Enum_Next;
        v[4] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, int>)&Enum_Skip;
        v[5] = (nint)(delegate* unmanaged[Stdcall]<nint, int>)&Enum_Reset;
        v[6] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&Enum_Clone;
        return v;
    }

    private static nint* BuildDropSourceVtbl()
    {
        nint* v = (nint*)NativeMemory.Alloc((nuint)(5 * sizeof(nint)));
        v[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&DropSource_QueryInterface;
        v[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Com_AddRef;
        v[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Com_Release;
        v[3] = (nint)(delegate* unmanaged[Stdcall]<nint, int, uint, int>)&DropSource_QueryContinueDrag;
        v[4] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, int>)&DropSource_GiveFeedback;
        return v;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Com_AddRef(nint pThis) => NativeAddRef(pThis);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Com_Release(nint pThis) => NativeRelease(pThis);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObj_QueryInterface(nint pThis, Guid* riid, nint* ppv)
    {
        if (ppv == null) return Win32.E_INVALIDARG;
        if (*riid == IID_IUnknown || *riid == IID_IDataObject)
        {
            *ppv = pThis;
            NativeAddRef(pThis);
            return Win32.S_OK;
        }
        *ppv = 0;
        return Win32.E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObj_QueryGetData(nint pThis, Win32.FORMATETC* pFmt)
    {
        if (pFmt == null) return Win32.E_INVALIDARG;
        DragPayload payload = GetState<DragPayload>(pThis);
        for (int i = 0; i < payload.Entries.Count; i++)
        {
            Win32.FORMATETC f = payload.Entries[i].Format;
            if (f.cfFormat == pFmt->cfFormat &&
                (pFmt->tymed & f.tymed) != 0 &&
                (pFmt->dwAspect == 0 || pFmt->dwAspect == f.dwAspect))
            {
                return Win32.S_OK;
            }
        }
        return Win32.DV_E_FORMATETC;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObj_GetData(nint pThis, Win32.FORMATETC* pFmt, Win32.STGMEDIUM* pMed)
    {
        if (pFmt == null || pMed == null) return Win32.E_INVALIDARG;
        *pMed = default;
        DragPayload payload = GetState<DragPayload>(pThis);
        for (int i = 0; i < payload.Entries.Count; i++)
        {
            var entry = payload.Entries[i];
            if (entry.Format.cfFormat == pFmt->cfFormat &&
                (pFmt->tymed & entry.Format.tymed) != 0 &&
                (pFmt->dwAspect == 0 || pFmt->dwAspect == entry.Format.dwAspect))
            {
                nint hGlobal = AllocHGlobalFromBytes(entry.Data);
                if (hGlobal == 0) return unchecked((int)0x8007000E);
                pMed->tymed = Win32.TYMED_HGLOBAL;
                pMed->data = hGlobal;
                pMed->pUnkForRelease = 0;
                return Win32.S_OK;
            }
        }
        return Win32.DV_E_FORMATETC;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObj_GetDataHere(nint pThis, Win32.FORMATETC* pFmt, Win32.STGMEDIUM* pMed) =>
        Win32.E_NOTIMPL;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObj_GetCanonicalFormatEtc(nint pThis, Win32.FORMATETC* pIn, Win32.FORMATETC* pOut)
    {
        if (pOut == null) return Win32.E_INVALIDARG;
        *pOut = default;
        return Win32.DATA_S_SAMEFORMATETC;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObj_SetData(nint pThis, Win32.FORMATETC* pFmt, Win32.STGMEDIUM* pMed, int fRelease) =>
        Win32.E_NOTIMPL;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObj_EnumFormatEtc(nint pThis, uint dwDirection, nint* ppEnum)
    {
        if (ppEnum == null) return Win32.E_INVALIDARG;
        if (dwDirection != Win32.DATADIR_GET)
        {
            *ppEnum = 0;
            return Win32.E_NOTIMPL;
        }
        DragPayload payload = GetState<DragPayload>(pThis);
        var formats = payload.Entries.Select(e => e.Format).ToList();
        *ppEnum = CreateNativeEnumFormatEtc(new EnumState(formats, 0));
        return Win32.S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObj_DAdvise(nint pThis, Win32.FORMATETC* pFmt, uint advf, nint pSink, uint* pdwConn) =>
        Win32.OLE_E_ADVISENOTSUPPORTED;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObj_DUnadvise(nint pThis, uint dwConn) =>
        Win32.OLE_E_ADVISENOTSUPPORTED;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObj_EnumDAdvise(nint pThis, nint* ppEnum) =>
        Win32.OLE_E_ADVISENOTSUPPORTED;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Enum_QueryInterface(nint pThis, Guid* riid, nint* ppv)
    {
        if (ppv == null) return Win32.E_INVALIDARG;
        if (*riid == IID_IUnknown || *riid == IID_IEnumFORMATETC)
        {
            *ppv = pThis;
            NativeAddRef(pThis);
            return Win32.S_OK;
        }
        *ppv = 0;
        return Win32.E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Enum_Next(nint pThis, uint celt, Win32.FORMATETC* rgelt, uint* pceltFetched)
    {
        if (rgelt == null) return Win32.E_INVALIDARG;
        EnumState state = GetState<EnumState>(pThis);
        uint copied = 0;
        while (copied < celt && state.Index < state.Formats.Count)
        {
            rgelt[copied] = state.Formats[state.Index];
            copied++;
            state.Index++;
        }
        if (pceltFetched != null) *pceltFetched = copied;
        return copied == celt ? Win32.S_OK : Win32.S_FALSE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Enum_Skip(nint pThis, uint celt)
    {
        EnumState state = GetState<EnumState>(pThis);
        int remaining = state.Formats.Count - state.Index;
        int skip = (int)Math.Min(celt, (uint)Math.Max(0, remaining));
        state.Index += skip;
        return skip == celt ? Win32.S_OK : Win32.S_FALSE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Enum_Reset(nint pThis)
    {
        GetState<EnumState>(pThis).Index = 0;
        return Win32.S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Enum_Clone(nint pThis, nint* ppEnum)
    {
        if (ppEnum == null) return Win32.E_INVALIDARG;
        EnumState state = GetState<EnumState>(pThis);
        *ppEnum = CreateNativeEnumFormatEtc(new EnumState(state.Formats, state.Index));
        return Win32.S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DropSource_QueryInterface(nint pThis, Guid* riid, nint* ppv)
    {
        if (ppv == null) return Win32.E_INVALIDARG;
        if (*riid == IID_IUnknown || *riid == IID_IDropSource)
        {
            *ppv = pThis;
            NativeAddRef(pThis);
            return Win32.S_OK;
        }
        *ppv = 0;
        return Win32.E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DropSource_QueryContinueDrag(nint pThis, int fEscapePressed, uint grfKeyState)
    {
        if (fEscapePressed != 0)
        {
            return Win32.DRAGDROP_S_CANCEL;
        }

        if (Win32.GetCursorPos(out Win32.POINT pt))
        {
            GetState<DropSourceState>(pThis).UpdateCursor(pt);
        }

        if ((grfKeyState & Win32.MK_LBUTTON) == 0)
        {
            return Win32.DRAGDROP_S_DROP;
        }

        return Win32.S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DropSource_GiveFeedback(nint pThis, uint dwEffect) =>
        Win32.DRAGDROP_S_USEDEFAULTCURSORS;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_listenerAttached && _hostHwnd != 0)
        {
            Win32.RemoveClipboardFormatListener(_hostHwnd);
            _listenerAttached = false;
        }
    }
}
