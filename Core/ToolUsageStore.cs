using System.IO;
using System.Text.Json;

namespace KoraKagaz;

/// <summary>Lightweight local usage counter that surfaces your most frequently used tools on the Home dashboard.</summary>
public static class ToolUsageStore
{
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KoraKagaz",
        "tool_usage.json");

    private static readonly string PinnedPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KoraKagaz",
        "pinned_tools.json");

    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static Dictionary<string, int>? _cache;
    private static List<string>? _pinnedCache;

    public static Dictionary<string, int> Load(string? customPath = null)
    {
        lock (Sync)
        {
            return LoadUnlocked(customPath, out _);
        }
    }

    private static Dictionary<string, int> LoadUnlocked(string? customPath, out bool ioFailed)
    {
        ioFailed = false;
        if (customPath is null && _cache is not null)
            return new Dictionary<string, int>(_cache, StringComparer.OrdinalIgnoreCase);

        string path = customPath ?? StorePath;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                {
                    var missing = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    if (customPath is null) _cache = missing;
                    return new Dictionary<string, int>(missing, StringComparer.OrdinalIgnoreCase);
                }
                var loaded = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path));
                var dict = loaded is not null
                    ? new Dictionary<string, int>(loaded, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                if (customPath is null) _cache = dict;
                return new Dictionary<string, int>(dict, StringComparer.OrdinalIgnoreCase);
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(40 * (attempt + 1));
            }
            catch (Exception ex)
            {
                ioFailed = ex is not JsonException;
                AppLogger.Warn("ToolUsage", "Could not read tool_usage.json", ex.Message);
                var fallback = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                // Do not poison _cache with an empty dict on transient I/O errors so later increments never wipe saved counts.
                if (customPath is null && !ioFailed) _cache = fallback;
                return fallback;
            }
        }
        ioFailed = true;
        return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    }

    public static void Record(string toolKey, string? customPath = null)
    {
        if (string.IsNullOrWhiteSpace(toolKey)) return;
        lock (Sync)
        {
            Dictionary<string, int> counts = LoadUnlocked(customPath, out bool ioFailed);
            if (ioFailed) return;
            counts[toolKey] = counts.GetValueOrDefault(toolKey, 0) + 1;
            SaveUnlocked(counts, customPath);
        }
    }

    public static List<(string Key, int Count)> GetTopUsed(int maxCount, string? customPath = null)
    {
        Dictionary<string, int> counts = Load(customPath);
        return counts
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .Select(kv => (kv.Key, kv.Value))
            .ToList();
    }

    public static bool HasUsage(string? customPath = null)
        => Load(customPath).Values.Any(v => v > 0);

    public static void Reset(string? customPath = null)
    {
        Save(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), customPath);
    }

    private static void Save(Dictionary<string, int> counts, string? customPath)
    {
        lock (Sync) SaveUnlocked(counts, customPath);
    }

    private static void SaveUnlocked(Dictionary<string, int> counts, string? customPath)
    {
        string path = customPath ?? StorePath;
        string tmp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, JsonSerializer.Serialize(counts, JsonOpts));
            File.Move(tmp, path, overwrite: true);
            if (customPath is null)
                _cache = new Dictionary<string, int>(counts, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ToolUsage", "Could not save tool_usage.json", ex.Message);
        }
        finally
        {
            if (File.Exists(tmp)) { try { File.Delete(tmp); } catch (Exception) { /* Best-effort temp file cleanup */ } }
        }
    }

    // --- Customizable Pinned Tools (All-Tools Sidebar & Home Quick Start) ---

    public static List<string> LoadPinned(string? customPath = null)
    {
        lock (Sync)
        {
            if (customPath is null && _pinnedCache is not null)
                return [.. _pinnedCache];

            string path = customPath ?? PinnedPath;
            try
            {
                if (!File.Exists(path))
                {
                    if (customPath is null) _pinnedCache = [];
                    return [];
                }
                List<string>? loaded = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path));
                var clean = (loaded ?? [])
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(12)
                    .ToList();
                if (customPath is null) _pinnedCache = clean;
                return [.. clean];
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ToolUsage", "Could not read pinned_tools.json", ex.Message);
                return [];
            }
        }
    }

    public static bool IsPinned(string toolTitleOrKey, string? customPath = null)
        => LoadPinned(customPath).Contains(toolTitleOrKey, StringComparer.OrdinalIgnoreCase);

    public static bool TogglePinned(string toolTitleOrKey, string? customPath = null)
    {
        if (string.IsNullOrWhiteSpace(toolTitleOrKey)) return false;
        string clean = toolTitleOrKey.Trim();
        lock (Sync)
        {
            List<string> list = LoadPinned(customPath);
            int idx = list.FindIndex(s => s.Equals(clean, StringComparison.OrdinalIgnoreCase));
            bool nowPinned;
            if (idx >= 0)
            {
                list.RemoveAt(idx);
                nowPinned = false;
            }
            else
            {
                list.Insert(0, clean);
                if (list.Count > 12) list.RemoveRange(12, list.Count - 12);
                nowPinned = true;
            }
            SavePinnedUnlocked(list, customPath);
            return nowPinned;
        }
    }

    public static void ResetPinned(string? customPath = null)
    {
        lock (Sync)
        {
            SavePinnedUnlocked([], customPath);
        }
    }

    private static void SavePinnedUnlocked(List<string> list, string? customPath)
    {
        string path = customPath ?? PinnedPath;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, JsonOpts));
            File.Move(tmp, path, overwrite: true);
            if (customPath is null) _pinnedCache = [.. list];
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ToolUsage", "Could not save pinned_tools.json", ex.Message);
        }
    }
}
