namespace SnapVault.Capture;

internal enum ScrollStitchStatus
{
    Initialized = 0,
    Stitched = 1,
    NoMovement = 2,
    OverlapNotFound = 3,
    MaxHeightReached = 4
}

internal readonly record struct ScrollStitchStepResult(
    ScrollStitchStatus Status,
    int DeltaY,
    int StickyTop,
    int StickyBottom,
    int TotalHeight,
    int FrameCount,
    float MatchError);

internal sealed class ScrollStitcher
{
    internal const int MaxStitchedHeight = 20000;
    private const int CoarseProfileBins = 32;

    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;
    private readonly int _scrollbarGuard;
    private readonly List<byte[]> _strips = [];
    private readonly List<int> _stripHeights = [];

    private byte[]? _prevFrame;
    private byte[]? _latestFrame;
    private int _stickyTop;
    private int _stickyBottom;
    private int _totalContentHeight;
    private int _frameCount;
    private bool _stickyLocked;

    internal int Width => _width;
    internal int FrameHeight => _height;
    internal int StickyTop => _stickyTop;
    internal int StickyBottom => _stickyBottom;
    internal int FrameCount => _frameCount;
    internal int TotalHeight => _frameCount == 0 ? 0 : _totalContentHeight + _stickyBottom;

    internal ScrollStitcher(int width, int height)
    {
        if (width < 16 || height < 24)
        {
            throw new ArgumentException("Scroll region too small for ScrollStitcher.");
        }

        _width = width;
        _height = height;
        _stride = width * 4;
        _scrollbarGuard = Math.Clamp(width / 24, 12, 28);
    }

