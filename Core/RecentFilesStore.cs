using System.IO;
using System.Text.Json;

namespace KoraKagaz;

public sealed record RecentFileItem(
    string FilePath,
    string FileName,
    int PageCount,
    long FileSizeBytes,
    DateTime LastOpenedUtc,
    int LastPage = 1,
    double LastZoom = 0,
    PdfFitMode LastFitMode = PdfFitMode.FitWidth,
    PdfPageLayoutMode LastLayoutMode = PdfPageLayoutMode.Continuous)
{
    public string FolderPath => Path.GetDirectoryName(FilePath) ?? string.Empty;
    public string SizeLabel => FileSizeBytes >= 1024 * 1024
        ? $"{FileSizeBytes / (1024.0 * 1024.0):0.00} MB"
        : $"{Math.Max(1, FileSizeBytes / 1024.0):0.0} KB";
    public string MetaLine => $"{PageCount} page{(PageCount == 1 ? "" : "s")}  •  {SizeLabel}  •  {WindowsDateTime.FormatDateTime(LastOpenedUtc.ToLocalTime())}";
}

public sealed record ReadingPositionSnapshot(
    int Page,
    double Zoom,
    PdfFitMode FitMode,
    PdfPageLayoutMode LayoutMode);

public static class RecentFilesStore
{
    private const int MaxEntries = 16;
    private const string CrossProcessMutexName = @"Local\KoraKagaz_RecentFiles_v1";
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static string StorePath => AppDataPaths.GetPath("recent.json");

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

    private static List<RecentFileItem> LoadCore(out bool ioFailed, string? customStorePath = null)
    {
        ioFailed = false;
        string path = customStorePath ?? StorePath;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return [];
                string json = File.ReadAllText(path);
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
            RecentFileItem? prev = list.FirstOrDefault(x => string.Equals(x.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            list.RemoveAll(x => string.Equals(x.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            int preservedPage = prev is not null ? Math.Clamp(prev.LastPage, 1, Math.Max(1, pageCount)) : 1;
            double preservedZoom = prev is not null && double.IsFinite(prev.LastZoom) && prev.LastZoom >= 0.25 && prev.LastZoom <= 6.0 ? prev.LastZoom : 0;
            PdfFitMode preservedFit = prev?.LastFitMode ?? PdfFitMode.FitWidth;
            PdfPageLayoutMode preservedLayout = prev?.LastLayoutMode ?? PdfPageLayoutMode.Continuous;
            list.Insert(0, new RecentFileItem(filePath, Path.GetFileName(filePath), pageCount, fileSizeBytes, DateTime.UtcNow, preservedPage, preservedZoom, preservedFit, preservedLayout));
            if (list.Count > MaxEntries)
                list = list.Take(MaxEntries).ToList();
            SaveUnlocked(list);
        });
    }

    public static void SaveReadingPosition(string filePath, int page, double zoom, PdfFitMode fitMode, PdfPageLayoutMode layoutMode, string? customStorePath = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathRooted(filePath)) return;
        int safePage = Math.Max(1, page);
        double safeZoom = double.IsFinite(zoom) && zoom >= 0.25 && zoom <= 6.0 ? Math.Round(zoom, 4) : 0;
        WithCrossProcessLock(() =>
        {
            List<RecentFileItem> list = LoadCore(out bool ioFailed, customStorePath);
            if (ioFailed) return;
            int idx = list.FindIndex(x => string.Equals(x.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                RecentFileItem cur = list[idx];
                int clampedPage = cur.PageCount > 0 ? Math.Clamp(safePage, 1, cur.PageCount) : safePage;
                list[idx] = cur with
                {
                    LastPage = clampedPage,
                    LastZoom = safeZoom,
                    LastFitMode = fitMode,
                    LastLayoutMode = layoutMode
                };
                SaveUnlocked(list, customStorePath);
            }
        });
    }

    public static ReadingPositionSnapshot? TryGetReadingPosition(string filePath, string? customStorePath = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathRooted(filePath)) return null;
        List<RecentFileItem> list = LoadCore(out _, customStorePath);
        RecentFileItem? item = list.FirstOrDefault(x => string.Equals(x.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        if (item is null) return null;
        bool hasMeaningful = item.LastPage > 1
            || (item.LastZoom >= 0.25 && item.LastZoom <= 6.0 && item.LastFitMode == PdfFitMode.None)
            || item.LastFitMode == PdfFitMode.FitPage
            || item.LastLayoutMode == PdfPageLayoutMode.TwoPageSpread;
        if (!hasMeaningful) return null;
        return new ReadingPositionSnapshot(
            Math.Max(1, item.LastPage),
            item.LastZoom >= 0.25 && item.LastZoom <= 6.0 ? item.LastZoom : 1.0,
            item.LastFitMode,
            item.LastLayoutMode);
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

    private static void SaveUnlocked(List<RecentFileItem> items, string? customStorePath = null)
    {
        string path = customStorePath ?? StorePath;
        string tmp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, JsonSerializer.Serialize(items, JsonOpts));
            File.Move(tmp, path, overwrite: true);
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

    internal static void RecordForTest(string filePath, int pageCount, long fileSizeBytes, string customStorePath)
    {
        WithCrossProcessLock(() =>
        {
            List<RecentFileItem> list = LoadCore(out bool ioFailed, customStorePath);
            if (ioFailed) return;
            list.RemoveAll(x => string.Equals(x.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, new RecentFileItem(filePath, Path.GetFileName(filePath), pageCount, fileSizeBytes, DateTime.UtcNow));
            SaveUnlocked(list, customStorePath);
        });
    }
}
