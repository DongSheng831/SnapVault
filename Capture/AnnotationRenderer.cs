using System.Drawing;
using System.Globalization;
using System.Numerics;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace SnapVault.Capture;

internal sealed class MosaicBitmapCache : IDisposable
{
    private readonly Dictionary<string, CachedMosaic> _entries = new(StringComparer.Ordinal);

    private sealed record CachedMosaic(
        int Left,
        int Top,
        int Right,
        int Bottom,
        int BlockSize,
        ID2D1Bitmap Bitmap);

    internal ID2D1Bitmap? GetOrCreate(
        ID2D1RenderTarget rt,
        string id,
        byte[] sourceBgra,
        int sourceWidth,
        int sourceHeight,
        int sourceStride,
        int srcLeft,
        int srcTop,
        int srcRight,
        int srcBottom,
        int blockSize)
    {
        if (_entries.TryGetValue(id, out CachedMosaic? existing))
        {
            if (existing.Left == srcLeft &&
                existing.Top == srcTop &&
                existing.Right == srcRight &&
                existing.Bottom == srcBottom &&
                existing.BlockSize == blockSize)
            {
                return existing.Bitmap;
            }

            existing.Bitmap.Dispose();
            _entries.Remove(id);
        }

        ID2D1Bitmap? bmp = AnnotationRenderer.CreatePixelatedMosaicBitmap(
            rt,
            sourceBgra,
            sourceWidth,
            sourceHeight,
            sourceStride,
            srcLeft,
            srcTop,
            srcRight,
            srcBottom,
            blockSize);

        if (bmp is not null)
        {
            _entries[id] = new CachedMosaic(srcLeft, srcTop, srcRight, srcBottom, blockSize, bmp);
        }

        return bmp;
    }

    public void Clear()
    {
        foreach (CachedMosaic entry in _entries.Values)
        {
            entry.Bitmap.Dispose();
        }
        _entries.Clear();
    }

    public void Dispose() => Clear();
}

