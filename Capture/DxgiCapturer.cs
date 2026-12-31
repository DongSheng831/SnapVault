using System.Diagnostics;
using SnapVault.Native;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace SnapVault.Capture;

internal readonly record struct MonitorCaptureInfo(
    string DeviceName,
    Win32.RECT DesktopBounds,
    Format SourceFormat,
    bool IsHdr,
    float SdrWhiteScale,
    float MaxLuminanceNits,
    ModeRotation Rotation);

internal sealed unsafe class CapturedScreen : IDisposable
{
    private byte[] _bgraPixels;
    private bool _disposed;

    internal Win32.RECT VirtualBounds { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal int Stride { get; }
    internal byte[] BgraPixels => _bgraPixels;
    internal IReadOnlyList<MonitorCaptureInfo> Monitors { get; }
    internal double ElapsedMilliseconds { get; }
    internal bool AnyHdrMonitor { get; }

    internal CapturedScreen(
        Win32.RECT virtualBounds,
        byte[] bgraPixels,
        IReadOnlyList<MonitorCaptureInfo> monitors,
        double elapsedMilliseconds)
    {
        VirtualBounds = virtualBounds;
        Width = virtualBounds.Width;
        Height = virtualBounds.Height;
        Stride = Width * 4;
        _bgraPixels = bgraPixels;
        Monitors = monitors;
        ElapsedMilliseconds = elapsedMilliseconds;
        AnyHdrMonitor = monitors.Any(m => m.IsHdr);
    }

    internal void GetPixelBgr(int screenX, int screenY, out byte r, out byte g, out byte b)
    {
        if (_disposed || Width <= 0 || Height <= 0 || _bgraPixels.Length < 4)
        {
            r = g = b = 0;
            return;
        }

        int localX = Math.Clamp(screenX - VirtualBounds.Left, 0, Width - 1);
        int localY = Math.Clamp(screenY - VirtualBounds.Top, 0, Height - 1);
        long offset = (long)localY * Stride + (long)localX * 4;
        if (offset < 0 || offset + 2 >= _bgraPixels.Length)
        {
            r = g = b = 0;
            return;
        }

        b = _bgraPixels[offset + 0];
        g = _bgraPixels[offset + 1];
        r = _bgraPixels[offset + 2];
    }

    internal string FormatHexColor(int screenX, int screenY)
    {
        GetPixelBgr(screenX, screenY, out byte r, out byte g, out byte b);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    internal byte[] CropBgra(Win32.RECT screenRect, out int cropWidth, out int cropHeight)
    {
        Win32.RECT clipped = Win32.RECT.Intersect(screenRect, VirtualBounds);
        cropWidth = clipped.Width;
        cropHeight = clipped.Height;
        if (_disposed || cropWidth <= 0 || cropHeight <= 0)
        {
            cropWidth = 0;
            cropHeight = 0;
            return [];
        }

        int srcStartX = clipped.Left - VirtualBounds.Left;
        int srcStartY = clipped.Top - VirtualBounds.Top;
        long requiredBytes = (long)(srcStartY + cropHeight - 1) * Stride + (long)(srcStartX + cropWidth) * 4;
        if (srcStartX < 0 || srcStartY < 0 || requiredBytes > _bgraPixels.Length)
        {
            cropWidth = 0;
            cropHeight = 0;
            return [];
        }

        int dstStride = cropWidth * 4;
        byte[] result = new byte[dstStride * cropHeight];

        fixed (byte* pSrcBase = _bgraPixels)
        fixed (byte* pDstBase = result)
        {
            for (int y = 0; y < cropHeight; y++)
            {
                byte* srcRow = pSrcBase + (srcStartY + y) * Stride + srcStartX * 4;
                byte* dstRow = pDstBase + y * dstStride;
                Buffer.MemoryCopy(srcRow, dstRow, dstStride, dstStride);
            }
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bgraPixels = [];
    }
}

internal sealed unsafe class DxgiCapturer : IDisposable
{
    private sealed class OutputSession : IDisposable
    {
        public required IDXGIOutput Output { get; init; }
        public required IDXGIOutputDuplication Duplication { get; init; }
        public MonitorCaptureInfo Info;
        public ID3D11Texture2D? StagingTex;
        public uint StagingWidth;
        public uint StagingHeight;
        public bool HasCachedFrame;

        public void EnsureStagingTexture(ID3D11Device device, uint width, uint height)
        {
            if (StagingTex is not null && StagingWidth == width && StagingHeight == height)
            {
                return;
            }

            StagingTex?.Dispose();
            StagingTex = null;
            var desc = new Texture2DDescription(
                Format.B8G8R8A8_UNorm,
                width,
                height,
                1,
                1,
                BindFlags.None,
                ResourceUsage.Staging,
                CpuAccessFlags.Read);

            StagingTex = device.CreateTexture2D(desc);
            StagingWidth = width;
            StagingHeight = height;
            HasCachedFrame = false;
        }

        public void Dispose()
        {
            StagingTex?.Dispose();
            StagingTex = null;
            Duplication.Dispose();
            Output.Dispose();
        }
    }

    private sealed class AdapterSession : IDisposable
    {
        public required IDXGIAdapter1 Adapter { get; init; }
        public required ID3D11Device Device { get; init; }
        public required ID3D11DeviceContext Context { get; init; }
        public List<OutputSession> Outputs { get; } = [];
        public HdrToneMapper? ToneMapper;

        public HdrToneMapper GetOrCreateToneMapper()
        {
            ToneMapper ??= new HdrToneMapper(Device, Context);
            return ToneMapper;
        }

        public void Dispose()
        {
            foreach (OutputSession output in Outputs)
            {
                output.Dispose();
            }
            Outputs.Clear();
            ToneMapper?.Dispose();
            ToneMapper = null;
            Context.Dispose();
            Device.Dispose();
            Adapter.Dispose();
        }
    }

    private readonly object _sync = new();
    private readonly List<AdapterSession> _adapters = [];
    private bool _initialized;
    private volatile bool _topologyDirty;
    private bool _disposed;

    internal string LastDiagnostics { get; private set; } = string.Empty;

    internal void InvalidateTopology() => _topologyDirty = true;

    internal void WarmUp()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialized && _adapters.Count > 0 && !HasTopologyChanged())
            {
                return;
            }

            RebuildSessions();
            _topologyDirty = false;
        }
    }

