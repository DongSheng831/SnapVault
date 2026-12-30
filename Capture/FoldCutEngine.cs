using System.Numerics;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace SnapVault.Capture;

/// <summary>
/// Standalone offscreen fold-cut engine supporting multi-segment vertical cropping,
/// wavy crease rendering, coordinate mapping, and CPU BGRA fallback for ultra-tall images.
/// </summary>
internal static class FoldCutEngine
{
    internal static List<(float YStart, float YEnd)> ExtractCutIntervals(IReadOnlyList<VectorAnnotation> annotations)
    {
        var cuts = new List<(float YStart, float YEnd)>();
        for (int i = 0; i < annotations.Count; i++)
        {
            VectorAnnotation ann = annotations[i];
            if (ann.IsActive && ann.Kind == AnnotationKind.FoldCut)
            {
                cuts.Add((ann.Y1, ann.Y2));
            }
        }
        return cuts;
    }

    internal static FoldCutLayout BuildLayout(int rawHeight, IReadOnlyList<(float YStart, float YEnd)> cuts) =>
        FoldCutLayout.Build(rawHeight, cuts);

    internal static FoldCutLayout BuildLayout(int rawHeight, IReadOnlyList<VectorAnnotation> annotations) =>
        FoldCutLayout.Build(rawHeight, annotations);

    internal static bool TryCreateFoldCut(
        FoldCutLayout currentLayout,
        float displayY1,
        float displayY2,
        out float rawY1,
        out float rawY2,
        out int removedPx,
        out string? rejectReason)
    {
        float dTop = Math.Min(displayY1, displayY2);
        float dBot = Math.Max(displayY1, displayY2);
        float cutH = dBot - dTop;
        if (cutH < 8f)
        {
            rawY1 = 0f;
            rawY2 = 0f;
            removedPx = 0;
            rejectReason = null;
            return false;
        }

        if (currentLayout.FoldedHeight - cutH < FoldCutLayout.MinRemainingHeight)
        {
            rawY1 = 0f;
            rawY2 = 0f;
            removedPx = 0;
            rejectReason = "保留高度过小，无法继续折叠";
            return false;
        }

        rawY1 = currentLayout.DisplayYToRawY(dTop);
        rawY2 = currentLayout.DisplayYToRawY(dBot);
        if (rawY2 - rawY1 < 4f)
        {
            removedPx = 0;
            rejectReason = null;
            return false;
        }

        removedPx = (int)MathF.Round(cutH);
        rejectReason = null;
        return true;
    }

    internal static void DrawWavyCrease(
        ID2D1Factory d2dFactory,
        ID2D1RenderTarget rt,
        float originX,
        float seamY,
        float width)
    {
        if (width < 4f)
        {
            return;
        }

        const float halfPeriod = 7.0f;
        const float amp = 1.8f;

        using ID2D1PathGeometry wavePath = d2dFactory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = wavePath.Open())
        {
            sink.BeginFigure(new Vector2(originX, seamY), FigureBegin.Hollow);
            float x = originX;
            bool up = true;
            while (x < originX + width)
            {
                float nextX = Math.Min(originX + width, x + halfPeriod);
                float segRatio = (nextX - x) / halfPeriod;
                float midX = (x + nextX) * 0.5f;
                float ctrlY = seamY + (up ? -amp : amp) * segRatio;
                sink.AddQuadraticBezier(new QuadraticBezierSegment
                {
                    Point1 = new Vector2(midX, ctrlY),
                    Point2 = new Vector2(nextX, seamY)
                });
                x = nextX;
                up = !up;
            }
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }

        using ID2D1SolidColorBrush shadowBrush = rt.CreateSolidColorBrush(new Color4(0.059f, 0.090f, 0.165f, 0.30f));
        using ID2D1SolidColorBrush highlightBrush = rt.CreateSolidColorBrush(new Color4(0.973f, 0.980f, 0.988f, 0.78f));

        Matrix3x2 prevTransform = rt.Transform;
        rt.Transform = prevTransform * Matrix3x2.CreateTranslation(0f, 0.6f);
        rt.DrawGeometry(wavePath, shadowBrush, 1.6f, null);
        rt.Transform = prevTransform;