internal static unsafe class AnnotationRenderer
{
    internal static void DrawAnnotations(
        ID2D1Factory d2dFactory,
        ID2D1RenderTarget rt,
        IDWriteFactory dwriteFactory,
        byte[] sourceBgra,
        int sourceWidth,
        int sourceHeight,
        int sourceStride,
        int sourceOriginX,
        int sourceOriginY,
        float drawOriginX,
        float drawOriginY,
        float selectionWidth,
        float selectionHeight,
        IReadOnlyList<VectorAnnotation> annotations,
        VectorAnnotation? draftAnnotation,
        bool isLivePreview,
        string? hoveredInactiveMaskId,
        MosaicBitmapCache? cache,
        float uiScale = 1.0f,
        bool skipNumberBubbles = false)
    {
        if (selectionWidth <= 1f || selectionHeight <= 1f)
        {
            return;
        }

        float scale = isLivePreview && uiScale > 0.5f ? uiScale : 1.0f;

        int totalCount = annotations.Count + (draftAnnotation is not null ? 1 : 0);
        if (totalCount == 0)
        {
            return;
        }

        VectorAnnotation GetAt(int index) =>
            index < annotations.Count ? annotations[index] : draftAnnotation!;

        // Pass 1: Mosaic & Smart Redaction Masks (clean rounded fine mosaic; no text, no bright border).
        for (int i = 0; i < totalCount; i++)
        {
            VectorAnnotation ann = GetAt(i);
            if (ann.Kind is not (AnnotationKind.Mosaic or AnnotationKind.RedactMask))
            {
                continue;
            }

            if (!ann.IsActive)
            {
                if (isLivePreview && ann.Kind == AnnotationKind.RedactMask &&
                    string.Equals(ann.Id, hoveredInactiveMaskId, StringComparison.Ordinal))
                {
                    DrawInactiveMaskHoverOutline(d2dFactory, rt, ann, drawOriginX, drawOriginY, selectionWidth, selectionHeight, scale);
                }
                continue;
            }

            DrawMosaicAnnotation(
                d2dFactory,
                rt,
                ann,
                sourceBgra,
                sourceWidth,
                sourceHeight,
                sourceStride,
                sourceOriginX,
                sourceOriginY,
                drawOriginX,
                drawOriginY,
                selectionWidth,
                selectionHeight,
                cache);
        }

        // Pass 2: Spotlight (dims everything inside selection outside the spotlight hole(s) by 58%).
        DrawSpotlights(
            d2dFactory,
            rt,
            annotations,
            draftAnnotation,
            drawOriginX,
            drawOriginY,
            selectionWidth,
            selectionHeight);

        // Pass 3: Rectangles.
        for (int i = 0; i < totalCount; i++)
        {
            VectorAnnotation ann = GetAt(i);
            if (!ann.IsActive || ann.Kind != AnnotationKind.Rectangle)
            {
                continue;
            }

            ann.GetNormalizedBounds(out float l, out float t, out float r, out float b);
            if (r - l < 2f || b - t < 2f)
            {
                continue;
            }

            Color4 color = ParseHexColor(ann.ColorHex, new Color4(0.94f, 0.27f, 0.27f, 1.0f));
            using ID2D1SolidColorBrush brush = rt.CreateSolidColorBrush(color);
            var rr = new RoundedRectangle(
                new RectangleF(drawOriginX + l, drawOriginY + t, r - l, b - t),
                2.5f,
                2.5f);
            rt.DrawRoundedRectangle(rr, brush, Math.Max(1.5f, ann.StrokeWidth), null!);
        }

        // Pass 4: Vector Arrows.
        for (int i = 0; i < totalCount; i++)
        {
            VectorAnnotation ann = GetAt(i);
            if (!ann.IsActive || ann.Kind != AnnotationKind.Arrow)
            {
                continue;
            }

            DrawArrowAnnotation(d2dFactory, rt, ann, drawOriginX, drawOriginY);
        }

        // Pass 5: Auto-incremented Number Bubbles.
        if (skipNumberBubbles)
        {
            return;
        }

        IDWriteTextFormat? bubbleFormat = null;
        try
        {
            for (int i = 0; i < totalCount; i++)
            {
                VectorAnnotation ann = GetAt(i);
                if (!ann.IsActive || ann.Kind != AnnotationKind.NumberBubble)
                {
                    continue;
                }

                bubbleFormat ??= CreateBubbleTextFormat(dwriteFactory, scale);
                DrawNumberBubble(rt, bubbleFormat, ann, drawOriginX, drawOriginY, scale);
            }
        }
        finally
        {
            bubbleFormat?.Dispose();
        }
    }

    internal static void DrawMappedNumberBubbles(
        ID2D1RenderTarget rt,
        IDWriteFactory dwriteFactory,
        IReadOnlyList<VectorAnnotation> annotations,
        float drawOriginX,
        float drawOriginY,
        FoldCutLayout foldLayout,
        bool isLivePreview,
        float uiScale = 1.0f)
    {
        float scale = isLivePreview && uiScale > 0.5f ? uiScale : 1.0f;
        IDWriteTextFormat? bubbleFormat = null;
        try
        {
            for (int i = 0; i < annotations.Count; i++)
            {
                VectorAnnotation ann = annotations[i];
                if (!ann.IsActive || ann.Kind != AnnotationKind.NumberBubble)
                {
                    continue;
                }

                if (!foldLayout.TryRawYToDisplayY(ann.Y1, out float mappedY))
                {
                    continue;
                }

                bubbleFormat ??= CreateBubbleTextFormat(dwriteFactory, scale);
                DrawNumberBubbleAt(rt, bubbleFormat, ann, drawOriginX + ann.X1, drawOriginY + mappedY, scale);
            }
        }
        finally
        {
            bubbleFormat?.Dispose();
        }
    }

    internal static void DrawFoldWavyCrease(
        ID2D1Factory d2dFactory,
        ID2D1RenderTarget rt,
        float originX,
        float seamY,
        float width) =>
        FoldCutEngine.DrawWavyCrease(d2dFactory, rt, originX, seamY, width);

    internal static void DrawFoldDraftBand(
        ID2D1RenderTarget rt,
        float left,
        float top,
        float right,
        float bottom,
        float uiScale = 1.0f) =>
        FoldCutEngine.DrawFoldDraftBand(rt, left, top, right, bottom, uiScale);

