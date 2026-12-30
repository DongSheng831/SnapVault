namespace SnapVault.Capture;

internal readonly record struct FoldInterval(float RawStart, float RawEnd);

internal readonly record struct KeepSegment(
    float RawStart,
    float RawEnd,
    float DisplayStart,
    float DisplayEnd);

/// <summary>
/// Computes merged vertical fold-cut intervals, remaining segments, seam positions,
/// and bidirectional Y-coordinate mappings between raw selection space and folded display space.
/// </summary>
internal sealed class FoldCutLayout
{
    internal const int MinRemainingHeight = 16;

    internal static FoldCutLayout Empty(int rawHeight)
    {
        int safeH = Math.Max(0, rawHeight);
        var segments = safeH > 0
            ? new List<KeepSegment>(1) { new(0f, safeH, 0f, safeH) }
            : new List<KeepSegment>();
        return new FoldCutLayout(
            rawHeight: safeH,
            foldedHeight: safeH,
            hasFolds: false,
            segments: segments,
            seamDisplayYs: []);
    }

    internal static FoldCutLayout Build(int rawHeight, IReadOnlyList<VectorAnnotation> annotations)
    {
        if (rawHeight <= 0 || annotations.Count == 0)
        {
            return Empty(rawHeight);
        }

        var rawCuts = new List<(float YStart, float YEnd)>();
        for (int i = 0; i < annotations.Count; i++)
        {
            VectorAnnotation ann = annotations[i];
            if (!ann.IsActive || ann.Kind != AnnotationKind.FoldCut)
            {
                continue;
            }

            rawCuts.Add((ann.Y1, ann.Y2));
        }

        return Build(rawHeight, rawCuts);
    }

    internal static FoldCutLayout Build(int rawHeight, IReadOnlyList<(float YStart, float YEnd)> cuts)
    {
        if (rawHeight <= 0 || cuts.Count == 0)
        {
            return Empty(rawHeight);
        }

        var rawCuts = new List<FoldInterval>(cuts.Count);
        for (int i = 0; i < cuts.Count; i++)
        {
            float start = Math.Clamp(MathF.Round(Math.Min(cuts[i].YStart, cuts[i].YEnd)), 0f, rawHeight);
            float end = Math.Clamp(MathF.Round(Math.Max(cuts[i].YStart, cuts[i].YEnd)), 0f, rawHeight);
            if (end - start >= 1f)
            {
                rawCuts.Add(new FoldInterval(start, end));
            }
        }

        if (rawCuts.Count == 0)
        {
            return Empty(rawHeight);
        }

        rawCuts.Sort(static (a, b) =>
        {
            int cmp = a.RawStart.CompareTo(b.RawStart);
            return cmp != 0 ? cmp : a.RawEnd.CompareTo(b.RawEnd);
        });

        // Merge overlapping or adjacent intervals.
        var merged = new List<FoldInterval>(rawCuts.Count) { rawCuts[0] };
        for (int i = 1; i < rawCuts.Count; i++)
        {
            FoldInterval next = rawCuts[i];
            FoldInterval last = merged[^1];
            if (next.RawStart <= last.RawEnd)
            {
                merged[^1] = new FoldInterval(last.RawStart, Math.Max(last.RawEnd, next.RawEnd));
            }
            else
            {
                merged.Add(next);
            }
        }

        // Enforce minimum remaining height so the canvas never collapses completely.
        float minKeep = Math.Min(rawHeight, MinRemainingHeight);
        float maxRemovable = Math.Max(0f, rawHeight - minKeep);
        float totalRemoved = 0f;
        var clampedCuts = new List<FoldInterval>(merged.Count);
        for (int i = 0; i < merged.Count; i++)
        {
            FoldInterval cut = merged[i];
            float cutLen = cut.RawEnd - cut.RawStart;
            float remainingBudget = maxRemovable - totalRemoved;
            if (remainingBudget < 1f)
            {
                break;
            }

            if (cutLen > remainingBudget)
            {
                cut = new FoldInterval(cut.RawStart, cut.RawStart + remainingBudget);
                cutLen = remainingBudget;
            }

            if (cutLen >= 1f)
            {
                clampedCuts.Add(cut);
                totalRemoved += cutLen;
            }
        }

        if (clampedCuts.Count == 0)
        {
            return Empty(rawHeight);
        }

        var segments = new List<KeepSegment>(clampedCuts.Count + 1);
        var seams = new List<float>(clampedCuts.Count);

        float rawCursor = 0f;
        float dispCursor = 0f;
        for (int i = 0; i < clampedCuts.Count; i++)
        {
            FoldInterval cut = clampedCuts[i];
            if (cut.RawStart > rawCursor)
            {
                float segLen = cut.RawStart - rawCursor;
                segments.Add(new KeepSegment(rawCursor, cut.RawStart, dispCursor, dispCursor + segLen));
                dispCursor += segLen;
            }

            if (dispCursor > 0f && cut.RawEnd < rawHeight)
            {
                seams.Add(dispCursor);
            }

            rawCursor = cut.RawEnd;
        }

        if (rawCursor < rawHeight)
        {
            float tailLen = rawHeight - rawCursor;
            segments.Add(new KeepSegment(rawCursor, rawHeight, dispCursor, dispCursor + tailLen));
            dispCursor += tailLen;
        }

        int foldedHeight = Math.Max(1, (int)MathF.Round(dispCursor));
        return new FoldCutLayout(rawHeight, foldedHeight, hasFolds: true, segments, seams);
    }

    private FoldCutLayout(
        int rawHeight,
        int foldedHeight,
        bool hasFolds,
        IReadOnlyList<KeepSegment> segments,
        IReadOnlyList<float> seamDisplayYs)
    {
        RawHeight = rawHeight;
        FoldedHeight = foldedHeight;
        HasFolds = hasFolds;
        Segments = segments;
        SeamDisplayYs = seamDisplayYs;
    }

    internal int RawHeight { get; }
    internal int FoldedHeight { get; }
    internal int RemovedHeight => Math.Max(0, RawHeight - FoldedHeight);
    internal bool HasFolds { get; }
    internal IReadOnlyList<KeepSegment> Segments { get; }
    internal IReadOnlyList<float> SeamDisplayYs { get; }

    internal float DisplayYToRawY(float displayY)
    {
        if (!HasFolds || Segments.Count == 0)
        {
            return Math.Clamp(displayY, 0f, RawHeight);
        }

        float clamped = Math.Clamp(displayY, 0f, FoldedHeight);
        for (int i = 0; i < Segments.Count; i++)
        {
            KeepSegment seg = Segments[i];
            if (clamped <= seg.DisplayEnd || i == Segments.Count - 1)
            {
                float offset = Math.Clamp(clamped - seg.DisplayStart, 0f, seg.RawEnd - seg.RawStart);
                return Math.Clamp(seg.RawStart + offset, 0f, RawHeight);
            }
        }

        return Math.Clamp(clamped, 0f, RawHeight);
    }

    internal bool TryRawYToDisplayY(float rawY, out float displayY)
    {
        if (!HasFolds)
        {
            displayY = rawY;
            return true;
        }

        for (int i = 0; i < Segments.Count; i++)
        {
            KeepSegment seg = Segments[i];
            if (rawY >= seg.RawStart && rawY <= seg.RawEnd)
            {
                displayY = seg.DisplayStart + (rawY - seg.RawStart);
                return true;
            }
        }

        displayY = 0f;
        return false;
    }
}
