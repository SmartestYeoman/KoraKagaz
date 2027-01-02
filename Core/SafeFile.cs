using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace KoraKagaz;

internal enum SafeFileFaultPoint
{
    None = 0,
    MidWrite = 1,
    PostFlushPreValidate = 2,
    PreCommit = 3
}

/// <summary>
/// Unified atomic file-write and integrity engine for KoraKagaz:
/// same-directory temp staging + WriteThrough + Flush(flushToDisk: true),
/// optional dual PDFium + native QPDF validation before commit, atomic File.Replace
/// with .bak and retry/fallback for locked files, OneDrive placeholders, SMB/UNC shares,
/// disk-full detection, read-only enforcement, and \\?\ extended long-path support.
/// </summary>
public static class SafeFile
{
    private const int HrSharingViolation = unchecked((int)0x80070020);
    private const int HrLockViolation = unchecked((int)0x80070021);
    private const int HrDiskFull = unchecked((int)0x80070070);
    private const int HrHandleDiskFull = unchecked((int)0x80070027);
    private const int HrAccessDenied = unchecked((int)0x80070005);
    private const int HrUnableToRemoveReplaced = unchecked((int)0x80070497);
    private const int HrUnableToMoveReplacement = unchecked((int)0x80070498);
    private const int HrUnableToMoveReplacement2 = unchecked((int)0x80070499);
    private const int HrNotSameDevice = unchecked((int)0x80070011);
    private const int HrInvalidFunction = unchecked((int)0x80070001);

    private const int FileAttrRecallOnOpen = 0x00040000;
    private const int FileAttrRecallOnDataAccess = 0x00400000;

    [ThreadStatic]
    internal static Action<SafeFileFaultPoint, string>? TestFaultHook = null;
    /// <summary>The same for work on every thread, as the tools do it.</summary>
    internal static Action<SafeFileFaultPoint, string>? TestFaultHookEverywhere = null;
    private static void Fault(SafeFileFaultPoint point, string path) => (TestFaultHook ?? TestFaultHookEverywhere)?.Invoke(point, path);

    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("File path cannot be empty.", nameof(path));
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path;

