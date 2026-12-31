using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace KoraKagaz;

/// <summary>
/// Per-session DPAPI-encrypted disk spillover store for older Undo/Redo PDF revisions.
/// Keeps recent revisions hot in RAM for instant Ctrl+Z while spilling older snapshots
/// of heavy PDFs (50-250 MB) to user-scoped encrypted temp files, deterministically wiped
/// on tab close, history clear, process exit, and stale-session startup sweep.
/// </summary>
public static class UndoSpillStore
{
    private static readonly object SyncRoot = new();
    private static readonly byte[] MagicHeader = Encoding.ASCII.GetBytes("KORAKAGAZ_UNDO_v1\0");
    private static readonly byte[] EntropyBytes = Encoding.UTF8.GetBytes("KoraKagaz.LocalUndoSpill.v1");
    private static readonly string BaseDir = AppDataPaths.GetPath("undo_spill");
    private static readonly string SessionDirName = $"pid_{Environment.ProcessId}_{Guid.NewGuid():N}";
    private static readonly string SessionDir = Path.Combine(BaseDir, SessionDirName);
    private static long _sequence;

    /// <summary>Encrypts a PDF revision snapshot with Windows DPAPI and writes it atomically to a per-session spill file.</summary>
    public static string WriteSpill(string tabKey, byte[] plainPdfBytes, string? customBaseDir = null)
    {
        ArgumentNullException.ThrowIfNull(plainPdfBytes);
        if (plainPdfBytes.Length == 0)
            throw new ArgumentException("Cannot spill an empty revision.", nameof(plainPdfBytes));

        string dir = string.IsNullOrWhiteSpace(customBaseDir) ? SessionDir : customBaseDir;
        string safeTab = SanitizeKey(tabKey);
        long seq = Interlocked.Increment(ref _sequence);
        string finalPath = Path.Combine(dir, $"{safeTab}_{seq:D6}.kundo");
        byte[] cipher = DpapiProtect(plainPdfBytes);
        byte[] payload = new byte[MagicHeader.Length + cipher.Length];
        Buffer.BlockCopy(MagicHeader, 0, payload, 0, MagicHeader.Length);
        Buffer.BlockCopy(cipher, 0, payload, MagicHeader.Length, cipher.Length);
        SafeFile.WriteBytes(finalPath, payload);
        return finalPath;
    }

    /// <summary>Decrypts and returns a previously spilled PDF revision snapshot.</summary>
    public static byte[] ReadSpill(string spillPath)
    {
        if (string.IsNullOrWhiteSpace(spillPath) || !File.Exists(spillPath))
            throw new FileNotFoundException("Spilled undo revision file is no longer available on disk.", spillPath);

        byte[] raw = File.ReadAllBytes(spillPath);
        if (raw.Length <= MagicHeader.Length || !raw.AsSpan(0, MagicHeader.Length).SequenceEqual(MagicHeader))
            throw new InvalidDataException("Spilled undo revision header is corrupted or invalid.");

        return DpapiUnprotect(raw, MagicHeader.Length, raw.Length - MagicHeader.Length);
    }

    /// <summary>Best-effort deterministic deletion of a single spill file.</summary>
    public static void DeleteSpill(string? spillPath)
    {
        if (string.IsNullOrWhiteSpace(spillPath)) return;
        SafeFile.TryDelete(spillPath, "History");
    }

    /// <summary>Removes orphaned spill directories left behind by previously crashed KoraKagaz processes.</summary>
    public static int PurgeStaleSessions(string? customBaseDir = null)
    {
        string root = string.IsNullOrWhiteSpace(customBaseDir) ? BaseDir : customBaseDir;
        if (!Directory.Exists(root)) return 0;

        int removedDirs = 0;
        lock (SyncRoot)
        {
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(root))
                {
                    string name = Path.GetFileName(dir);
                    if (string.Equals(name, SessionDirName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (TryExtractPid(name, out int pid) && IsProcessAlive(pid))
                        continue;

                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        removedDirs++;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("History", $"Could not purge stale undo spill directory '{name}'", ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("History", "Stale undo spill sweep skipped", ex.Message);
            }
        }
        return removedDirs;
    }

    /// <summary>Deletes the active process's undo spill directory cleanly on application exit.</summary>
    public static void Shutdown()
    {
        lock (SyncRoot)
        {
            try
            {
                if (Directory.Exists(SessionDir))
                    Directory.Delete(SessionDir, recursive: true);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("History", "Could not delete session undo spill directory on exit", ex.Message);
            }
        }
    }

    private static string SanitizeKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "tab";
        var sb = new StringBuilder(Math.Min(key.Length, 24));
        foreach (char c in key)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(c);
            if (sb.Length >= 24) break;
        }
        return sb.Length > 0 ? sb.ToString() : "tab";
    }

    private static bool TryExtractPid(string folderName, out int pid)
    {
        pid = 0;
        if (!folderName.StartsWith("pid_", StringComparison.OrdinalIgnoreCase))
            return false;
        int nextUnderscore = folderName.IndexOf('_', 4);
        if (nextUnderscore <= 4) return false;
        return int.TryParse(folderName.AsSpan(4, nextUnderscore - 4), out pid) && pid > 0;
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid == Environment.ProcessId) return true;
        try
        {
            using Process p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("History", $"Process probe for PID {pid} inconclusive", ex.Message);
            return true;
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
            if (!CryptProtectData(ref inBlob, "KoraKagaz Undo Spill", ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                throw new InvalidOperationException($"Windows DPAPI undo spill encryption failed (Win32 error {Marshal.GetLastWin32Error()}).");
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
                throw new InvalidOperationException($"Windows DPAPI undo spill decryption failed (Win32 error {Marshal.GetLastWin32Error()}).");
            if (outBlob.pbData != IntPtr.Zero) NativeResourceTracker.OnDpapiBlobAcquire();
            byte[] plain = new byte[outBlob.cbData]; Marshal.Copy(outBlob.pbData, plain, 0, plain.Length); return plain;
        }
        finally { if (outBlob.pbData != IntPtr.Zero) { LocalFree(outBlob.pbData); NativeResourceTracker.OnDpapiBlobRelease(); } }
    }
}