    internal CapturedScreen CaptureAllMonitors(bool forceFreshFrame = false)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_initialized || _adapters.Count == 0 || HasTopologyChanged())
            {
                RebuildSessions();
                _topologyDirty = false;
            }

            var sw = Stopwatch.StartNew();

            bool retryOnAccessLost = true;
            while (true)
            {
                try
                {
                    return CaptureCore(sw, forceFreshFrame);
                }
                catch (SharpGen.Runtime.SharpGenException ex) when (
                    retryOnAccessLost && ShouldRebuildOnError(ex))
                {
                    retryOnAccessLost = false;
                    RebuildSessions();
                    _topologyDirty = false;
                }
            }
        }
    }

    private static bool ShouldRebuildOnError(SharpGen.Runtime.SharpGenException ex) =>
        ex.ResultCode == Vortice.DXGI.ResultCode.AccessLost ||
        ex.ResultCode == Vortice.DXGI.ResultCode.InvalidCall ||
        ex.ResultCode == Vortice.DXGI.ResultCode.DeviceRemoved ||
        ex.ResultCode == Vortice.DXGI.ResultCode.DeviceReset ||
        ex.ResultCode == Vortice.DXGI.ResultCode.SessionDisconnected ||
        ex.ResultCode.Code == unchecked((int)0x80070005);

    private bool HasTopologyChanged()
    {
        if (_topologyDirty)
        {
            return true;
        }

        int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vw = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
        int vh = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);
        if (vw <= 0 || vh <= 0)
        {
            return false;
        }

        var currentVirtual = new Win32.RECT(vx, vy, vx + vw, vy + vh);
        Win32.RECT cachedVirtual = default;
        foreach (AdapterSession adapter in _adapters)
        {
            foreach (OutputSession output in adapter.Outputs)
            {
                cachedVirtual = Win32.RECT.Union(cachedVirtual, output.Info.DesktopBounds);
            }
        }

        return cachedVirtual.Left != currentVirtual.Left ||
               cachedVirtual.Top != currentVirtual.Top ||
               cachedVirtual.Right != currentVirtual.Right ||
               cachedVirtual.Bottom != currentVirtual.Bottom;
    }

    private CapturedScreen CaptureCore(Stopwatch sw, bool forceFreshFrame)
    {
        if (_adapters.Count == 0)
        {
            throw new InvalidOperationException($"No active DXGI desktop outputs found for capture. {LastDiagnostics}");
        }

        Win32.RECT virtualBounds = default;
        var monitorInfos = new List<MonitorCaptureInfo>();

        foreach (AdapterSession adapter in _adapters)
        {
            foreach (OutputSession output in adapter.Outputs)
            {
                AcquireOutputFrame(adapter, output, forceFreshFrame);
                virtualBounds = Win32.RECT.Union(virtualBounds, output.Info.DesktopBounds);
                monitorInfos.Add(output.Info);
            }
        }

        if (virtualBounds.IsEmpty)
        {
            throw new InvalidOperationException("Computed virtual desktop bounds are empty.");
        }

        int totalWidth = virtualBounds.Width;
        int totalHeight = virtualBounds.Height;
        int totalStride = totalWidth * 4;
        byte[] canvas = new byte[totalStride * totalHeight];

        fixed (byte* pCanvas = canvas)
        {
            foreach (AdapterSession adapter in _adapters)
            {
                foreach (OutputSession output in adapter.Outputs)
                {
                    if (output.StagingTex is null || !output.HasCachedFrame)
                    {
                        continue;
                    }

                    MappedSubresource mapped = adapter.Context.Map(
                        output.StagingTex,
                        0,
                        MapMode.Read,
                        Vortice.Direct3D11.MapFlags.None);
                    try
                    {
                        BlitOutputToCanvas(
                            (byte*)mapped.DataPointer,
                            (int)mapped.RowPitch,
                            (int)output.StagingWidth,
                            (int)output.StagingHeight,
                            output.Info.DesktopBounds,
                            output.Info.Rotation,
                            pCanvas,
                            totalStride,
                            virtualBounds);
                    }
                    finally
                    {
                        adapter.Context.Unmap(output.StagingTex, 0);
                    }
                }
            }
        }

        return new CapturedScreen(virtualBounds, canvas, monitorInfos, sw.Elapsed.TotalMilliseconds);
    }

    private static void AcquireOutputFrame(AdapterSession adapter, OutputSession output, bool forceFreshFrame = false)
    {
        if (forceFreshFrame)
        {
            Win32.DwmFlush();
        }

        int maxAttempts = output.HasCachedFrame && !forceFreshFrame ? 2 : 4;
        bool dwmFlushed = forceFreshFrame;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            uint timeoutMs = attempt == 0
                ? (forceFreshFrame ? 40u : (output.HasCachedFrame ? 8u : 60u))
                : (output.HasCachedFrame ? 8u : 30u);

            SharpGen.Runtime.Result hr = output.Duplication.AcquireNextFrame(
                timeoutMs,
                out OutduplFrameInfo frameInfo,
                out IDXGIResource? desktopResource);

            if (hr == Vortice.DXGI.ResultCode.WaitTimeout)
            {
                if (output.HasCachedFrame)
                {
                    return;
                }

                if (attempt + 1 < maxAttempts)
                {
                    continue;
                }

                // First-time frame acquisition fallback with slightly longer wait.
                hr = output.Duplication.AcquireNextFrame(150u, out frameInfo, out desktopResource);
                if (hr == Vortice.DXGI.ResultCode.WaitTimeout)
                {
                    return;
                }
            }

            if (hr.Failure)
            {
                hr.CheckError();
            }

            bool shouldDrain = false;
            try
            {
                if (desktopResource is null)
                {
                    return;
                }

                if (frameInfo.LastPresentTime == 0)
                {
                    // Pointer-only update: desktop texture was NOT updated.
                    if (output.HasCachedFrame)
                    {
                        if (attempt + 1 < maxAttempts)
                        {
                            continue;
                        }
                        return;
                    }

                    if (attempt + 1 < maxAttempts)
                    {
                        if (!dwmFlushed)
                        {
                            Win32.DwmFlush();
                            dwmFlushed = true;
                        }
                        continue;
                    }

                    // Final fallback for a completely static cold desktop.
                    Win32.DwmFlush();
                    output.Output.WaitForVBlank();
                    using ID3D11Texture2D fallbackTex = desktopResource.QueryInterface<ID3D11Texture2D>();
                    if (fallbackTex.Description.Width > 0)
                    {
                        CopyOrConvertTexture(adapter, output, fallbackTex);
                        output.HasCachedFrame = true;
                    }
                    return;
                }

                using ID3D11Texture2D srcTex = desktopResource.QueryInterface<ID3D11Texture2D>();
                CopyOrConvertTexture(adapter, output, srcTex);
                output.HasCachedFrame = true;
                shouldDrain = true;
            }
            finally
            {
                desktopResource?.Dispose();
                output.Duplication.ReleaseFrame();
            }

            if (shouldDrain)
            {
                DrainQueuedFrames(adapter, output);
                return;
            }
        }
    }

    private static void DrainQueuedFrames(AdapterSession adapter, OutputSession output)
    {
        for (int drain = 0; drain < 3; drain++)
        {
            SharpGen.Runtime.Result hr = output.Duplication.AcquireNextFrame(
                0u,
                out OutduplFrameInfo frameInfo,
                out IDXGIResource? desktopResource);

            if (hr == Vortice.DXGI.ResultCode.WaitTimeout)
            {
                break;
            }

            if (hr.Failure)
            {
                hr.CheckError();
            }

            try
            {
                if (desktopResource is null || frameInfo.LastPresentTime == 0)
                {
                    continue;
                }

                using ID3D11Texture2D srcTex = desktopResource.QueryInterface<ID3D11Texture2D>();
                CopyOrConvertTexture(adapter, output, srcTex);
            }
            finally
            {
                desktopResource?.Dispose();
                output.Duplication.ReleaseFrame();
            }
        }
    }

    private static void CopyOrConvertTexture(AdapterSession adapter, OutputSession output, ID3D11Texture2D srcTex)
    {
        Texture2DDescription srcDesc = srcTex.Description;
        output.EnsureStagingTexture(adapter.Device, srcDesc.Width, srcDesc.Height);

        bool isHdr = srcDesc.Format == Format.R16G16B16A16_Float;
        if (srcDesc.Format == Format.R16G16B16A16_Float)
        {
            HdrToneMapper mapper = adapter.GetOrCreateToneMapper();
            ID3D11Texture2D sdrTex = mapper.ToneMapToBgra8(
                srcTex,
                output.Info.SdrWhiteScale,
                output.Info.MaxLuminanceNits);
            adapter.Context.CopyResource(output.StagingTex!, sdrTex);
        }
        else if (srcDesc.Format == Format.R10G10B10A2_UNorm)
        {
            HdrToneMapper mapper = adapter.GetOrCreateToneMapper();
            ID3D11Texture2D sdrTex = mapper.ConvertUnormToBgra8(srcTex);
            adapter.Context.CopyResource(output.StagingTex!, sdrTex);
        }
        else
        {
            adapter.Context.CopyResource(output.StagingTex!, srcTex);
        }

        output.Info = output.Info with
        {
            SourceFormat = srcDesc.Format,
            IsHdr = isHdr || output.Info.IsHdr
        };
    }

    private static void BlitOutputToCanvas(
        byte* srcBase,
        int srcPitch,
        int srcWidth,
        int srcHeight,
        Win32.RECT destRect,
        ModeRotation rotation,
        byte* dstBase,
        int dstStride,
        Win32.RECT virtualBounds)
    {
        int dstWidth = destRect.Width;
        int dstHeight = destRect.Height;
        int offsetX = destRect.Left - virtualBounds.Left;
        int offsetY = destRect.Top - virtualBounds.Top;

        if (rotation == ModeRotation.Identity || (srcWidth == dstWidth && srcHeight == dstHeight))
        {
            int copyWidth = Math.Min(srcWidth, dstWidth);
            int copyHeight = Math.Min(srcHeight, dstHeight);
            int rowBytes = copyWidth * 4;

            for (int y = 0; y < copyHeight; y++)
            {
                byte* sRow = srcBase + y * srcPitch;
                byte* dRow = dstBase + (offsetY + y) * dstStride + offsetX * 4;
                Buffer.MemoryCopy(sRow, dRow, rowBytes, rowBytes);
            }
            return;
        }

        // Rotation fallback when desktop duplication delivers pre-rotated surface dimensions.
        for (int dy = 0; dy < dstHeight; dy++)
        {
            uint* dRow = (uint*)(dstBase + (offsetY + dy) * dstStride + offsetX * 4);
            for (int dx = 0; dx < dstWidth; dx++)
            {
                int sx;
                int sy;
                switch (rotation)
                {
                    case ModeRotation.Rotate90:
                        sx = dy;
                        sy = srcHeight - 1 - dx;
                        break;
                    case ModeRotation.Rotate180:
                        sx = srcWidth - 1 - dx;
                        sy = srcHeight - 1 - dy;
                        break;
                    case ModeRotation.Rotate270:
                        sx = srcWidth - 1 - dy;
                        sy = dx;
                        break;
                    default:
                        sx = dx;
                        sy = dy;
                        break;
                }

                if ((uint)sx < (uint)srcWidth && (uint)sy < (uint)srcHeight)
                {
                    dRow[dx] = *(uint*)(srcBase + sy * srcPitch + sx * 4);
                }
            }
        }
    }

    private void RebuildSessions()
    {
        ClearSessions();
        var diag = new System.Text.StringBuilder();

        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

        var candidateAdapters = new List<(IDXGIAdapter1 Adapter, bool IsSoftware, string Name)>();
        for (uint adapterIndex = 0; factory.EnumAdapters1(adapterIndex, out IDXGIAdapter1 adapter).Success; adapterIndex++)
        {
            AdapterDescription1 desc = adapter.Description1;
            bool isSoftware = (desc.Flags & AdapterFlags.Software) != 0;
            candidateAdapters.Add((adapter, isSoftware, desc.Description ?? $"Adapter{adapterIndex}"));
        }

        bool hasHardware = candidateAdapters.Any(a => !a.IsSoftware);
        FeatureLevel[] featureLevels = [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];

        for (int aIdx = 0; aIdx < candidateAdapters.Count; aIdx++)
        {
            (IDXGIAdapter1 adapter, bool isSoftware, string adapterName) = candidateAdapters[aIdx];
            if (hasHardware && isSoftware)
            {
                diag.Append($"[{adapterName}: skipped software]; ");
                adapter.Dispose();
                continue;
            }

            var attachedOutputs = new List<IDXGIOutput>();
            try
            {
                for (uint outIndex = 0; adapter.EnumOutputs(outIndex, out IDXGIOutput output).Success; outIndex++)
                {
                    if (output.Description.AttachedToDesktop)
                    {
                        attachedOutputs.Add(output);
                    }
                    else
                    {
                        output.Dispose();
                    }
                }

                if (attachedOutputs.Count == 0)
                {
                    diag.Append($"[{adapterName}: 0 attached outputs]; ");
                    adapter.Dispose();
                    continue;
                }

                SharpGen.Runtime.Result d3dHr = D3D11.D3D11CreateDevice(
                        adapter,
                        DriverType.Unknown,
                        DeviceCreationFlags.BgraSupport,
                        featureLevels,
                        out ID3D11Device? device,
                        out _,
                        out ID3D11DeviceContext? context);
                if (d3dHr.Failure ||
                    device is null ||
                    context is null)
                {
                    diag.Append($"[{adapterName}: D3D11CreateDevice HR=0x{d3dHr.Code:X8}]; ");
                    context?.Dispose();
                    device?.Dispose();
                    foreach (IDXGIOutput o in attachedOutputs) o.Dispose();
                    adapter.Dispose();
                    continue;
                }

                var session = new AdapterSession
                {
                    Adapter = adapter,
                    Device = device,
                    Context = context
                };

                for (int oIdx = 0; oIdx < attachedOutputs.Count; oIdx++)
                {
                    IDXGIOutput output = attachedOutputs[oIdx];
                    OutputSession? outputSession = CreateOutputSession(device, output, out string outDiag);
                    diag.Append($"[{adapterName}->{outDiag}]; ");
                    if (outputSession is not null)
                    {
                        // Prime staging buffer once during warm-up so hotkey capture has a cached frame fallback.
                        try
                        {
                            AcquireOutputFrame(session, outputSession);
                        }
                        catch
                        {
                            // Ignore prime timeout/transient errors; CaptureAllMonitors handles fresh acquire.
                        }
                        session.Outputs.Add(outputSession);
                    }
                    else
                    {
                        output.Dispose();
                    }
                }
                attachedOutputs.Clear();

                if (session.Outputs.Count > 0)
                {
                    _adapters.Add(session);
                }
                else
                {
                    session.Dispose();
                }
            }
            catch
            {
                foreach (IDXGIOutput o in attachedOutputs) o.Dispose();
                adapter.Dispose();
                for (int rem = aIdx + 1; rem < candidateAdapters.Count; rem++)
                {
                    candidateAdapters[rem].Adapter.Dispose();
                }
                throw;
            }
        }

        LastDiagnostics = diag.ToString();
        _initialized = true;
    }

    private static OutputSession? CreateOutputSession(ID3D11Device device, IDXGIOutput output, out string diag)
    {
        OutputDescription desc = output.Description;
        RawRect rawCoords = desc.DesktopCoordinates;
        var bounds = new Win32.RECT(rawCoords.Left, rawCoords.Top, rawCoords.Right, rawCoords.Bottom);
        string deviceName = desc.DeviceName ?? string.Empty;

        bool isHdr = false;
        float maxLum = 1000.0f;

        using (IDXGIOutput6? output6 = output.QueryInterfaceOrNull<IDXGIOutput6>())
        {
            if (output6 is not null)
            {
                OutputDescription1 desc1 = output6.Description1;
                isHdr = HdrToneMapper.IsHdrColorSpace(desc1.ColorSpace) || desc1.BitsPerColor > 8;
                if (desc1.MaxLuminance > 100.0f)
                {
                    maxLum = desc1.MaxLuminance;
                }
            }
        }

        float sdrWhiteScale = HdrToneMapper.QuerySdrWhiteScale(deviceName);

        IDXGIOutputDuplication? duplication = null;
        string dupErr = string.Empty;
        using (IDXGIOutput5? output5 = output.QueryInterfaceOrNull<IDXGIOutput5>())
        {
            if (output5 is not null)
            {
                Format[] supportedFormats = [Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm];
                fixed (Format* pFormats = supportedFormats)
                {
                    nint* vtbl = *(nint**)output5.NativePointer;
                    var fn = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, Format*, nint*, int>)vtbl[26];
                    nint dupPtr = 0;
                    int hr = fn(
                        output5.NativePointer,
                        device.NativePointer,
                        0u,
                        (uint)supportedFormats.Length,
                        pFormats,
                        &dupPtr);
                    if (hr >= 0 && dupPtr != 0)
                    {
                        duplication = new IDXGIOutputDuplication(dupPtr);
                    }
                    else
                    {
                        dupErr = $"Dup1:HR=0x{hr:X8}";
                    }
                }
            }
        }

        if (duplication is null)
        {
            using IDXGIOutput1? output1 = output.QueryInterfaceOrNull<IDXGIOutput1>();
            if (output1 is not null)
            {
                try
                {
                    duplication = output1.DuplicateOutput(device);
                }
                catch (Exception ex)
                {
                    dupErr += $" Dup0:{ex.Message}";
                    duplication = null;
                }
            }
        }

        if (duplication is null)
        {
            diag = $"{deviceName}: FAILED ({dupErr.Trim()})";
            return null;
        }

        diag = $"{deviceName}: OK ({bounds.Width}x{bounds.Height})";

        var info = new MonitorCaptureInfo(
            deviceName,
            bounds,
            isHdr ? Format.R16G16B16A16_Float : Format.B8G8R8A8_UNorm,
            isHdr,
            sdrWhiteScale,
            maxLum,
            desc.Rotation);

        return new OutputSession
        {
            Output = output,
            Duplication = duplication,
            Info = info
        };
    }

    private void ClearSessions()
    {
        foreach (AdapterSession adapter in _adapters)
        {
            adapter.Dispose();
        }
        _adapters.Clear();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            ClearSessions();
            _initialized = false;
        }
    }
}
