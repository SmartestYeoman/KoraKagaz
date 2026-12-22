using System.IO;
using System.Text.Json;

namespace KoraKagaz;

public sealed record RecentFileItem(
    string FilePath,
    string FileName,
    int PageCount,
    long FileSizeBytes,
    DateTime LastOpenedUtc)
{
    public string FolderPath => Path.GetDirectoryName(FilePath) ?? string.Empty;
    public string SizeLabel => FileSizeBytes >= 1024 * 1024
        ? $"{FileSizeBytes / (1024.0 * 1024.0):0.00} MB"
        : $"{Math.Max(1, FileSizeBytes / 1024.0):0.0} KB";
    public string MetaLine => $"{PageCount} page{(PageCount == 1 ? "" : "s")}  •  {SizeLabel}  •  {WindowsDateTime.FormatDateTime(LastOpenedUtc.ToLocalTime())}";
}

public static class RecentFilesStore
{
    private const int MaxEntries = 16;
    private const string CrossProcessMutexName = @"Local\KoraKagaz_RecentFiles_v1";
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static string StorePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoraKagaz", "recent.json");

    private static void WithCrossProcessLock(Action action)
    {
        lock (Sync)
        {
            Mutex? mtx = null;
            bool acquired = false;
            try
            {
                mtx = new Mutex(initiallyOwned: false, CrossProcessMutexName);
                try { acquired = mtx.WaitOne(1500); }
                catch (AbandonedMutexException) { acquired = true; }
                action();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Recent", "Recent files lock error", ex.Message);
            }
            finally
            {
                if (acquired && mtx is not null) { try { mtx.ReleaseMutex(); } catch (Exception) { /* Best-effort resource teardown */ } }
                mtx?.Dispose();
            }
        }
    }

    public static List<RecentFileItem> Load() => LoadCore(out _);

    private static List<RecentFileItem> LoadCore(out bool ioFailed)
    {
        ioFailed = false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(StorePath)) return [];
                string json = File.ReadAllText(StorePath);
                var list = JsonSerializer.Deserialize<List<RecentFileItem>>(json, JsonOpts) ?? [];
                return list
                    .Where(x => x is not null && !string.IsNullOrWhiteSpace(x.FilePath))
                    .OrderByDescending(x => x.LastOpenedUtc)
                    .Take(MaxEntries)
                    .ToList();
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(50 * (attempt + 1));
            }
            catch (Exception ex)
            {
                ioFailed = ex is not JsonException;
                AppLogger.Warn("Recent", "Could not read recent.json", ex.Message);
                return [];
            }
        }
        return [];
    }

    public static void Record(string filePath, int pageCount, long fileSizeBytes)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathRooted(filePath)) return;
        WithCrossProcessLock(() =>
        {
            List<RecentFileItem> list = LoadCore(out bool ioFailed);
            if (ioFailed) return;
            list.RemoveAll(x => string.Equals(x.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, new RecentFileItem(filePath, Path.GetFileName(filePath), pageCount, fileSizeBytes, DateTime.UtcNow));
            if (list.Count > MaxEntries)
                list = list.Take(MaxEntries).ToList();
            SaveUnlocked(list);
        });
    }

    public static void Remove(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        WithCrossProcessLock(() =>
        {
            List<RecentFileItem> list = LoadCore(out bool ioFailed);
            if (ioFailed) return;
            list.RemoveAll(x => string.Equals(x.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            SaveUnlocked(list);
        });
    }

    public static void Clear() => WithCrossProcessLock(() => SaveUnlocked([]));

    private static void SaveUnlocked(List<RecentFileItem> items)
    {
        string tmp = StorePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, JsonSerializer.Serialize(items, JsonOpts));
            File.Move(tmp, StorePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Recent", "Could not save recent.json", ex.Message);
        }
        finally
        {
            if (File.Exists(tmp)) { try { File.Delete(tmp); } catch (Exception) { /* Best-effort temp file cleanup */ } }
        }
    }
}