        string full = Path.GetFullPath(path);
        if (full.Length < 220)
            return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + full[2..]
            : @"\\?\" + full;
    }

    public static string DisplayPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path[4..];
        return path;
    }

    /// <summary>
    /// Paths in a folder where nothing is yet. Tools that write several files into a chosen folder never ask about each one, so they must never write over
    /// what is there: an earlier result, or even an original. Files of one set get the same number: "a_part1 (2).pdf", "a_part2 (2).pdf".
    /// </summary>
    internal static string[] FreePaths(string folder, IReadOnlyList<string> names)
    {
        for (int n = 1; ; n++)
        {
            string[] paths = [.. names.Select(name => Path.Combine(folder, n == 1 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}"))];
            if (!paths.Any(p => File.Exists(p) || Directory.Exists(p))) return paths;
        }
    }

    internal static string FreePath(string folder, string name) => FreePaths(folder, [name])[0];

    public static string CreateTempPath(string targetPath, long estimatedSizeBytes = 0)
    {
        string normTarget = NormalizePath(targetPath);
        string display = DisplayPath(normTarget);
        EnsureTargetWritableAndHasSpace(normTarget, display, estimatedSizeBytes);

        string? dir = Path.GetDirectoryName(normTarget);
        if (string.IsNullOrEmpty(dir)) dir = NormalizePath(Directory.GetCurrentDirectory());
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) when (FolderTrouble(ex, Path.Combine(dir, "x")) is { } why) { throw new IOException(why, ex); }

        string fileName = Path.GetFileName(normTarget);
        if (fileName.Length > 200) fileName = fileName[..200];
        string token = Guid.NewGuid().ToString("N")[..12];
        return NormalizePath(Path.Combine(dir, $".{fileName}.tmp-{token}.tmp"));
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> s_unread = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The app could not read a file in which it keeps something, and works with defaults. The next write would put those over what the user had,
    /// so the file is copied aside first.
    /// </summary>
    internal static void NotRead(string filePath) => s_unread[NormalizePath(filePath)] = true;

    private static void KeepWhatWasNotRead(string target)
    {
        if (s_unread.IsEmpty || !s_unread.ContainsKey(target)) return;
        if (File.Exists(target))
        {
            string kept = $"{target}.not-read-{DateTime.Now:yyyyMMddHHmmssfff}.bak";
            CopyBackup(target, kept);
            AppLogger.Warn("File", $"{Path.GetFileName(target)} could not be read before. It was kept as {Path.GetFileName(kept)}.");
        }
        s_unread.TryRemove(target, out _);
    }

    public static void WriteBytes(string filePath, byte[] bytes, bool createBackup = false, bool allowEmpty = false)
    {
        if (bytes is null) throw new ArgumentNullException(nameof(bytes));
        if (!allowEmpty && bytes.Length == 0)
            throw new ArgumentException("Refusing to overwrite a file with empty content.", nameof(bytes));

        string normTarget = NormalizePath(filePath);
        KeepWhatWasNotRead(normTarget);
        string tmp = CreateTempPath(normTarget, bytes.LongLength);
        try
        {
            WriteBytesToTemp(tmp, bytes);
            Fault(SafeFileFaultPoint.PostFlushPreValidate, tmp);
            CommitTempFile(tmp, normTarget, createBackup: createBackup, validatePdf: false, allowEmpty: allowEmpty);
        }
        finally { TryDelete(tmp, "File"); }
    }

    public static void WritePdfBytes(
        string filePath,
        byte[] pdfBytes,
        bool createBackup = false,
        string? password = null,
        int? expectedPageCount = null)
    {
        if (pdfBytes is null || pdfBytes.Length == 0)
            throw new ArgumentException("Refusing to overwrite a PDF file with empty content.", nameof(pdfBytes));

        string normTarget = NormalizePath(filePath);
        string tmp = CreateTempPath(normTarget, pdfBytes.LongLength);
        try
        {
            WriteBytesToTemp(tmp, pdfBytes);
            Fault(SafeFileFaultPoint.PostFlushPreValidate, tmp);
            if (!File.ReadAllBytes(tmp).AsSpan().SequenceEqual(pdfBytes))
                throw new IOException($"The data written for '{DisplayPath(normTarget)}' does not match the document. The original file was not modified. Check the drive, or save to a different location.");
            CommitTempFile(tmp, normTarget, createBackup, validatePdf: true, password, expectedPageCount, allowEmpty: false);
        }
        finally { TryDelete(tmp, "File"); }
    }

    public static void WriteText(
        string filePath,
        string content,
        Encoding? encoding = null,
        bool createBackup = false,
        bool allowEmpty = true)
    {
        encoding ??= new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        byte[] preamble = encoding.GetPreamble();
        byte[] body = encoding.GetBytes(content ?? string.Empty);
        byte[] payload = preamble.Length == 0 ? body : [.. preamble, .. body];
        WriteBytes(filePath, payload, createBackup: createBackup, allowEmpty: allowEmpty);
    }

    public static Task WriteTextAsync(
        string filePath,
        string content,
        Encoding? encoding = null,
        bool createBackup = false,
        bool allowEmpty = true,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            WriteText(filePath, content, encoding, createBackup, allowEmpty);
        }, ct);
    }

    public static void WriteViaTemp(
        string filePath,
        Action<string> writeTempFile,
        bool createBackup = false,
        bool validatePdf = false,
        string? password = null,
        int? expectedPageCount = null,
        bool allowEmpty = false)
    {
        ArgumentNullException.ThrowIfNull(writeTempFile);
        string normTarget = NormalizePath(filePath);
        string tmp = CreateTempPath(normTarget);
        try
        {
            try { writeTempFile(tmp); }
            catch (Exception ex) when (!File.Exists(tmp) && FolderTrouble(ex, tmp) is { } why) { throw new IOException(why, ex); }
            Fault(SafeFileFaultPoint.PostFlushPreValidate, tmp);
            CommitTempFile(tmp, normTarget, createBackup, validatePdf, password, expectedPageCount, allowEmpty);
        }
        finally { TryDelete(tmp, "File"); }
    }

    public static void CommitTempFile(
        string tempPath,
        string targetPath,
        bool createBackup = false,
        bool validatePdf = false,
        string? password = null,
        int? expectedPageCount = null,
        bool allowEmpty = false)
    {
        string normTmp = NormalizePath(tempPath);
        string normTarget = NormalizePath(targetPath);
        string display = DisplayPath(normTarget);

        try
        {
            var info = new FileInfo(normTmp);
            if (!info.Exists)
                throw new FileNotFoundException($"Staged temporary file missing before commit for '{display}'.", normTmp);
            if (!allowEmpty && info.Length == 0)
                throw new InvalidDataException($"Refusing to commit an empty file to '{display}'.");

            FlushFileToDisk(normTmp);

            if (validatePdf)
                ValidatePdfOnDisk(normTmp, display, password, expectedPageCount);

            EnsureTargetWritableAndHasSpace(normTarget, display, 0);
            Fault(SafeFileFaultPoint.PreCommit, normTmp);
            SwapIntoPlace(normTmp, normTarget, display, createBackup);
            RemoveAbandonedTempFiles(normTarget);
        }
        catch (Exception ex) when (IsDiskFull(ex))
        {
            throw new IOException(
                $"Not enough disk space to save '{display}'. Free up space on the destination drive or choose a different location.", ex);
        }
    }

    /// <summary>
    /// A save that was killed (power cut, Task Manager) leaves its half-written copy beside the document. The next good save of the same
    /// document removes it. Only our own exact name pattern is touched, and nothing younger than ten minutes, because another window may be saving.
    /// </summary>
    private static void RemoveAbandonedTempFiles(string normTarget)
    {
        try
        {
            string? dir = Path.GetDirectoryName(normTarget);
            string name = Path.GetFileName(normTarget);
            if (name.Length > 200) name = name[..200];
            if (string.IsNullOrEmpty(dir)) return;
            foreach (string f in Directory.EnumerateFiles(dir, $".{name}.tmp-????????????.tmp"))
            {
                string token = Path.GetFileName(f)[(name.Length + 6)..^4];
                if (token.Length == 12 && token.All(char.IsAsciiHexDigitLower) && File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddMinutes(-10))
                    TryDelete(f);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogger.Warn("File", "Could not look for abandoned temporary files", ex.Message);
        }
    }

    public static void TryDelete(string? path, string logCategory = "File") => _ = TryDeleteBool(path, logCategory);

    public static bool TryDeleteBool(string? path, string logCategory = "File")
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string norm = NormalizePath(path);
            if (!File.Exists(norm)) return false;
            File.Delete(norm);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn(logCategory, $"Best-effort cleanup could not delete '{DisplayPath(path)}'", ex.Message);
            return false;
        }
    }

    public static void CopyBackup(string sourcePath, string backupPath, bool overwrite = false)
    {
        string normSrc = NormalizePath(sourcePath);
        string normDst = NormalizePath(backupPath);
        string? dir = Path.GetDirectoryName(normDst);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.Copy(normSrc, normDst, overwrite);
    }

    public static void ValidatePdfOnDisk(
        string filePath,
        string? displayName = null,
        string? password = null,
        int? expectedPageCount = null)
    {
        string normPath = NormalizePath(filePath);
        string label = displayName ?? DisplayPath(normPath);

        byte[] diskBytes = File.ReadAllBytes(normPath);
        if (diskBytes.Length < 64)
            throw new InvalidDataException($"Saved PDF '{label}' failed integrity validation: output is truncated ({diskBytes.Length} bytes).");
        if (!HasPdfHeader(diskBytes))
            throw new InvalidDataException($"Saved PDF '{label}' failed integrity validation: missing %PDF- header.");
        if (!HasEofMarker(diskBytes))
            throw new InvalidDataException($"Saved PDF '{label}' failed integrity validation: missing %%EOF trailer.");

        PdfiumLifetime.Initialize();
        int pdfiumPages = -1;
        bool pdfiumPasswordBlocked = false;

        lock (PdfiumNative.SyncRoot)
        {
            GCHandle pin = GCHandle.Alloc(diskBytes, GCHandleType.Pinned);
            IntPtr doc = IntPtr.Zero;
            try
            {
                doc = PdfiumNative.FPDF_LoadMemDocument(pin.AddrOfPinnedObject(), diskBytes.Length, password);
                if (doc == IntPtr.Zero)
                {
                    uint err = PdfiumNative.FPDF_GetLastError();
                    if (err == 4 && string.IsNullOrEmpty(password))
                    {
                        pdfiumPasswordBlocked = true;
                    }
                    else
                    {
                        throw new InvalidDataException(
                            $"Saved PDF '{label}' failed PDFium verification (error code {err}). The original file was not modified.");
                    }
                }
                else
                {
                    pdfiumPages = PdfiumNative.FPDF_GetPageCount(doc);
                    if (pdfiumPages <= 0)
                        throw new InvalidDataException($"Saved PDF '{label}' failed PDFium verification: document contains 0 pages.");
                    if (expectedPageCount.HasValue && pdfiumPages != expectedPageCount.Value)
                        throw new InvalidDataException(
                            $"Saved PDF '{label}' failed integrity verification: expected {Words.N(expectedPageCount.Value, "page")}, got {pdfiumPages}.");

                    IntPtr p0 = PdfiumNative.FPDF_LoadPage(doc, 0);
                    if (p0 == IntPtr.Zero)
                        throw new InvalidDataException($"Saved PDF '{label}' failed PDFium verification: page 1 could not be loaded.");
                    PdfiumNative.FPDF_ClosePage(p0);
                }
            }
            finally
            {
                if (doc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(doc);
                if (pin.IsAllocated) pin.Free();
            }
        }

        if (QpdfNativeOptimizer.TryValidateStructure(diskBytes, password, out int qpdfPages, out string? qpdfError, out bool qpdfPasswordBlocked))
        {
            if (qpdfPasswordBlocked && pdfiumPasswordBlocked && string.IsNullOrEmpty(password))
                return;
            if (!string.IsNullOrEmpty(qpdfError))
                throw new InvalidDataException($"Saved PDF '{label}' failed QPDF structural verification ({qpdfError}). The original file was not modified.");
            if (qpdfPages <= 0)
                throw new InvalidDataException($"Saved PDF '{label}' failed QPDF structural verification: document contains 0 pages.");
            if (pdfiumPages > 0 && qpdfPages != pdfiumPages)
                throw new InvalidDataException($"Saved PDF '{label}' failed consistency check: PDFium={pdfiumPages} vs QPDF={qpdfPages} pages.");
            if (expectedPageCount.HasValue && qpdfPages != expectedPageCount.Value)
                throw new InvalidDataException($"Saved PDF '{label}' failed QPDF page-count check: expected {expectedPageCount.Value}, got {qpdfPages}.");
        }
    }

    internal static bool LooksLikePdf(string filePath, ReadOnlySpan<byte> payload)
        => filePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || (payload.Length >= 5 && HasPdfHeader(payload));

    /// <summary>What is wrong with the folder, in plain words: Windows names our temporary file, which nobody knows.</summary>
    private static string? FolderTrouble(Exception ex, string normTmp)
    {
        string folder = Path.GetDirectoryName(DisplayPath(normTmp)) ?? "";
        return ex switch
        {
            UnauthorizedAccessException => $"Windows does not allow saving in the folder '{folder}'. Choose another folder, such as Documents.",
            DirectoryNotFoundException or DriveNotFoundException => $"The folder '{folder}' is not there any more. If it is on a USB stick or a network drive, connect it again, or choose another folder.",
            _ => null
        };
    }

    private static void WriteBytesToTemp(string normTmp, byte[] bytes)
    {
        try
        {
            using var fs = new FileStream(normTmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough);
            var hook = TestFaultHook;
            if (hook is not null && bytes.Length > 1)
            {
                int half = bytes.Length / 2;
                fs.Write(bytes, 0, half);
                fs.Flush(flushToDisk: true);
                hook.Invoke(SafeFileFaultPoint.MidWrite, normTmp);
                fs.Write(bytes, half, bytes.Length - half);
            }
            else
            {
                fs.Write(bytes, 0, bytes.Length);
                hook?.Invoke(SafeFileFaultPoint.MidWrite, normTmp);
            }
            fs.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (IsDiskFull(ex))
        {
            throw new IOException($"Not enough disk space in '{Path.GetDirectoryName(DisplayPath(normTmp))}'. Free up space and try again.", ex);
        }
        catch (Exception ex) when (FolderTrouble(ex, normTmp) is { } why) { throw new IOException(why, ex); }
    }

    private static void FlushFileToDisk(string normPath)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var fs = new FileStream(normPath, FileMode.Open, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
                fs.Flush(flushToDisk: true);
                return;
            }
            catch (Exception ex) when (attempt == 0 && ex is IOException or UnauthorizedAccessException)
            {
                // One retry: antivirus or the indexer often holds a new file for a moment. The second failure propagates.
                Thread.Sleep(35);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("File", $"Deferred FlushFileToDisk skipped for '{DisplayPath(normPath)}'", ex.Message);
                return;
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    /// <summary>Null when a save could replace this file now. Only asks Windows for the right to do so, and changes nothing.</summary>
    public static string? WhyNotReplaceable(string path)
    {
        const uint Delete = 0x00010000, GenericRead = 0x80000000, ShareAll = 7, OpenExisting = 3;
        string norm = NormalizePath(path), name = Path.GetFileName(path);
        if (!File.Exists(norm) || IsCloudPlaceholder(norm)) return null;
        if ((File.GetAttributes(norm) & FileAttributes.ReadOnly) != 0)
            return $"\"{name}\" is write-protected, so it cannot be replaced. Choose another name.";
        using var handle = CreateFileW(norm, Delete | GenericRead, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        return handle.IsInvalid && Marshal.GetLastWin32Error() is 32 or 33
            ? $"\"{name}\" is open in another program, so it cannot be replaced. Close it there, or choose another name."
            : null;
    }

    private static void EnsureTargetWritableAndHasSpace(string normTarget, string display, long estimatedSizeBytes)
    {
        if (File.Exists(normTarget) && (File.GetAttributes(normTarget) & FileAttributes.ReadOnly) != 0)
            throw new UnauthorizedAccessException(
                $"Cannot overwrite read-only file '{display}'. Clear the Read-Only attribute in File Properties or use Save As to save a copy.");

        if (estimatedSizeBytes <= 0 || IsUncPath(display)) return;
        try
        {
            string? root = Path.GetPathRoot(display);
            if (!string.IsNullOrEmpty(root) && root.Length >= 2 && root[1] == ':')
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady && drive.DriveType != DriveType.Network)
                {
                    long needed = estimatedSizeBytes + 65536;
                    if (drive.AvailableFreeSpace < needed)
                        throw new IOException(
                            $"Not enough free disk space on drive {root} to save '{display}' (need {FormatSize(needed)}, available {FormatSize(drive.AvailableFreeSpace)}).",
                            HrDiskFull);
                }
            }
        }
        catch (IOException) { throw; }
        catch (Exception ex) { AppLogger.Warn("File", $"Free-space pre-check skipped for '{display}'", ex.Message); }
    }

    private static void SwapIntoPlace(string normTmp, string normTarget, string display, bool createBackup)
    {
        bool isNetwork = IsNetworkLocation(display);
        bool isCloud = IsCloudPlaceholder(normTarget);
        int maxAttempts = (isNetwork || isCloud) ? 5 : 4;
        int[] delaysMs = [35, 85, 175, 320, 500];

        Exception? lastErr = null;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                if (File.Exists(normTarget))
                {
                    if (createBackup)
                    {
                        string normBak = NormalizePath(display + ".bak");
                        try
                        {
                            File.Replace(normTmp, normTarget, normBak, ignoreMetadataErrors: true);
                            AppLogger.Info("File", $"Atomically replaced '{display}' (backup -> '{DisplayPath(normBak)}')");
                            return;
                        }
                        catch (Exception repEx) when (IsReplaceFallbackable(repEx, isNetwork, isCloud))
                        {
                            AppLogger.Warn("File", $"File.Replace fallback triggered for '{display}'", repEx.Message);
                            StageBackupBestEffort(normTarget, normBak, display);
                            File.Move(normTmp, normTarget, overwrite: true);
                            return;
                        }
                    }
                    else
                    {
                        try
                        {
                            File.Replace(normTmp, normTarget, destinationBackupFileName: null, ignoreMetadataErrors: true);
                            return;
                        }
                        catch (Exception repEx) when (IsReplaceFallbackable(repEx, isNetwork, isCloud))
                        {
                            AppLogger.Warn("File", $"File.Replace fallback triggered for '{display}'", repEx.Message);
                            File.Move(normTmp, normTarget, overwrite: true);
                            return;
                        }
                    }
                }
                else
                {
                    File.Move(normTmp, normTarget, overwrite: true);
                    return;
                }
            }
            catch (Exception ex) when (IsSharingOrLock(ex) || (isCloud && ex.HResult == HrAccessDenied))
            {
                lastErr = ex;
                if (attempt < maxAttempts - 1) { Thread.Sleep(delaysMs[Math.Min(attempt, delaysMs.Length - 1)]); continue; }
                break;
            }
            catch (UnauthorizedAccessException)
            {
                if (File.Exists(normTarget) && (File.GetAttributes(normTarget) & FileAttributes.ReadOnly) != 0)
                    throw new UnauthorizedAccessException(
                        $"Cannot overwrite read-only file '{display}'. Clear the Read-Only attribute in File Properties or use Save As to save a copy.");
                throw;
            }
        }

        if (lastErr is not null)
        {
            string hint = isCloud
                ? "It may be mid-sync with OneDrive/cloud storage or open in another program."
                : isNetwork
                    ? "Another user or process on the network share may have it open."
                    : "It is currently open or locked by another program (such as a PDF viewer, Explorer preview pane, or cloud sync).";
            throw new IOException(
                $"Cannot save '{display}' because the file is locked. {hint} Close the other program and retry, or use Save As to save a copy.",
                lastErr);
        }
    }

    private static void StageBackupBestEffort(string normTarget, string normBak, string display)
    {
        string bakTmp = CreateTempPath(normBak);
        try
        {
            File.Copy(normTarget, bakTmp, overwrite: true);
            File.Move(bakTmp, normBak, overwrite: true);
            AppLogger.Info("File", $"Created safety backup '{DisplayPath(normBak)}'");
        }
        catch (Exception ex) { AppLogger.Warn("File", $"Pre-overwrite backup skipped for '{display}'", ex.Message); }
        finally { TryDelete(bakTmp, "File"); }
    }

    private static bool IsReplaceFallbackable(Exception ex, bool isNetwork, bool isCloud)
    {
        if (ex is PlatformNotSupportedException) return true;
        int hr = ex.HResult;
        if (hr is HrNotSameDevice or HrInvalidFunction or HrUnableToRemoveReplaced or HrUnableToMoveReplacement or HrUnableToMoveReplacement2)
            return true;
        return (isNetwork || isCloud) && ex is IOException && !IsSharingOrLock(ex) && !IsDiskFull(ex);
    }

    private static bool IsSharingOrLock(Exception ex) => ex.HResult is HrSharingViolation or HrLockViolation;
    private static bool IsDiskFull(Exception ex) => ex.HResult is HrDiskFull or HrHandleDiskFull;
    private static bool IsUncPath(string p) => p.StartsWith(@"\\", StringComparison.Ordinal);

    private static bool IsNetworkLocation(string displayPath)
    {
        if (IsUncPath(displayPath)) return true;
        try
        {
            string? r = Path.GetPathRoot(displayPath);
            if (!string.IsNullOrEmpty(r) && r.Length >= 2 && r[1] == ':')
                return new DriveInfo(r).DriveType == DriveType.Network;
        }
        catch (Exception) { /* Drive probe unavailable */ }
        return false;
    }

    private static bool IsCloudPlaceholder(string normTarget)
    {
        try
        {
            if (!File.Exists(normTarget)) return false;
            int raw = (int)File.GetAttributes(normTarget);
            return (raw & (FileAttrRecallOnOpen | FileAttrRecallOnDataAccess | (int)FileAttributes.Offline | (int)FileAttributes.ReparsePoint)) != 0;
        }
        catch (Exception) { /* Attribute probe only: treat as a normal local file. */ return false; }
    }

    private static bool HasPdfHeader(ReadOnlySpan<byte> data)
    {
        int limit = Math.Min(data.Length - 5, 1024);
        for (int i = 0; i <= limit; i++)
            if (data[i] == (byte)'%' && data[i + 1] == (byte)'P' && data[i + 2] == (byte)'D' && data[i + 3] == (byte)'F' && data[i + 4] == (byte)'-')
                return true;
        return false;
    }

    private static bool HasEofMarker(ReadOnlySpan<byte> data)
    {
        int start = Math.Max(0, data.Length - 4096);
        return data[start..].IndexOf("%%EOF"u8) >= 0;
    }

    private static string FormatSize(long bytes)
        => bytes < 1024 ? $"{bytes} B" : bytes < 1024L * 1024 ? $"{bytes / 1024.0:F1} KB" : $"{bytes / (1024.0 * 1024.0):F1} MB";
}