    private static IDWriteTextFormat CreateBubbleTextFormat(IDWriteFactory dwriteFactory, float uiScale)
    {
        IDWriteTextFormat fmt = dwriteFactory.CreateTextFormat(
            "Segoe UI",
            null,
            FontWeight.Bold,
            FontStyle.Normal,
            FontStretch.Normal,
            12.0f * uiScale,
            "en-US");
        fmt.TextAlignment = TextAlignment.Center;
        fmt.ParagraphAlignment = ParagraphAlignment.Center;
        return fmt;
    }

    private static void DrawMosaicAnnotation(
        ID2D1Factory d2dFactory,
        ID2D1RenderTarget rt,
        VectorAnnotation ann,
        byte[] sourceBgra,
        int sourceWidth,
        int sourceHeight,
        int sourceStride,
        int sourceOriginX,
        int sourceOriginY,
        float drawOriginX,
        float drawOriginY,
        float selectionWidth,
        float selectionHeight,
        MosaicBitmapCache? cache)
    {
        ann.GetNormalizedBounds(out float l, out float t, out float r, out float b);
        l = Math.Clamp(l, 0f, selectionWidth);
        t = Math.Clamp(t, 0f, selectionHeight);
        r = Math.Clamp(r, 0f, selectionWidth);
        b = Math.Clamp(b, 0f, selectionHeight);

        if (r - l < 2f || b - t < 2f)
        {
            return;
        }

        int srcLeft = Math.Clamp(sourceOriginX + (int)MathF.Floor(l), 0, Math.Max(0, sourceWidth - 1));
        int srcTop = Math.Clamp(sourceOriginY + (int)MathF.Floor(t), 0, Math.Max(0, sourceHeight - 1));
        int srcRight = Math.Clamp(sourceOriginX + (int)MathF.Ceiling(r), srcLeft + 1, sourceWidth);
        int srcBottom = Math.Clamp(sourceOriginY + (int)MathF.Ceiling(b), srcTop + 1, sourceHeight);

        int blockSize = Math.Clamp(ann.BlockSize, 4, 32);
        bool ownsBitmap = false;
        ID2D1Bitmap? mosaicBmp = cache is not null
            ? cache.GetOrCreate(rt, ann.Id, sourceBgra, sourceWidth, sourceHeight, sourceStride, srcLeft, srcTop, srcRight, srcBottom, blockSize)
            : CreatePixelatedMosaicBitmap(rt, sourceBgra, sourceWidth, sourceHeight, sourceStride, srcLeft, srcTop, srcRight, srcBottom, blockSize);

        if (mosaicBmp is null)
        {
            return;
        }

        if (cache is null)
        {
            ownsBitmap = true;
        }

        try
        {
            var destRect = new RawRectF(drawOriginX + l, drawOriginY + t, drawOriginX + r, drawOriginY + b);
            float radius = Math.Clamp(ann.CornerRadius, 0f, Math.Min(r - l, b - t) * 0.45f);

            if (radius > 0.5f)
            {
                using ID2D1RoundedRectangleGeometry clipGeo = d2dFactory.CreateRoundedRectangleGeometry(
                    new RoundedRectangle(new RectangleF(destRect.Left, destRect.Top, destRect.Right - destRect.Left, destRect.Bottom - destRect.Top), radius, radius));

                var layerParams = new LayerParameters
                {
                    ContentBounds = destRect,
                    GeometricMask = clipGeo,
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = 1.0f,
                    LayerOptions = LayerOptions.None
                };

                rt.PushLayer(layerParams, null);
                try
                {
                    rt.DrawBitmap(mosaicBmp, destRect, 1.0f, BitmapInterpolationMode.NearestNeighbor, null);
                }
                finally
                {
                    rt.PopLayer();
                }
            }
            else
            {
                rt.DrawBitmap(mosaicBmp, destRect, 1.0f, BitmapInterpolationMode.NearestNeighbor, null);
            }
        }
        finally
        {
            if (ownsBitmap)
            {
                mosaicBmp.Dispose();
            }
        }
    }

