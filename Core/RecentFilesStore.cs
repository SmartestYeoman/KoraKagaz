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
    PdfPageLayoutMode LastLayoutMode = PdfPageLayoutMode.Continuous,
    bool IsPinned = false,
    double LastPagePart = 0)
{
    public string FolderPath => Path.GetDirectoryName(FilePath) ?? string.Empty;
    public string SizeLabel => FileSizeBytes >= 1024 * 1024
        ? $"{FileSizeBytes / (1024.0 * 1024.0):0.00} MB"
        : $"{Math.Max(1, FileSizeBytes / 1024.0):0.0} KB";
    public string RelativeTimeLabel
    {
        get
        {
            TimeSpan age = DateTime.UtcNow - LastOpenedUtc;
            if (age.TotalMinutes < 1) return "Just now";
            if (age.TotalMinutes < 60) return $"{(int)age.TotalMinutes}m ago";
            if (age.TotalHours < 24) return $"{(int)age.TotalHours}h ago";
            if (age.TotalDays < 2) return "Yesterday";
            if (age.TotalDays < 7) return $"{(int)age.TotalDays}d ago";
            return LastOpenedUtc.ToLocalTime().ToString("dd MMM");
        }
    }
    public string MetaLine => $"{PageCount} page{(PageCount == 1 ? "" : "s")}  •  {SizeLabel}  •  {WindowsDateTime.FormatDateTime(LastOpenedUtc.ToLocalTime())}";
}

public sealed record ReadingPositionSnapshot(
    int Page,
    double Zoom,
    PdfFitMode FitMode,
    PdfPageLayoutMode LayoutMode,
    double PagePart = 0);

public static class RecentFilesStore
{
    private const int MaxEntries = 30;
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
                SafeFile.NotRead(path);
                AppLogger.Warn("Recent", "Could not read recent.json", ex.Message);
                return [];
            }
        }
        return [];
    }

    public static void Record(string filePath, int pageCount, long fileSizeBytes)
        => RecordBatch([(filePath, pageCount, fileSizeBytes)]);

    public static void RecordBatch(IReadOnlyList<(string FilePath, int PageCount, long FileSizeBytes)> entries)
    {
        if (entries.Count == 0) return;
        WithCrossProcessLock(() =>
        {
            List<RecentFileItem> list = LoadCore(out bool ioFailed);
            if (ioFailed) return;
            bool changed = false;
            DateTime now = DateTime.UtcNow;
            for (int i = 0; i < entries.Count; i++)
            {
                (string filePath, int pageCount, long fileSizeBytes) = entries[i];
                if (MainWindow.IsSyntheticOrTempPath(filePath)) continue; // a temporary copy is gone after exit
                RecentFileItem? prev = list.FirstOrDefault(x => string.Equals(x.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
                list.RemoveAll(x => string.Equals(x.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
                int preservedPage = prev is not null ? Math.Clamp(prev.LastPage, 1, Math.Max(1, pageCount)) : 1;
                double preservedZoom = prev is not null && double.IsFinite(prev.LastZoom) && prev.LastZoom >= 0.25 && prev.LastZoom <= 6.0 ? prev.LastZoom : 0;
                PdfFitMode preservedFit = prev?.LastFitMode ?? PdfFitMode.FitWidth;
                PdfPageLayoutMode preservedLayout = prev?.LastLayoutMode ?? PdfPageLayoutMode.Continuous;
                bool preservedPin = prev?.IsPinned ?? false;
                list.Insert(0, new RecentFileItem(filePath, Path.GetFileName(filePath), pageCount, fileSizeBytes, now.AddTicks(i), preservedPage, preservedZoom, preservedFit, preservedLayout, preservedPin));
                changed = true;
            }
            if (!changed) return;
            if (list.Count > MaxEntries)
                list = list.OrderByDescending(x => x.IsPinned).ThenByDescending(x => x.LastOpenedUtc).Take(MaxEntries).ToList();
            SaveUnlocked(list);
        });
    }

    public static bool TogglePin(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        bool nowPinned = false;
        WithCrossProcessLock(() =>
        {
            List<RecentFileItem> list = LoadCore(out bool ioFailed);
            if (ioFailed) return;
            int idx = list.FindIndex(x => string.Equals(x.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                nowPinned = !list[idx].IsPinned;
                list[idx] = list[idx] with { IsPinned = nowPinned };
                SaveUnlocked(list);
            }
        });
        return nowPinned;
    }

    public static void SaveReadingPosition(string filePath, int page, double zoom, PdfFitMode fitMode, PdfPageLayoutMode layoutMode, string? customStorePath = null, double pagePart = 0)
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
                    LastLayoutMode = layoutMode,
                    LastPagePart = double.IsFinite(pagePart) ? Math.Round(Math.Clamp(pagePart, -1, 1), 4) : 0
                };
                SaveUnlocked(list, customStorePath);
            }
        });
    }

    public static ReadingPositionSnapshot? TryGetReadingPosition(string filePath, string? customStorePath = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathRooted(filePath)) return null;
        return TryGetReadingPositionFromList(LoadCore(out _, customStorePath), filePath);
    }

    public static ReadingPositionSnapshot? TryGetReadingPositionFromList(IReadOnlyList<RecentFileItem> list, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathRooted(filePath)) return null;
        RecentFileItem? item = list.FirstOrDefault(x => string.Equals(x.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        if (item is null) return null;
        bool hasMeaningful = item.LastPage > 1 || item.LastPagePart > 0.02
            || (item.LastZoom >= 0.25 && item.LastZoom <= 6.0 && item.LastFitMode == PdfFitMode.None)
            || item.LastFitMode == PdfFitMode.FitPage
            || item.LastLayoutMode == PdfPageLayoutMode.TwoPageSpread;
        if (!hasMeaningful) return null;
        return new ReadingPositionSnapshot(
            Math.Max(1, item.LastPage),
            item.LastZoom >= 0.25 && item.LastZoom <= 6.0 ? item.LastZoom : 1.0,
            item.LastFitMode,
            item.LastLayoutMode,
            double.IsFinite(item.LastPagePart) ? Math.Clamp(item.LastPagePart, -1, 1) : 0);
    }

    public static void Remove(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        RemoveMany([filePath]);
    }

    public static void RemoveMany(IEnumerable<string> filePaths, string? customStorePath = null)
    {
        var targets = new HashSet<string>(
            filePaths.Where(p => !string.IsNullOrWhiteSpace(p)),
            StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0) return;
        WithCrossProcessLock(() =>
        {
            List<RecentFileItem> list = LoadCore(out bool ioFailed, customStorePath);
            if (ioFailed) return;
            int removed = list.RemoveAll(x => targets.Contains(x.FilePath));
            if (removed > 0) SaveUnlocked(list, customStorePath);
        });
    }

    public static void Clear() => WithCrossProcessLock(() => SaveUnlocked([]));

    /// <summary>Takes "Clear all" back. A file opened since then keeps its newer entry.</summary>
    public static void PutBack(IReadOnlyList<RecentFileItem> items) => WithCrossProcessLock(() =>
    {
        List<RecentFileItem> now = Load();
        SaveUnlocked([.. now, .. items.Where(i => !now.Any(n => string.Equals(n.FilePath, i.FilePath, StringComparison.OrdinalIgnoreCase)))]);
    });

    private static void SaveUnlocked(List<RecentFileItem> items, string? customStorePath = null)
    {
        string path = customStorePath ?? StorePath;
        try
        {
            SafeFile.WriteText(path, JsonSerializer.Serialize(items, JsonOpts));
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Recent", "Could not save recent.json", ex.Message);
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
