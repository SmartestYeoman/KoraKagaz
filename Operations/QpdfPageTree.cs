using System.IO;
using System.Runtime.InteropServices;

namespace KoraKagaz;

/// <summary>
/// PDFium accepts a page list with entries that lead nowhere or to something that is not a page, and then crashes the whole program
/// when such a file is edited. A crash in native code cannot be caught, so the page list is checked before.
/// </summary>
internal static class QpdfPageTree
{
    /// <summary>Null when QPDF finds no damage; otherwise a rewritten copy. An empty page stands in for a missing one, so that page numbers stay right.
    /// <paramref name="missing"/> is <see cref="All"/> when the list leads to no page at all or cannot be mended.</summary>
    internal static byte[]? Mend(byte[] pdf, string? password, out int missing) => Prepare(pdf, password, false, out missing, out _);

    /// <summary>
    /// A drawing inside a page may borrow its pictures and fonts from the page's own list instead of having a list. When PDFium writes that page
    /// again, it sees that the page itself does not name them and takes them off the list: the pictures disappear and nothing reports it.
    /// With <paramref name="ownLists"/> each such drawing gets a list of its own, which changes nothing on the page.
    /// </summary>
    private static byte[]? Prepare(byte[] pdf, string? password, bool ownLists, out int missing, out int given)
    {
        lock (QpdfNativeOptimizer.QpdfSyncRoot) return PrepareAlone(pdf, password, ownLists, out missing, out given); // two at once and QPDF reports good files as damaged
    }

    private static byte[]? PrepareAlone(byte[] pdf, string? password, bool ownLists, out int missing, out int given)
    {
        missing = given = 0;
        IntPtr q = qpdf_init();
        if (q == IntPtr.Zero) return null;
        NativeResourceTracker.OnQpdfAcquire();
        GCHandle pin = GCHandle.Alloc(pdf, GCHandleType.Pinned);
        try
        {
            qpdf_silence_errors(q);
            qpdf_set_suppress_warnings(q, 1);
            if ((qpdf_read_memory(q, "in.pdf", pin.AddrOfPinnedObject(), (ulong)pdf.LongLength, password ?? "") & 2) != 0) return null;
            int pages = qpdf_get_num_pages(q);
            if (pages == 0) missing = All;
            if (pages <= 0) return null;
            // QPDF does not warn about a wrong page count, but PDFium believes it.
            uint list = qpdf_oh_get_key(q, qpdf_get_root(q), "/Pages");
            bool whole = qpdf_more_warnings(q) == 0 && qpdf_oh_get_int_value(q, qpdf_oh_get_key(q, list, "/Count")) == pages;
            if (ownLists) given = GiveOwnLists(q, pages);
            if (whole) return given > 0 ? Written(q) : null;
            if (!Enumerable.Range(0, pages).Any(p => qpdf_oh_is_dictionary(q, qpdf_get_page_n(q, (nuint)p)) != 0)) { missing = All; return null; }
            qpdf_oh_replace_key(q, list, "/Count", qpdf_oh_new_integer(q, pages)); // otherwise QPDF refuses to change the list
            for (int p = 0; p < pages; p++)
            {
                uint page = qpdf_get_page_n(q, (nuint)p);
                if (qpdf_oh_is_dictionary(q, page) != 0) continue;
                if ((qpdf_add_page_at(q, q, Empty(q), 1, page) & 2) != 0 || (qpdf_remove_page(q, qpdf_get_page_n(q, (nuint)p + 1)) & 2) != 0) { missing = All; return null; }
                missing++;
            }
            // Adding and taking away a page makes QPDF write one flat list with the right count.
            if ((qpdf_add_page(q, q, Empty(q), 0) & 2) != 0 || (qpdf_remove_page(q, qpdf_get_page_n(q, (nuint)pages)) & 2) != 0) { missing = All; return null; }
            return Written(q);
        }
        finally
        {
            if (qpdf_has_error(q) != 0) qpdf_get_error(q); // otherwise QPDF prints it
            qpdf_cleanup(ref q);
            NativeResourceTracker.OnQpdfRelease();
            pin.Free();
        }
    }

