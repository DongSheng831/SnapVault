namespace SnapVault.Core;

internal static class AppPaths
{
    internal static string RootDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SnapVault");

    internal static string SettingsFilePath { get; } = Path.Combine(RootDir, "settings.json");

    internal static string IndexFilePath { get; } = Path.Combine(RootDir, "index.json");

    internal static string CapturesDir { get; } = Path.Combine(RootDir, "captures");

    internal static string ThumbsDir { get; } = Path.Combine(RootDir, "thumbs");

    internal static string ExportsDir { get; } = Path.Combine(RootDir, "exports");

    internal static void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(CapturesDir);
        Directory.CreateDirectory(ThumbsDir);
        Directory.CreateDirectory(ExportsDir);
    }
}