        rt.DrawGeometry(wavePath, highlightBrush, 1.0f, null);
    }

    internal static void DrawFoldDraftBand(
        ID2D1RenderTarget rt,
        float left,
        float top,
        float right,
        float bottom,
        float uiScale = 1.0f)
    {
        float w = right - left;
        float h = bottom - top;
        if (w <= 1f || h <= 1f)
        {
            return;
        }

        float s = Math.Max(0.75f, uiScale);
        var bandRect = new RawRectF(left, top, right, bottom);
        using ID2D1SolidColorBrush fillBrush = rt.CreateSolidColorBrush(new Color4(0.937f, 0.267f, 0.267f, 0.22f));
        using ID2D1SolidColorBrush stripeBrush = rt.CreateSolidColorBrush(new Color4(0.937f, 0.267f, 0.267f, 0.48f));
        using ID2D1SolidColorBrush edgeBrush = rt.CreateSolidColorBrush(new Color4(0.973f, 0.443f, 0.443f, 0.90f));

        rt.FillRectangle(bandRect, fillBrush);

        rt.PushAxisAlignedClip(bandRect, AntialiasMode.PerPrimitive);
        try
        {
            float spacing = 12.0f * s;
            float strokeW = 2.0f * s;
            for (float x = left - h; x < right + h; x += spacing)
            {
                rt.DrawLine(
                    new Vector2(x, bottom),
                    new Vector2(x + h, top),
                    stripeBrush,
                    strokeW,
                    null);
            }
        }
        finally
        {
            rt.PopAxisAlignedClip();
        }

        float edgeW = 1.5f * s;
        rt.DrawLine(new Vector2(left, top), new Vector2(right, top), edgeBrush, edgeW, null);
        rt.DrawLine(new Vector2(left, bottom), new Vector2(right, bottom), edgeBrush, edgeW, null);
    }

    internal static void RenderFoldedComposite(
        ID2D1Factory d2dFactory,
        ID2D1RenderTarget targetRt,
        IDWriteFactory dwriteFactory,
        ID2D1Bitmap sourceBmp,
        int width,
        FoldCutLayout layout,
        IReadOnlyList<VectorAnnotation>? annotations,
        bool isLivePreview,
        float uiScale = 1.0f)
    {
        for (int i = 0; i < layout.Segments.Count; i++)
        {
            KeepSegment seg = layout.Segments[i];
            var srcRect = new RawRectF(0f, seg.RawStart, width, seg.RawEnd);
            var dstRect = new RawRectF(0f, seg.DisplayStart, width, seg.DisplayEnd);
            targetRt.DrawBitmap(
                sourceBmp,
                dstRect,
                1.0f,
                BitmapInterpolationMode.NearestNeighbor,
                srcRect);
        }

        if (annotations is { Count: > 0 })
        {
            AnnotationRenderer.DrawMappedNumberBubbles(
                targetRt,
                dwriteFactory,
                annotations,
                drawOriginX: 0f,
                drawOriginY: 0f,
                layout,
                isLivePreview,
                uiScale);
        }

        for (int i = 0; i < layout.SeamDisplayYs.Count; i++)
        {
            DrawWavyCrease(
                d2dFactory,
                targetRt,
                originX: 0f,
                seamY: layout.SeamDisplayYs[i],
                width: width);
        }
    }

    internal static byte[] ComposeFoldedBgra(
        byte[] rawBgra,
        int width,
        int height,
        FoldCutLayout layout,
        out int outHeight)
    {
        if (!layout.HasFolds || width <= 0 || height <= 0 || rawBgra.Length < width * height * 4)
        {
            outHeight = height;
            return rawBgra;
        }

        int stride = width * 4;
        outHeight = Math.Max(1, layout.FoldedHeight);
        byte[] output = new byte[outHeight * stride];
        int dstY = 0;

        for (int i = 0; i < layout.Segments.Count; i++)
        {
            KeepSegment seg = layout.Segments[i];
            int srcStart = Math.Clamp((int)MathF.Round(seg.RawStart), 0, height);
            int srcEnd = Math.Clamp((int)MathF.Round(seg.RawEnd), srcStart, height);
            int rows = Math.Min(srcEnd - srcStart, outHeight - dstY);
            if (rows <= 0) continue;

            Buffer.BlockCopy(rawBgra, srcStart * stride, output, dstY * stride, rows * stride);
            dstY += rows;
        }

        return output;
    }
}