    private static byte[]? Written(IntPtr q)
    {
        if ((qpdf_init_write_memory(q) & 2) != 0) return null;
        qpdf_set_preserve_encryption(q, 1);
        qpdf_set_object_stream_mode(q, 1); // keep as it is
        if ((qpdf_write(q) & 2) != 0) return null;
        byte[] written = new byte[checked((int)qpdf_get_buffer_length(q))];
        Marshal.Copy(qpdf_get_buffer(q), written, 0, written.Length);
        return written;
    }

    private static readonly string[] Lists = ["/XObject", "/Font", "/ExtGState", "/ColorSpace", "/Pattern", "/Shading", "/Properties"];

    private static int GiveOwnLists(IntPtr q, int pages)
    {
        var own = new Dictionary<int, (uint List, string Lent)>(); // by drawing: the list made for it (0 when it has one or none can be right), and what it was made from
        int given = 0;
        for (int p = 0; p < pages; p++)
        {
            uint node = qpdf_get_page_n(q, (nuint)p);
            for (int up = 0; up < 32 && qpdf_oh_is_dictionary(q, node) != 0 && qpdf_oh_has_key(q, node, "/Resources") == 0; up++) node = qpdf_oh_get_key(q, node, "/Parent");
            if (qpdf_oh_is_dictionary(q, node) == 0) continue;
            uint lent = qpdf_oh_get_key(q, node, "/Resources");
            string? lentText = null;
            void Look(uint resources, int depth)
            {
                if (depth > 8 || qpdf_oh_is_dictionary(q, resources) == 0) return;
                uint drawings = qpdf_oh_get_key(q, resources, "/XObject");
                foreach (string name in Keys(q, drawings))
                {
                    uint form = qpdf_oh_get_key(q, drawings, name);
                    if (qpdf_oh_is_stream(q, form) == 0) continue;
                    uint dict = qpdf_oh_get_dict(q, form);
                    if (Marshal.PtrToStringUTF8(qpdf_oh_get_name(q, qpdf_oh_get_key(q, dict, "/Subtype"))) != "/Form") continue;
                    int id = qpdf_oh_get_object_id(q, form);
                    bool seen = own.TryGetValue(id, out var mine);
                    if (seen && mine.List == 0) continue;
                    if (!seen && qpdf_oh_has_key(q, dict, "/Resources") != 0)
                    {
                        own[id] = (0, "");
                        Look(qpdf_oh_get_key(q, dict, "/Resources"), depth + 1);
                        continue;
                    }
                    lentText ??= string.Concat(Lists.Select(l => l + Marshal.PtrToStringUTF8(qpdf_oh_unparse_resolved(q, qpdf_oh_get_key(q, lent, l)))));
                    if (mine.Lent == lentText) continue;
                    uint list = seen ? mine.List : qpdf_oh_new_dictionary(q);
                    if (!Lend(q, lent, list))
                    {
                        // The same drawing on two pages that mean different things by one name: no list can be right for both
                        qpdf_oh_remove_key(q, dict, "/Resources");
                        own[id] = (0, "");
                        given--;
                        continue;
                    }
                    own[id] = (list, lentText);
                    if (seen) continue;
                    qpdf_oh_replace_key(q, dict, "/Resources", list);
                    given++;
                }
            }
            Look(lent, 0);
        }
        return given;
    }

    /// <summary>Copies the names of the page's lists, so that changing the page's own does not reach the copy. False when a name is there already for something else.</summary>
    private static bool Lend(IntPtr q, uint from, uint to)
    {
        foreach (string kind in Lists)
        {
            uint theirs = qpdf_oh_get_key(q, from, kind);
            if (qpdf_oh_is_dictionary(q, theirs) == 0) continue;
            if (qpdf_oh_has_key(q, to, kind) == 0) qpdf_oh_replace_key(q, to, kind, qpdf_oh_new_dictionary(q));
            uint mine = qpdf_oh_get_key(q, to, kind);
            foreach (string name in Keys(q, theirs))
            {
                uint item = qpdf_oh_get_key(q, theirs, name);
                if (qpdf_oh_has_key(q, mine, name) == 0) qpdf_oh_replace_key(q, mine, name, item);
                else if (Marshal.PtrToStringUTF8(qpdf_oh_unparse(q, item)) is var a && Marshal.PtrToStringUTF8(qpdf_oh_unparse(q, qpdf_oh_get_key(q, mine, name))) != a) return false;
            }
        }
        return true;
    }

