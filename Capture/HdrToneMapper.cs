using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using SnapVault.Native;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace SnapVault.Capture;

internal readonly record struct HdrSelfTestResult(
    bool Passed,
    string DriverKind,
    string PixelSummary,
    string Message);

internal sealed unsafe class HdrToneMapper : IDisposable
{
    private const string HlslSource = """
        cbuffer ToneMapParams : register(b0)
        {
            float SdrWhiteScale;
            float MaxHdrScale;
            float ShoulderStart;
            float Mode;
        };

        Texture2D<float4> SrcTex : register(t0);

        struct VSOut
        {
            float4 Pos : SV_POSITION;
            float2 Uv  : TEXCOORD0;
        };

        VSOut VSMain(uint id : SV_VertexID)
        {
            VSOut o;
            o.Uv = float2((id << 1) & 2, id & 2);
            o.Pos = float4(o.Uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
            return o;
        }

        float3 LinearToSrgb(float3 c)
        {
            c = saturate(c);
            float3 low = c * 12.92;
            float3 high = 1.055 * pow(max(c, 0.0031308), 1.0 / 2.4) - 0.055;
            return (c <= 0.0031308) ? low : high;
        }

        float4 PSMain(VSOut input) : SV_TARGET
        {
            float4 hdr = SrcTex.Load(int3(input.Pos.xy, 0));
            if (Mode > 0.5)
            {
                return float4(saturate(hdr.rgb), 1.0);
            }

            float scale = max(SdrWhiteScale, 1.0);
            float3 linearRgb = max(hdr.rgb, 0.0) / scale;

            float y = dot(linearRgb, float3(0.2126, 0.7152, 0.0722));
            float shoulder = clamp(ShoulderStart, 0.5, 0.95);

            if (y > shoulder)
            {
                float head = 1.0 - shoulder;
                float yOut = shoulder + head * (1.0 - exp(-(y - shoulder) / max(head, 0.05)));
                float3 mapped = linearRgb * (yOut / max(y, 1e-5));

                // Gentle highlight desaturation prevents harsh channel clipping on bright HDR peaks.
                float desat = saturate((y - 1.0) / max(MaxHdrScale - 1.0, 1.0)) * 0.35;
                linearRgb = lerp(mapped, float3(yOut, yOut, yOut), desat);
            }

            float3 srgb = LinearToSrgb(linearRgb);
            return float4(srgb, 1.0);
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct ToneMapParams
    {
        public float SdrWhiteScale;
        public float MaxHdrScale;
        public float ShoulderStart;
        public float Mode;
    }

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11Buffer _constantBuffer;

    private ID3D11Texture2D? _outputTex;
    private ID3D11RenderTargetView? _outputRtv;
    private uint _outputWidth;
    private uint _outputHeight;
    private bool _disposed;

    internal HdrToneMapper(ID3D11Device device, ID3D11DeviceContext context)
    {
        _device = device;
        _context = context;

        ReadOnlyMemory<byte> vsBytecode = Compiler.Compile(HlslSource, "VSMain", "SnapVault_HdrToneMap.hlsl", "vs_4_0");
        ReadOnlyMemory<byte> psBytecode = Compiler.Compile(HlslSource, "PSMain", "SnapVault_HdrToneMap.hlsl", "ps_4_0");

        _vs = _device.CreateVertexShader(vsBytecode.Span);
        _ps = _device.CreatePixelShader(psBytecode.Span);

        _constantBuffer = _device.CreateBuffer(new BufferDescription(
            (uint)sizeof(ToneMapParams),
            BindFlags.ConstantBuffer,
            ResourceUsage.Dynamic,
            CpuAccessFlags.Write));
    }

    internal static bool IsHdrFormat(Format format) =>
        format == Format.R16G16B16A16_Float || format == Format.R10G10B10A2_UNorm;

    internal static bool IsHdrColorSpace(ColorSpaceType colorSpace) => colorSpace is
        ColorSpaceType.RgbFullG2084NoneP2020 or
        ColorSpaceType.RgbFullG10NoneP709 or
        ColorSpaceType.RgbStudioG2084NoneP2020 or
        ColorSpaceType.RgbStudioG24NoneP2020;

    internal static float QuerySdrWhiteScale(string gdiDeviceName)
    {
        try
        {
            int status = Win32.GetDisplayConfigBufferSizes(
                Win32.QDC_ONLY_ACTIVE_PATHS,
                out uint pathCount,
                out uint modeCount);
            if (status != 0 || pathCount == 0)
            {
                return 3.0f;
            }

            var paths = new Win32.DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new Win32.DISPLAYCONFIG_MODE_INFO[modeCount];

            fixed (Win32.DISPLAYCONFIG_PATH_INFO* pPaths = paths)
            fixed (Win32.DISPLAYCONFIG_MODE_INFO* pModes = modes)
            {
                status = Win32.QueryDisplayConfig(
                    Win32.QDC_ONLY_ACTIVE_PATHS,
                    ref pathCount,
                    pPaths,
                    ref modeCount,
                    pModes,
                    0);
                if (status != 0)
                {
                    return 3.0f;
                }
            }

            for (int i = 0; i < pathCount; i++)
            {
                var sourceName = new Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME
                {
                    header = new Win32.DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = Win32.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                        size = (uint)sizeof(Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME),
                        adapterId = paths[i].sourceInfo.adapterId,
                        id = paths[i].sourceInfo.id
                    }
                };

                if (Win32.DisplayConfigGetDeviceInfo(&sourceName.header) != 0)
                {
                    continue;
                }

                string pathDeviceName = new string(sourceName.viewGdiDeviceName);
                if (!string.Equals(pathDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var whiteLevel = new Win32.DISPLAYCONFIG_SDR_WHITE_LEVEL
                {
                    header = new Win32.DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = Win32.DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL,
                        size = (uint)sizeof(Win32.DISPLAYCONFIG_SDR_WHITE_LEVEL),
                        adapterId = paths[i].targetInfo.adapterId,
                        id = paths[i].targetInfo.id
                    }
                };

                if (Win32.DisplayConfigGetDeviceInfo(&whiteLevel.header) == 0 && whiteLevel.SDRWhiteLevel > 0)
                {
                    // SDRWhiteLevel is fixed-point where 1000 == 80 nits (1.0x scRGB).
                    return Math.Clamp(whiteLevel.SDRWhiteLevel / 1000.0f, 1.0f, 6.0f);
                }
            }
        }
        catch
        {
            // Fall back to default 240 nits (3.0x) if DisplayConfig query fails.
        }

        return 3.0f;
    }

    internal ID3D11Texture2D ToneMapToBgra8(ID3D11Texture2D hdrSource, float sdrWhiteScale, float maxLuminanceNits = 1000.0f)
    {
        float maxHdrScale = Math.Max(maxLuminanceNits / Math.Max(80.0f * sdrWhiteScale, 80.0f), 2.0f);
        var param = new ToneMapParams
        {
            SdrWhiteScale = Math.Clamp(sdrWhiteScale, 1.0f, 8.0f),
            MaxHdrScale = maxHdrScale,
            ShoulderStart = 0.80f,
            Mode = 0.0f
        };
        return RenderWithParams(hdrSource, param);
    }

    internal ID3D11Texture2D ConvertUnormToBgra8(ID3D11Texture2D unormSource)
    {
        var param = new ToneMapParams
        {
            SdrWhiteScale = 1.0f,
            MaxHdrScale = 2.0f,
            ShoulderStart = 0.80f,
            Mode = 1.0f
        };
        return RenderWithParams(unormSource, param);
    }

    private ID3D11Texture2D RenderWithParams(ID3D11Texture2D source, ToneMapParams param)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Texture2DDescription srcDesc = source.Description;
        EnsureOutputTarget(srcDesc.Width, srcDesc.Height);

        using ID3D11ShaderResourceView srv = _device.CreateShaderResourceView(source);

        MappedSubresource mappedCb = _context.Map(_constantBuffer, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            *(ToneMapParams*)mappedCb.DataPointer = param;
        }
        finally
        {
            _context.Unmap(_constantBuffer, 0);
        }

        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _context.IASetInputLayout(null);
        _context.VSSetShader(_vs);
        _context.PSSetShader(_ps);
        _context.PSSetConstantBuffer(0, _constantBuffer);
        _context.PSSetShaderResource(0, srv);
        _context.RSSetViewport(new Viewport(0, 0, srcDesc.Width, srcDesc.Height, 0.0f, 1.0f));
        _context.OMSetRenderTargets(_outputRtv!);

        _context.Draw(3, 0);

        // Unbind SRV and RTV immediately so source/output textures can be reused or copied cleanly.
        _context.PSSetShaderResource(0, null!);
        _context.OMSetRenderTargets((ID3D11RenderTargetView)null!);

        return _outputTex!;
    }

    internal static HdrSelfTestResult RunGpuSelfTest()
    {
        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        string driverKind = "Hardware";

        try
        {
            FeatureLevel[] levels = [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
            if (D3D11.D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    levels,
                    out device,
                    out _,
                    out context).Failure || device is null || context is null)
            {
                driverKind = "WARP";
                D3D11.D3D11CreateDevice(
                    null,
                    DriverType.Warp,
                    DeviceCreationFlags.BgraSupport,
                    levels,
                    out device,
                    out _,
                    out context).CheckError();
            }

            using (device)
            using (context)
            using (var mapper = new HdrToneMapper(device, context))
            {
                // 4x1 scRGB 16-bit float pixels: black (0.0), midtone (0.5), SDR white (3.0), bright HDR peak (10.0).
                ushort[] halfPixels = new ushort[4 * 4];
                float[] testValues = [0.0f, 0.5f, 3.0f, 10.0f];
                for (int i = 0; i < 4; i++)
                {
                    ushort h = BitConverter.HalfToUInt16Bits((Half)testValues[i]);
                    halfPixels[i * 4 + 0] = h;
                    halfPixels[i * 4 + 1] = h;
                    halfPixels[i * 4 + 2] = h;
                    halfPixels[i * 4 + 3] = BitConverter.HalfToUInt16Bits((Half)1.0f);
                }

                fixed (ushort* pData = halfPixels)
                {
                    var hdrDesc = new Texture2DDescription(
                        Format.R16G16B16A16_Float,
                        4,
                        1,
                        1,
                        1,
                        BindFlags.ShaderResource,
                        ResourceUsage.Immutable);
                    var subresource = new SubresourceData(pData, 4 * 8);

                    using ID3D11Texture2D hdrTex = device.CreateTexture2D(hdrDesc, [subresource]);
                    ID3D11Texture2D sdrTex = mapper.ToneMapToBgra8(hdrTex, sdrWhiteScale: 3.0f, maxLuminanceNits: 1000.0f);

                    var stagingDesc = new Texture2DDescription(
                        Format.B8G8R8A8_UNorm,
                        4,
                        1,
                        1,
                        1,
                        BindFlags.None,
                        ResourceUsage.Staging,
                        CpuAccessFlags.Read);

                    using ID3D11Texture2D staging = device.CreateTexture2D(stagingDesc);
                    context.CopyResource(staging, sdrTex);

                    MappedSubresource mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                    try
                    {
                        byte* row = (byte*)mapped.DataPointer;
                        byte p0 = row[0];
                        byte p1 = row[4];
                        byte p2 = row[8];
                        byte p3 = row[12];

                        bool monotonic = p0 == 0 && p1 > 0 && p1 < p2 && p2 < p3 && p3 >= 245;
                        string summary = $"[0.0->{p0}, 0.5->{p1}, 3.0->{p2}, 10.0->{p3}]";
                        return new HdrSelfTestResult(
                            monotonic,
                            driverKind,
                            summary,
                            monotonic ? "HDR->SDR tone-mapping curve verified." : "Unexpected tone-mapping output values.");
                    }
                    finally
                    {
                        context.Unmap(staging, 0);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return new HdrSelfTestResult(false, driverKind, "N/A", ex.Message);
        }
    }

    private void EnsureOutputTarget(uint width, uint height)
    {
        if (_outputTex is not null && _outputWidth == width && _outputHeight == height)
        {
            return;
        }

        _outputRtv?.Dispose();
        _outputRtv = null;
        _outputTex?.Dispose();
        _outputTex = null;

        var desc = new Texture2DDescription(
            Format.B8G8R8A8_UNorm,
            width,
            height,
            1,
            1,
            BindFlags.RenderTarget | BindFlags.ShaderResource,
            ResourceUsage.Default);

        _outputTex = _device.CreateTexture2D(desc);
        _outputRtv = _device.CreateRenderTargetView(_outputTex);
        _outputWidth = width;
        _outputHeight = height;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _outputRtv?.Dispose();
        _outputTex?.Dispose();
        _constantBuffer.Dispose();
        _ps.Dispose();
        _vs.Dispose();
    }
}