    internal ScrollStitchStepResult AddFrame(byte[] bgraPixels)
    {
        if (bgraPixels.Length < _stride * _height)
        {
            return new ScrollStitchStepResult(ScrollStitchStatus.OverlapNotFound, 0, _stickyTop, _stickyBottom, TotalHeight, _frameCount, float.MaxValue);
        }

        byte[] copy = new byte[_stride * _height];
        Buffer.BlockCopy(bgraPixels, 0, copy, 0, copy.Length);

        if (_prevFrame is null)
        {
            _prevFrame = copy;
            _latestFrame = copy;
            _strips.Add(copy);
            _stripHeights.Add(_height);
            _totalContentHeight = _height;
            _frameCount = 1;
            return new ScrollStitchStepResult(ScrollStitchStatus.Initialized, 0, 0, 0, _height, 1, 0f);
        }

        int activeWidth = Math.Max(16, _width - _scrollbarGuard);
        float[] rowMad = ComputeRowMad(_prevFrame, copy, activeWidth);

        int staticRows = 0;
        for (int y = 0; y < _height; y++)
        {
            if (rowMad[y] <= 2.5f) staticRows++;
        }

        if (staticRows >= (int)(_height * 0.96f))
        {
            return new ScrollStitchStepResult(ScrollStitchStatus.NoMovement, 0, _stickyTop, _stickyBottom, TotalHeight, _frameCount, 0f);
        }

        // Detect static sticky header (top) & sticky footer (bottom) via differential masking
        int detectedTop = 0;
        int maxTop = (int)(_height * 0.40f);
        while (detectedTop < maxTop && rowMad[detectedTop] <= 2.5f)
        {
            detectedTop++;
        }

        int detectedBottom = 0;
        int maxBottom = (int)(_height * 0.30f);
        while (detectedBottom < maxBottom && rowMad[_height - 1 - detectedBottom] <= 2.5f)
        {
            detectedBottom++;
        }

        // Ignore tiny 1-2px border noise; cap initial sticky bands so contentH stays >= max(40, _height / 2).
        if (detectedTop < 4) detectedTop = 0;
        if (detectedBottom < 4) detectedBottom = 0;

        int minContentH = Math.Max(40, _height / 2);
        int maxStickyTotal = Math.Max(0, _height - minContentH);
        if (detectedTop + detectedBottom > maxStickyTotal)
        {
            if (maxStickyTotal == 0)
            {
                detectedTop = 0;
                detectedBottom = 0;
            }
            else
            {
                int total = detectedTop + detectedBottom;
                detectedTop = detectedTop * maxStickyTotal / total;
                detectedBottom = maxStickyTotal - detectedTop;
            }
        }

        if (!_stickyLocked)
        {
            _stickyTop = detectedTop;
            _stickyBottom = detectedBottom;
            _stickyLocked = true;
        }
        else
        {
            // Allow shrinking if blank margins on early frames had over-estimated sticky bands.
            _stickyTop = Math.Min(_stickyTop, detectedTop);
            _stickyBottom = Math.Min(_stickyBottom, detectedBottom);
        }

        int contentTop = Math.Clamp(_stickyTop, 0, _height - 20);
        int contentBottom = Math.Clamp(_height - _stickyBottom, contentTop + 20, _height);
        int contentH = contentBottom - contentTop;

        if (TotalHeight >= MaxStitchedHeight)
        {
            return new ScrollStitchStepResult(ScrollStitchStatus.MaxHeightReached, 0, _stickyTop, _stickyBottom, TotalHeight, _frameCount, 0f);
        }

        bool found = TryFindVerticalOverlap(
            _prevFrame,
            copy,
            activeWidth,
            contentTop,
            contentBottom,
            out int bestDy,
            out float bestErr);

        if (!found && (_stickyTop > 0 || _stickyBottom > 0))
        {
            if (TryFindVerticalOverlap(
                    _prevFrame,
                    copy,
                    activeWidth,
                    0,
                    _height,
                    out int fullDy,
                    out float fullErr) && fullErr <= 15.0f)
            {
                _stickyTop = 0;
                _stickyBottom = 0;
                contentTop = 0;
                contentBottom = _height;
                bestDy = fullDy;
                bestErr = fullErr;
                found = true;
            }
        }

        if (!found)
        {
            return new ScrollStitchStepResult(ScrollStitchStatus.OverlapNotFound, 0, _stickyTop, _stickyBottom, TotalHeight, _frameCount, bestErr);
        }

        if (bestDy <= 0)
        {
            return new ScrollStitchStepResult(ScrollStitchStatus.NoMovement, 0, _stickyTop, _stickyBottom, TotalHeight, _frameCount, bestErr);
        }

        int appendH = Math.Min(bestDy, Math.Max(0, MaxStitchedHeight - _totalContentHeight - _stickyBottom));
        if (appendH <= 0)
        {
            return new ScrollStitchStepResult(ScrollStitchStatus.MaxHeightReached, 0, _stickyTop, _stickyBottom, TotalHeight, _frameCount, bestErr);
        }

        // First scrolling frame: trim frame 0's sticky bottom so only the scrolling content + top header remain.
        if (_frameCount == 1 && _stickyBottom > 0 && _stripHeights[0] == _height)
        {
            _stripHeights[0] = _height - _stickyBottom;
            _totalContentHeight = _stripHeights[0];
        }

        // Extract ONLY the newly revealed strip [contentBottom - appendH .. contentBottom)
        int srcStartY = contentBottom - appendH;
        byte[] newStrip = new byte[appendH * _stride];
        Buffer.BlockCopy(copy, srcStartY * _stride, newStrip, 0, newStrip.Length);

        _strips.Add(newStrip);
        _stripHeights.Add(appendH);
        _totalContentHeight += appendH;
        _frameCount++;
        _prevFrame = copy;
        _latestFrame = copy;

        return new ScrollStitchStepResult(ScrollStitchStatus.Stitched, appendH, _stickyTop, _stickyBottom, TotalHeight, _frameCount, bestErr);
    }

