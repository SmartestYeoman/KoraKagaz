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
    DateTime SavedUtc,
    int OwnerPid = 0,
    long OwnerStartTicks = 0);

public static class SessionRecoveryStore
{
    public const long MaxSnapshotBytes = 200L * 1024 * 1024;
    private static readonly object SyncRoot = new();
    private static readonly object SnapshotWriterGate = new();
    private static readonly long OwnStartTicks = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
    private static readonly ConcurrentDictionary<string, long> TabEpochs = new(StringComparer.OrdinalIgnoreCase);
    private static long _globalPurgeEpoch;
    private enum ManifestReadState { Ok, IoFailure, Corrupt }
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly byte[] MagicHeader = Encoding.ASCII.GetBytes("KORAKAGAZ_DPAPI_v1\0");
    private static readonly byte[] EntropyBytes = Encoding.UTF8.GetBytes("KoraKagaz.LocalCrashRecovery.v1");

    private static readonly string DefaultDir = AppDataPaths.GetPath("recovery");

    public static bool Enabled { get; set; } = true;

    /// <summary>
    /// Serializes manifest and snapshot changes with every other KoraKagaz process using the same folder, so two windows
    /// running as separate processes cannot drop each other's entries. Always taken inside <see cref="SyncRoot"/>.
    /// </summary>
    private sealed class CrossProcessLock : IDisposable
    {
        private readonly Mutex _mutex;
        private readonly bool _owned;