    private static void DrawInactiveMaskHoverOutline(
        ID2D1Factory d2dFactory,
        ID2D1RenderTarget rt,
        VectorAnnotation ann,
        float drawOriginX,
        float drawOriginY,
        float selectionWidth,
        float selectionHeight,
        float uiScale)
    {
        ann.GetNormalizedBounds(out float l, out float t, out float r, out float b);
        l = Math.Clamp(l, 0f, selectionWidth);
        t = Math.Clamp(t, 0f, selectionHeight);
        r = Math.Clamp(r, 0f, selectionWidth);
        b = Math.Clamp(b, 0f, selectionHeight);
        if (r - l < 2f || b - t < 2f)
        {
            return;
        }

        var strokeProps = new StrokeStyleProperties
        {
            DashStyle = DashStyle.Dash,
            DashCap = CapStyle.Round,
            StartCap = CapStyle.Round,
            EndCap = CapStyle.Round
        };
        float[] dashes = [3.0f, 3.0f];
        using ID2D1StrokeStyle strokeStyle = d2dFactory.CreateStrokeStyle(strokeProps, dashes);
        using ID2D1SolidColorBrush mutedBrush = rt.CreateSolidColorBrush(new Color4(0.58f, 0.64f, 0.72f, 0.65f));
        var rr = new RoundedRectangle(
            new RectangleF(drawOriginX + l, drawOriginY + t, r - l, b - t),
            Math.Max(2f, ann.CornerRadius),
            Math.Max(2f, ann.CornerRadius));
        rt.DrawRoundedRectangle(rr, mutedBrush, 1.0f * uiScale, strokeStyle);
    }

    internal static ID2D1Bitmap? CreatePixelatedMosaicBitmap(
        ID2D1RenderTarget rt,
        byte[] sourceBgra,
        int sourceWidth,
        int sourceHeight,
        int sourceStride,
        int srcLeft,
        int srcTop,
        int srcRight,
        int srcBottom,
        int blockSize)
    {
        int w = srcRight - srcLeft;
        int h = srcBottom - srcTop;
        if (w <= 0 || h <= 0 || sourceBgra.Length < sourceStride * sourceHeight)
        {
            return null;
        }

        int gridW = Math.Max(1, (w + blockSize - 1) / blockSize);
        int gridH = Math.Max(1, (h + blockSize - 1) / blockSize);
        byte[] gridPixels = new byte[gridW * gridH * 4];

        for (int gy = 0; gy < gridH; gy++)
        {
            int py0 = srcTop + gy * blockSize;
            int py1 = Math.Min(srcBottom, py0 + blockSize);

            for (int gx = 0; gx < gridW; gx++)
            {
                int px0 = srcLeft + gx * blockSize;
                int px1 = Math.Min(srcRight, px0 + blockSize);

                long sumB = 0;
                long sumG = 0;
                long sumR = 0;
                int count = 0;

                for (int y = py0; y < py1; y++)
                {
                    int rowOffset = y * sourceStride;
                    for (int x = px0; x < px1; x++)
                    {
                        int idx = rowOffset + x * 4;
                        sumB += sourceBgra[idx + 0];
                        sumG += sourceBgra[idx + 1];
                        sumR += sourceBgra[idx + 2];
                        count++;
                    }
                }

                int dstIdx = (gy * gridW + gx) * 4;
                if (count > 0)
                {
                    gridPixels[dstIdx + 0] = (byte)(sumB / count);
                    gridPixels[dstIdx + 1] = (byte)(sumG / count);
                    gridPixels[dstIdx + 2] = (byte)(sumR / count);
                    gridPixels[dstIdx + 3] = 255;
                }
            }
        }

        fixed (byte* pGrid = gridPixels)
        {
            var bmpProps = new BitmapProperties(
                new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                96.0f,
                96.0f);
            return rt.CreateBitmap(new SizeI(gridW, gridH), (nint)pGrid, (uint)(gridW * 4), bmpProps);
        }
    }

