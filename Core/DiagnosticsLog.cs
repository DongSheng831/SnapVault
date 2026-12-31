using System.Text;

namespace SnapVault.Core;

internal static class DiagnosticsLog
{
    private const long MaxLogBytes = 256 * 1024;
    private static readonly object s_lock = new();

    internal static string LogFilePath => Path.Combine(AppPaths.RootDir, "diagnostics.log");

    internal static void Info(string category, string message)
    {
        WriteLine(category, message);
    }

    internal static void Error(string category, string context, Exception ex)
    {
        WriteLine(category, $"ERROR {context}: {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}");
    }

    private static void WriteLine(string category, string message)
    {
        try
        {
            AppPaths.EnsureDirectories();
            string path = LogFilePath;
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{category}] {message}{Environment.NewLine}";

            lock (s_lock)
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length >= MaxLogBytes)
                {
                    File.WriteAllText(path, line, Encoding.UTF8);
                }
                else
                {
                    File.AppendAllText(path, line, Encoding.UTF8);
                }
            }
        }
        catch
        {
            // Never let diagnostic logging disrupt UI or message loop.
        }
    }
}