    private static List<string> Keys(IntPtr q, uint dictionary)
    {
        var keys = new List<string>();
        if (qpdf_oh_is_dictionary(q, dictionary) == 0) return keys;
        qpdf_oh_begin_dict_key_iter(q, dictionary);
        while (qpdf_oh_dict_more_keys(q) != 0)
            if (Marshal.PtrToStringUTF8(qpdf_oh_dict_next_key(q)) is { } key) keys.Add(key);
        return keys;
    }

    private const int All = -1;

    private static uint Empty(IntPtr q) => qpdf_oh_parse(q, "<< /Type /Page /MediaBox [0 0 595 842] /Resources << >> >>");

    /// <summary>The file itself, or a copy made safe for PDFium: mended when damaged, and with a list of its own for each drawing that borrows the page's.</summary>
    internal static byte[] ForEditing(byte[] pdf, string? password)
    {
        byte[]? mended = Prepare(pdf, password, true, out int missing, out int given);
        if (missing == All) throw new InvalidDataException("The page list of this PDF is damaged and leads to no page, so it cannot be changed. Ask the sender for a fresh copy, or download it again.");
        if (mended is null) return pdf;
        if (given > 0 && missing == 0) AppLogger.Info("QPDF", $"{given} drawing(s) got their own list of pictures and fonts before editing");
        else AppLogger.Info("QPDF", $"The document is damaged and was mended before editing; empty pages in place of missing ones: {missing}");
        return mended;
    }

    private const string Dll = "qpdf29";
    private const CallingConvention C = CallingConvention.Cdecl;
    [DllImport(Dll, CallingConvention = C)] private static extern IntPtr qpdf_init();
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_cleanup(ref IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_silence_errors(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_set_suppress_warnings(IntPtr q, int value);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_read_memory(IntPtr q, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, IntPtr buffer, ulong size, [MarshalAs(UnmanagedType.LPUTF8Str)] string password);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_has_error(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern IntPtr qpdf_get_error(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_get_num_pages(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_more_warnings(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern uint qpdf_get_page_n(IntPtr q, nuint index);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_remove_page(IntPtr q, uint page);
    [DllImport(Dll, CallingConvention = C)] private static extern uint qpdf_get_root(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern uint qpdf_oh_get_key(IntPtr q, uint oh, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    [DllImport(Dll, CallingConvention = C)] private static extern long qpdf_oh_get_int_value(IntPtr q, uint oh);
    [DllImport(Dll, CallingConvention = C)] private static extern uint qpdf_oh_new_integer(IntPtr q, long value);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_oh_replace_key(IntPtr q, uint oh, [MarshalAs(UnmanagedType.LPUTF8Str)] string key, uint item);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_add_page(IntPtr q, IntPtr from, uint page, int first);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_add_page_at(IntPtr q, IntPtr from, uint page, int before, uint at);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_oh_is_dictionary(IntPtr q, uint oh);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_oh_is_stream(IntPtr q, uint oh);
    [DllImport(Dll, CallingConvention = C)] private static extern uint qpdf_oh_get_dict(IntPtr q, uint oh);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_oh_get_object_id(IntPtr q, uint oh);
    [DllImport(Dll, CallingConvention = C)] private static extern IntPtr qpdf_oh_get_name(IntPtr q, uint oh);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_oh_has_key(IntPtr q, uint oh, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_oh_remove_key(IntPtr q, uint oh, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    [DllImport(Dll, CallingConvention = C)] private static extern IntPtr qpdf_oh_unparse_resolved(IntPtr q, uint oh);
    [DllImport(Dll, CallingConvention = C)] private static extern IntPtr qpdf_oh_unparse(IntPtr q, uint oh);
    [DllImport(Dll, CallingConvention = C)] private static extern uint qpdf_oh_new_dictionary(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_oh_begin_dict_key_iter(IntPtr q, uint oh);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_oh_dict_more_keys(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern IntPtr qpdf_oh_dict_next_key(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern uint qpdf_oh_parse(IntPtr q, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_set_object_stream_mode(IntPtr q, int mode);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_init_write_memory(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern void qpdf_set_preserve_encryption(IntPtr q, int value);
    [DllImport(Dll, CallingConvention = C)] private static extern int qpdf_write(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern nuint qpdf_get_buffer_length(IntPtr q);
    [DllImport(Dll, CallingConvention = C)] private static extern IntPtr qpdf_get_buffer(IntPtr q);
}