    private static void DrawSpotlights(
        ID2D1Factory d2dFactory,
        ID2D1RenderTarget rt,
        IReadOnlyList<VectorAnnotation> annotations,
        VectorAnnotation? draftAnnotation,
        float drawOriginX,
        float drawOriginY,
        float selectionWidth,
        float selectionHeight)
    {
        var holes = new List<(float L, float T, float R, float B, float Opacity)>();

        void Collect(VectorAnnotation ann)
        {
            if (!ann.IsActive || ann.Kind != AnnotationKind.Spotlight)
            {
                return;
            }

            ann.GetNormalizedBounds(out float l, out float t, out float r, out float b);
            l = Math.Clamp(l, 0f, selectionWidth);
            t = Math.Clamp(t, 0f, selectionHeight);
            r = Math.Clamp(r, 0f, selectionWidth);
            b = Math.Clamp(b, 0f, selectionHeight);
            if (r - l >= 4f && b - t >= 4f)
            {
                holes.Add((l, t, r, b, Math.Clamp(ann.DimOpacity, 0.10f, 0.90f)));
            }
        }

        for (int i = 0; i < annotations.Count; i++)
        {
            Collect(annotations[i]);
        }
        if (draftAnnotation is not null)
        {
            Collect(draftAnnotation);
        }

        if (holes.Count == 0)
        {
            return;
        }

        using ID2D1RectangleGeometry fullGeo = d2dFactory.CreateRectangleGeometry(
            new RawRectF(drawOriginX, drawOriginY, drawOriginX + selectionWidth, drawOriginY + selectionHeight));

        ID2D1Geometry? unionGeo = null;
        try
        {
            for (int i = 0; i < holes.Count; i++)
            {
                var h = holes[i];
                float rad = Math.Clamp(6f, 1f, Math.Min(h.R - h.L, h.B - h.T) * 0.45f);
                using ID2D1RoundedRectangleGeometry holeGeo = d2dFactory.CreateRoundedRectangleGeometry(
                    new RoundedRectangle(
                        new RectangleF(drawOriginX + h.L, drawOriginY + h.T, h.R - h.L, h.B - h.T),
                        rad,
                        rad));

                if (unionGeo is null)
                {
                    ID2D1PathGeometry path = d2dFactory.CreatePathGeometry();
                    try
                    {
                        using (ID2D1GeometrySink sink = path.Open())
                        {
                            holeGeo.CombineWithGeometry(holeGeo, CombineMode.Union, null, 0.25f, sink);
                            sink.Close();
                        }
                        unionGeo = path;
                    }
                    catch
                    {
                        path.Dispose();
                        throw;
                    }
                }
                else
                {
                    ID2D1PathGeometry nextUnion = d2dFactory.CreatePathGeometry();
                    try
                    {
                        using (ID2D1GeometrySink sink = nextUnion.Open())
                        {
                            unionGeo.CombineWithGeometry(holeGeo, CombineMode.Union, null, 0.25f, sink);
                            sink.Close();
                        }
                        unionGeo.Dispose();
                        unionGeo = nextUnion;
                    }
                    catch
                    {
                        nextUnion.Dispose();
                        throw;
                    }
                }
            }

            if (unionGeo is null)
            {
                return;
            }

            using ID2D1PathGeometry outsideGeo = d2dFactory.CreatePathGeometry();
            using (ID2D1GeometrySink sink = outsideGeo.Open())
            {
                fullGeo.CombineWithGeometry(unionGeo, CombineMode.Exclude, null, 0.25f, sink);
                sink.Close();
            }

            float dimOpacity = holes[^1].Opacity;
            using ID2D1SolidColorBrush dimBrush = rt.CreateSolidColorBrush(new Color4(0f, 0f, 0f, dimOpacity));
            rt.FillGeometry(outsideGeo, dimBrush);

            using ID2D1SolidColorBrush rimBrush = rt.CreateSolidColorBrush(new Color4(0.984f, 0.749f, 0.141f, 0.85f));
            for (int i = 0; i < holes.Count; i++)
            {
                var h = holes[i];
                float rad = Math.Clamp(6f, 1f, Math.Min(h.R - h.L, h.B - h.T) * 0.45f);
                rt.DrawRoundedRectangle(
                    new RoundedRectangle(
                        new RectangleF(drawOriginX + h.L, drawOriginY + h.T, h.R - h.L, h.B - h.T),
                        rad,
                        rad),
                    rimBrush,
                    1.5f,
                    null!);
            }
        }
        finally
        {
            unionGeo?.Dispose();
        }
    }

