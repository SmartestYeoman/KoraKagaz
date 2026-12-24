using System.IO;

namespace KoraKagaz;

/// <summary>
/// Central local-data directory resolver supporting both Standard Install (%LocalAppData%\KoraKagaz)
/// and Portable Mode (when a 'portable.flag' file sits beside KoraKagaz.exe, all settings, recent files,
/// profiles, saved stamps, recovery snapshots, and logs live cleanly inside .\Data\ beside the EXE).
/// </summary>
public static class AppDataPaths
{
    public static bool IsPortableMode { get; } = DetectPortableMode();

    public static string RootDirectory { get; } = ResolveRootDirectory();

    public static string GetPath(params string[] relativeParts)
    {
        if (relativeParts is null || relativeParts.Length == 0)
            return RootDirectory;

        string path = RootDirectory;
        foreach (string part in relativeParts)
            path = Path.Combine(path, part);
        return path;
    }

    internal static string ResolveForBaseDirectory(string baseDir)
    {
        if (!string.IsNullOrWhiteSpace(baseDir) && File.Exists(Path.Combine(baseDir, "portable.flag")))
            return Path.Combine(baseDir, "Data");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoraKagaz");
    }

    private static bool DetectPortableMode()
    {
        try
        {
            return File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.flag"));
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveRootDirectory()
    {
        if (IsPortableMode)
            return Path.Combine(AppContext.BaseDirectory, "Data");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoraKagaz");
    }
}
