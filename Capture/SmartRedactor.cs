using System.Text;
using System.Text.RegularExpressions;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace SnapVault.Capture;

internal readonly record struct OcrWordBox(string Text, float Left, float Top, float Right, float Bottom);

internal readonly record struct RedactionMatch(
    SensitiveCategory Category,
    float Left,
    float Top,
    float Right,
    float Bottom);

internal sealed record SmartRedactionScanResult(
    IReadOnlyList<RedactionMatch> Matches,
    bool OcrAvailable,
    string Diagnostic);

internal sealed record OcrExtractResult(
    string Text,
    bool IsTable,
    int LineCount,
    bool OcrAvailable);

internal sealed record OcrLayoutResult(
    string Text,
    bool IsTable,
    int LineCount,
    int ColumnCount,
    bool OcrAvailable,
    IReadOnlyList<OcrWordBox> Words);

internal static partial class SmartRedactor
{
    [GeneratedRegex(@"(?<!\d)(?:\+?86[\s\-]?)?1[3-9]\d[\s\-]?\d{4}[\s\-]?\d{4}(?!\d)")]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?<!\d)(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)(?::\d{1,5}|/\d{1,2})?(?!\d)")]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(@"(?<![0-9A-Fa-f:])(?:(?:[0-9A-Fa-f]{1,4}:){3,7}[0-9A-Fa-f]{1,4}|(?:[0-9A-Fa-f]{0,4}:){1,6}:(?::|[0-9A-Fa-f]{1,4})(?::[0-9A-Fa-f]{1,4}){0,5})(?![0-9A-Fa-f:])")]
    private static partial Regex Ipv6Regex();

    [GeneratedRegex(@"\b(?:sk-(?:proj-|live-|test-)?[A-Za-z0-9_\-]{12,}|pk_(?:live|test)_[A-Za-z0-9]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{16,}|AKIA[0-9A-Z]{16}|AIza[0-9A-Za-z_\-]{20,}|xox[baprs]-[A-Za-z0-9\-]{10,}|glpat-[A-Za-z0-9_\-]{12,}|hf_[A-Za-z0-9]{16,}|eyJ[A-Za-z0-9_\-]{10,}\.eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{8,})\b")]
    private static partial Regex ApiKeyPrefixRegex();

    [GeneratedRegex(@"(?i)(?:api[_\-]?key|access[_\-]?token|secret[_\-]?key|bearer|token|password|passwd|pwd)\s*[:=]\s*[""']?([A-Za-z0-9_\-\.]{10,})[""']?")]
    private static partial Regex ApiKeyAssignRegex();

    [GeneratedRegex(@"(?:[¥￥$€£]|(?:RMB|CNY|USD|EUR|GBP|HKD)\b)\s*\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?|(?:[¥￥$€£]|(?:RMB|CNY|USD|EUR|GBP|HKD)\b)\s*\d+(?:\.\d{1,2})?|(?<!\d)\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?\s*(?:元|万元|亿元|块|美元|人民币)|(?<!\d)\d+(?:\.\d{1,2})?\s*(?:元|万元|亿元|块|美元|人民币)")]
    private static partial Regex AmountRegex();

    internal static async Task<SmartRedactionScanResult> ScanBgraAsync(
        byte[] bgraPixels,
        int width,
        int height,
        CancellationToken ct = default)
    {
        var (ocrResult, invScale, ocrAvailable, diagnostic) = await RunOcrEngineAsync(bgraPixels, width, height, ct);
        if (!ocrAvailable || ocrResult is null)
        {
            return new SmartRedactionScanResult([], ocrAvailable, diagnostic);
        }

        var matches = new List<RedactionMatch>();
        var linePreviews = new List<string>(ocrResult.Lines.Count);
        foreach (OcrLine line in ocrResult.Lines)
        {
            if (line.Words.Count == 0)
            {
                continue;
            }

            linePreviews.Add(line.Text);
            var wordBoxes = new List<OcrWordBox>(line.Words.Count);
            foreach (OcrWord w in line.Words)
            {
                Windows.Foundation.Rect r = w.BoundingRect;
                wordBoxes.Add(new OcrWordBox(
                    w.Text,
                    (float)r.X * invScale,
                    (float)r.Y * invScale,
                    (float)(r.X + r.Width) * invScale,
                    (float)(r.Y + r.Height) * invScale));
            }

            matches.AddRange(DetectSensitiveInLine(wordBoxes, width, height));
        }

        return new SmartRedactionScanResult(
            matches,
            OcrAvailable: true,
            $"OCR lines={ocrResult.Lines.Count}, matches={matches.Count}, text=[{string.Join(" | ", linePreviews)}]");
    }

    internal static async Task<OcrExtractResult> ExtractTextAsync(
        byte[] bgraPixels,
        int width,
        int height,
        CancellationToken ct = default)
    {
        OcrLayoutResult layout = await RecognizeLayoutAsync(bgraPixels, width, height, ct).ConfigureAwait(false);
        return new OcrExtractResult(layout.Text, layout.IsTable, layout.LineCount, layout.OcrAvailable);
    }

    internal static async Task<OcrLayoutResult> RecognizeLayoutAsync(
        byte[] bgraPixels,
        int width,
        int height,
        CancellationToken ct = default)
    {
        var (ocrResult, invScale, ocrAvailable, _) = await RunOcrEngineAsync(bgraPixels, width, height, ct).ConfigureAwait(false);
        if (!ocrAvailable || ocrResult is null)
        {
            return new OcrLayoutResult(string.Empty, IsTable: false, LineCount: 0, ColumnCount: 0, ocrAvailable, []);
        }

        var allWords = new List<OcrWordBox>();
        foreach (OcrLine line in ocrResult.Lines)
        {
            foreach (OcrWord w in line.Words)
            {
                if (string.IsNullOrWhiteSpace(w.Text))
                {
                    continue;
                }

                Windows.Foundation.Rect r = w.BoundingRect;
                allWords.Add(new OcrWordBox(
                    w.Text,
                    (float)r.X * invScale,
                    (float)r.Y * invScale,
                    (float)(r.X + r.Width) * invScale,
                    (float)(r.Y + r.Height) * invScale));
            }
        }

        return FormatWordsAsTextOrTsv(allWords);
    }

    internal static OcrLayoutResult FormatWordsAsTextOrTsv(IReadOnlyList<OcrWordBox> words)
    {
        if (words.Count == 0)
        {
            return new OcrLayoutResult(string.Empty, IsTable: false, LineCount: 0, ColumnCount: 0, OcrAvailable: true, []);
        }

        var sorted = new List<OcrWordBox>(words);
        sorted.Sort((a, b) =>
        {
            float ay = (a.Top + a.Bottom) * 0.5f;
            float by = (b.Top + b.Bottom) * 0.5f;
            int cmp = ay.CompareTo(by);
            return cmp != 0 ? cmp : a.Left.CompareTo(b.Left);
        });

        // Cluster words into visual rows using vertical overlap or center-Y proximity.
        var rows = new List<(float Top, float Bottom, float CenterY, List<OcrWordBox> Words)>();
        for (int i = 0; i < sorted.Count; i++)
        {
            OcrWordBox w = sorted[i];
            float wCy = (w.Top + w.Bottom) * 0.5f;
            float wH = Math.Max(6f, w.Bottom - w.Top);

            int bestRowIdx = -1;
            float bestDist = float.MaxValue;
            for (int r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                float rowH = Math.Max(6f, row.Bottom - row.Top);
                float minH = Math.Min(wH, rowH);
                float overlap = Math.Min(row.Bottom, w.Bottom) - Math.Max(row.Top, w.Top);
                float centerDist = MathF.Abs(row.CenterY - wCy);

                if (centerDist <= minH * 0.55f || overlap >= minH * 0.45f)
                {
                    if (centerDist < bestDist)
                    {
                        bestDist = centerDist;
                        bestRowIdx = r;
                    }
                }
            }

            if (bestRowIdx >= 0)
            {
                var row = rows[bestRowIdx];
                row.Words.Add(w);
                float newTop = Math.Min(row.Top, w.Top);
                float newBottom = Math.Max(row.Bottom, w.Bottom);
                float sumCy = 0f;
                for (int k = 0; k < row.Words.Count; k++)
                {
                    sumCy += (row.Words[k].Top + row.Words[k].Bottom) * 0.5f;
                }
                rows[bestRowIdx] = (newTop, newBottom, sumCy / row.Words.Count, row.Words);
            }
            else
            {
                rows.Add((w.Top, w.Bottom, wCy, [w]));
            }
        }

        rows.Sort((a, b) => a.CenterY.CompareTo(b.CenterY));

        var orderedWords = new List<OcrWordBox>(sorted.Count);
        var rowCells = new List<List<(string Text, float Left, float Right)>>(rows.Count);
        int multiColumnRows = 0;

        for (int r = 0; r < rows.Count; r++)
        {
            List<OcrWordBox> rWords = rows[r].Words;
            rWords.Sort((a, b) => a.Left.CompareTo(b.Left));
            orderedWords.AddRange(rWords);

            var cells = new List<(string Text, float Left, float Right)>();
            var cellSb = new StringBuilder(64);
            float cellLeft = rWords[0].Left;
            float cellRight = rWords[0].Right;
            cellSb.Append(rWords[0].Text);

            for (int i = 1; i < rWords.Count; i++)
            {
                OcrWordBox prev = rWords[i - 1];
                OcrWordBox cur = rWords[i];
                float minH = Math.Max(8f, Math.Min(prev.Bottom - prev.Top, cur.Bottom - cur.Top));
                float gap = cur.Left - prev.Right;

                if (gap > minH * 1.35f)
                {
                    cells.Add((cellSb.ToString(), cellLeft, cellRight));
                    cellSb.Clear();
                    cellSb.Append(cur.Text);
                    cellLeft = cur.Left;
                    cellRight = cur.Right;
                }
                else
                {
                    if (ShouldInsertSpace(prev, cur))
                    {
                        cellSb.Append(' ');
                    }
                    cellSb.Append(cur.Text);
                    cellRight = Math.Max(cellRight, cur.Right);
                }
            }
            cells.Add((cellSb.ToString(), cellLeft, cellRight));

            if (cells.Count >= 2)
            {
                multiColumnRows++;
            }
            rowCells.Add(cells);
        }

        bool isTable = multiColumnRows >= 2;
        if (!isTable)
        {
            var plainLines = new List<string>(rowCells.Count);
            for (int r = 0; r < rowCells.Count; r++)
            {
                plainLines.Add(string.Join(" ", rowCells[r].Select(c => c.Text)));
            }
            return new OcrLayoutResult(
                string.Join("\r\n", plainLines),
                IsTable: false,
                LineCount: plainLines.Count,
                ColumnCount: 1,
                OcrAvailable: true,
                orderedWords);
        }

        // Build column anchors from multi-cell rows so sparse cells align into Excel columns.
        var colCenters = new List<float>();
        var colCounts = new List<int>();
        for (int r = 0; r < rowCells.Count; r++)
        {
            if (rowCells[r].Count < 2) continue;
            foreach (var cell in rowCells[r])
            {
                float cx = (cell.Left + cell.Right) * 0.5f;
                int matchedCol = -1;
                float bestDx = float.MaxValue;
                for (int c = 0; c < colCenters.Count; c++)
                {
                    float dx = MathF.Abs(colCenters[c] - cx);
                    if (dx <= 44f && dx < bestDx)
                    {
                        bestDx = dx;
                        matchedCol = c;
                    }
                }

                if (matchedCol >= 0)
                {
                    int n = colCounts[matchedCol];
                    colCenters[matchedCol] = (colCenters[matchedCol] * n + cx) / (n + 1);
                    colCounts[matchedCol] = n + 1;
                }
                else
                {
                    colCenters.Add(cx);
                    colCounts.Add(1);
                }
            }
        }

        colCenters.Sort();
        int maxCols = Math.Max(2, Math.Max(colCenters.Count, rowCells.Max(c => c.Count)));
        var tsvLines = new List<string>(rowCells.Count);

        for (int r = 0; r < rowCells.Count; r++)
        {
            var cells = rowCells[r];
            if (colCenters.Count >= 2 && cells.Count <= colCenters.Count)
            {
                string[] rowSlots = new string[colCenters.Count];
                Array.Fill(rowSlots, string.Empty);
                int minSlot = 0;

                foreach (var cell in cells)
                {
                    float cx = (cell.Left + cell.Right) * 0.5f;
                    int bestSlot = minSlot;
                    float bestDist = float.MaxValue;
                    for (int s = minSlot; s < colCenters.Count; s++)
                    {
                        float d = MathF.Abs(colCenters[s] - cx);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            bestSlot = s;
                        }
                    }

                    rowSlots[bestSlot] = string.IsNullOrEmpty(rowSlots[bestSlot])
                        ? cell.Text
                        : $"{rowSlots[bestSlot]} {cell.Text}";
                    minSlot = Math.Min(colCenters.Count - 1, bestSlot + 1);
                }

                int lastNonEmpty = rowSlots.Length - 1;
                while (lastNonEmpty > 0 && string.IsNullOrEmpty(rowSlots[lastNonEmpty]))
                {
                    lastNonEmpty--;
                }
                tsvLines.Add(string.Join('\t', rowSlots.AsSpan(0, lastNonEmpty + 1).ToArray()));
            }
            else
            {
                tsvLines.Add(string.Join('\t', cells.Select(c => c.Text)));
            }
        }

        return new OcrLayoutResult(
            string.Join("\r\n", tsvLines),
            IsTable: true,
            LineCount: tsvLines.Count,
            ColumnCount: maxCols,
            OcrAvailable: true,
            orderedWords);
    }

    private static async Task<(OcrResult? Result, float InvScale, bool OcrAvailable, string Diagnostic)> RunOcrEngineAsync(
        byte[] bgraPixels,
        int width,
        int height,
        CancellationToken ct)
    {
        if (width < 4 || height < 4 || bgraPixels.Length < width * height * 4)
        {
            return (null, 1.0f, true, "Empty selection.");
        }

        OcrEngine? engine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is null)
        {
            IReadOnlyList<Windows.Globalization.Language> langs = OcrEngine.AvailableRecognizerLanguages;
            if (langs.Count > 0)
            {
                engine = OcrEngine.TryCreateFromLanguage(langs[0]);
            }
        }

        if (engine is null)
        {
            return (null, 1.0f, false, "No Windows OCR language pack available.");
        }

        ct.ThrowIfCancellationRequested();

        int maxDim = (int)OcrEngine.MaxImageDimension;
        float scale = 1.0f;
        int ocrW = width;
        int ocrH = height;
        byte[] ocrBytes;

        if (width > maxDim || height > maxDim)
        {
            scale = Math.Min((float)maxDim / width, (float)maxDim / height);
            ocrW = Math.Max(1, (int)MathF.Floor(width * scale));
            ocrH = Math.Max(1, (int)MathF.Floor(height * scale));
            ocrBytes = DownsampleBgraOpaque(bgraPixels, width, height, ocrW, ocrH);
        }
        else
        {
            ocrBytes = CopyBgraOpaque(bgraPixels, width, height);
        }

        ct.ThrowIfCancellationRequested();

        using var writer = new DataWriter();
        writer.WriteBytes(ocrBytes);
        IBuffer buffer = writer.DetachBuffer();

        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(
            buffer,
            BitmapPixelFormat.Bgra8,
            ocrW,
            ocrH,
            BitmapAlphaMode.Premultiplied);

        OcrResult ocrResult = await engine.RecognizeAsync(bitmap).AsTask(ct);
        ct.ThrowIfCancellationRequested();

        float invScale = scale < 1.0f ? 1.0f / scale : 1.0f;
        return (ocrResult, invScale, true, string.Empty);
    }

    internal static async Task<string> ExtractPlainTextAsync(
        byte[] bgraPixels,
        int width,
        int height,
        CancellationToken ct = default)
    {
        if (width < 4 || height < 4 || bgraPixels.Length < width * height * 4)
        {
            return string.Empty;
        }

        OcrEngine? engine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is null)
        {
            IReadOnlyList<Windows.Globalization.Language> langs = OcrEngine.AvailableRecognizerLanguages;
            if (langs.Count > 0)
            {
                engine = OcrEngine.TryCreateFromLanguage(langs[0]);
            }
        }

        if (engine is null)
        {
            return string.Empty;
        }

        ct.ThrowIfCancellationRequested();

        int maxDim = (int)OcrEngine.MaxImageDimension;
        int ocrW = width;
        int ocrH = height;
        byte[] ocrBytes;

        if (width > maxDim || height > maxDim)
        {
            float scale = Math.Min((float)maxDim / width, (float)maxDim / height);
            ocrW = Math.Max(1, (int)MathF.Floor(width * scale));
            ocrH = Math.Max(1, (int)MathF.Floor(height * scale));
            ocrBytes = DownsampleBgraOpaque(bgraPixels, width, height, ocrW, ocrH);
        }
        else
        {
            ocrBytes = CopyBgraOpaque(bgraPixels, width, height);
        }

        ct.ThrowIfCancellationRequested();

        using var writer = new DataWriter();
        writer.WriteBytes(ocrBytes);
        IBuffer buffer = writer.DetachBuffer();

        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(
            buffer,
            BitmapPixelFormat.Bgra8,
            ocrW,
            ocrH,
            BitmapAlphaMode.Premultiplied);

        OcrResult ocrResult = await engine.RecognizeAsync(bitmap).AsTask(ct);
        ct.ThrowIfCancellationRequested();

        if (ocrResult.Lines.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(256);
        foreach (OcrLine line in ocrResult.Lines)
        {
            string lineText = line.Text?.Trim() ?? string.Empty;
            if (lineText.Length == 0) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(lineText);
        }
        return sb.ToString();
    }

    internal static List<RedactionMatch> DetectSensitiveInLine(
        IReadOnlyList<OcrWordBox> words,
        int imageWidth,
        int imageHeight)
    {
        if (words.Count == 0)
        {
            return [];
        }

        var sb = new StringBuilder(128);
        var spans = new (int Start, int End, OcrWordBox Word)[words.Count];

        for (int i = 0; i < words.Count; i++)
        {
            OcrWordBox cur = words[i];
            if (i > 0)
            {
                OcrWordBox prev = words[i - 1];
                if (ShouldInsertSpace(prev, cur))
                {
                    sb.Append(' ');
                }
            }

            int start = sb.Length;
            sb.Append(cur.Text);
            int end = sb.Length;
            spans[i] = (start, end, cur);
        }

        string lineText = sb.ToString();
        var candidates = new List<(int Priority, SensitiveCategory Category, int Start, int End)>();

        void AddRegexMatches(Regex regex, int priority, SensitiveCategory category, int groupIndex = 0)
        {
            foreach (Match m in regex.Matches(lineText))
            {
                Group g = m.Groups[groupIndex];
                if (g.Success && g.Length > 0)
                {
                    candidates.Add((priority, category, g.Index, g.Index + g.Length));
                }
            }
        }

        // Priority order: ApiKey > Email > IP > Phone > Amount
        AddRegexMatches(ApiKeyPrefixRegex(), 1, SensitiveCategory.ApiKey);
        AddRegexMatches(ApiKeyAssignRegex(), 1, SensitiveCategory.ApiKey, groupIndex: 1);
        AddRegexMatches(EmailRegex(), 2, SensitiveCategory.Email);
        AddRegexMatches(Ipv4Regex(), 3, SensitiveCategory.IpAddress);
        AddRegexMatches(Ipv6Regex(), 3, SensitiveCategory.IpAddress);
        AddRegexMatches(PhoneRegex(), 4, SensitiveCategory.Phone);
        AddRegexMatches(AmountRegex(), 5, SensitiveCategory.Amount);

        if (candidates.Count == 0)
        {
            return [];
        }

        candidates.Sort((a, b) =>
        {
            int p = a.Priority.CompareTo(b.Priority);
            return p != 0 ? p : (b.End - b.Start).CompareTo(a.End - a.Start);
        });

        var acceptedRanges = new List<(int Start, int End)>();
        var results = new List<RedactionMatch>();

        foreach (var cand in candidates)
        {
            bool overlapsExisting = false;
            foreach (var r in acceptedRanges)
            {
                if (cand.Start < r.End && cand.End > r.Start)
                {
                    overlapsExisting = true;
                    break;
                }
            }
            if (overlapsExisting)
            {
                continue;
            }

            if (TryComputeMatchBounds(spans, cand.Start, cand.End, imageWidth, imageHeight, out float l, out float t, out float rgt, out float btm))
            {
                acceptedRanges.Add((cand.Start, cand.End));
                results.Add(new RedactionMatch(cand.Category, l, t, rgt, btm));
            }
        }

        return results;
    }

    internal static List<VectorAnnotation> ToVectorAnnotations(IReadOnlyList<RedactionMatch> matches)
    {
        var list = new List<VectorAnnotation>(matches.Count);
        for (int i = 0; i < matches.Count; i++)
        {
            RedactionMatch m = matches[i];
            list.Add(new VectorAnnotation
            {
                Kind = AnnotationKind.RedactMask,
                X1 = m.Left,
                Y1 = m.Top,
                X2 = m.Right,
                Y2 = m.Bottom,
                BlockSize = 5,
                CornerRadius = 4.0f,
                IsActive = true,
                SensitiveKind = m.Category
            });
        }
        return list;
    }

    internal static void RunBackgroundExtractText(
        byte[] bgraPixels,
        int width,
        int height,
        Action<OcrExtractResult> onComplete,
        Action<Exception> onError)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                OcrExtractResult res = await ExtractTextAsync(bgraPixels, width, height);
                onComplete(res);
            }
            catch (Exception ex)
            {
                onError(ex);
            }
        });
    }

    internal static void RunBackgroundScan(
        byte[] bgraPixels,
        int width,
        int height,
        CancellationToken ct,
        Action<SmartRedactionScanResult> onSuccess)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                SmartRedactionScanResult scan = await ScanBgraAsync(bgraPixels, width, height, ct);
                if (!ct.IsCancellationRequested)
                {
                    onSuccess(scan);
                }
            }
            catch
            {
                // Ignore cancellation or transient OCR failure.
            }
        }, ct);
    }

    private static bool TryComputeMatchBounds(
        (int Start, int End, OcrWordBox Word)[] spans,
        int matchStart,
        int matchEnd,
        int imageWidth,
        int imageHeight,
        out float left,
        out float top,
        out float right,
        out float bottom)
    {
        left = float.MaxValue;
        top = float.MaxValue;
        right = float.MinValue;
        bottom = float.MinValue;
        bool any = false;

        for (int i = 0; i < spans.Length; i++)
        {
            var sp = spans[i];
            if (sp.End <= matchStart || sp.Start >= matchEnd)
            {
                continue;
            }

            any = true;
            OcrWordBox w = sp.Word;
            int wordLen = Math.Max(1, sp.End - sp.Start);
            int overlapStart = Math.Max(sp.Start, matchStart) - sp.Start;
            int overlapEnd = Math.Min(sp.End, matchEnd) - sp.Start;

            float wLeft = w.Left;
            float wRight = w.Right;
            if (overlapStart > 0 || overlapEnd < wordLen)
            {
                float width = Math.Max(1f, w.Right - w.Left);
                wLeft = w.Left + width * ((float)overlapStart / wordLen);
                wRight = w.Left + width * ((float)overlapEnd / wordLen);
            }

            left = Math.Min(left, wLeft);
            top = Math.Min(top, w.Top);
            right = Math.Max(right, wRight);
            bottom = Math.Max(bottom, w.Bottom);
        }

        if (!any || right <= left || bottom <= top)
        {
            left = top = right = bottom = 0;
            return false;
        }

        left = Math.Clamp(left - 3f, 0f, imageWidth);
        top = Math.Clamp(top - 2f, 0f, imageHeight);
        right = Math.Clamp(right + 3f, 0f, imageWidth);
        bottom = Math.Clamp(bottom + 2f, 0f, imageHeight);
        return right - left >= 4f && bottom - top >= 4f;
    }

    private static bool ShouldInsertSpace(OcrWordBox prev, OcrWordBox cur)
    {
        if (string.IsNullOrEmpty(prev.Text) || string.IsNullOrEmpty(cur.Text))
        {
            return false;
        }

        char last = prev.Text[^1];
        char first = cur.Text[0];

        if (last is '@' or '.' or '-' or '_' or ':' or '/' or '¥' or '￥' or '$' or '€' or '£' ||
            first is '@' or '.' or '-' or '_' or ':' or '/')
        {
            return false;
        }

        float minHeight = Math.Max(6f, Math.Min(prev.Bottom - prev.Top, cur.Bottom - cur.Top));
        float gap = cur.Left - prev.Right;
        return gap > minHeight * 0.12f;
    }

    private static byte[] CopyBgraOpaque(byte[] src, int width, int height)
    {
        int len = width * height * 4;
        byte[] dst = new byte[len];
        System.Buffer.BlockCopy(src, 0, dst, 0, len);
        for (int i = 3; i < len; i += 4)
        {
            dst[i] = 255;
        }
        return dst;
    }

    private static byte[] DownsampleBgraOpaque(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        byte[] dst = new byte[dstW * dstH * 4];
        int srcStride = srcW * 4;
        int dstStride = dstW * 4;

        for (int y = 0; y < dstH; y++)
        {
            int sy = Math.Clamp((int)((long)y * srcH / dstH), 0, srcH - 1);
            int sRow = sy * srcStride;
            int dRow = y * dstStride;

            for (int x = 0; x < dstW; x++)
            {
                int sx = Math.Clamp((int)((long)x * srcW / dstW), 0, srcW - 1);
                int sIdx = sRow + sx * 4;
                int dIdx = dRow + x * 4;
                dst[dIdx + 0] = src[sIdx + 0];
                dst[dIdx + 1] = src[sIdx + 1];
                dst[dIdx + 2] = src[sIdx + 2];
                dst[dIdx + 3] = 255;
            }
        }

        return dst;
    }
}
