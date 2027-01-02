using System.Runtime.InteropServices;

namespace KoraKagaz;

/// <summary>
/// When PDFium adds to a page that it has added to before, it deletes the page's earlier default graphics state as unused,
/// although the earlier content still names it (seen with PDFium 161). Strict readers can call such a page faulty.
/// This puts back every plain graphics state that a page had before and has lost.
/// </summary>
internal static class QpdfGraphicsStates
{
    private const string Dll = "qpdf29";
    private const CallingConvention C = CallingConvention.Cdecl;

    /// <returns><paramref name="after"/> itself when nothing is missing, or when it cannot be repaired.</returns>
    public static byte[] Keep(byte[] before, byte[] after, string? password)
    {
        // QPDF at work in two threads reports good files as damaged or closed with a password.
        lock (QpdfNativeOptimizer.QpdfSyncRoot)
        try
        {
            using var old = new Doc(before, password);
            using var now = new Doc(after, password);
            if (!old.Ok || !now.Ok || old.Pages != now.Pages) return after;
            int restored = 0;
            for (int p = 0; p < old.Pages; p++)
            {
                Dictionary<string, string> had = old.States(p, out _);
                if (had.Count == 0) continue;
                Dictionary<string, string> has = now.States(p, out uint resources);
                foreach ((string name, string value) in had)
                    if (!has.ContainsKey(name) && !value.Contains(" R", StringComparison.Ordinal) && now.Add(resources, name, value)) restored++;
            }
            if (restored == 0) return after;
            byte[]? whole = now.Write();
            if (whole is null) { AppLogger.Warn("QPDF", "Graphics states could not be put back", $"{restored} missing"); return after; }
            AppLogger.Info("QPDF", $"Put back {restored} graphics state(s) that later content edits had dropped");
            return whole;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            AppLogger.Warn("QPDF", "Graphics states not checked", ex.Message);
            return after;
        }
    }

    private sealed class Doc : IDisposable
    {
        private IntPtr _q;
        private GCHandle _pin;
        public bool Ok { get; }
        public int Pages { get; }

        public Doc(byte[] pdf, string? password)
        {
            _q = qpdf_init();
            if (_q == IntPtr.Zero) return;
            NativeResourceTracker.OnQpdfAcquire();
            qpdf_silence_errors(_q);
            qpdf_set_suppress_warnings(_q, 1);
            _pin = GCHandle.Alloc(pdf, GCHandleType.Pinned);
            if ((qpdf_read_memory(_q, "page.pdf", _pin.AddrOfPinnedObject(), (ulong)pdf.LongLength, password ?? "") & 2) != 0) return;
            Pages = qpdf_get_num_pages(_q);
            Ok = Pages > 0;
        }

        /// <summary>Name and definition of each graphics state of a page. Resources may be inherited from a parent node.</summary>
        public Dictionary<string, string> States(int page, out uint resources)
        {
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            uint node = qpdf_get_page_n(_q, (nuint)page);
            for (int up = 0; up < 32 && qpdf_oh_is_dictionary(_q, node) != 0 && qpdf_oh_has_key(_q, node, "/Resources") == 0; up++)
                node = qpdf_oh_get_key(_q, node, "/Parent");
            resources = 0;
            if (qpdf_oh_is_dictionary(_q, node) == 0) return found;
            resources = qpdf_oh_get_key(_q, node, "/Resources");
            if (qpdf_oh_is_dictionary(_q, resources) == 0) { resources = 0; return found; }
            uint states = qpdf_oh_get_key(_q, resources, "/ExtGState");
            if (qpdf_oh_is_dictionary(_q, states) == 0) return found;
            var names = new List<string>();
            qpdf_oh_begin_dict_key_iter(_q, states);
            while (qpdf_oh_dict_more_keys(_q) != 0)
                if (Marshal.PtrToStringUTF8(qpdf_oh_dict_next_key(_q)) is { } name) names.Add(name);
            foreach (string name in names)
                found[name] = Marshal.PtrToStringUTF8(qpdf_oh_unparse_resolved(_q, qpdf_oh_get_key(_q, states, name))) ?? "";
            return found;
        }

        public bool Add(uint resources, string name, string value)
        {
            if (resources == 0 || !value.StartsWith("<<", StringComparison.Ordinal)) return false;
            uint states = qpdf_oh_get_key(_q, resources, "/ExtGState");
            if (qpdf_oh_is_dictionary(_q, states) == 0)
            {
                states = qpdf_oh_new_dictionary(_q);
                qpdf_oh_replace_key(_q, resources, "/ExtGState", states);
            }
            uint item = qpdf_oh_parse(_q, value);
            if (qpdf_oh_is_dictionary(_q, item) == 0) return false;
            qpdf_oh_replace_key(_q, states, name, item);
            return true;
        }

        public byte[]? Write()
        {
            if ((qpdf_init_write_memory(_q) & 2) != 0) return null;
            qpdf_set_preserve_encryption(_q, 1);
            qpdf_set_object_stream_mode(_q, 1); // keep as it is
            if ((qpdf_write(_q) & 2) != 0) return null;
            nuint size = qpdf_get_buffer_length(_q);
            IntPtr at = qpdf_get_buffer(_q);
            if (at == IntPtr.Zero || size < 64 || size > int.MaxValue) return null;
            var result = new byte[(int)size];
            Marshal.Copy(at, result, 0, result.Length);
            return result;
        }

        public void Dispose()
        {
            if (_q != IntPtr.Zero) { qpdf_cleanup(ref _q); NativeResourceTracker.OnQpdfRelease(); _q = IntPtr.Zero; }
            if (_pin.IsAllocated) _pin.Free();
        }
    }

    [DllImport(Dll, CallingConvention = C)] private static extern IntPtr qpdf_init();
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_cleanup(ref IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_silence_errors(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_set_suppress_warnings(IntPtr q, int value);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_read_memory(IntPtr q, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, IntPtr data, ulong size, [MarshalAs(UnmanagedType.LPUTF8Str)] string password);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_get_num_pages(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern uint qpdf_get_page_n(IntPtr q, nuint index);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_oh_is_dictionary(IntPtr q, uint oh);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_oh_has_key(IntPtr q, uint oh, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    [DllImport(Dll, CallingConvention = C)] private static extern uint qpdf_oh_get_key(IntPtr q, uint oh, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_oh_begin_dict_key_iter(IntPtr q, uint oh);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_oh_dict_more_keys(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern IntPtr qpdf_oh_dict_next_key(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern IntPtr qpdf_oh_unparse_resolved(IntPtr q, uint oh);
    [DllImport(Dll, CallingConvention = C)] private static extern uint qpdf_oh_parse(IntPtr q, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Dll, CallingConvention = C)] private static extern uint qpdf_oh_new_dictionary(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_oh_replace_key(IntPtr q, uint oh, [MarshalAs(UnmanagedType.LPUTF8Str)] string key, uint item);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_init_write_memory(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_set_preserve_encryption(IntPtr q, int value);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_set_object_stream_mode(IntPtr q, int mode);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_write(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern nuint qpdf_get_buffer_length(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern IntPtr qpdf_get_buffer(IntPtr q);
}
