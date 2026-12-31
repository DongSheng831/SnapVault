using SnapVault.UI;

namespace SnapVault.Core;

internal enum FeedbackLevel
{
    Info = 0,
    Success = 1,
    Warning = 2,
    Error = 3,
    Stealth = 4
}

internal sealed record FeedbackRecord(
    long Id,
    DateTimeOffset Timestamp,
    FeedbackLevel Level,
    string Title,
    string Detail,
    string? Key);

internal static class ActionFeedbackHub
{
    private const int MaxHistoryCount = 30;
    private static readonly object s_lock = new();
    private static readonly List<FeedbackRecord> s_history = [];

    private static Action<Action>? s_uiDispatcher;
    private static FeedbackToastWindow? s_toastWindow;
    private static TrayManager? s_trayManager;
    private static AppSettings? s_settings;
    private static long s_nextId = 1;
    private static bool s_initialized;

    internal static event Action? HistoryChanged;

    internal static void Initialize(
        Action<Action> uiDispatcher,
        FeedbackToastWindow toastWindow,
        TrayManager trayManager,
        AppSettings settings)
    {
        lock (s_lock)
        {
            s_uiDispatcher = uiDispatcher;
            s_toastWindow = toastWindow;
            s_trayManager = trayManager;
            s_settings = settings;
            s_initialized = true;
        }
    }

    internal static void Shutdown()
    {
        lock (s_lock)
        {
            s_initialized = false;
            s_uiDispatcher = null;
            s_toastWindow = null;
            s_trayManager = null;
            s_settings = null;
            s_history.Clear();
        }
    }

    internal static IReadOnlyList<FeedbackRecord> GetRecentHistory(int maxCount = 20)
    {
        lock (s_lock)
        {
            int count = Math.Clamp(maxCount, 0, s_history.Count);
            if (count == 0)
            {
                return [];
            }

            var result = new List<FeedbackRecord>(count);
            for (int i = 0; i < count; i++)
            {
                result.Add(s_history[i]);
            }
            return result;
        }
    }

    internal static void Notify(
        FeedbackLevel level,
        string title,
        string detail = "",
        int durationMs = 0,
        string? key = null,
        bool forceTrayBalloon = false,
        bool forceHud = false)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        Action<Action>? dispatcher;
        FeedbackToastWindow? toast;
        TrayManager? tray;
        AppSettings? settings;

        lock (s_lock)
        {
            if (!s_initialized)
            {
                return;
            }

            dispatcher = s_uiDispatcher;
            toast = s_toastWindow;
            tray = s_trayManager;
            settings = s_settings;

            DateTimeOffset now = DateTimeOffset.Now;
            if (!string.IsNullOrEmpty(key) &&
                s_history.Count > 0 &&
                string.Equals(s_history[0].Key, key, StringComparison.Ordinal) &&
                (now - s_history[0].Timestamp).TotalMilliseconds <= 1500)
            {
                s_history[0] = s_history[0] with
                {
                    Timestamp = now,
                    Level = level,
                    Title = title,
                    Detail = detail ?? string.Empty
                };
            }
            else
            {
                s_history.Insert(0, new FeedbackRecord(
                    s_nextId++,
                    now,
                    level,
                    title,
                    detail ?? string.Empty,
                    key));
                if (s_history.Count > MaxHistoryCount)
                {
                    s_history.RemoveRange(MaxHistoryCount, s_history.Count - MaxHistoryCount);
                }
            }
        }

        HistoryChanged?.Invoke();

        if (dispatcher is null)
        {
            return;
        }

        int resolvedDuration = durationMs == 0
            ? (level is FeedbackLevel.Warning or FeedbackLevel.Error ? 3000 : 1800)
            : durationMs;

        bool showHud = settings is not null && (settings.EnableActionHud || forceHud);
        bool showTray = settings is not null && (
            settings.EnableTrayBalloon ||
            forceTrayBalloon ||
            (!settings.EnableActionHud && level is FeedbackLevel.Warning or FeedbackLevel.Error));

        dispatcher(() =>
        {
            if (showHud && toast is not null)
            {
                toast.ShowToast(level, title, detail ?? string.Empty, resolvedDuration, key);
            }

            if (showTray && tray is not null)
            {
                string trayBody = string.IsNullOrWhiteSpace(detail) ? title : detail;
                tray.ShowNotification(title, trayBody, isWarning: level is FeedbackLevel.Warning or FeedbackLevel.Error);
            }
        });
    }

    internal static void Dismiss(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        Action<Action>? dispatcher;
        FeedbackToastWindow? toast;
        lock (s_lock)
        {
            if (!s_initialized)
            {
                return;
            }
            dispatcher = s_uiDispatcher;
            toast = s_toastWindow;
        }

        if (dispatcher is not null && toast is not null)
        {
            dispatcher(() => toast.DismissByKey(key));
        }
    }
}
