using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using SnapVault.Capture;
using SnapVault.Core;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SnapVault.Vault;

internal enum StitchDirection
{
    HorizontalCompare = 0,
    VerticalSteps = 1
}

internal sealed class VaultStore : IDisposable
{
    internal const int MaxUnstarredCount = 50;
    internal static readonly TimeSpan MaxUnstarredAge = TimeSpan.FromHours(72);
    internal const int ThumbnailMaxWidth = 300;
    internal const int ThumbnailMaxHeight = 450;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private sealed class PendingUndoDelete
    {
        public required List<(CaptureIndexEntry Entry, int OriginalIndex)> Items { get; init; }
        public required string Label { get; init; }
        public required long CreatedTick { get; init; }
        public required int WindowMs { get; init; }
        public required CancellationTokenSource Cts { get; init; }
    }

    private readonly string _rootDir;
    private readonly string _capturesDir;
    private readonly string _thumbsDir;
    private readonly string _exportsDir;
    private readonly string _indexFilePath;
    private readonly object _sync = new();
    private readonly List<CaptureIndexEntry> _entries = [];

    private PendingUndoDelete? _pendingUndo;
    private OcrBackgroundQueue? _ocrQueue;
    private bool _disposed;

    internal void AttachOcrQueue(OcrBackgroundQueue? queue)
    {
        _ocrQueue = queue;
    }

    internal event Action? ItemsChanged;
    internal event Action<string>? UndoStateChanged;

    internal string RootDir => _rootDir;
    internal string CapturesDir => _capturesDir;
    internal string ThumbsDir => _thumbsDir;
    internal string ExportsDir => _exportsDir;
    internal string IndexFilePath => _indexFilePath;

    internal VaultStore(bool clearUnstarredOnStartup = false, string? customRootDir = null)
    {
        if (string.IsNullOrEmpty(customRootDir))
        {
            _rootDir = AppPaths.RootDir;
            _capturesDir = AppPaths.CapturesDir;
            _thumbsDir = AppPaths.ThumbsDir;
            _exportsDir = AppPaths.ExportsDir;
            _indexFilePath = AppPaths.IndexFilePath;
        }
        else
        {
            _rootDir = customRootDir;
            _capturesDir = Path.Combine(customRootDir, "captures");
            _thumbsDir = Path.Combine(customRootDir, "thumbs");
            _exportsDir = Path.Combine(customRootDir, "exports");
            _indexFilePath = Path.Combine(customRootDir, "index.json");
        }

        EnsureDirectories();

        CaptureIndex loaded = IndexSerializer.Load(_indexFilePath);
        _entries.AddRange(loaded.Entries);

        if (clearUnstarredOnStartup)
        {
            ClearAllUnstarred();
        }
    }

    private void EnsureDirectories()
    {
        Directory.CreateDirectory(_rootDir);
        Directory.CreateDirectory(_capturesDir);
        Directory.CreateDirectory(_thumbsDir);
        Directory.CreateDirectory(_exportsDir);
    }

    internal int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    internal IReadOnlyList<CaptureIndexEntry> GetAllEntries()
    {
        lock (_sync)
        {
            return [.. _entries];
        }
    }