    private static void DrawArrowAnnotation(
        ID2D1Factory d2dFactory,
        ID2D1RenderTarget rt,
        VectorAnnotation ann,
        float drawOriginX,
        float drawOriginY)
    {
        var p1 = new Vector2(drawOriginX + ann.X1, drawOriginY + ann.Y1);
        var p2 = new Vector2(drawOriginX + ann.X2, drawOriginY + ann.Y2);
        Vector2 delta = p2 - p1;
        float len = delta.Length();
        if (len < 6f)
        {
            return;
        }

        Vector2 dir = delta / len;
        var perp = new Vector2(-dir.Y, dir.X);

        float stroke = Math.Clamp(ann.StrokeWidth, 1.5f, 8f);
        float headLen = Math.Clamp(len * 0.28f, 12f, 22f);
        float headHalfW = headLen * 0.46f;
        float shaftTipHalfW = stroke * 0.80f;
        float shaftTailHalfW = stroke * 0.42f;

        Vector2 headBase = p2 - dir * headLen;
        Vector2 shaftMeet = p2 - dir * (headLen * 0.72f);

        using ID2D1PathGeometry path = d2dFactory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = path.Open())
        {
            sink.BeginFigure(p1 + perp * shaftTailHalfW, FigureBegin.Filled);
            sink.AddLine(shaftMeet + perp * shaftTipHalfW);
            sink.AddLine(headBase + perp * headHalfW);
            sink.AddLine(p2);
            sink.AddLine(headBase - perp * headHalfW);
            sink.AddLine(shaftMeet - perp * shaftTipHalfW);
            sink.AddLine(p1 - perp * shaftTailHalfW);
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
        }

        Color4 color = ParseHexColor(ann.ColorHex, new Color4(0.94f, 0.27f, 0.27f, 1.0f));
        using ID2D1SolidColorBrush brush = rt.CreateSolidColorBrush(color);
        rt.FillGeometry(path, brush);
    }

    private static void DrawNumberBubble(
        ID2D1RenderTarget rt,
        IDWriteTextFormat textFormat,
        VectorAnnotation ann,
        float drawOriginX,
        float drawOriginY,
        float uiScale) =>
        DrawNumberBubbleAt(rt, textFormat, ann, drawOriginX + ann.X1, drawOriginY + ann.Y1, uiScale);

    private static void DrawNumberBubbleAt(
        ID2D1RenderTarget rt,
        IDWriteTextFormat textFormat,
        VectorAnnotation ann,
        float cx,
        float cy,
        float uiScale)
    {
        float radius = (ann.Number >= 10 ? 14.5f : 13.0f) * uiScale;

        Color4 fill = ParseHexColor(ann.ColorHex, new Color4(0.94f, 0.27f, 0.27f, 1.0f));
        using ID2D1SolidColorBrush shadowBrush = rt.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.30f));
        using ID2D1SolidColorBrush fillBrush = rt.CreateSolidColorBrush(fill);
        using ID2D1SolidColorBrush whiteBrush = rt.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 1.0f));

        rt.FillEllipse(new Ellipse(new Vector2(cx, cy + 1.5f * uiScale), radius, radius), shadowBrush);
        rt.FillEllipse(new Ellipse(new Vector2(cx, cy), radius, radius), fillBrush);
        rt.DrawEllipse(new Ellipse(new Vector2(cx, cy), radius, radius), whiteBrush, 2.0f * uiScale, null!);

        string label = Math.Max(1, ann.Number).ToString(CultureInfo.InvariantCulture);
        rt.DrawText(
            label,
            textFormat,
            new Rect(cx - radius, cy - radius, radius * 2f, radius * 2f),
            whiteBrush);
    }

    internal static Color4 ParseHexColor(string? hex, Color4 fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return fallback;
        }

        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#')
        {
            span = span[1..];
        }

        if (span.Length == 6 &&
            byte.TryParse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) &&
            byte.TryParse(span.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) &&
            byte.TryParse(span.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return new Color4(r / 255f, g / 255f, b / 255f, 1.0f);
        }

        return fallback;
    }
}
