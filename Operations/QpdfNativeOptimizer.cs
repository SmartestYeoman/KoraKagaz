using System.Text;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KoraKagaz;

/// <summary>
/// Native in-memory wrapper over QPDF 11.9 (qpdf29.dll, Apache-2.0) for true lossless PDF
/// structural compaction: PDF 1.5+ Object Streams, XRef Streams, Flate stream compression,
/// and unreferenced/orphaned object garbage collection while preserving bookmarks, AcroForms,
/// links, annotations, and vector content 100% intact.
/// </summary>
internal static class QpdfNativeOptimizer
{
    private const string Dll = "qpdf29";
    internal static readonly object QpdfSyncRoot = new();

    // qpdf_object_stream_e
    private const int QPDF_O_DISABLE = 0;
    private const int QPDF_O_PRESERVE = 1;
    private const int QPDF_S_PRESERVE = 1;
    private const int QPDF_O_GENERATE = 2;

    // qpdf_stream_data_e
    private const int QPDF_S_COMPRESS = 2;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr qpdf_get_qpdf_version();

    [DllImport(Dll, EntryPoint = "qpdf_init", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr qpdf_init_raw();

    [DllImport(Dll, EntryPoint = "qpdf_cleanup", CallingConvention = CallingConvention.Cdecl)]
    private static extern void qpdf_cleanup_raw(ref IntPtr qpdf);

    private static IntPtr qpdf_init() { IntPtr h = qpdf_init_raw(); if (h != IntPtr.Zero) NativeResourceTracker.OnQpdfAcquire(); return h; }
    private static void qpdf_cleanup(ref IntPtr qpdf) { if (qpdf == IntPtr.Zero) return; qpdf_cleanup_raw(ref qpdf); NativeResourceTracker.OnQpdfRelease(); }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int qpdf_is_encrypted(IntPtr qpdf);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void qpdf_set_preserve_encryption(IntPtr qpdf, int value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void qpdf_silence_errors(IntPtr qpdf);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void qpdf_set_suppress_warnings(IntPtr qpdf, int value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int qpdf_read_memory(
        IntPtr qpdf,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string description,
        IntPtr buffer,
        ulong size,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string password);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int qpdf_init_write_memory(IntPtr qpdf);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void qpdf_set_object_stream_mode(IntPtr qpdf, int mode);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void qpdf_set_stream_data_mode(IntPtr qpdf, int mode);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void qpdf_set_compress_streams(IntPtr qpdf, int value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void qpdf_set_preserve_unreferenced_objects(IntPtr qpdf, int value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void qpdf_set_linearization(IntPtr qpdf, int value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int qpdf_write(IntPtr qpdf);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint qpdf_get_buffer_length(IntPtr qpdf);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr qpdf_get_buffer(IntPtr qpdf);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int qpdf_has_error(IntPtr qpdf);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr qpdf_get_error_full_text(IntPtr qpdf, IntPtr error);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr qpdf_get_error(IntPtr qpdf);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int qpdf_get_num_pages(IntPtr qpdf);


    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void qpdf_set_attempt_recovery(IntPtr qpdf, int value);

    /// <summary>Returns the live native QPDF library version (e.g., "11.9.1") or null if qpdf29.dll / MinGW runtimes cannot load.</summary>
    public static string? GetNativeVersion()
    {
        try
        {
            IntPtr ptr = qpdf_get_qpdf_version();
            return ptr != IntPtr.Zero ? Marshal.PtrToStringUTF8(ptr) : null;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("QPDF", "qpdf_get_qpdf_version unavailable", ex.Message);
            return null;
        }
    }

    /// <summary>Runs a fast real in-memory QPDF compaction round-trip to prove qpdf29.dll and its MinGW runtimes load and execute cleanly.</summary>
    public static bool VerifyNativeSelfTest(out string detail)
    {
        string? ver = GetNativeVersion();
        if (string.IsNullOrWhiteSpace(ver))
        {
            detail = "qpdf29.dll or MinGW runtime DLLs failed to load.";
            return false;
        }

        const string tinyPdf =
            "%PDF-1.4\n" +
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n" +
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n" +
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>\nendobj\n" +
            "xref\n0 4\n0000000000 65535 f \n0000000009 00000 n \n0000000058 00000 n \n0000000115 00000 n \n" +
            "trailer\n<< /Size 4 /Root 1 0 R >>\nstartxref\n183\n%%EOF\n";

        byte[]? compacted = TryOptimizeLossless(System.Text.Encoding.ASCII.GetBytes(tinyPdf));
        if (compacted is null || compacted.Length < 64 || !System.Text.Encoding.ASCII.GetString(compacted, 0, 5).Equals("%PDF-", StringComparison.Ordinal))
        {
            detail = $"QPDF v{ver} loaded, but in-memory self-test compaction failed.";
            return false;
        }

        detail = $"QPDF v{ver} verified ({compacted.Length} B output).";
        return true;
    }

    /// <summary>
    /// Writes the same document again without encryption. With <paramref name="objectStreams"/> false every object is written plainly, for reading by
    /// <see cref="PdfComposer"/>. Stream contents are taken over byte for byte. Null when the document cannot be read.
    /// </summary>
    internal static byte[]? Rewrite(byte[] pdfBytes, string? password, bool objectStreams)
    {
        lock (QpdfSyncRoot)
        {
            IntPtr handle = IntPtr.Zero; GCHandle pinned = default;
            try
            {
                handle = qpdf_init(); if (handle == IntPtr.Zero) return null;
                qpdf_silence_errors(handle); qpdf_set_suppress_warnings(handle, 1);
                pinned = GCHandle.Alloc(pdfBytes, GCHandleType.Pinned);
                int rc = qpdf_read_memory(handle, "rewrite.pdf", pinned.AddrOfPinnedObject(), (ulong)pdfBytes.LongLength, password ?? string.Empty);
                if ((rc & 2) == 0) rc = qpdf_init_write_memory(handle);
                if ((rc & 2) == 0)
                {
                    qpdf_set_stream_data_mode(handle, QPDF_S_PRESERVE);
                    qpdf_set_preserve_encryption(handle, 0);
                    qpdf_set_object_stream_mode(handle, objectStreams ? QPDF_O_GENERATE : QPDF_O_DISABLE);
                    rc = qpdf_write(handle);
                }
                nuint length = (rc & 2) == 0 ? qpdf_get_buffer_length(handle) : 0;
                IntPtr buffer = length > 0 ? qpdf_get_buffer(handle) : IntPtr.Zero;
                if (buffer == IntPtr.Zero || length > int.MaxValue)
                {
                    AppLogger.Warn("QPDF", "Rewriting the document failed", ReadLastError(handle));
                    return null;
                }
                var output = new byte[(int)length];
                Marshal.Copy(buffer, output, 0, output.Length);
                return output;
            }
            finally
            {
                if (handle != IntPtr.Zero) qpdf_cleanup(ref handle);
                if (pinned.IsAllocated) pinned.Free();
            }
        }
    }

    /// <summary>
    /// Runs QPDF lossless structural optimization in memory. Returns null if QPDF cannot
    /// process the input (e.g., missing DLL or malformed stream) so callers can fall back cleanly.
    /// Never throws on expected PDF quirks.
    /// </summary>
    public static byte[]? TryOptimizeLossless(
        byte[] pdfBytes,
        string? password = null,
        bool linearize = false)
    {
        if (pdfBytes is null || pdfBytes.Length < 64) return null;

        lock (QpdfSyncRoot)
        {
        IntPtr handle = IntPtr.Zero;
        GCHandle pinned = default;
        var sw = Stopwatch.StartNew();
        try
        {
            handle = qpdf_init();
            if (handle == IntPtr.Zero) return null;

            qpdf_silence_errors(handle);
            qpdf_set_suppress_warnings(handle, 1);

            pinned = GCHandle.Alloc(pdfBytes, GCHandleType.Pinned);
            int rc = qpdf_read_memory(
                handle,
                "memory.pdf",
                pinned.AddrOfPinnedObject(),
                (ulong)pdfBytes.LongLength,
                password ?? string.Empty);

            if ((rc & 2) != 0 || qpdf_has_error(handle) != 0)
            {
                string err = ReadLastError(handle);
                AppLogger.Warn("QPDF", "qpdf_read_memory skipped", err);
                return null;
            }

            bool wasEncrypted = qpdf_is_encrypted(handle) != 0;

            int initWr = qpdf_init_write_memory(handle);
            if ((initWr & 2) != 0 || qpdf_has_error(handle) != 0)
                return null;

            qpdf_set_object_stream_mode(handle, QPDF_O_GENERATE);
            // Note: in QPDF, qpdf_set_stream_data_mode(COMPRESS) internally resets preserve_encryption to false.
            // On encrypted PDFs, use qpdf_set_compress_streams(1) + preserve_encryption(1) to keep passwords intact.
            if (!wasEncrypted)
                qpdf_set_stream_data_mode(handle, QPDF_S_COMPRESS);
            qpdf_set_compress_streams(handle, 1);
            qpdf_set_preserve_unreferenced_objects(handle, 0);
            qpdf_set_linearization(handle, linearize ? 1 : 0);
            if (wasEncrypted)
                qpdf_set_preserve_encryption(handle, 1);

            int wc = qpdf_write(handle);
            if ((wc & 2) != 0 || qpdf_has_error(handle) != 0)
            {
                string err = ReadLastError(handle);
                AppLogger.Warn("QPDF", "qpdf_write skipped", err);
                return null;
            }

            nuint outLen = qpdf_get_buffer_length(handle);
            IntPtr outPtr = qpdf_get_buffer(handle);
            if (outPtr == IntPtr.Zero || outLen < 64 || outLen > int.MaxValue)
                return null;

            byte[] output = new byte[(int)outLen];
            Marshal.Copy(outPtr, output, 0, output.Length);

            AppLogger.Info(
                "QPDF",
                $"Compacted {pdfBytes.LongLength / 1024} KB -> {output.LongLength / 1024} KB in {sw.ElapsedMilliseconds}ms");
            return output;
        }
        catch (DllNotFoundException ex)
        {
            AppLogger.Warn("QPDF", "qpdf29.dll unavailable; falling back to PDFium", ex.Message);
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("QPDF", "Native QPDF optimization skipped", ex.Message);
            return null;
        }
        finally
        {
            // qpdf_read_memory holds a non-owning pointer to the pinned input buffer until qpdf_cleanup completes.
            if (handle != IntPtr.Zero)
            {
                try { qpdf_cleanup(ref handle); }
                catch { /* best-effort native cleanup */ }
            }
            if (pinned.IsAllocated) pinned.Free();
        }
        }
    }

    /// <summary>
    /// Decrypts a password-protected or owner-locked PDF in memory using QPDF while preserving 100%
    /// of document catalog structure (/Names /Dests, /Outlines bookmarks, /AcroForm, /Annots, /GoTo links,
    /// PushButtons, and XFA) intact — unlike FPDF_ImportPagesByIndex which strips catalog-level named destinations.
    /// </summary>
    public static byte[]? TryDecryptPreservingStructure(byte[] pdfBytes, string? password = null)
    {
        if (pdfBytes is null || pdfBytes.Length < 64) return null;

        lock (QpdfSyncRoot)
        {
        IntPtr handle = IntPtr.Zero;
        GCHandle pinned = default;
        var sw = Stopwatch.StartNew();
        try
        {
            handle = qpdf_init();
            if (handle == IntPtr.Zero) return null;

            qpdf_silence_errors(handle);
            qpdf_set_suppress_warnings(handle, 1);

            pinned = GCHandle.Alloc(pdfBytes, GCHandleType.Pinned);
            int rc = qpdf_read_memory(
                handle,
                "decrypt.pdf",
                pinned.AddrOfPinnedObject(),
                (ulong)pdfBytes.LongLength,
                password ?? string.Empty);

            if ((rc & 2) != 0 || qpdf_has_error(handle) != 0)
            {
                string err = ReadLastError(handle);
                AppLogger.Warn("QPDF", "qpdf_read_memory decrypt skipped", err);
                return null;
            }

            int initWr = qpdf_init_write_memory(handle);
            if ((initWr & 2) != 0 || qpdf_has_error(handle) != 0)
                return null;

            qpdf_set_preserve_encryption(handle, 0);
            qpdf_set_object_stream_mode(handle, QPDF_O_PRESERVE);
            qpdf_set_preserve_unreferenced_objects(handle, 0);
            qpdf_set_linearization(handle, 0);

            int wc = qpdf_write(handle);
            if ((wc & 2) != 0 || qpdf_has_error(handle) != 0)
            {
                string err = ReadLastError(handle);
                AppLogger.Warn("QPDF", "qpdf_write decrypt skipped", err);
                return null;
            }

            nuint outLen = qpdf_get_buffer_length(handle);
            IntPtr outPtr = qpdf_get_buffer(handle);
            if (outPtr == IntPtr.Zero || outLen < 64 || outLen > int.MaxValue)
                return null;

            byte[] output = new byte[(int)outLen];
            Marshal.Copy(outPtr, output, 0, output.Length);
            AppLogger.Action("Security", $"Decrypted PDF (QPDF structure-preserving) in {sw.ElapsedMilliseconds}ms");
            return output;
        }
        catch (DllNotFoundException ex)
        {
            AppLogger.Warn("QPDF", "qpdf29.dll unavailable for decrypt; falling back to PDFium", ex.Message);
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("QPDF", "QPDF decrypt failed; falling back to PDFium", ex.Message);
            return null;
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                try { qpdf_cleanup(ref handle); }
                catch { /* best-effort native cleanup */ }
            }
            if (pinned.IsAllocated) pinned.Free();
        }
        }
    }

    /// <summary>
    /// Rebuilds a damaged PDF (broken cross-reference table, missing trailer, truncated tail) from the objects that are still intact.
    /// Returns null when nothing usable can be recovered. The result is validated and its first page is loaded before it is returned.
    /// </summary>
    internal static byte[]? TryRepair(byte[] pdfBytes, string? password, out int pageCount)
        => TryRepairCore(pdfBytes, password, out pageCount)
           ?? (HideCrossReferenceTable(pdfBytes) is { } hidden ? TryRepairCore(hidden, password, out pageCount) : null)
           ?? (AppendMinimalTrailer(pdfBytes) is { } patched ? TryRepairCore(patched, password, out pageCount) : null)
           ?? (pdfBytes is { Length: >= 64 } && QpdfPageTree.Mend(pdfBytes, password, out _) is { } rest ? TryRepairCore(rest, password, out pageCount) : null); // some pages are gone, the others are not

    /// <summary>
    /// A cross-reference table can be well formed and still wrong, for example with every object marked as deleted. QPDF then trusts it
    /// and finds an empty document. With the pointer to the table gone it looks for the objects themselves.
    /// </summary>
    private static byte[]? HideCrossReferenceTable(byte[] pdfBytes)
    {
        int at = pdfBytes is null ? -1 : pdfBytes.AsSpan().LastIndexOf("startxref"u8);
        if (at < 0) return null;
        byte[] copy = [.. pdfBytes!];
        for (int i = at + 9; i < copy.Length && (copy[i] is (byte)' ' or (byte)'\r' or (byte)'\n' || char.IsAsciiDigit((char)copy[i])); i++)
            if (char.IsAsciiDigit((char)copy[i])) copy[i] = (byte)'0';
        return copy;
    }

    /// <summary>
    /// A file cut off before its trailer (an incomplete download) gives QPDF nowhere to start.
    /// Point it at the last document catalog that survived; encrypted files need the lost trailer's key data, so they stay unrecoverable.
    /// </summary>
    private static byte[]? AppendMinimalTrailer(byte[] pdfBytes)
    {
        if (pdfBytes is null || pdfBytes.Length > 512 * 1024 * 1024) return null;
        string text = Encoding.Latin1.GetString(pdfBytes);
        for (int at = text.LastIndexOf("/Catalog", StringComparison.Ordinal); at > 0; at = text.LastIndexOf("/Catalog", at - 1, StringComparison.Ordinal))
        {
            int from = Math.Max(0, at - 4096);
            Match header = Regex.Match(text[from..at], @"(?<!\d)(\d{1,10})\s+(\d{1,5})\s+obj\b(?![\s\S]*\bendobj\b)", RegexOptions.RightToLeft, TimeSpan.FromSeconds(2));
            if (!header.Success) continue;
            // Without /Size the repaired file opens, but nothing that a tool makes of it can be saved
            long size = Regex.Matches(text, @"(?<!\d)(\d{1,7})\s+\d{1,5}\s+obj\b", RegexOptions.None, TimeSpan.FromSeconds(5)).Max(m => long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)) + 1;
            byte[] tail = Encoding.ASCII.GetBytes($"\ntrailer\n<< /Size {size} /Root {header.Groups[1].Value} {header.Groups[2].Value} R >>\nstartxref\n0\n%%EOF\n");
            return [.. pdfBytes, .. tail];
        }
        return null;
    }

    private static byte[]? TryRepairCore(byte[] pdfBytes, string? password, out int pageCount)
    {
        pageCount = 0;
        if (pdfBytes is null || pdfBytes.Length < 64) return null;
        byte[] output;
        lock (QpdfSyncRoot)
        {
            IntPtr handle = IntPtr.Zero; GCHandle pinned = default;
            try
            {
                handle = qpdf_init(); if (handle == IntPtr.Zero) return null;
                qpdf_silence_errors(handle); qpdf_set_suppress_warnings(handle, 1); qpdf_set_attempt_recovery(handle, 1);
                pinned = GCHandle.Alloc(pdfBytes, GCHandleType.Pinned);
                int rc = qpdf_read_memory(handle, "repair.pdf", pinned.AddrOfPinnedObject(), (ulong)pdfBytes.LongLength, password ?? string.Empty);
                if ((rc & 2) == 0) rc = qpdf_init_write_memory(handle);
                if ((rc & 2) == 0)
                {
                    qpdf_set_preserve_encryption(handle, 1);
                    qpdf_set_object_stream_mode(handle, QPDF_O_PRESERVE);
                    rc = qpdf_write(handle);
                }
                nuint outLen = (rc & 2) == 0 ? qpdf_get_buffer_length(handle) : 0;
                IntPtr outPtr = outLen > 0 ? qpdf_get_buffer(handle) : IntPtr.Zero;
                if (outPtr == IntPtr.Zero || outLen < 64 || outLen > int.MaxValue)
                {
                    AppLogger.Warn("QPDF", "PDF repair found nothing recoverable", ReadLastError(handle));
                    return null;
                }
                output = new byte[(int)outLen];
                Marshal.Copy(outPtr, output, 0, output.Length);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("QPDF", "PDF repair failed", ex.Message);
                return null;
            }
            finally
            {
                if (handle != IntPtr.Zero) qpdf_cleanup(ref handle);
                if (pinned.IsAllocated) pinned.Free();
            }
        }
        try
        {
            using PdfEngine check = PdfEngine.OpenBytes(output, "repaired.pdf", "repaired.pdf", password);
            if (check.PageCount == 0) return null;
            _ = check.RenderThumbnail(0, 32);
            pageCount = check.PageCount;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("QPDF", "Repaired PDF still does not open", ex.Message);
            return null;
        }
        return output;
    }

    /// <summary>
    /// Strict structural check: cross-reference table, trailer and page tree, with QPDF's automatic recovery switched off.
    /// Deliberately not qpdf_check_pdf: that decodes every image, which took 13 s on a 23 MB scan and refused to save
    /// documents that merely arrived with one unreadable stream.
    /// </summary>
    internal static bool TryValidateStructure(byte[] pdfBytes, string? password, out int pageCount, out string? error, out bool passwordRequired)
    {
        pageCount = -1; error = null; passwordRequired = false;
        if (pdfBytes is null || pdfBytes.Length < 64) { error = "PDF payload is too small or empty."; return true; }
        lock (QpdfSyncRoot)
        {
            IntPtr handle = IntPtr.Zero; GCHandle pinned = default;
            try
            {
                handle = qpdf_init(); if (handle == IntPtr.Zero) return false;
                qpdf_silence_errors(handle); qpdf_set_suppress_warnings(handle, 1); qpdf_set_attempt_recovery(handle, 0);
                pinned = GCHandle.Alloc(pdfBytes, GCHandleType.Pinned);
                int rc = qpdf_read_memory(handle, "verify.pdf", pinned.AddrOfPinnedObject(), (ulong)pdfBytes.LongLength, password ?? string.Empty);
                if ((rc & 2) != 0 || qpdf_has_error(handle) != 0)
                {
                    string err = ReadLastError(handle);
                    if (err.Contains("invalid password", StringComparison.OrdinalIgnoreCase)) passwordRequired = true;
                    error = err; return true;
                }
                int pages = qpdf_get_num_pages(handle);
                if (pages <= 0 || qpdf_has_error(handle) != 0) { error = qpdf_has_error(handle) != 0 ? ReadLastError(handle) : $"Invalid page count ({pages})."; return true; }
                pageCount = pages; return true;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            finally
            {
                if (handle != IntPtr.Zero) { try { qpdf_cleanup(ref handle); } catch (Exception) { /* best-effort cleanup */ } }
                if (pinned.IsAllocated) pinned.Free();
            }
        }
    }

    private static string ReadLastError(IntPtr handle)
    {
        try
        {
            IntPtr errObj = qpdf_get_error(handle);
            if (errObj == IntPtr.Zero) return "unknown qpdf error";
            IntPtr txtPtr = qpdf_get_error_full_text(handle, errObj);
            return txtPtr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(txtPtr) ?? "qpdf error") : "qpdf error";
        }
        catch
        {
            // Reading the error text failed: report a generic error.
            return "qpdf error";
        }
    }
}