    internal bool BuildFinalImage(out byte[] bgraPixels, out int width, out int height)
    {
        if (_strips.Count == 0 || _totalContentHeight <= 0)
        {
            bgraPixels = [];
            width = 0;
            height = 0;
            return false;
        }

        int footerH = _frameCount > 1 ? _stickyBottom : 0;
        width = _width;
        height = _totalContentHeight + footerH;
        bgraPixels = new byte[height * _stride];

        int dstY = 0;
        for (int i = 0; i < _strips.Count; i++)
        {
            int sh = _stripHeights[i];
            int bytes = sh * _stride;
            Buffer.BlockCopy(_strips[i], 0, bgraPixels, dstY * _stride, bytes);
            dstY += sh;
        }

        if (footerH > 0 && _latestFrame is not null)
        {
            int srcFooterStart = (_height - footerH) * _stride;
            Buffer.BlockCopy(_latestFrame, srcFooterStart, bgraPixels, dstY * _stride, footerH * _stride);
        }

        return true;
    }

    private float[] ComputeRowMad(byte[] prev, byte[] curr, int activeWidth)
    {
        float[] mad = new float[_height];
        int stepX = Math.Max(1, activeWidth / 120);
        int samples = (activeWidth + stepX - 1) / stepX;

        for (int y = 0; y < _height; y++)
        {
            int rowOff = y * _stride;
            long sum = 0;
            for (int x = 0; x < activeWidth; x += stepX)
            {
                int idx = rowOff + x * 4;
                sum += Math.Abs(prev[idx + 0] - curr[idx + 0]);
                sum += Math.Abs(prev[idx + 1] - curr[idx + 1]);
                sum += Math.Abs(prev[idx + 2] - curr[idx + 2]);
            }
            mad[y] = sum / (float)(samples * 3);
        }

        return mad;
    }

    private bool TryFindVerticalOverlap(
        byte[] prev,
        byte[] curr,
        int activeWidth,
        int contentTop,
        int contentBottom,
        out int bestDy,
        out float bestError)
    {
        bestDy = 0;
        bestError = float.MaxValue;

        int contentH = contentBottom - contentTop;
        int minOverlap = Math.Clamp(contentH / 5, 16, 80);
        int maxDy = contentH - minOverlap;
        if (maxDy < 2)
        {
            return false;
        }

        float[] prevProfiles = BuildRowProfiles(prev, activeWidth, contentTop, contentBottom);
        float[] currProfiles = BuildRowProfiles(curr, activeWidth, contentTop, contentBottom);
        float[] rowTexture = BuildRowTextureWeights(curr, activeWidth, contentTop, contentBottom);

        // Coarse pass across dy in [2 .. maxDy]
        const int topK = 4;
        Span<int> topDys = stackalloc int[topK];
        Span<float> topErrs = stackalloc float[topK];
        for (int k = 0; k < topK; k++)
        {
            topDys[k] = 0;
            topErrs[k] = float.MaxValue;
        }

        for (int dy = 2; dy <= maxDy; dy += 2)
        {
            int overlap = Math.Min(contentH - dy, 160);
            int startRow = Math.Max(0, (contentH - dy - overlap) / 2);
            float err = EvaluateCoarseOverlap(prevProfiles, currProfiles, rowTexture, startRow, dy, overlap);

            if (err < topErrs[topK - 1])
            {
                int insertAt = topK - 1;
                while (insertAt > 0 && err < topErrs[insertAt - 1])
                {
                    topErrs[insertAt] = topErrs[insertAt - 1];
                    topDys[insertAt] = topDys[insertAt - 1];
                    insertAt--;
                }
                topErrs[insertAt] = err;
                topDys[insertAt] = dy;
            }
        }

        // Fine pass around top candidates (+/- 2px) using full RGB comparison
        for (int k = 0; k < topK; k++)
        {
            int centerDy = topDys[k];
            if (centerDy <= 0) continue;

            for (int dy = Math.Max(2, centerDy - 2); dy <= Math.Min(maxDy, centerDy + 2); dy++)
            {
                int overlap = Math.Min(contentH - dy, 180);
                float err = EvaluateFineOverlap(prev, curr, activeWidth, contentTop, contentH, dy, overlap);
                if (err < bestError)
                {
                    bestError = err;
                    bestDy = dy;
                }
            }
        }

        return bestDy >= 2 && bestError <= 18.0f;
    }

