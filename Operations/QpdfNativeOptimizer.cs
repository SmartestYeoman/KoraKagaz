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

    // qpdf_object_stream_e
    private const int QPDF_O_GENERATE = 2;

    // qpdf_stream_data_e
    private const int QPDF_S_COMPRESS = 2;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr qpdf_get_qpdf_version();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr qpdf_init();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void qpdf_cleanup(ref IntPtr qpdf);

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
            if (pinned.IsAllocated) pinned.Free();
            if (handle != IntPtr.Zero)
            {
                try { qpdf_cleanup(ref handle); }
                catch { /* best-effort native cleanup */ }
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
            return "qpdf error";
        }
    }
}
