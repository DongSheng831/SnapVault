using SnapVault.Native;

namespace SnapVault.Core;

internal static class MemoryTrimmer
{
    private static readonly object s_lock = new();
    private static CancellationTokenSource? s_pendingCts;

    internal static void TrimNow()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        Win32.K32EmptyWorkingSet(Win32.GetCurrentProcess());
    }

    internal static void ScheduleTrimAfterHide(Action? releaseBitmaps = null, int delayMs = 2000)
    {
        CancellationTokenSource cts;
        CancellationToken token;
        lock (s_lock)
        {
            s_pendingCts?.Cancel();
            s_pendingCts = new CancellationTokenSource();
            cts = s_pendingCts;
            token = cts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                {
                    return;
                }

                releaseBitmaps?.Invoke();
                TrimNow();
            }
            catch (OperationCanceledException)
            {
                // Cancelled because a window was reopened before the delay elapsed.
            }
            finally
            {
                lock (s_lock)
                {
                    if (ReferenceEquals(s_pendingCts, cts))
                    {
                        s_pendingCts = null;
                    }
                }
                cts.Dispose();
            }
        });
    }

    internal static void CancelScheduledTrim()
    {
        lock (s_lock)
        {
            s_pendingCts?.Cancel();
            s_pendingCts = null;
        }
    }
}
