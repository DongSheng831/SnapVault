using System.Text;
using System.Text.Json;
using SnapVault.Capture;
using SnapVault.Core;

namespace SnapVault.Vault;

internal static class IndexSerializer
{
    private static readonly object s_fileLock = new();

    internal static CaptureIndex Load(string? filePath = null)
    {
        string path = string.IsNullOrEmpty(filePath) ? AppPaths.IndexFilePath : filePath;

        lock (s_fileLock)
        {
            try
            {
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    CaptureIndex? loaded = JsonSerializer.Deserialize(json, AppJsonContext.Default.CaptureIndex);
                    if (loaded is not null)
                    {
                        loaded.Entries ??= [];
                        foreach (CaptureIndexEntry entry in loaded.Entries)
                        {
                            entry.Annotations ??= [];
                            entry.RawImageFileName ??= string.Empty;
                            entry.ThumbnailFileName ??= string.Empty;
                            entry.ContentHash ??= string.Empty;
                            entry.SourceApp ??= string.Empty;
                            entry.SourceWindowTitle ??= string.Empty;
                            entry.OcrText ??= string.Empty;
                            entry.PickedHexColor ??= "#000000";
                        }
                        return loaded;
                    }
                }
            }
            catch
            {
                // Fall back to empty index if file is corrupted or unreadable.
            }

            return new CaptureIndex();
        }
    }

    internal static void Save(CaptureIndex index, string? filePath = null)
    {
        string path = string.IsNullOrEmpty(filePath) ? AppPaths.IndexFilePath : filePath;
        string? dir = Path.GetDirectoryName(path);

        lock (s_fileLock)
        {
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(index, AppJsonContext.Default.CaptureIndex);
            string tempPath = path + ".tmp";
            File.WriteAllText(tempPath, json, Encoding.UTF8);

            try
            {
                File.Move(tempPath, path, overwrite: true);
            }
            catch (UnauthorizedAccessException)
            {
                File.Copy(tempPath, path, overwrite: true);
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    internal static string SerializeEntry(CaptureIndexEntry entry) =>
        JsonSerializer.Serialize(entry, AppJsonContext.Default.CaptureIndexEntry);

    internal static CaptureIndexEntry? DeserializeEntry(string json) =>
        JsonSerializer.Deserialize(json, AppJsonContext.Default.CaptureIndexEntry);

    /// <summary>
    /// In-memory view model grouping adjacent unstarred same-app captures (gap <= 2 min)
    /// into collapsible Smart Session Stacks without modifying disk files or index.json.
    /// </summary>
    internal static List<VaultCardDisplayItem> BuildSmartSessionStacks(
        IReadOnlyList<CaptureIndexEntry> entries,
        double maxAdjacentGapSeconds = 120.0)
    {
        var result = new List<VaultCardDisplayItem>(entries.Count);
        if (entries.Count == 0)
        {
            return result;
        }

        static string NormalizeApp(CaptureIndexEntry e) =>
            string.IsNullOrWhiteSpace(e.SourceApp)
                ? (e.SourceKind == VaultSourceKind.Clipboard ? "剪贴板" : "桌面")
                : e.SourceApp.Trim();

        int i = 0;
        while (i < entries.Count)
        {
            CaptureIndexEntry head = entries[i];
            if (head.IsStarred || head.SourceKind == VaultSourceKind.Stitch)
            {
                result.Add(new VaultCardDisplayItem(head.Id, [head], NormalizeApp(head)));
                i++;
                continue;
            }

            string headApp = NormalizeApp(head);
            var group = new List<CaptureIndexEntry> { head };
            int j = i + 1;
            while (j < entries.Count)
            {
                CaptureIndexEntry prev = group[^1];
                CaptureIndexEntry next = entries[j];
                if (next.IsStarred || next.SourceKind == VaultSourceKind.Stitch)
                {
                    break;
                }

                string nextApp = NormalizeApp(next);
                if (!string.Equals(headApp, nextApp, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                double gapSec = Math.Abs((prev.CreatedAt - next.CreatedAt).TotalSeconds);
                if (gapSec > maxAdjacentGapSeconds)
                {
                    break;
                }

                group.Add(next);
                j++;
            }

            if (group.Count >= 2)
            {
                string stackKey = $"stack:{group[^1].Id}";
                result.Add(new VaultCardDisplayItem(stackKey, group, headApp));
            }
            else
            {
                result.Add(new VaultCardDisplayItem(head.Id, group, headApp));
            }

            i = j;
        }

        return result;
    }
}

internal sealed class VaultCardDisplayItem
{
    internal string StackKey { get; }
    internal IReadOnlyList<CaptureIndexEntry> Entries { get; }
    internal string SourceApp { get; }
    internal bool IsStack => Entries.Count >= 2;
    internal CaptureIndexEntry PrimaryEntry => Entries[0];

    internal VaultCardDisplayItem(string stackKey, IReadOnlyList<CaptureIndexEntry> entries, string sourceApp)
    {
        StackKey = stackKey;
        Entries = entries;
        SourceApp = sourceApp;
    }
}