        public CrossProcessLock(string dir)
        {
            byte[] hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dir).ToUpperInvariant()));
            _mutex = new Mutex(false, @"Local\KoraKagaz_Recovery_" + Convert.ToHexString(hash, 0, 8));
            try { _owned = _mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { _owned = true; /* The other process died holding it; every write inside is atomic, so the files are intact */ }
            if (!_owned)
            {
                _mutex.Dispose();
                throw new IOException("Another KoraKagaz window is still using the recovery folder.");
            }
        }

        public void Dispose()
        {
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
    }

    /// <summary>True while the process that wrote the entry is still running. Its unsaved work is not lost, so nobody else may offer or delete it.</summary>
    private static bool IsOwnerAlive(RecoveryEntry e)
    {
        if (e.OwnerPid <= 0) return false;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(e.OwnerPid);
            return !p.HasExited && p.StartTime.ToUniversalTime().Ticks == e.OwnerStartTicks;
        }
        catch (ArgumentException) { return false; /* No such process */ }
        catch (InvalidOperationException) { return false; /* It exited while we looked */ }
        catch (System.ComponentModel.Win32Exception ex)
        {
            AppLogger.Warn("Recovery", "Could not inspect the process that owns a snapshot; treating it as running", ex.Message);
            return true;
        }
    }

    /// <summary>Snapshots left behind by a process that is no longer running.</summary>
    public static List<RecoveryEntry> LoadOrphanedEntries(string? customDir = null)
        => LoadEntries(customDir).Where(e => !IsOwnerAlive(e)).ToList();

    /// <summary>Takes ownership of orphaned snapshots before opening them. Returns only those no other window claimed first.</summary>
    public static List<RecoveryEntry> ClaimOrphanedEntries(IEnumerable<string> ids, string? customDir = null)
    {
        var wanted = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string dir = customDir ?? DefaultDir;
        lock (SyncRoot)
        {
            using var xp = new CrossProcessLock(dir);
            List<RecoveryEntry> manifest = LoadEntriesUnlocked(dir, out ManifestReadState state);
            if (state != ManifestReadState.Ok) return [];
            var claimed = new List<RecoveryEntry>();
            for (int i = 0; i < manifest.Count; i++)
            {
                if (!wanted.Contains(manifest[i].Id) || IsOwnerAlive(manifest[i])) continue;
                manifest[i] = manifest[i] with { OwnerPid = Environment.ProcessId, OwnerStartTicks = OwnStartTicks };
                claimed.Add(manifest[i]);
            }
            if (claimed.Count > 0) WriteManifestAtomicUnlocked(dir, manifest);
            return claimed;
        }
    }

    /// <summary>Gives a claimed snapshot back, so it is offered again at the next start instead of waiting for this process to end.</summary>
    public static void ReleaseClaim(string id, string? customDir = null)
    {
        string dir = customDir ?? DefaultDir;
        try
        {
            lock (SyncRoot)
            {
                using var xp = new CrossProcessLock(dir);
                List<RecoveryEntry> manifest = LoadEntriesUnlocked(dir, out ManifestReadState state);
                int i = manifest.FindIndex(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (state != ManifestReadState.Ok || i < 0) return;
                manifest[i] = manifest[i] with { OwnerPid = 0, OwnerStartTicks = 0 };
                WriteManifestAtomicUnlocked(dir, manifest);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Recovery", "Could not release a recovery snapshot; it is offered again once this process ends", ex.Message);
        }
    }

    private static int s_toldOnce;

    private static string SanitizeId(string tabId)
        => string.Concat(tabId.Select(c => char.IsLetterOrDigit(c) ? c : '_'));

    /// <summary>Returns false when the document is too large to protect, so the caller can tell the user.</summary>
    public static bool SaveDirtySnapshotAsync(string tabId, string originalPath, string fileName, byte[] pdfBytes, string? customDir = null)
    {
        if (!Enabled && customDir is null) return true;
        if (string.IsNullOrWhiteSpace(tabId) || pdfBytes.Length == 0) return true;
        if (pdfBytes.LongLength > MaxSnapshotBytes)
        {
            AppLogger.Warn("Recovery", $"Crash recovery skipped for '{fileName}' ({pdfBytes.LongLength / (1024 * 1024)} MB exceeds {MaxSnapshotBytes / (1024 * 1024)} MB cap — save frequently with Ctrl+S)");
            return false;
        }
        string safeId = SanitizeId(tabId);
        long capturedTabEpoch, capturedGlobalEpoch;
        lock (SyncRoot)
        {
            capturedTabEpoch = TabEpochs.AddOrUpdate(safeId, 1, (_, cur) => cur + 1);
            capturedGlobalEpoch = _globalPurgeEpoch;
        }
        _ = Task.Run(() => SaveDirtySnapshotCore(safeId, originalPath, fileName, pdfBytes, customDir, capturedTabEpoch, capturedGlobalEpoch));
        return true;
    }

    public static void SaveDirtySnapshot(string tabId, string originalPath, string fileName, byte[] pdfBytes, string? customDir = null)
    {
        if (!Enabled && customDir is null) return;
        if (string.IsNullOrWhiteSpace(tabId) || pdfBytes.Length == 0) return;
        if (pdfBytes.LongLength > MaxSnapshotBytes)
        {
            AppLogger.Warn("Recovery", $"Crash recovery skipped for '{fileName}' (exceeds {MaxSnapshotBytes / (1024 * 1024)} MB cap)");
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
            // One encryption at a time: each holds several copies of the document in memory. Snapshots overtaken by a newer edit while waiting are dropped.
            byte[] protectedBlob;
            lock (SnapshotWriterGate)
            {
                lock (SyncRoot)
                {
                    if (TabEpochs.GetValueOrDefault(safeId, 0) != expectedTabEpoch || _globalPurgeEpoch != expectedGlobalEpoch)
                        return;
                }
                protectedBlob = DpapiProtect(pdfBytes);
            }

            lock (SyncRoot)
            {
                using var xp = new CrossProcessLock(dir);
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
                    SafeFile.CommitTempFile(tmpPath, snapPath);
                }
                finally
                {
                    SafeFile.TryDelete(tmpPath, "Recovery");
                }

                List<RecoveryEntry> manifest = LoadEntriesUnlocked(dir, out ManifestReadState readState);
                if (readState == ManifestReadState.IoFailure)
                {
                    AppLogger.Warn("Recovery", "Skipped manifest update due to transient I/O failure to avoid dropping other recovery entries");
                    return;
                }
                manifest.RemoveAll(e => e.Id.Equals(safeId, StringComparison.OrdinalIgnoreCase));
                manifest.Add(new RecoveryEntry(safeId, originalPath ?? string.Empty, fileName ?? "Recovered.pdf", snapPath, DateTime.UtcNow, Environment.ProcessId, OwnStartTicks));
                WriteManifestAtomicUnlocked(dir, manifest);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Recovery", $"Could not save encrypted recovery snapshot for '{fileName}'", ex.Message);
            if (Interlocked.Exchange(ref s_toldOnce, 1) == 0)
                LeftOut.Say("The copy of your unsaved changes, which is kept in case of a crash, could not be written. Save often with Ctrl+S. " + ex.Plain());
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
                using var xp = new CrossProcessLock(dir);
                // Read before the files go: entries without a file are not given back, and their names would stay in the list on the disk
                List<RecoveryEntry> manifest = LoadEntriesUnlocked(dir, out ManifestReadState readState);
                foreach (string safeId in ids)
                {
                    foreach (string ext in new[] { ".kenc", ".pdf" })
                    {
                        string snapPath = Path.Combine(dir, $"{safeId}{ext}");
                        if (File.Exists(snapPath))
                        {
                            if (SafeFile.TryDeleteBool(snapPath, "Recovery")) removed++;
                        }
                    }
                }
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
                        if (SafeFile.TryDeleteBool(f, "Recovery")) removed++;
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
            string revDir = Path.Combine(Path.GetTempPath(), TempCopies.Revisions);
            try
            {
                if (Directory.Exists(revDir))
                {
                    foreach (string f in Directory.EnumerateFiles(revDir))
                    {
                        if (SafeFile.TryDeleteBool(f, "Recovery")) removed++;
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
            SafeFile.CommitTempFile(tmp, mfPath);
        }
        finally
        {
            SafeFile.TryDelete(tmp, "Recovery");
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
        using SafeHGlobalBuffer inBuf = SafeHGlobalBuffer.FromBytes(plain);
        using SafeHGlobalBuffer entBuf = SafeHGlobalBuffer.FromBytes(EntropyBytes);
        var outBlob = default(DATA_BLOB);
        try
        {
            var inBlob = new DATA_BLOB { cbData = plain.Length, pbData = inBuf.Pointer };
            var entBlob = new DATA_BLOB { cbData = EntropyBytes.Length, pbData = entBuf.Pointer };
            if (!CryptProtectData(ref inBlob, "KoraKagaz Recovery", ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                throw new InvalidOperationException($"Windows DPAPI encryption failed (Win32 error {Marshal.GetLastWin32Error()}).");
            if (outBlob.pbData != IntPtr.Zero) NativeResourceTracker.OnDpapiBlobAcquire();
            byte[] cipher = new byte[outBlob.cbData]; Marshal.Copy(outBlob.pbData, cipher, 0, cipher.Length); return cipher;
        }
        finally { if (outBlob.pbData != IntPtr.Zero) { LocalFree(outBlob.pbData); NativeResourceTracker.OnDpapiBlobRelease(); } }
    }

    private static byte[] DpapiUnprotect(byte[] buffer, int offset, int length)
    {
        using SafeHGlobalBuffer inBuf = SafeHGlobalBuffer.FromBytes(buffer, offset, length);
        using SafeHGlobalBuffer entBuf = SafeHGlobalBuffer.FromBytes(EntropyBytes);
        var outBlob = default(DATA_BLOB);
        try
        {
            var inBlob = new DATA_BLOB { cbData = length, pbData = inBuf.Pointer };
            var entBlob = new DATA_BLOB { cbData = EntropyBytes.Length, pbData = entBuf.Pointer };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                throw new InvalidOperationException($"Windows DPAPI decryption failed (Win32 error {Marshal.GetLastWin32Error()}).");
            if (outBlob.pbData != IntPtr.Zero) NativeResourceTracker.OnDpapiBlobAcquire();
            byte[] plain = new byte[outBlob.cbData]; Marshal.Copy(outBlob.pbData, plain, 0, plain.Length); return plain;
        }
        finally { if (outBlob.pbData != IntPtr.Zero) { LocalFree(outBlob.pbData); NativeResourceTracker.OnDpapiBlobRelease(); } }
    }
}