    internal int GetUnstarredCount()
    {
        lock (_sync)
        {
            int count = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (!_entries[i].IsStarred) count++;
            }
            return count;
        }
    }

    internal CaptureIndexEntry? GetById(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (_sync)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (string.Equals(_entries[i].Id, id, StringComparison.Ordinal))
                {
                    return _entries[i];
                }
            }
            return null;
        }
    }

    internal string GetRawImagePath(CaptureIndexEntry entry) =>
        Path.Combine(_capturesDir, entry.RawImageFileName);

    internal string GetThumbnailPath(CaptureIndexEntry entry)
    {
        string name = string.IsNullOrEmpty(entry.ThumbnailFileName)
            ? entry.RawImageFileName
            : entry.ThumbnailFileName;
        return Path.Combine(_thumbsDir, name);
    }

    internal string GetExportPath(CaptureIndexEntry entry) =>
        Path.Combine(_exportsDir, $"{entry.Id}_export.png");

    internal CaptureIndexEntry AddItem(
        byte[] rawBgra,
        int rawW,
        int rawH,
        byte[]? previewBgra = null,
        int previewW = 0,
        int previewH = 0,
        VaultSourceKind sourceKind = VaultSourceKind.Capture,
        string sourceApp = "",
        string sourceWindowTitle = "",
        string pickedHexColor = "#000000",
        int screenX = 0,
        int screenY = 0,
        bool cleanShareEnabled = false,
        CleanShareStyle? cleanShare = null,
        IReadOnlyList<VectorAnnotation>? annotations = null,
        bool deduplicateByHash = false,
        bool runAsyncOcr = true,
        bool runAsyncPrune = true,
        DateTimeOffset? createdAtOverride = null)
    {
        if (rawW <= 0 || rawH <= 0 || rawBgra.Length < rawW * rawH * 4)
        {
            throw new ArgumentException("Invalid BGRA buffer for VaultStore.AddItem.");
        }

        EnsureDirectories();
        string hash = ComputeContentHash(rawBgra, rawW, rawH);

        if (deduplicateByHash)
        {
            lock (_sync)
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (string.Equals(_entries[i].ContentHash, hash, StringComparison.Ordinal))
                    {
                        CaptureIndexEntry existing = _entries[i];
                        if (i > 0)
                        {
                            _entries.RemoveAt(i);
                            _entries.Insert(0, existing);
                            SaveLocked();
                        }
                        ItemsChanged?.Invoke();
                        return existing;
                    }
                }
            }
        }

        DateTimeOffset now = createdAtOverride ?? DateTimeOffset.Now;
        string rawFileName = GenerateUniqueTimestampName(now);
        string rawPath = Path.Combine(_capturesDir, rawFileName);
        CleanShareComposer.SaveBgraAsPng(rawPath, rawBgra, rawW, rawH);

        byte[] thumbSrc = previewBgra is { Length: > 0 } && previewW > 0 && previewH > 0
            ? previewBgra
            : rawBgra;
        int thumbSrcW = previewBgra is { Length: > 0 } && previewW > 0 && previewH > 0 ? previewW : rawW;
        int thumbSrcH = previewBgra is { Length: > 0 } && previewW > 0 && previewH > 0 ? previewH : rawH;

        byte[] thumbBgra = GenerateThumbnailBgra(thumbSrc, thumbSrcW, thumbSrcH, out int thumbW, out int thumbH);
        string thumbFileName = Path.GetFileNameWithoutExtension(rawFileName) + "_thumb.png";
        string thumbPath = Path.Combine(_thumbsDir, thumbFileName);
        CleanShareComposer.SaveBgraAsPng(thumbPath, thumbBgra, thumbW, thumbH);

        var entry = new CaptureIndexEntry
        {
            RawImageFileName = rawFileName,
            ThumbnailFileName = thumbFileName,
            ContentHash = hash,
            CreatedAt = now,
            Width = rawW,
            Height = rawH,
            ThumbWidth = thumbW,
            ThumbHeight = thumbH,
            ScreenX = screenX,
            ScreenY = screenY,
            PickedHexColor = pickedHexColor ?? "#000000",
            SourceApp = sourceApp ?? string.Empty,
            SourceWindowTitle = sourceWindowTitle ?? string.Empty,
            SourceKind = sourceKind,
            CleanShareEnabled = cleanShareEnabled,
            CleanShare = cleanShare?.Clone(),
            Annotations = annotations is not null ? annotations.Select(a => a.Clone()).ToList() : []
        };

        lock (_sync)
        {
            _entries.Insert(0, entry);
            SaveLocked();
        }

        ItemsChanged?.Invoke();

        if (runAsyncPrune)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    PruneUnstarred(MaxUnstarredCount, MaxUnstarredAge);
                }
                catch
                {
                    // Best-effort background cleanup.
                }
            });
        }

        if (runAsyncOcr)
        {
            byte[] ocrCopy = new byte[rawW * rawH * 4];
            System.Buffer.BlockCopy(rawBgra, 0, ocrCopy, 0, ocrCopy.Length);
            string entryId = entry.Id;
            if (_ocrQueue is not null)
            {
                _ocrQueue.EnqueueVaultEntry(entryId, ocrCopy, rawW, rawH);
            }
            else
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string text = await SmartRedactor.ExtractPlainTextAsync(ocrCopy, rawW, rawH).ConfigureAwait(false);
                        UpdateOcrText(entryId, text, markCompleted: true);
                    }
                    catch
                    {
                        // Best-effort background OCR indexing.
                    }
                });
            }
        }

        return entry;
    }

    internal IReadOnlyList<CaptureIndexEntry> Search(string? query, bool starredOnly = false, bool ocrOnly = false)
    {
        string trimmed = query?.Trim() ?? string.Empty;
        string[] tokens = trimmed.Length == 0
            ? []
            : trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        lock (_sync)
        {
            if (tokens.Length == 0 && !starredOnly && !ocrOnly)
            {
                return [.. _entries];
            }

            var results = new List<CaptureIndexEntry>(_entries.Count);
            for (int i = 0; i < _entries.Count; i++)
            {
                CaptureIndexEntry e = _entries[i];
                if (starredOnly && !e.IsStarred)
                {
                    continue;
                }
                if (ocrOnly && string.IsNullOrWhiteSpace(e.OcrText))
                {
                    continue;
                }

                if (tokens.Length == 0 || MatchesAllTokens(e, tokens))
                {
                    results.Add(e);
                }
            }
            return results;
        }
    }

    private static bool MatchesAllTokens(CaptureIndexEntry e, string[] tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            string tok = tokens[i];
            bool hit =
                e.OcrText.Contains(tok, StringComparison.OrdinalIgnoreCase) ||
                e.SourceApp.Contains(tok, StringComparison.OrdinalIgnoreCase) ||
                e.SourceWindowTitle.Contains(tok, StringComparison.OrdinalIgnoreCase) ||
                e.RawImageFileName.Contains(tok, StringComparison.OrdinalIgnoreCase) ||
                e.PickedHexColor.Contains(tok, StringComparison.OrdinalIgnoreCase);

            if (!hit)
            {
                return false;
            }
        }
        return true;
    }

    internal bool UpdateOcrText(string id, string ocrText, bool markCompleted = true)
    {
        bool updated = false;
        lock (_sync)
        {
            CaptureIndexEntry? target = FindEntryLocked(id);
            if (target is null)
            {
                return false;
            }

            string normalized = ocrText?.Trim() ?? string.Empty;
            if (!string.Equals(target.OcrText, normalized, StringComparison.Ordinal) ||
                target.OcrCompleted != markCompleted)
            {
                target.OcrText = normalized;
                target.OcrCompleted = markCompleted;
                SaveLocked();
                updated = true;
            }
        }

        if (updated)
        {
            ItemsChanged?.Invoke();
        }
        return updated;
    }

    internal bool ToggleStar(string id)
    {
        bool newState = false;
        bool found = false;

        lock (_sync)
        {
            CaptureIndexEntry? entry = FindEntryLocked(id);
            if (entry is not null)
            {
                entry.IsStarred = !entry.IsStarred;
                newState = entry.IsStarred;
                found = true;
                SaveLocked();
            }
        }

        if (found)
        {
            ItemsChanged?.Invoke();
        }
        return newState;
    }

    internal bool SoftDelete(string id, int undoWindowMs = 3000)
    {
        PendingUndoDelete? previousToCommit = null;
        PendingUndoDelete createdPending;

        lock (_sync)
        {
            int idx = -1;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (string.Equals(_entries[i].Id, id, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }

            if (idx < 0)
            {
                return false;
            }

            previousToCommit = _pendingUndo;
            _pendingUndo = null;

            CaptureIndexEntry removed = _entries[idx];
            _entries.RemoveAt(idx);
            SaveLocked();

            var cts = new CancellationTokenSource();
            createdPending = new PendingUndoDelete
            {
                Items = [(removed, idx)],
                Label = "已删除该条截图",
                CreatedTick = Environment.TickCount64,
                WindowMs = Math.Max(200, undoWindowMs),
                Cts = cts
            };
            _pendingUndo = createdPending;
        }

        FinalizePreviousAndScheduleUndo(previousToCommit, createdPending);
        return true;
    }

    internal int ClearAllUnstarredWithUndo(int undoWindowMs = 3500)
    {
        PendingUndoDelete? previousToCommit = null;
        PendingUndoDelete? createdPending = null;
        int removedCount = 0;

        lock (_sync)
        {
            var removedList = new List<(CaptureIndexEntry Entry, int OriginalIndex)>();
            for (int i = 0; i < _entries.Count; i++)
            {
                if (!_entries[i].IsStarred)
                {
                    removedList.Add((_entries[i], i));
                }
            }

            if (removedList.Count == 0)
            {
                return 0;
            }

            previousToCommit = _pendingUndo;
            _pendingUndo = null;

            for (int i = removedList.Count - 1; i >= 0; i--)
            {
                _entries.RemoveAt(removedList[i].OriginalIndex);
            }
            SaveLocked();
            removedCount = removedList.Count;

            var cts = new CancellationTokenSource();
            createdPending = new PendingUndoDelete
            {
                Items = removedList,
                Label = $"已清空 {removedCount} 张未星标截图",
                CreatedTick = Environment.TickCount64,
                WindowMs = Math.Max(200, undoWindowMs),
                Cts = cts
            };
            _pendingUndo = createdPending;
        }

        FinalizePreviousAndScheduleUndo(previousToCommit, createdPending);
        return removedCount;
    }

    private void FinalizePreviousAndScheduleUndo(PendingUndoDelete? previousToCommit, PendingUndoDelete createdPending)
    {
        if (previousToCommit is not null)
        {
            previousToCommit.Cts.Cancel();
            foreach (var item in previousToCommit.Items)
            {
                DeleteEntryFiles(item.Entry);
            }
        }

        ItemsChanged?.Invoke();
        UndoStateChanged?.Invoke(createdPending.Label);

        CancellationToken token = createdPending.Cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(createdPending.WindowMs, token).ConfigureAwait(false);
                bool shouldDeleteFiles = false;
                lock (_sync)
                {
                    if (ReferenceEquals(_pendingUndo, createdPending) && !token.IsCancellationRequested)
                    {
                        _pendingUndo = null;
                        shouldDeleteFiles = true;
                    }
                }

                if (shouldDeleteFiles)
                {
                    foreach (var item in createdPending.Items)
                    {
                        DeleteEntryFiles(item.Entry);
                    }
                    UndoStateChanged?.Invoke(string.Empty);
                    ItemsChanged?.Invoke();
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled by Undo or replacement delete.
            }
            finally
            {
                createdPending.Cts.Dispose();
            }
        });
    }

    internal bool UndoLastDelete()
    {
        PendingUndoDelete? pending;
        lock (_sync)
        {
            pending = _pendingUndo;
            if (pending is null)
            {
                return false;
            }

            _pendingUndo = null;
            pending.Cts.Cancel();

            // Restore in ascending OriginalIndex order so indices remain accurate.
            pending.Items.Sort((a, b) => a.OriginalIndex.CompareTo(b.OriginalIndex));
            foreach (var item in pending.Items)
            {
                int insertIdx = Math.Clamp(item.OriginalIndex, 0, _entries.Count);
                _entries.Insert(insertIdx, item.Entry);
            }
            SaveLocked();
        }

        ItemsChanged?.Invoke();
        UndoStateChanged?.Invoke(string.Empty);
        return true;
    }

    internal bool HasPendingUndo(out string label, out float remainingRatio)
    {
        lock (_sync)
        {
            if (_pendingUndo is null)
            {
                label = string.Empty;
                remainingRatio = 0f;
                return false;
            }

            long elapsed = Environment.TickCount64 - _pendingUndo.CreatedTick;
            remainingRatio = Math.Clamp(1f - (float)elapsed / _pendingUndo.WindowMs, 0f, 1f);
            label = _pendingUndo.Label;
            return true;
        }
    }

    internal void CommitPendingDeleteNow()
    {
        PendingUndoDelete? pending;
        lock (_sync)
        {
            pending = _pendingUndo;
            _pendingUndo = null;
        }

        if (pending is not null)
        {
            pending.Cts.Cancel();
            foreach (var item in pending.Items)
            {
                DeleteEntryFiles(item.Entry);
            }
        }
    }

    internal int PruneUnstarred(int maxCount = MaxUnstarredCount, TimeSpan? maxAge = null, DateTimeOffset? nowOverride = null)
    {
        TimeSpan ageLimit = maxAge ?? MaxUnstarredAge;
        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;
        var toDelete = new List<CaptureIndexEntry>();

        lock (_sync)
        {
            int unstarredSeen = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                CaptureIndexEntry e = _entries[i];
                if (e.IsStarred)
                {
                    continue;
                }

                bool overAge = (now - e.CreatedAt) > ageLimit;
                if (overAge)
                {
                    toDelete.Add(e);
                    continue;
                }

                unstarredSeen++;
                if (unstarredSeen > maxCount)
                {
                    toDelete.Add(e);
                }
            }

            if (toDelete.Count > 0)
            {
                var deleteSet = new HashSet<string>(toDelete.Select(x => x.Id), StringComparer.Ordinal);
                _entries.RemoveAll(e => deleteSet.Contains(e.Id));
                SaveLocked();
            }
        }

        if (toDelete.Count > 0)
        {
            foreach (CaptureIndexEntry e in toDelete)
            {
                DeleteEntryFiles(e);
            }
            ItemsChanged?.Invoke();
        }

        return toDelete.Count;
    }

    internal int ClearAllUnstarred()
    {
        var toDelete = new List<CaptureIndexEntry>();
        lock (_sync)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (!_entries[i].IsStarred)
                {
                    toDelete.Add(_entries[i]);
                    _entries.RemoveAt(i);
                }
            }

            if (toDelete.Count > 0)
            {
                SaveLocked();
            }
        }

        if (toDelete.Count > 0)
        {
            foreach (CaptureIndexEntry e in toDelete)
            {
                DeleteEntryFiles(e);
            }
            ItemsChanged?.Invoke();
        }

        return toDelete.Count;
    }

    internal bool UpdateItemAnnotations(
        string id,
        IReadOnlyList<VectorAnnotation> annotations,
        bool cleanShareEnabled,
        CleanShareStyle? cleanShare,
        byte[] composedBgra,
        int composedW,
        int composedH)
    {
        CaptureIndexEntry? target;
        string oldExportPath;

        lock (_sync)
        {
            target = FindEntryLocked(id);
            if (target is null)
            {
                return false;
            }

            target.Annotations = annotations.Select(a => a.Clone()).ToList();
            target.CleanShareEnabled = cleanShareEnabled;
            target.CleanShare = cleanShare?.Clone();

            if (composedBgra.Length >= composedW * composedH * 4 && composedW > 0 && composedH > 0)
            {
                byte[] thumbBgra = GenerateThumbnailBgra(composedBgra, composedW, composedH, out int thumbW, out int thumbH);
                if (string.IsNullOrEmpty(target.ThumbnailFileName))
                {
                    target.ThumbnailFileName = Path.GetFileNameWithoutExtension(target.RawImageFileName) + "_thumb.png";
                }
                CleanShareComposer.SaveBgraAsPng(GetThumbnailPath(target), thumbBgra, thumbW, thumbH);
                target.ThumbWidth = thumbW;
                target.ThumbHeight = thumbH;
            }

            oldExportPath = GetExportPath(target);
            SaveLocked();
        }

        try
        {
            if (File.Exists(oldExportPath))
            {
                File.Delete(oldExportPath);
            }
        }
        catch
        {
            // Ignore transient file lock.
        }

        ItemsChanged?.Invoke();
        return true;
    }

    internal bool EnsureComposedExport(
        CaptureIndexEntry entry,
        out byte[] composedBgra,
        out int width,
        out int height,
        out string filePath)
    {
        string rawPath = GetRawImagePath(entry);
        if (!File.Exists(rawPath))
        {
            composedBgra = [];
            width = 0;
            height = 0;
            filePath = string.Empty;
            return false;
        }

        if (!DecodePngToBgra(rawPath, out byte[] rawBgra, out int rawW, out int rawH))
        {
            composedBgra = [];
            width = 0;
            height = 0;
            filePath = string.Empty;
            return false;
        }

        bool hasActiveAnnotations = false;
        for (int i = 0; i < entry.Annotations.Count; i++)
        {
            if (entry.Annotations[i].IsActive)
            {
                hasActiveAnnotations = true;
                break;
            }
        }

        if (!hasActiveAnnotations && !entry.CleanShareEnabled)
        {
            composedBgra = rawBgra;
            width = rawW;
            height = rawH;
            filePath = rawPath;
            return true;
        }

        CleanShareStyle? style = entry.CleanShareEnabled ? (entry.CleanShare ?? new CleanShareStyle { Enabled = true }) : null;
        CompositeImageResult composed = CleanShareComposer.Compose(rawBgra, rawW, rawH, entry.Annotations, style);
        if (composed.Width <= 0 || composed.Height <= 0 || composed.BgraPixels.Length == 0)
        {
            composedBgra = rawBgra;
            width = rawW;
            height = rawH;
            filePath = rawPath;
            return true;
        }

        string exportPath = GetExportPath(entry);
        CleanShareComposer.SaveBgraAsPng(exportPath, composed.BgraPixels, composed.Width, composed.Height);
        composedBgra = composed.BgraPixels;
        width = composed.Width;
        height = composed.Height;
        filePath = exportPath;
        return true;
    }

    internal CaptureIndexEntry? CreateCleanShareCopy(string id, out byte[] framedBgra, out int w, out int h)
    {
        framedBgra = [];
        w = 0;
        h = 0;

        CaptureIndexEntry? src = GetById(id);
        if (src is null || !EnsureComposedExport(src, out byte[] baseBgra, out int baseW, out int baseH, out _))
        {
            return null;
        }

        var style = new CleanShareStyle
        {
            Enabled = true,
            Padding = 28f,
            CornerRadius = 14f,
            ShadowBlurRadius = 24f,
            ShadowOffsetY = 10f,
            ShadowOpacity = 0.45f,
            ThemeIndex = 0
        };

        CompositeImageResult framed = CleanShareComposer.Compose(baseBgra, baseW, baseH, [], style);
        if (framed.Width <= 0 || framed.Height <= 0 || framed.BgraPixels.Length == 0)
        {
            return null;
        }

        framedBgra = framed.BgraPixels;
        w = framed.Width;
        h = framed.Height;

        CaptureIndexEntry created = AddItem(
            framedBgra,
            w,
            h,
            sourceKind: VaultSourceKind.Capture,
            sourceApp: "Clean Share",
            sourceWindowTitle: src.SourceWindowTitle,
            pickedHexColor: src.PickedHexColor,
            cleanShareEnabled: true,
            cleanShare: style,
            runAsyncOcr: false,
            runAsyncPrune: true);

        if (!string.IsNullOrEmpty(src.OcrText))
        {
            lock (_sync)
            {
                created.OcrText = src.OcrText;
                SaveLocked();
            }
            ItemsChanged?.Invoke();
        }

        return created;
    }

    internal CaptureIndexEntry? StitchItems(
        IReadOnlyList<string> itemIds,
        StitchDirection direction,
        out byte[] stitchedBgra,
        out int stitchedW,
        out int stitchedH)
    {
        stitchedBgra = [];
        stitchedW = 0;
        stitchedH = 0;

        int maxCount = direction == StitchDirection.HorizontalCompare ? 4 : 12;
        if (itemIds.Count < 2 || itemIds.Count > maxCount)
        {
            return null;
        }

        var images = new List<(byte[] Bgra, int W, int H, string OcrText)>(itemIds.Count);
        for (int i = 0; i < itemIds.Count; i++)
        {
            CaptureIndexEntry? entry = GetById(itemIds[i]);
            if (entry is null || !EnsureComposedExport(entry, out byte[] bgra, out int w, out int h, out _))
            {
                return null;
            }
            images.Add((bgra, w, h, entry.OcrText));
        }

        const int outerPad = 20;
        const int gap = 16;

        if (direction == StitchDirection.HorizontalCompare)
        {
            int targetH = Math.Clamp(images.Max(x => x.H), 260, 1200);
            var scaled = new List<(byte[] Bgra, int W, int H)>(images.Count);
            int totalW = outerPad * 2 + gap * (images.Count - 1);

            for (int i = 0; i < images.Count; i++)
            {
                var src = images[i];
                int sw = Math.Max(1, (int)Math.Round(src.W * (targetH / (double)src.H)));
                byte[] resampled = ResizeBgra(src.Bgra, src.W, src.H, sw, targetH);
                scaled.Add((resampled, sw, targetH));
                totalW += sw;
            }

            stitchedW = totalW;
            stitchedH = targetH + outerPad * 2;
            stitchedBgra = CreateSolidCanvasBgra(stitchedW, stitchedH, 0x0F, 0x17, 0x2A);

            int curX = outerPad;
            for (int i = 0; i < scaled.Count; i++)
            {
                var item = scaled[i];
                BlitBgraRounded(stitchedBgra, stitchedW, stitchedH, item.Bgra, item.W, item.H, curX, outerPad, 10);
                DrawStepBadge(stitchedBgra, stitchedW, stitchedH, curX + 18, outerPad + 18, i + 1);
                curX += item.W + gap;
            }
        }
        else
        {
            int targetW = Math.Clamp(images.Max(x => x.W), 460, 1400);
            var scaled = new List<(byte[] Bgra, int W, int H)>(images.Count);
            int totalH = outerPad * 2 + gap * (images.Count - 1);

            for (int i = 0; i < images.Count; i++)
            {
                var src = images[i];
                int sh = Math.Max(1, (int)Math.Round(src.H * (targetW / (double)src.W)));
                byte[] resampled = ResizeBgra(src.Bgra, src.W, src.H, targetW, sh);
                scaled.Add((resampled, targetW, sh));
                totalH += sh;
            }

            stitchedW = targetW + outerPad * 2;
            stitchedH = totalH;
            stitchedBgra = CreateSolidCanvasBgra(stitchedW, stitchedH, 0x0F, 0x17, 0x2A);

            int curY = outerPad;
            for (int i = 0; i < scaled.Count; i++)
            {
                var item = scaled[i];
                BlitBgraRounded(stitchedBgra, stitchedW, stitchedH, item.Bgra, item.W, item.H, outerPad, curY, 10);
                DrawStepBadge(stitchedBgra, stitchedW, stitchedH, outerPad + 18, curY + 18, i + 1);
                curY += item.H + gap;
            }
        }

        string combinedOcr = string.Join("\n", images.Select(x => x.OcrText).Where(t => !string.IsNullOrWhiteSpace(t)));
        string label = direction == StitchDirection.HorizontalCompare ? "横向对比拼图" : "纵向步骤拼图";
        CaptureIndexEntry created = AddItem(
            stitchedBgra,
            stitchedW,
            stitchedH,
            sourceKind: VaultSourceKind.Stitch,
            sourceApp: label,
            sourceWindowTitle: $"{itemIds.Count} 张合成",
            runAsyncOcr: false,
            runAsyncPrune: true);

        if (!string.IsNullOrEmpty(combinedOcr))
        {
            lock (_sync)
            {
                created.OcrText = combinedOcr;
                SaveLocked();
            }
            ItemsChanged?.Invoke();
        }

        return created;
    }

    internal static string ComputeContentHash(byte[] bgra, int width, int height)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> dims = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(dims[0..4], width);
        BinaryPrimitives.WriteInt32LittleEndian(dims[4..8], height);
        sha.AppendData(dims);
        int byteLen = Math.Min(bgra.Length, width * height * 4);
        sha.AppendData(bgra.AsSpan(0, byteLen));
        byte[] hash = sha.GetHashAndReset();
        return Convert.ToHexString(hash);
    }

    internal static byte[] GenerateThumbnailBgra(
        byte[] srcBgra,
        int srcW,
        int srcH,
        out int thumbW,
        out int thumbH,
        int maxWidth = ThumbnailMaxWidth,
        int maxHeight = ThumbnailMaxHeight)
    {
        if (srcW <= maxWidth && srcH <= maxHeight)
        {
            thumbW = srcW;
            thumbH = srcH;
            byte[] copy = new byte[srcW * srcH * 4];
            System.Buffer.BlockCopy(srcBgra, 0, copy, 0, copy.Length);
            return copy;
        }

        double scale = Math.Min((double)maxWidth / srcW, (double)maxHeight / srcH);
        thumbW = Math.Max(1, (int)Math.Round(srcW * scale));
        thumbH = Math.Max(1, (int)Math.Round(srcH * scale));
        return ResizeBgra(srcBgra, srcW, srcH, thumbW, thumbH);
    }

    internal static byte[] ResizeBgra(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        if (srcW == dstW && srcH == dstH)
        {
            byte[] exact = new byte[dstW * dstH * 4];
            System.Buffer.BlockCopy(src, 0, exact, 0, exact.Length);
            return exact;
        }

        byte[] dst = new byte[dstW * dstH * 4];
        int srcStride = srcW * 4;
        int dstStride = dstW * 4;

        // Area-average box filter when downsampling for crisp thumbnails; bilinear when upsampling.
        if (dstW < srcW || dstH < srcH)
        {
            double xRatio = (double)srcW / dstW;
            double yRatio = (double)srcH / dstH;

            for (int dy = 0; dy < dstH; dy++)
            {
                int sy0 = Math.Clamp((int)Math.Floor(dy * yRatio), 0, srcH - 1);
                int sy1 = Math.Clamp((int)Math.Ceiling((dy + 1) * yRatio) - 1, sy0, srcH - 1);
                int dRow = dy * dstStride;

                for (int dx = 0; dx < dstW; dx++)
                {
                    int sx0 = Math.Clamp((int)Math.Floor(dx * xRatio), 0, srcW - 1);
                    int sx1 = Math.Clamp((int)Math.Ceiling((dx + 1) * xRatio) - 1, sx0, srcW - 1);

                    long sumB = 0, sumG = 0, sumR = 0, sumA = 0;
                    int count = 0;
                    for (int sy = sy0; sy <= sy1; sy++)
                    {
                        int sRow = sy * srcStride;
                        for (int sx = sx0; sx <= sx1; sx++)
                        {
                            int sIdx = sRow + sx * 4;
                            sumB += src[sIdx + 0];
                            sumG += src[sIdx + 1];
                            sumR += src[sIdx + 2];
                            sumA += src[sIdx + 3];
                            count++;
                        }
                    }

                    int dIdx = dRow + dx * 4;
                    dst[dIdx + 0] = (byte)(sumB / count);
                    dst[dIdx + 1] = (byte)(sumG / count);
                    dst[dIdx + 2] = (byte)(sumR / count);
                    dst[dIdx + 3] = (byte)(sumA / count);
                }
            }
            return dst;
        }

        for (int dy = 0; dy < dstH; dy++)
        {
            float gy = (dy + 0.5f) * srcH / dstH - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(gy), 0, srcH - 1);
            int y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            float fy = Math.Clamp(gy - y0, 0f, 1f);
            int dRow = dy * dstStride;

            for (int dx = 0; dx < dstW; dx++)
            {
                float gx = (dx + 0.5f) * srcW / dstW - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(gx), 0, srcW - 1);
                int x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                float fx = Math.Clamp(gx - x0, 0f, 1f);

                int i00 = y0 * srcStride + x0 * 4;
                int i10 = y0 * srcStride + x1 * 4;
                int i01 = y1 * srcStride + x0 * 4;
                int i11 = y1 * srcStride + x1 * 4;

                int dIdx = dRow + dx * 4;
                for (int c = 0; c < 4; c++)
                {
                    float top = src[i00 + c] + (src[i10 + c] - src[i00 + c]) * fx;
                    float bot = src[i01 + c] + (src[i11 + c] - src[i01 + c]) * fx;
                    dst[dIdx + c] = (byte)Math.Clamp((int)MathF.Round(top + (bot - top) * fy), 0, 255);
                }
            }
        }
        return dst;
    }

    internal static byte[] EncodeBgraToPngBytes(byte[] bgraPixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4)
        {
            throw new ArgumentException("Invalid BGRA image buffer for PNG encoding.");
        }

        byte[] rawScanlines = new byte[height * (1 + width * 4)];
        int srcStride = width * 4;
        int dstStride = 1 + width * 4;

        for (int y = 0; y < height; y++)
        {
            int sRow = y * srcStride;
            int dRow = y * dstStride;
            rawScanlines[dRow] = 0;

            for (int x = 0; x < width; x++)
            {
                int sIdx = sRow + x * 4;
                int dIdx = dRow + 1 + x * 4;
                rawScanlines[dIdx + 0] = bgraPixels[sIdx + 2];
                rawScanlines[dIdx + 1] = bgraPixels[sIdx + 1];
                rawScanlines[dIdx + 2] = bgraPixels[sIdx + 0];
                rawScanlines[dIdx + 3] = 255;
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

        using var outMs = new MemoryStream(compressedIdat.Length + 128);
        ReadOnlySpan<byte> pngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
        outMs.Write(pngSignature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[0..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WritePngChunk(outMs, "IHDR"u8, ihdr);
        WritePngChunk(outMs, "IDAT"u8, compressedIdat);
        WritePngChunk(outMs, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return outMs.ToArray();
    }

    internal static bool DecodePngToBgra(string path, out byte[] bgraPixels, out int width, out int height)
    {
        bgraPixels = [];
        width = 0;
        height = 0;

        if (!File.Exists(path))
        {
            return false;
        }

        byte[] bytes = File.ReadAllBytes(path);
        return DecodePngBytesToBgra(bytes, out bgraPixels, out width, out height);
    }

    internal static bool DecodePngBytesToBgra(ReadOnlySpan<byte> pngBytes, out byte[] bgraPixels, out int width, out int height)
    {
        if (TryDecodePngFast(pngBytes, out bgraPixels, out width, out height))
        {
            return true;
        }

        return TryDecodeImageWithWinRt(pngBytes.ToArray(), out bgraPixels, out width, out height);
    }

    private static bool TryDecodePngFast(ReadOnlySpan<byte> data, out byte[] bgraPixels, out int width, out int height)
    {
        bgraPixels = [];
        width = 0;
        height = 0;

        if (data.Length < 33) return false;
        ReadOnlySpan<byte> sig = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!data[..8].SequenceEqual(sig)) return false;

        int pos = 8;
        byte bitDepth = 0;
        byte colorType = 0;
        byte interlace = 0;
        byte[]? palette = null;
        byte[]? trns = null;
        using var idatStream = new MemoryStream();

        while (pos + 12 <= data.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            ReadOnlySpan<byte> type = data.Slice(pos + 4, 4);
            pos += 8;

            if (len > (uint)(data.Length - pos - 4))
            {
                return false;
            }

            ReadOnlySpan<byte> chunk = data.Slice(pos, (int)len);
            pos += (int)len + 4; // skip CRC

            if (type.SequenceEqual("IHDR"u8))
            {
                if (chunk.Length < 13) return false;
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(chunk[0..4]);
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(chunk[4..8]);
                bitDepth = chunk[8];
                colorType = chunk[9];
                byte compression = chunk[10];
                byte filter = chunk[11];
                interlace = chunk[12];
                if (width <= 0 || height <= 0 || compression != 0 || filter != 0 || interlace != 0 || bitDepth != 8)
                {
                    return false;
                }
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                palette = chunk.ToArray();
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                trns = chunk.ToArray();
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                idatStream.Write(chunk);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }
        }

        if (width <= 0 || height <= 0 || idatStream.Length == 0)
        {
            return false;
        }

        int bpp = colorType switch
        {
            0 => 1, // Grayscale
            2 => 3, // RGB
            3 => 1, // Palette
            4 => 2, // Grayscale + Alpha
            6 => 4, // RGBA
            _ => 0
        };
        if (bpp == 0) return false;
        if (colorType == 3 && palette is null) return false;

        int rowBytes = width * bpp;
        int expectedLen = height * (1 + rowBytes);
        byte[] raw = new byte[expectedLen];

        idatStream.Position = 0;
        using (var zlib = new ZLibStream(idatStream, CompressionMode.Decompress))
        {
            int totalRead = 0;
            while (totalRead < expectedLen)
            {
                int r = zlib.Read(raw, totalRead, expectedLen - totalRead);
                if (r <= 0) break;
                totalRead += r;
            }
            if (totalRead < expectedLen)
            {
                return false;
            }
        }

        byte[] prevRow = new byte[rowBytes];
        byte[] curRow = new byte[rowBytes];
        bgraPixels = new byte[width * height * 4];
        int srcStride = 1 + rowBytes;

        for (int y = 0; y < height; y++)
        {
            int rStart = y * srcStride;
            byte filterType = raw[rStart];
            ReadOnlySpan<byte> scan = raw.AsSpan(rStart + 1, rowBytes);

            switch (filterType)
            {
                case 0:
                    scan.CopyTo(curRow);
                    break;
                case 1:
                    for (int i = 0; i < rowBytes; i++)
                    {
                        byte left = i >= bpp ? curRow[i - bpp] : (byte)0;
                        curRow[i] = (byte)(scan[i] + left);
                    }
                    break;
                case 2:
                    for (int i = 0; i < rowBytes; i++)
                    {
                        curRow[i] = (byte)(scan[i] + prevRow[i]);
                    }
                    break;
                case 3:
                    for (int i = 0; i < rowBytes; i++)
                    {
                        byte left = i >= bpp ? curRow[i - bpp] : (byte)0;
                        byte up = prevRow[i];
                        curRow[i] = (byte)(scan[i] + ((left + up) >> 1));
                    }
                    break;
                case 4:
                    for (int i = 0; i < rowBytes; i++)
                    {
                        byte a = i >= bpp ? curRow[i - bpp] : (byte)0;
                        byte b = prevRow[i];
                        byte c = i >= bpp ? prevRow[i - bpp] : (byte)0;
                        curRow[i] = (byte)(scan[i] + PaethPredictor(a, b, c));
                    }
                    break;
                default:
                    return false;
            }

            int dstRow = y * width * 4;
            switch (colorType)
            {
                case 6: // RGBA
                    for (int x = 0; x < width; x++)
                    {
                        int s = x * 4;
                        int d = dstRow + s;
                        bgraPixels[d + 0] = curRow[s + 2];
                        bgraPixels[d + 1] = curRow[s + 1];
                        bgraPixels[d + 2] = curRow[s + 0];
                        bgraPixels[d + 3] = curRow[s + 3];
                    }
                    break;
                case 2: // RGB
                    for (int x = 0; x < width; x++)
                    {
                        int s = x * 3;
                        int d = dstRow + x * 4;
                        bgraPixels[d + 0] = curRow[s + 2];
                        bgraPixels[d + 1] = curRow[s + 1];
                        bgraPixels[d + 2] = curRow[s + 0];
                        bgraPixels[d + 3] = 255;
                    }
                    break;
                case 0: // Gray
                    for (int x = 0; x < width; x++)
                    {
                        byte v = curRow[x];
                        int d = dstRow + x * 4;
                        bgraPixels[d + 0] = v;
                        bgraPixels[d + 1] = v;
                        bgraPixels[d + 2] = v;
                        bgraPixels[d + 3] = 255;
                    }
                    break;
                case 4: // GrayA
                    for (int x = 0; x < width; x++)
                    {
                        byte v = curRow[x * 2];
                        byte a = curRow[x * 2 + 1];
                        int d = dstRow + x * 4;
                        bgraPixels[d + 0] = v;
                        bgraPixels[d + 1] = v;
                        bgraPixels[d + 2] = v;
                        bgraPixels[d + 3] = a;
                    }
                    break;
                case 3: // Palette
                    for (int x = 0; x < width; x++)
                    {
                        int idx = curRow[x] * 3;
                        int d = dstRow + x * 4;
                        if (idx + 2 < palette!.Length)
                        {
                            bgraPixels[d + 0] = palette[idx + 2];
                            bgraPixels[d + 1] = palette[idx + 1];
                            bgraPixels[d + 2] = palette[idx + 0];
                            bgraPixels[d + 3] = (trns is not null && curRow[x] < trns.Length) ? trns[curRow[x]] : (byte)255;
                        }
                    }
                    break;
            }

            (prevRow, curRow) = (curRow, prevRow);
        }

        return true;
    }

    private static byte PaethPredictor(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        if (pb <= pc) return b;
        return c;
    }

    private static bool TryDecodeImageWithWinRt(byte[] imageBytes, out byte[] bgraPixels, out int width, out int height)
    {
        bgraPixels = [];
        width = 0;
        height = 0;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(imageBytes);
                writer.StoreAsync().AsTask().GetAwaiter().GetResult();
            }
            stream.Seek(0);
            BitmapDecoder decoder = BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
            using SoftwareBitmap softBmp = decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied).AsTask().GetAwaiter().GetResult();

            width = softBmp.PixelWidth;
            height = softBmp.PixelHeight;
            bgraPixels = new byte[width * height * 4];
            var winrtBuf = Windows.Security.Cryptography.CryptographicBuffer.CreateFromByteArray(bgraPixels);
            softBmp.CopyToBuffer(winrtBuf);
            Windows.Security.Cryptography.CryptographicBuffer.CopyToByteArray(winrtBuf, out bgraPixels);
            return width > 0 && height > 0;
        }
        catch
        {
            return false;
        }
    }

    private string GenerateUniqueTimestampName(DateTimeOffset now)
    {
        string baseName = $"{now:yyyyMMdd_HHmmss_fff}";
        string candidate = $"{baseName}.png";
        int suffix = 1;
        while (File.Exists(Path.Combine(_capturesDir, candidate)))
        {
            candidate = $"{baseName}_{suffix:00}.png";
            suffix++;
        }
        return candidate;
    }

    private CaptureIndexEntry? FindEntryLocked(string id)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (string.Equals(_entries[i].Id, id, StringComparison.Ordinal))
            {
                return _entries[i];
            }
        }
        return null;
    }

    private void SaveLocked()
    {
        var index = new CaptureIndex
        {
            Version = 1,
            Entries = [.. _entries]
        };
        IndexSerializer.Save(index, _indexFilePath);
    }

    private void DeleteEntryFiles(CaptureIndexEntry entry)
    {
        TryDeleteFile(GetRawImagePath(entry));
        if (!string.IsNullOrEmpty(entry.ThumbnailFileName))
        {
            TryDeleteFile(GetThumbnailPath(entry));
        }
        TryDeleteFile(GetExportPath(entry));
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore transient file lock.
        }
    }

    private static byte[] CreateSolidCanvasBgra(int width, int height, byte r, byte g, byte b)
    {
        byte[] buf = new byte[width * height * 4];
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i + 0] = b;
            buf[i + 1] = g;
            buf[i + 2] = r;
            buf[i + 3] = 255;
        }
        return buf;
    }

    private static void BlitBgraRounded(byte[] dst, int dstW, int dstH, byte[] src, int srcW, int srcH, int ox, int oy, int radius)
    {
        float r2 = radius * radius;
        for (int y = 0; y < srcH; y++)
        {
            int dy = oy + y;
            if (dy < 0 || dy >= dstH) continue;

            for (int x = 0; x < srcW; x++)
            {
                int dx = ox + x;
                if (dx < 0 || dx >= dstW) continue;

                // Clip 4 corners to rounded rectangle
                float cx = x < radius ? radius - x - 0.5f : (x >= srcW - radius ? x - (srcW - radius) + 0.5f : 0f);
                float cy = y < radius ? radius - y - 0.5f : (y >= srcH - radius ? y - (srcH - radius) + 0.5f : 0f);
                if (cx > 0f && cy > 0f && (cx * cx + cy * cy) > r2)
                {
                    continue;
                }

                int sIdx = (y * srcW + x) * 4;
                int dIdx = (dy * dstW + dx) * 4;
                dst[dIdx + 0] = src[sIdx + 0];
                dst[dIdx + 1] = src[sIdx + 1];
                dst[dIdx + 2] = src[sIdx + 2];
                dst[dIdx + 3] = 255;
            }
        }
    }

    private static void DrawStepBadge(byte[] dst, int dstW, int dstH, int cx, int cy, int number)
    {
        const int radius = 12;
        for (int dy = -radius; dy <= radius; dy++)
        {
            for (int dx = -radius; dx <= radius; dx++)
            {
                if (dx * dx + dy * dy <= radius * radius)
                {
                    SetPixel(dst, dstW, dstH, cx + dx, cy + dy, 0x3B, 0x82, 0xF6);
                }
            }
        }

        // Crisp 5x7 pixel bitmap glyphs for digits 1..99
        if (number >= 10 && number <= 99)
        {
            int tens = number / 10;
            int ones = number % 10;
            DrawDigitGlyph(dst, dstW, dstH, cx - 3, cy, tens);
            DrawDigitGlyph(dst, dstW, dstH, cx + 3, cy, ones);
            return;
        }

        DrawDigitGlyph(dst, dstW, dstH, cx, cy, Math.Clamp(number, 0, 9));
    }

    private static void DrawDigitGlyph(byte[] dst, int dstW, int dstH, int cx, int cy, int digit)
    {
        ReadOnlySpan<byte> glyph = digit switch
        {
            0 => [0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110],
            1 => [0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
            2 => [0b01110, 0b10001, 0b00001, 0b00110, 0b01000, 0b10000, 0b11111],
            3 => [0b01110, 0b10001, 0b00001, 0b00110, 0b00001, 0b10001, 0b01110],
            4 => [0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010],
            5 => [0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110],
            6 => [0b00110, 0b01000, 0b10000, 0b11110, 0b10001, 0b10001, 0b01110],
            7 => [0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b01000, 0b01000],
            8 => [0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110],
            _ => [0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00010, 0b01100]
        };

        for (int row = 0; row < 7; row++)
        {
            byte bits = glyph[row];
            for (int col = 0; col < 5; col++)
            {
                if ((bits & (1 << (4 - col))) != 0)
                {
                    SetPixel(dst, dstW, dstH, cx - 2 + col, cy - 3 + row, 255, 255, 255);
                }
            }
        }
    }

    private static void SetPixel(byte[] dst, int dstW, int dstH, int x, int y, byte r, byte g, byte b)
    {
        if (x < 0 || y < 0 || x >= dstW || y >= dstH) return;
        int idx = (y * dstW + x) * 4;
        dst[idx + 0] = b;
        dst[idx + 1] = g;
        dst[idx + 2] = r;
        dst[idx + 3] = 255;
    }

    private static void WritePngChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)data.Length);
        s.Write(lenBuf);
        s.Write(type);
        if (!data.IsEmpty) s.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc32(crc, type);
        crc = UpdateCrc32(crc, data);
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
        s.Write(crcBuf);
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CommitPendingDeleteNow();
    }
}
