using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace KoraKagaz;

public sealed record RecoveryEntry(
    string Id,
    string OriginalFilePath,
    string FileName,
    string SnapshotPath,
    DateTime SavedUtc);

public static class SessionRecoveryStore
{
    public const long MaxSnapshotBytes = 40L * 1024 * 1024;
    private static readonly object SyncRoot = new();
    private static readonly ConcurrentDictionary<string, long> TabEpochs = new(StringComparer.OrdinalIgnoreCase);
    private static long _globalPurgeEpoch;
    private enum ManifestReadState { Ok, IoFailure, Corrupt }
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly byte[] MagicHeader = Encoding.ASCII.GetBytes("KORAKAGAZ_DPAPI_v1\0");
    private static readonly byte[] EntropyBytes = Encoding.UTF8.GetBytes("KoraKagaz.LocalCrashRecovery.v1");

    private static readonly string DefaultDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KoraKagaz",
        "recovery");

    public static bool Enabled { get; set; } = true;

    private static string SanitizeId(string tabId)
        => string.Concat(tabId.Select(c => char.IsLetterOrDigit(c) ? c : '_'));

    public static void SaveDirtySnapshotAsync(string tabId, string originalPath, string fileName, byte[] pdfBytes, string? customDir = null)
    {
        if (!Enabled && customDir is null) return;
        if (string.IsNullOrWhiteSpace(tabId) || pdfBytes.Length == 0) return;
        if (pdfBytes.LongLength > MaxSnapshotBytes)
        {
            AppLogger.Warn("Recovery", $"Crash recovery skipped for '{fileName}' ({pdfBytes.LongLength / (1024 * 1024)} MB exceeds {MaxSnapshotBytes / (1024 * 1024)} MB cap — save frequently with Ctrl+S)");
            return;
        }
        string safeId = SanitizeId(tabId);
        long capturedTabEpoch, capturedGlobalEpoch;
        lock (SyncRoot)
        {
            capturedTabEpoch = TabEpochs.AddOrUpdate(safeId, 1, (_, cur) => cur + 1);
            capturedGlobalEpoch = _globalPurgeEpoch;
        }
        _ = Task.Run(() => SaveDirtySnapshotCore(safeId, originalPath, fileName, pdfBytes, customDir, capturedTabEpoch, capturedGlobalEpoch));
    }

    public static void SaveDirtySnapshot(string tabId, string originalPath, string fileName, byte[] pdfBytes, string? customDir = null)
    {
        if (!Enabled && customDir is null) return;
        if (string.IsNullOrWhiteSpace(tabId) || pdfBytes.Length == 0) return;
        if (pdfBytes.LongLength > MaxSnapshotBytes)
        {
            AppLogger.Warn("Recovery", $"Crash recovery skipped for '{fileName}' (exceeds 40 MB cap)");
            return;
        }
        string safeId = SanitizeId(tabId);
        long capturedTabEpoch, capturedGlobalEpoch;
        lock (SyncRoot)
        {
            capturedTabEpoch = TabEpochs.AddOrUpdate(safeId, 1, (_, cur) => cur + 1);
            capturedGlobalEpoch = _globalPurgeEpoch;
        }
        SaveDirtySnapshotCore(safeId, originalPath, fileName, pdfBytes, customDir, capturedTabEpoch, capturedGlobalEpoch);
    }

    internal static bool IsSnapshotEpochStaleForTest(string tabId, long expectedEpoch)
    {
        lock (SyncRoot)
            return TabEpochs.GetValueOrDefault(SanitizeId(tabId), 0) != expectedEpoch;
    }

    internal static long CurrentSnapshotEpochForTest(string tabId)
    {
        lock (SyncRoot)
            return TabEpochs.GetOrAdd(SanitizeId(tabId), 0);
    }

    private static void SaveDirtySnapshotCore(string safeId, string originalPath, string fileName, byte[] pdfBytes, string? customDir, long expectedTabEpoch, long expectedGlobalEpoch)
    {
        string dir = customDir ?? DefaultDir;
        try
        {
            byte[] protectedBlob = DpapiProtect(pdfBytes);

            lock (SyncRoot)
            {
                // Abort if the tab was saved, closed, or purged while DPAPI encryption ran off-lock.
                if (TabEpochs.GetValueOrDefault(safeId, 0) != expectedTabEpoch || _globalPurgeEpoch != expectedGlobalEpoch)
                    return;

                Directory.CreateDirectory(dir);
                string snapPath = Path.Combine(dir, $"{safeId}.kenc");
                string tmpPath = snapPath + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough))
                    {
                        fs.Write(MagicHeader, 0, MagicHeader.Length);
                        fs.Write(protectedBlob, 0, protectedBlob.Length);
                        fs.Flush(flushToDisk: true);
                    }
                    File.Move(tmpPath, snapPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tmpPath)) { try { File.Delete(tmpPath); } catch (Exception) { /* Best-effort temp file cleanup */ } }
                }

                List<RecoveryEntry> manifest = LoadEntriesUnlocked(dir, out ManifestReadState readState);
                if (readState == ManifestReadState.IoFailure)
                {
                    AppLogger.Warn("Recovery", "Skipped manifest update due to transient I/O failure to avoid dropping other recovery entries");
                    return;
                }
                manifest.RemoveAll(e => e.Id.Equals(safeId, StringComparison.OrdinalIgnoreCase));
                manifest.Add(new RecoveryEntry(safeId, originalPath ?? string.Empty, fileName ?? "Recovered.pdf", snapPath, DateTime.UtcNow));
                WriteManifestAtomicUnlocked(dir, manifest);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Recovery", $"Could not save encrypted recovery snapshot for '{fileName}'", ex.Message);
        }
    }

    public static byte[] ReadSnapshotBytes(string snapshotPath)
    {
        byte[] raw = File.ReadAllBytes(snapshotPath);
        if (raw.Length > MagicHeader.Length && raw.AsSpan(0, MagicHeader.Length).SequenceEqual(MagicHeader))
            return DpapiUnprotect(raw, MagicHeader.Length, raw.Length - MagicHeader.Length);
        return raw;
    }

    public static void RemoveSnapshot(string tabId, string? customDir = null)
        => RemoveSnapshots([tabId], customDir);

    public static int RemoveSnapshots(IEnumerable<string> tabIds, string? customDir = null)
    {
        var ids = tabIds
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => string.Concat(s.Select(c => char.IsLetterOrDigit(c) ? c : '_')))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) return 0;

        int removed = 0;
        string dir = customDir ?? DefaultDir;
        lock (SyncRoot)
        {
            foreach (string safeId in ids)
                TabEpochs.AddOrUpdate(safeId, 1, (_, cur) => cur + 1);
            try
            {
                foreach (string safeId in ids)
                {
                    foreach (string ext in new[] { ".kenc", ".pdf" })
                    {
                        string snapPath = Path.Combine(dir, $"{safeId}{ext}");
                        if (File.Exists(snapPath))
                        {
                            try { File.Delete(snapPath); removed++; }
                            catch (Exception ex) { AppLogger.Warn("Recovery", $"Could not delete '{safeId}{ext}'", ex.Message); }
                        }
                    }
                }
                List<RecoveryEntry> manifest = LoadEntriesUnlocked(dir, out ManifestReadState readState);
                if (readState != ManifestReadState.IoFailure && manifest.RemoveAll(e => ids.Contains(e.Id)) > 0)
                    WriteManifestAtomicUnlocked(dir, manifest);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Recovery", "Could not remove owned recovery snapshots", ex.Message);
            }
        }
        return removed;
    }

    public static List<RecoveryEntry> LoadEntries(string? customDir = null)
    {
        lock (SyncRoot)
            return LoadEntriesUnlocked(customDir ?? DefaultDir, out _);
    }

    private static List<RecoveryEntry> LoadEntriesUnlocked(string dir, out ManifestReadState state)
    {
        state = ManifestReadState.Ok;
        string mfPath = Path.Combine(dir, "manifest.json");
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(mfPath)) return [];
                var entries = JsonSerializer.Deserialize<List<RecoveryEntry>>(File.ReadAllText(mfPath)) ?? [];
                state = ManifestReadState.Ok;
                return entries.Where(e => e is not null && !string.IsNullOrWhiteSpace(e.SnapshotPath) && File.Exists(e.SnapshotPath)).ToList();
            }
            catch (IOException ex) when (attempt < 2)
            {
                AppLogger.Warn("Recovery", "Recovery manifest busy, retrying", ex.Message);
                Thread.Sleep(50 * (attempt + 1));
            }
            catch (Exception ex)
            {
                state = ex is JsonException ? ManifestReadState.Corrupt : ManifestReadState.IoFailure;
                AppLogger.Warn("Recovery", "Could not read recovery manifest", ex.Message);
                return [];
            }
        }
        return [];
    }

    public static int PurgeAll(string? customDir = null)
    {
        int removed = 0;
        string dir = customDir ?? DefaultDir;
        lock (SyncRoot)
        {
            if (customDir is null) _globalPurgeEpoch++;
            try
            {
                if (Directory.Exists(dir))
                {
                    foreach (string f in Directory.EnumerateFiles(dir))
                    {
                        try { File.Delete(f); removed++; }
                        catch (Exception ex) { AppLogger.Warn("Recovery", $"Could not delete '{Path.GetFileName(f)}'", ex.Message); }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Recovery", "Recovery directory purge skipped", ex.Message);
            }
        }

        if (customDir is null)
        {
            string revDir = Path.Combine(Path.GetTempPath(), "KoraKagaz_Revisions");
            try
            {
                if (Directory.Exists(revDir))
                {
                    foreach (string f in Directory.EnumerateFiles(revDir))
                    {
                        try { File.Delete(f); removed++; }
                        catch (Exception ex) { AppLogger.Warn("Recovery", $"Could not delete revision temp '{Path.GetFileName(f)}'", ex.Message); }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Recovery", "Revision temp purge skipped", ex.Message);
            }
        }
        return removed;
    }

    private static void WriteManifestAtomicUnlocked(string dir, List<RecoveryEntry> entries)
    {
        Directory.CreateDirectory(dir);
        string mfPath = Path.Combine(dir, "manifest.json");
        string tmp = mfPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entries, JsonOpts));
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(jsonBytes, 0, jsonBytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, mfPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) { try { File.Delete(tmp); } catch (Exception) { /* Best-effort temp file cleanup */ } }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    private static byte[] DpapiProtect(byte[] plain)
    {
        IntPtr inPtr = IntPtr.Zero;
        IntPtr entPtr = IntPtr.Zero;
        var outBlob = default(DATA_BLOB);
        try
        {
            inPtr = Marshal.AllocHGlobal(plain.Length);
            entPtr = Marshal.AllocHGlobal(EntropyBytes.Length);
            Marshal.Copy(plain, 0, inPtr, plain.Length);
            Marshal.Copy(EntropyBytes, 0, entPtr, EntropyBytes.Length);
            var inBlob = new DATA_BLOB { cbData = plain.Length, pbData = inPtr };
            var entBlob = new DATA_BLOB { cbData = EntropyBytes.Length, pbData = entPtr };
            if (!CryptProtectData(ref inBlob, "KoraKagaz Recovery", ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                throw new InvalidOperationException($"Windows DPAPI encryption failed (Win32 error {Marshal.GetLastWin32Error()}).");
            byte[] cipher = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, cipher, 0, cipher.Length);
            return cipher;
        }
        finally
        {
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
            if (entPtr != IntPtr.Zero) Marshal.FreeHGlobal(entPtr);
        }
    }

    private static byte[] DpapiUnprotect(byte[] buffer, int offset, int length)
    {
        IntPtr inPtr = IntPtr.Zero;
        IntPtr entPtr = IntPtr.Zero;
        var outBlob = default(DATA_BLOB);
        try
        {
            inPtr = Marshal.AllocHGlobal(length);
            entPtr = Marshal.AllocHGlobal(EntropyBytes.Length);
            Marshal.Copy(buffer, offset, inPtr, length);
            Marshal.Copy(EntropyBytes, 0, entPtr, EntropyBytes.Length);
            var inBlob = new DATA_BLOB { cbData = length, pbData = inPtr };
            var entBlob = new DATA_BLOB { cbData = EntropyBytes.Length, pbData = entPtr };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                throw new InvalidOperationException($"Windows DPAPI decryption failed (Win32 error {Marshal.GetLastWin32Error()}).");
            byte[] plain = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plain, 0, plain.Length);
            return plain;
        }
        finally
        {
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
            if (entPtr != IntPtr.Zero) Marshal.FreeHGlobal(entPtr);
        }
    }
}
