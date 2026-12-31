using System.IO;
using Microsoft.Win32;

namespace KoraKagaz;

public enum HardwareTier { Low, Mid, High }

/// <summary>
/// Auto-detects host RAM and CPU cores once at startup so KoraKagaz tunes streaming thresholds,
/// render bitmap caps, page cache budgets, and background concurrency automatically for
/// low-, mid-, and high-end Windows devices without exposing manual performance knobs.
/// </summary>
public sealed record HardwareProfile(
    HardwareTier Tier,
    long TotalMemoryBytes,
    int LogicalCores,
    long StreamThresholdBytes,
    int DefaultPageCacheBudget,
    int MaxBitmapSidePx,
    int MultiOpenConcurrency)
{
    public static HardwareProfile Current { get; } = Detect();
    public double TotalRamGb => TotalMemoryBytes / (1024.0 * 1024.0 * 1024.0);

    private static HardwareProfile Detect()
    {
        long totalRam = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        int cores = Math.Max(1, Environment.ProcessorCount);
        const long gb = 1024L * 1024L * 1024L;

        // Low-end: <= 8 GB RAM or <= 4 logical cores
        if (totalRam <= 9L * gb || cores <= 4)
        {
            return new HardwareProfile(
                Tier: HardwareTier.Low,
                TotalMemoryBytes: totalRam,
                LogicalCores: cores,
                StreamThresholdBytes: 2L * 1024 * 1024,    // Stream >= 2 MB from disk (avoids 2x RAM copy on multi-tab opens)
                DefaultPageCacheBudget: 8,
                MaxBitmapSidePx: 3072,
                MultiOpenConcurrency: 1);
        }

        // High-end: >= 20 GB RAM and >= 8 logical cores
        if (totalRam >= 20L * gb && cores >= 8)
        {
            return new HardwareProfile(
                Tier: HardwareTier.High,
                TotalMemoryBytes: totalRam,
                LogicalCores: cores,
                StreamThresholdBytes: 8L * 1024 * 1024,
                DefaultPageCacheBudget: 24,
                MaxBitmapSidePx: 6144,
                MultiOpenConcurrency: 2);
        }

        // Mid-range: 10-19 GB RAM (most modern laptops, e.g. 16 GB)
        return new HardwareProfile(
            Tier: HardwareTier.Mid,
            TotalMemoryBytes: totalRam,
            LogicalCores: cores,
            StreamThresholdBytes: 4L * 1024 * 1024,
            DefaultPageCacheBudget: 14,
            MaxBitmapSidePx: 4096,
            MultiOpenConcurrency: 2);
    }
}

/// <summary>
/// Global remembered folder memory across all Open, Save, and Output Folder pickers.
/// Once a user picks a custom directory, KoraKagaz remembers it across sessions until they choose another.
/// </summary>
public static class DialogPathMemory
{
    private static readonly object Sync = new();
    private static string _lastOpenDir = string.Empty;
    private static string _lastSaveDir = string.Empty;
    private static string _lastOutputDir = string.Empty;

    public static string LastOpenDirectory { get { lock (Sync) return _lastOpenDir; } }
    public static string LastSaveDirectory { get { lock (Sync) return _lastSaveDir; } }
    public static string LastOutputDirectory { get { lock (Sync) return _lastOutputDir; } }

    public static void LoadFromState(PersistedWindowState state)
    {
        lock (Sync)
        {
            _lastOpenDir = CleanExistingDir(state.LastOpenDirectory);
            _lastSaveDir = CleanExistingDir(state.LastSaveDirectory);
            _lastOutputDir = CleanExistingDir(state.LastOutputDirectory);
        }
    }

    public static void ApplyOpenDirectory(OpenFileDialog dlg, string? fallbackDir = null)
    {
        string dir = ResolvePreferred(LastOpenDirectory, fallbackDir);
        if (!string.IsNullOrEmpty(dir)) dlg.InitialDirectory = dir;
    }

    public static void ApplySaveDirectory(SaveFileDialog dlg, string? fallbackDir = null)
    {
        string dir = ResolvePreferred(LastSaveDirectory, fallbackDir);
        if (!string.IsNullOrEmpty(dir)) dlg.InitialDirectory = dir;
        // Said while the dialog is still open, not after a long tool has done all its work
        dlg.FileOk += (_, e) =>
        {
            if (SafeFile.WhyNotReplaceable(dlg.FileName) is not { } why) return;
            e.Cancel = true;
            System.Windows.MessageBox.Show(why, "Choose Another Name", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
        };
    }

    public static void ApplyOutputFolder(OpenFolderDialog dlg, string? fallbackDir = null)
    {
        string dir = ResolvePreferred(LastOutputDirectory, !string.IsNullOrEmpty(LastSaveDirectory) ? LastSaveDirectory : fallbackDir);
        if (!string.IsNullOrEmpty(dir)) dlg.InitialDirectory = dir;
    }

    public static void RememberOpenPath(string? fileOrFolderPath)
    {
        string dir = ExtractDirectory(fileOrFolderPath);
        if (string.IsNullOrEmpty(dir)) return;
        bool changed;
        lock (Sync)
        {
            changed = !string.Equals(_lastOpenDir, dir, StringComparison.OrdinalIgnoreCase);
            _lastOpenDir = dir;
        }
        if (changed) PersistAsync();
    }

    public static void RememberSavePath(string? filePath)
    {
        string dir = ExtractDirectory(filePath);
        if (string.IsNullOrEmpty(dir)) return;
        bool changed;
        lock (Sync)
        {
            changed = !string.Equals(_lastSaveDir, dir, StringComparison.OrdinalIgnoreCase);
            _lastSaveDir = dir;
        }
        if (changed) PersistAsync();
    }

    public static void RememberOutputFolder(string? folderPath)
    {
        string dir = CleanExistingDir(folderPath);
        if (string.IsNullOrEmpty(dir)) return;
        bool changed;
        lock (Sync)
        {
            changed = !string.Equals(_lastOutputDir, dir, StringComparison.OrdinalIgnoreCase);
            _lastOutputDir = dir;
            if (string.IsNullOrEmpty(_lastSaveDir)) _lastSaveDir = dir;
        }
        if (changed) PersistAsync();
    }

    private static string ResolvePreferred(string remembered, string? fallback)
    {
        string r = CleanExistingDir(remembered);
        if (!string.IsNullOrEmpty(r)) return r;
        string fb = ExtractDirectory(fallback);
        if (!string.IsNullOrEmpty(fb)) return fb;
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    private static string ExtractDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            if (Directory.Exists(path)) return path;
            string? d = Path.GetDirectoryName(path);
            return CleanExistingDir(d);
        }
        catch { /* Malformed or unreachable remembered folder: the dialog opens at its default. */ return string.Empty; }
    }

    private static string CleanExistingDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return string.Empty;
        try { return Directory.Exists(dir) ? dir : string.Empty; }
        catch { /* Malformed or unreachable remembered folder: the dialog opens at its default. */ return string.Empty; }
    }

    private static void PersistAsync()
    {
        if (MotionEffects.SuppressForAudit) return;
        string openDir = LastOpenDirectory;
        string saveDir = LastSaveDirectory;
        string outDir = LastOutputDirectory;
        _ = Task.Run(() =>
        {
            try
            {
                PersistedWindowState cur = WindowStateStore.Load();
                WindowStateStore.Save(cur with
                {
                    LastOpenDirectory = openDir,
                    LastSaveDirectory = saveDir,
                    LastOutputDirectory = outDir
                });
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Settings", "Could not persist remembered dialog directories", ex.Message);
            }
        });
    }
}