    private float[] BuildRowProfiles(byte[] frame, int activeWidth, int contentTop, int contentBottom)
    {
        int contentH = contentBottom - contentTop;
        float[] profiles = new float[contentH * CoarseProfileBins];
        int binW = Math.Max(1, activeWidth / CoarseProfileBins);

        for (int r = 0; r < contentH; r++)
        {
            int rowOff = (contentTop + r) * _stride;
            int profOff = r * CoarseProfileBins;
            for (int b = 0; b < CoarseProfileBins; b++)
            {
                int xStart = b * binW;
                int xEnd = Math.Min(activeWidth, xStart + binW);
                long lumSum = 0;
                int cnt = 0;
                for (int x = xStart; x < xEnd; x += 2)
                {
                    int idx = rowOff + x * 4;
                    lumSum += (frame[idx + 2] * 30 + frame[idx + 1] * 59 + frame[idx + 0] * 11) / 100;
                    cnt++;
                }
                profiles[profOff + b] = cnt > 0 ? lumSum / (float)cnt : 0f;
            }
        }
        return profiles;
    }

    private float[] BuildRowTextureWeights(byte[] frame, int activeWidth, int contentTop, int contentBottom)
    {
        int contentH = contentBottom - contentTop;
        float[] weights = new float[contentH];
        int step = Math.Max(2, activeWidth / 64);

        for (int r = 0; r < contentH; r++)
        {
            int rowOff = (contentTop + r) * _stride;
            long diff = 0;
            int cnt = 0;
            for (int x = step; x < activeWidth; x += step)
            {
                int i0 = rowOff + (x - step) * 4;
                int i1 = rowOff + x * 4;
                diff += Math.Abs(frame[i1 + 1] - frame[i0 + 1]);
                cnt++;
            }
            float avgGrad = cnt > 0 ? diff / (float)cnt : 0f;
            weights[r] = avgGrad >= 3.0f ? 1.5f : 0.4f;
        }
        return weights;
    }

    private static float EvaluateCoarseOverlap(
        float[] prevProf,
        float[] currProf,
        float[] rowTexture,
        int startRow,
        int dy,
        int overlap)
    {
        double weightedErr = 0;
        double weightSum = 0;

        for (int r = startRow; r < startRow + overlap; r += 2)
        {
            float w = rowTexture[r];
            int cOff = r * CoarseProfileBins;
            int pOff = (r + dy) * CoarseProfileBins;
            float rowSum = 0f;
            for (int b = 0; b < CoarseProfileBins; b++)
            {
                rowSum += MathF.Abs(currProf[cOff + b] - prevProf[pOff + b]);
            }
            weightedErr += (rowSum / CoarseProfileBins) * w;
            weightSum += w;
        }

        return weightSum > 0 ? (float)(weightedErr / weightSum) : float.MaxValue;
    }

    private float EvaluateFineOverlap(
        byte[] prev,
        byte[] curr,
        int activeWidth,
        int contentTop,
        int contentH,
        int dy,
        int overlap)
    {
        int startRow = Math.Max(0, (contentH - dy - overlap) / 2);
        int stepX = Math.Max(1, activeWidth / 120);
        int samplesPerRow = (activeWidth + stepX - 1) / stepX;

        long totalErr = 0;
        long totalSamples = 0;

        for (int r = startRow; r < startRow + overlap; r += 2)
        {
            int cOff = (contentTop + r) * _stride;
            int pOff = (contentTop + r + dy) * _stride;
            for (int x = 0; x < activeWidth; x += stepX)
            {
                int ci = cOff + x * 4;
                int pi = pOff + x * 4;
                totalErr += Math.Abs(curr[ci + 0] - prev[pi + 0]);
                totalErr += Math.Abs(curr[ci + 1] - prev[pi + 1]);
                totalErr += Math.Abs(curr[ci + 2] - prev[pi + 2]);
                totalSamples += 3;
            }
        }

        return totalSamples > 0 ? totalErr / (float)totalSamples : float.MaxValue;
    }
}
