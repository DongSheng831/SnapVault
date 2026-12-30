using System.Collections.Concurrent;
using SnapVault.Capture;
using SnapVault.UI;

namespace SnapVault.Vault;

internal sealed class OcrBackgroundQueue : IDisposable
{
    private readonly VaultStore _vaultStore;
    private readonly ConcurrentQueue<Func<Task>> _highPriorityQueue = new();
    private readonly ConcurrentQueue<BackfillWorkItem> _backfillQueue = new();
    private readonly HashSet<string> _queuedEntryIds = new(StringComparer.Ordinal);
    private readonly object _dedupLock = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Thread _workerThread;

    private int _pendingBackfillCount;
    private int _processedBackfillCount;
    private bool _disposed;

    private sealed record BackfillWorkItem(string EntryId, byte[]? BgraPixels, int Width, int Height);

    internal int PendingBackfillCount => Volatile.Read(ref _pendingBackfillCount);
    internal int ProcessedBackfillCount => Volatile.Read(ref _processedBackfillCount);

    internal OcrBackgroundQueue(VaultStore vaultStore)
    {
        _vaultStore = vaultStore;
        _workerThread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "SnapVault.OcrQueue"
        };
        _workerThread.Start();
    }

    internal void EnqueueSilentOcr(
        byte[] bgraPixels,
        int width,
        int height,
        Action<OcrLayoutResult> onCompleted,
        Action<Exception>? onError = null,
        bool copyToClipboard = true)
    {
        if (_disposed) return;

        _highPriorityQueue.Enqueue(async () =>
        {
            try
            {
                OcrLayoutResult res = await SmartRedactor.RecognizeLayoutAsync(
                    bgraPixels,
                    width,
                    height,
                    _disposeCts.Token).ConfigureAwait(false);

                if (copyToClipboard && res.OcrAvailable && !string.IsNullOrWhiteSpace(res.Text))
                {
                    CaptureOverlayWindow.CopyUnicodeTextToClipboard(res.Text);
                }

                onCompleted(res);
            }
            catch (OperationCanceledException)
            {
                // Queue disposed.
            }
            catch (Exception ex)
            {
                onError?.Invoke(ex);
            }
        });
        _signal.Release();
    }

    internal void EnqueuePinOcr(
        byte[] bgraPixels,
        int width,
        int height,
        CancellationToken ct,
        Action<IReadOnlyList<OcrWordBox>> onCompleted)
    {
        if (_disposed || ct.IsCancellationRequested) return;

        _highPriorityQueue.Enqueue(async () =>
        {
            if (ct.IsCancellationRequested || _disposeCts.IsCancellationRequested)
            {
                return;
            }

            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
                OcrLayoutResult res = await SmartRedactor.RecognizeLayoutAsync(
                    bgraPixels,
                    width,
                    height,
                    linked.Token).ConfigureAwait(false);

                if (!ct.IsCancellationRequested)
                {
                    onCompleted(res.Words);
                }
            }
            catch
            {
                // Best-effort Pin OCR word boxes.
            }
        });
        _signal.Release();
    }

    internal int EnqueueMissingHistoryEntries()
    {
        if (_disposed) return 0;

        IReadOnlyList<CaptureIndexEntry> entries = _vaultStore.GetAllEntries();
        int enqueued = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            CaptureIndexEntry e = entries[i];
            if (e.OcrCompleted || !string.IsNullOrWhiteSpace(e.OcrText))
            {
                continue;
            }

            if (EnqueueVaultEntry(e.Id))
            {
                enqueued++;
            }
        }
        return enqueued;
    }

    internal bool EnqueueVaultEntry(string entryId, byte[]? bgraCopy = null, int width = 0, int height = 0)
    {
        if (_disposed || string.IsNullOrEmpty(entryId))
        {
            return false;
        }

        lock (_dedupLock)
        {
            if (!_queuedEntryIds.Add(entryId))
            {
                return false;
            }
        }

        Interlocked.Increment(ref _pendingBackfillCount);
        _backfillQueue.Enqueue(new BackfillWorkItem(entryId, bgraCopy, width, height));
        _signal.Release();
        return true;
    }

    internal async Task<bool> WaitForBackfillIdleAsync(int timeoutMs = 8000)
    {
        long deadline = Environment.TickCount64 + Math.Max(50, timeoutMs);
        while (Environment.TickCount64 < deadline)
        {
            if (Volatile.Read(ref _pendingBackfillCount) == 0 && _backfillQueue.IsEmpty)
            {
                return true;
            }
            await Task.Delay(25).ConfigureAwait(false);
        }
        return Volatile.Read(ref _pendingBackfillCount) == 0 && _backfillQueue.IsEmpty;
    }

    private void WorkerLoop()
    {
        CancellationToken ct = _disposeCts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _signal.Wait(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (_highPriorityQueue.TryDequeue(out Func<Task>? highTask))
            {
                try
                {
                    highTask().GetAwaiter().GetResult();
                }
                catch
                {
                    // Guard worker thread against transient task errors.
                }
                continue;
            }

            if (_backfillQueue.TryDequeue(out BackfillWorkItem? item))
            {
                try
                {
                    ProcessBackfillItem(item, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Keep low-priority queue resilient.
                }
                finally
                {
                    lock (_dedupLock)
                    {
                        _queuedEntryIds.Remove(item.EntryId);
                    }
                    Interlocked.Increment(ref _processedBackfillCount);
                    Interlocked.Decrement(ref _pendingBackfillCount);
                }

                // Yield between low-priority items so foreground capture/UI stays uncontended.
                try
                {
                    Thread.Sleep(80);
                }
                catch
                {
                    // Ignore sleep interruption.
                }
            }
        }
    }

    private void ProcessBackfillItem(BackfillWorkItem item, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;

        CaptureIndexEntry? entry = _vaultStore.GetById(item.EntryId);
        if (entry is null)
        {
            return;
        }
        if (entry.OcrCompleted || !string.IsNullOrWhiteSpace(entry.OcrText))
        {
            if (!entry.OcrCompleted && !string.IsNullOrWhiteSpace(entry.OcrText))
            {
                _vaultStore.UpdateOcrText(entry.Id, entry.OcrText, markCompleted: true);
            }
            return;
        }

        byte[]? bgra = item.BgraPixels;
        int w = item.Width;
        int h = item.Height;

        if (bgra is null || w <= 0 || h <= 0)
        {
            string rawPath = _vaultStore.GetRawImagePath(entry);
            if (!VaultStore.DecodePngToBgra(rawPath, out bgra, out w, out h))
            {
                _vaultStore.UpdateOcrText(entry.Id, string.Empty, markCompleted: true);
                return;
            }
        }

        OcrLayoutResult res = SmartRedactor.RecognizeLayoutAsync(bgra, w, h, ct).GetAwaiter().GetResult();
        if (res.OcrAvailable)
        {
            _vaultStore.UpdateOcrText(entry.Id, res.Text, markCompleted: true);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _disposeCts.Cancel();
        try
        {
            _signal.Release();
        }
        catch
        {
            // Ignore semaphore release after dispose.
        }

        if (_workerThread.IsAlive)
        {
            _workerThread.Join(millisecondsTimeout: 1000);
        }

        _signal.Dispose();
        _disposeCts.Dispose();
    }
}
