using System.Drawing;
using System.IO.Compression;
using System.Numerics;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace SnapVault.Capture;

internal sealed record CompositeImageResult(byte[] BgraPixels, int Width, int Height);

internal static unsafe class CleanShareComposer
{
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    internal static string GetThemeDisplayName(int themeIndex) => (Math.Abs(themeIndex) % 3) switch
    {
        1 => "云雾灰",
        2 => "暖纸白",
        _ => "深邃靛蓝"
    };

    internal static CompositeImageResult Compose(
        byte[] rawCropBgra,
        int width,
        int height,
        IReadOnlyList<VectorAnnotation> annotations,
        CleanShareStyle? cleanShare)
    {
        if (width <= 0 || height <= 0 || rawCropBgra.Length < width * height * 4)
        {
            return new CompositeImageResult([], 0, 0);
        }

        bool hasActiveAnnotations = false;
        for (int i = 0; i < annotations.Count; i++)
        {
            if (annotations[i].IsActive)
            {
                hasActiveAnnotations = true;
                break;
            }
        }

        FoldCutLayout foldLayout = FoldCutEngine.BuildLayout(height, annotations);
        bool enableCleanShare = cleanShare is { Enabled: true };
        if (!enableCleanShare && !hasActiveAnnotations && !foldLayout.HasFolds)
        {
            return new CompositeImageResult(rawCropBgra, width, height);
        }

        // Guard D3D11 16384px max texture height: fold in CPU BGRA if raw height exceeds GPU limit.
        if (height > 16384)
        {
            if (!foldLayout.HasFolds)
            {
                return new CompositeImageResult(rawCropBgra, width, height);
            }

            byte[] foldedBgra = FoldCutEngine.ComposeFoldedBgra(rawCropBgra, width, height, foldLayout, out int foldedH);
            if (!enableCleanShare || foldedH > 16384)
            {
                return new CompositeImageResult(foldedBgra, width, foldedH);
            }

            rawCropBgra = foldedBgra;
            height = foldedH;
            foldLayout = FoldCutLayout.Empty(height);
        }

        CreateOffscreenContext(
            out ID3D11Device d3dDevice,
            out ID3D11DeviceContext d3dContext,
            out IDXGIDevice dxgiDevice,
            out ID2D1Factory1 d2dFactory,
            out ID2D1Device d2dDevice,
            out ID2D1DeviceContext dc,
            out IDWriteFactory dwriteFactory);

        using (d3dDevice)
        using (d3dContext)
        using (dxgiDevice)
        using (d2dFactory)
        using (d2dDevice)
        using (dc)
        using (dwriteFactory)
        {
            dc.SetDpi(96.0f, 96.0f);

            // Stage 1: Render raw crop + vector annotations onto an offscreen target.
            using ID3D11Texture2D annotatedTex = CreateRenderTargetTexture(d3dDevice, (uint)width, (uint)height);
            using IDXGISurface annotatedSurface = annotatedTex.QueryInterface<IDXGISurface>();
            using ID2D1Bitmap1 annotatedTargetBmp = dc.CreateBitmapFromDxgiSurface(
                annotatedSurface,
                new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                    96.0f,
                    96.0f,
                    BitmapOptions.Target));

            using ID2D1Bitmap1 rawBmp = CreateBitmapFromBgra(dc, rawCropBgra, width, height, Vortice.DCommon.AlphaMode.Ignore);

            dc.Target = annotatedTargetBmp;
            dc.BeginDraw();
            try
            {
                var cropRect = new RawRectF(0, 0, width, height);
                dc.DrawBitmap(rawBmp, cropRect, 1.0f, BitmapInterpolationMode.NearestNeighbor, cropRect);

                if (hasActiveAnnotations)
                {
                    AnnotationRenderer.DrawAnnotations(
                        d2dFactory,
                        dc,
                        dwriteFactory,
                        rawCropBgra,
                        width,
                        height,
                        width * 4,
                        sourceOriginX: 0,
                        sourceOriginY: 0,
                        drawOriginX: 0f,
                        drawOriginY: 0f,
                        selectionWidth: width,
                        selectionHeight: height,
                        annotations: annotations,
                        draftAnnotation: null,
                        isLivePreview: false,
                        hoveredInactiveMaskId: null,
                        cache: null,
                        uiScale: 1.0f,
                        skipNumberBubbles: foldLayout.HasFolds);
                }
            }
            finally
            {
                dc.EndDraw();
                dc.Target = null;
            }

            // Stage 1.5: Fold-Cut offscreen segment cropping, seamless stitching, mapped bubbles & wavy creases.
            ID3D11Texture2D? foldedTex = null;
            IDXGISurface? foldedSurface = null;
            ID2D1Bitmap1? foldedTargetBmp = null;
            ID3D11Texture2D composedTex = annotatedTex;
            ID2D1Bitmap1 composedBmp = annotatedTargetBmp;
            int effectiveHeight = height;

            try
            {
                if (foldLayout.HasFolds)
                {
                    effectiveHeight = foldLayout.FoldedHeight;
                    foldedTex = CreateRenderTargetTexture(d3dDevice, (uint)width, (uint)effectiveHeight);
                    foldedSurface = foldedTex.QueryInterface<IDXGISurface>();
                    foldedTargetBmp = dc.CreateBitmapFromDxgiSurface(
                        foldedSurface,
                        new BitmapProperties1(
                            new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                            96.0f,
                            96.0f,
                            BitmapOptions.Target));

                    dc.Target = foldedTargetBmp;
                    dc.BeginDraw();
                    try
                    {
                        dc.Clear(new Color4(0f, 0f, 0f, 0f));
                        FoldCutEngine.RenderFoldedComposite(
                            d2dFactory,
                            dc,
                            dwriteFactory,
                            annotatedTargetBmp,
                            width,
                            foldLayout,
                            hasActiveAnnotations ? annotations : null,
                            isLivePreview: false);
                    }
                    finally
                    {
                        dc.EndDraw();
                        dc.Target = null;
                    }

                    composedTex = foldedTex;
                    composedBmp = foldedTargetBmp;
                }

                if (!enableCleanShare || cleanShare is null)
                {
                    byte[] annotatedBytes = ReadbackTextureBgra(d3dDevice, d3dContext, composedTex, width, effectiveHeight);
                    return new CompositeImageResult(annotatedBytes, width, effectiveHeight);
                }

                // Stage 2: Clean Share framing (rounded corners, diffused soft shadow, restrained gradient backdrop).
                float basePad = cleanShare.Padding > 0f
                    ? cleanShare.Padding
                    : 28f;

                int padSide = (int)MathF.Round(basePad);
                int padTop = (int)MathF.Round(basePad);
                int padBottom = (int)MathF.Round(basePad + 6f);
                int outW = width + padSide * 2;
                int outH = effectiveHeight + padTop + padBottom;
                float cornerR = Math.Clamp(cleanShare.CornerRadius, 6f, Math.Min(width, effectiveHeight) * 0.14f);

                // Clip annotated screenshot to a clean rounded card with transparent corners.
                using ID3D11Texture2D cardTex = CreateRenderTargetTexture(d3dDevice, (uint)width, (uint)effectiveHeight);
                using IDXGISurface cardSurface = cardTex.QueryInterface<IDXGISurface>();
                using ID2D1Bitmap1 cardBmp = dc.CreateBitmapFromDxgiSurface(
                    cardSurface,
                    new BitmapProperties1(
                        new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                        96.0f,
                        96.0f,
                        BitmapOptions.Target));

                dc.Target = cardBmp;
                dc.BeginDraw();
                try
                {
                    dc.Clear(new Color4(0f, 0f, 0f, 0f));
                    using ID2D1RoundedRectangleGeometry cardClip = d2dFactory.CreateRoundedRectangleGeometry(
                        new RoundedRectangle(new RectangleF(0f, 0f, width, effectiveHeight), cornerR, cornerR));

                    var layerParams = new LayerParameters
                    {
                        ContentBounds = new RawRectF(0f, 0f, width, effectiveHeight),
                        GeometricMask = cardClip,
                        MaskAntialiasMode = AntialiasMode.PerPrimitive,
                        MaskTransform = Matrix3x2.Identity,
                        Opacity = 1.0f,
                        LayerOptions = LayerOptions.None
                    };

                    dc.PushLayer(layerParams, null);
                    try
                    {
                        dc.DrawBitmap(
                            composedBmp,
                            new RawRectF(0, 0, width, effectiveHeight),
                            1.0f,
                            BitmapInterpolationMode.Linear,
                            new RawRectF(0, 0, width, effectiveHeight));
                    }
                    finally
                    {
                        dc.PopLayer();
                    }
                }
                finally
                {
                    dc.EndDraw();
                    dc.Target = null;
                }

                // Composite backdrop gradient + layered diffused shadow + rounded screenshot card + subtle rim.
                using ID3D11Texture2D finalTex = CreateRenderTargetTexture(d3dDevice, (uint)outW, (uint)outH);
                using IDXGISurface finalSurface = finalTex.QueryInterface<IDXGISurface>();
                using ID2D1Bitmap1 finalBmp = dc.CreateBitmapFromDxgiSurface(
                    finalSurface,
                    new BitmapProperties1(
                        new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                        96.0f,
                        96.0f,
                        BitmapOptions.Target));

                int theme = Math.Abs(cleanShare.ThemeIndex) % 3;
                GetThemeColors(theme, out Color4 c0, out Color4 c1, out Color4 c2, out Color4 rimColor);

                dc.Target = finalBmp;
                dc.BeginDraw();
                try
                {
                    GradientStop[] stops =
                    [
                        new GradientStop(0.0f, c0),
                        new GradientStop(0.52f, c1),
                        new GradientStop(1.0f, c2)
                    ];

                    using ID2D1GradientStopCollection stopCollection = dc.CreateGradientStopCollection(stops);
                    using ID2D1LinearGradientBrush backdropBrush = dc.CreateLinearGradientBrush(
                        new LinearGradientBrushProperties(new Vector2(0f, 0f), new Vector2(outW, outH)),
                        stopCollection);

                    dc.FillRectangle(new RawRectF(0, 0, outW, outH), backdropBrush);

                    // Diffused soft ambient shadow + tight contact shadow via D2D Shadow effect.
                    float ambientBlur = Math.Clamp(cleanShare.ShadowBlurRadius, 12f, 36f);
                    float ambientAlpha = theme == 0 ? Math.Clamp(cleanShare.ShadowOpacity, 0.20f, 0.50f) : 0.24f;
                    DrawShadowPass(dc, cardBmp, ambientBlur, new Vector4(0.03f, 0.05f, 0.12f, ambientAlpha), padSide, padTop + cleanShare.ShadowOffsetY);

                    float contactAlpha = theme == 0 ? 0.30f : 0.12f;
                    DrawShadowPass(dc, cardBmp, 5.5f, new Vector4(0.03f, 0.05f, 0.10f, contactAlpha), padSide, padTop + 3f);

                    dc.DrawBitmap(
                        cardBmp,
                        new RawRectF(padSide, padTop, padSide + width, padTop + effectiveHeight),
                        1.0f,
                        BitmapInterpolationMode.Linear,
                        new RawRectF(0, 0, width, effectiveHeight));

                    using ID2D1SolidColorBrush rimBrush = dc.CreateSolidColorBrush(rimColor);
                    dc.DrawRoundedRectangle(
                        new RoundedRectangle(new RectangleF(padSide + 0.5f, padTop + 0.5f, width - 1f, effectiveHeight - 1f), cornerR, cornerR),
                        rimBrush,
                        1.0f,
                        null!);
                }
                finally
                {
                    dc.EndDraw();
                    dc.Target = null;
                }

                byte[] outBytes = ReadbackTextureBgra(d3dDevice, d3dContext, finalTex, outW, outH);
                return new CompositeImageResult(outBytes, outW, outH);
            }
            finally
            {
                foldedTargetBmp?.Dispose();
                foldedSurface?.Dispose();
                foldedTex?.Dispose();
            }
        }
    }

    internal static byte[] RenderTestOcrBannerBgra(string[] lines, int width, int height)
    {
        CreateOffscreenContext(
            out ID3D11Device d3dDevice,
            out ID3D11DeviceContext d3dContext,
            out IDXGIDevice dxgiDevice,
            out ID2D1Factory1 d2dFactory,
            out ID2D1Device d2dDevice,
            out ID2D1DeviceContext dc,
            out IDWriteFactory dwriteFactory);

        using (d3dDevice)
        using (d3dContext)
        using (dxgiDevice)
        using (d2dFactory)
        using (d2dDevice)
        using (dc)
        using (dwriteFactory)
        {
            dc.SetDpi(96.0f, 96.0f);
            using ID3D11Texture2D tex = CreateRenderTargetTexture(d3dDevice, (uint)width, (uint)height);
            using IDXGISurface surface = tex.QueryInterface<IDXGISurface>();
            using ID2D1Bitmap1 bmp = dc.CreateBitmapFromDxgiSurface(
                surface,
                new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                    96.0f,
                    96.0f,
                    BitmapOptions.Target));

            using ID2D1SolidColorBrush textBrush = dc.CreateSolidColorBrush(new Color4(0.08f, 0.10f, 0.14f, 1.0f));
            using IDWriteTextFormat font = dwriteFactory.CreateTextFormat(
                "Segoe UI",
                null,
                FontWeight.Normal,
                FontStyle.Normal,
                FontStretch.Normal,
                26.0f,
                "en-US");

            dc.Target = bmp;
            dc.BeginDraw();
            try
            {
                dc.Clear(new Color4(1.0f, 1.0f, 1.0f, 1.0f));
                float y = 22f;
                for (int i = 0; i < lines.Length; i++)
                {
                    dc.DrawText(lines[i], font, new Rect(24f, y, width - 48f, 40f), textBrush);
                    y += 48f;
                }
            }
            finally
            {
                dc.EndDraw();
                dc.Target = null;
            }

            return ReadbackTextureBgra(d3dDevice, d3dContext, tex, width, height);
        }
    }

    internal static void SaveBgraAsPng(string filePath, byte[] bgraPixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4)
        {
            throw new ArgumentException("Invalid BGRA image buffer for PNG encoding.");
        }

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] rawScanlines = new byte[height * (1 + width * 4)];
        int srcStride = width * 4;
        int dstStride = 1 + width * 4;

        for (int y = 0; y < height; y++)
        {
            int sRow = y * srcStride;
            int dRow = y * dstStride;
            rawScanlines[dRow] = 0; // Filter type 0 (None)

            for (int x = 0; x < width; x++)
            {
                int sIdx = sRow + x * 4;
                int dIdx = dRow + 1 + x * 4;
                rawScanlines[dIdx + 0] = bgraPixels[sIdx + 2]; // R
                rawScanlines[dIdx + 1] = bgraPixels[sIdx + 1]; // G
                rawScanlines[dIdx + 2] = bgraPixels[sIdx + 0]; // B
                rawScanlines[dIdx + 3] = 255;                  // Opaque A
            }
        }

        byte[] compressedIdat;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(rawScanlines, 0, rawScanlines.Length);
            }
            compressedIdat = ms.ToArray();
        }

        string tempPath = filePath + ".tmp";
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            ReadOnlySpan<byte> pngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
            fs.Write(pngSignature);

            Span<byte> ihdr = stackalloc byte[13];
            WriteUInt32BigEndian(ihdr[0..4], (uint)width);
            WriteUInt32BigEndian(ihdr[4..8], (uint)height);
            ihdr[8] = 8;  // Bit depth
            ihdr[9] = 6;  // Color type: RGBA
            ihdr[10] = 0; // Compression
            ihdr[11] = 0; // Filter
            ihdr[12] = 0; // Interlace
            WritePngChunk(fs, "IHDR"u8, ihdr);
            WritePngChunk(fs, "IDAT"u8, compressedIdat);
            WritePngChunk(fs, "IEND"u8, ReadOnlySpan<byte>.Empty);
        }

        try
        {
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch (UnauthorizedAccessException)
        {
            // Some sandboxed/AV-monitored directories deny MoveFileExW; copy + delete fallback.
            File.Copy(tempPath, filePath, overwrite: true);
            try { File.Delete(tempPath); } catch { }
        }
    }

    private static void DrawShadowPass(
        ID2D1DeviceContext dc,
        ID2D1Bitmap1 sourceBmp,
        float blurStdDev,
        Vector4 color,
        float offsetX,
        float offsetY)
    {
        using ID2D1Effect shadow = new ID2D1Effect(dc.CreateEffect(EffectGuids.Shadow));
        shadow.SetInput(0, sourceBmp, new SharpGen.Runtime.RawBool(true));
        shadow.SetValue((uint)ShadowProperties.BlurStandardDeviation, PropertyType.Float, &blurStdDev, sizeof(float));
        shadow.SetValue((uint)ShadowProperties.Color, PropertyType.Vector4, &color, (uint)sizeof(Vector4));
        dc.DrawImage(shadow, new Vector2(offsetX, offsetY));
    }

    private static void GetThemeColors(int themeIndex, out Color4 c0, out Color4 c1, out Color4 c2, out Color4 rimColor)
    {
        switch (themeIndex)
        {
            case 1: // 云雾灰 (Mist Slate)
                c0 = new Color4(0.957f, 0.969f, 0.984f, 1.0f); // #F4F7FB
                c1 = new Color4(0.914f, 0.937f, 0.969f, 1.0f); // #E9EFF7
                c2 = new Color4(0.863f, 0.898f, 0.949f, 1.0f); // #DCE5F2
                rimColor = new Color4(1.0f, 1.0f, 1.0f, 0.65f);
                break;

            case 2: // 暖纸白 (Warm Paper)
                c0 = new Color4(0.980f, 0.973f, 0.957f, 1.0f); // #FAF8F4
                c1 = new Color4(0.945f, 0.925f, 0.894f, 1.0f); // #F1ECE4
                c2 = new Color4(0.902f, 0.875f, 0.831f, 1.0f); // #E6DFD4
                rimColor = new Color4(1.0f, 1.0f, 1.0f, 0.60f);
                break;

            default: // 深邃靛蓝 (Deep Indigo, matching docs/snapvault.html)
                c0 = new Color4(0.118f, 0.161f, 0.231f, 1.0f); // #1E293B
                c1 = new Color4(0.192f, 0.180f, 0.506f, 1.0f); // #312E81
                c2 = new Color4(0.059f, 0.090f, 0.165f, 1.0f); // #0F172A
                rimColor = new Color4(1.0f, 1.0f, 1.0f, 0.14f);
                break;
        }
    }

    private static void CreateOffscreenContext(
        out ID3D11Device d3dDevice,
        out ID3D11DeviceContext d3dContext,
        out IDXGIDevice dxgiDevice,
        out ID2D1Factory1 d2dFactory,
        out ID2D1Device d2dDevice,
        out ID2D1DeviceContext d2dContext,
        out IDWriteFactory dwriteFactory)
    {
        ID3D11Device? dev = null;
        ID3D11DeviceContext? ctx = null;
        IDXGIDevice? dxgi = null;
        ID2D1Factory1? d2dFac = null;
        ID2D1Device? d2dDev = null;
        ID2D1DeviceContext? d2dCtx = null;
        IDWriteFactory? dwFac = null;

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
                    out dev,
                    out _,
                    out ctx).Failure || dev is null || ctx is null)
            {
                ctx?.Dispose();
                ctx = null;
                dev?.Dispose();
                dev = null;

                D3D11.D3D11CreateDevice(
                    null,
                    DriverType.Warp,
                    DeviceCreationFlags.BgraSupport,
                    levels,
                    out dev,
                    out _,
                    out ctx).CheckError();
            }

            dxgi = dev!.QueryInterface<IDXGIDevice>();
            d2dFac = D2D1.D2D1CreateFactory<ID2D1Factory1>();
            d2dDev = d2dFac.CreateDevice(dxgi);
            d2dCtx = d2dDev.CreateDeviceContext(DeviceContextOptions.None);
            dwFac = DWrite.DWriteCreateFactory<IDWriteFactory>();

            d3dDevice = dev;
            d3dContext = ctx!;
            dxgiDevice = dxgi;
            d2dFactory = d2dFac;
            d2dDevice = d2dDev;
            d2dContext = d2dCtx;
            dwriteFactory = dwFac;
        }
        catch
        {
            dwFac?.Dispose();
            d2dCtx?.Dispose();
            d2dDev?.Dispose();
            d2dFac?.Dispose();
            dxgi?.Dispose();
            ctx?.Dispose();
            dev?.Dispose();
            throw;
        }
    }

    private static ID3D11Texture2D CreateRenderTargetTexture(ID3D11Device device, uint width, uint height)
    {
        var desc = new Texture2DDescription(
            Format.B8G8R8A8_UNorm,
            width,
            height,
            1,
            1,
            BindFlags.RenderTarget | BindFlags.ShaderResource,
            ResourceUsage.Default);
        return device.CreateTexture2D(desc);
    }

    private static ID2D1Bitmap1 CreateBitmapFromBgra(
        ID2D1DeviceContext dc,
        byte[] pixels,
        int width,
        int height,
        Vortice.DCommon.AlphaMode alphaMode)
    {
        fixed (byte* pData = pixels)
        {
            var props = new BitmapProperties1(
                new PixelFormat(Format.B8G8R8A8_UNorm, alphaMode),
                96.0f,
                96.0f,
                BitmapOptions.None);
            return dc.CreateBitmap(new SizeI(width, height), (nint)pData, (uint)(width * 4), props);
        }
    }

    private static byte[] ReadbackTextureBgra(
        ID3D11Device device,
        ID3D11DeviceContext context,
        ID3D11Texture2D texture,
        int width,
        int height)
    {
        var stagingDesc = new Texture2DDescription(
            Format.B8G8R8A8_UNorm,
            (uint)width,
            (uint)height,
            1,
            1,
            BindFlags.None,
            ResourceUsage.Staging,
            CpuAccessFlags.Read);

        using ID3D11Texture2D staging = device.CreateTexture2D(stagingDesc);
        context.CopyResource(staging, texture);

        int dstStride = width * 4;
        byte[] result = new byte[dstStride * height];

        MappedSubresource mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            byte* srcBase = (byte*)mapped.DataPointer;
            fixed (byte* dstBase = result)
            {
                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(
                        srcBase + y * (int)mapped.RowPitch,
                        dstBase + y * dstStride,
                        dstStride,
                        dstStride);
                }
            }
        }
        finally
        {
            context.Unmap(staging, 0);
        }

        return result;
    }

    private static void WritePngChunk(FileStream fs, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        WriteUInt32BigEndian(lenBuf, (uint)data.Length);
        fs.Write(lenBuf);
        fs.Write(type);
        if (!data.IsEmpty)
        {
            fs.Write(data);
        }

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc32(crc, type);
        crc = UpdateCrc32(crc, data);
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBuf = stackalloc byte[4];
        WriteUInt32BigEndian(crcBuf, crc);
        fs.Write(crcBuf);
    }

    private static void WriteUInt32BigEndian(Span<byte> dst, uint value)
    {
        dst[0] = (byte)(value >> 24);
        dst[1] = (byte)(value >> 16);
        dst[2] = (byte)(value >> 8);
        dst[3] = (byte)value;
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            crc = Crc32Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        }
        return crc;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[n] = c;
        }
        return table;
    }
}
