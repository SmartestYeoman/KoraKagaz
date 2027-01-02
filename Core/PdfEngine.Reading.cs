using System.IO;
using System.Text;

namespace KoraKagaz;

// Printed page numbers and attached files
public sealed partial class PdfEngine
{
    private List<string>? _pageLabels;
    private List<string>? _attachedFiles;

    internal bool AttachmentsBarClosed { get; set; }

    /// <summary>The first page is a picture, or its text is unreadable. Null until LoadReadingAids has looked.</summary>
    internal bool? FirstPageNeedsOcr { get; private set; }

    /// <summary>The page numbers as printed (i, ii, 1, A-1), or null if the PDF does not name its pages.</summary>
    internal List<string>? PageLabels => _pageLabels;

    /// <summary>The names of the attached files, safe to be used as file names.</summary>
    internal List<string> AttachedFiles => _attachedFiles ?? [];

    /// <summary>The pages (from 0) that carry notes, stamps, links or form fields.</summary>
    public List<int> PagesWithAnnotations()
    {
        lock (PdfiumNative.SyncRoot)
        {
            var pages = new List<int>();
            for (int p = 0; p < PageCount; p++)
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, p);
                if (page == IntPtr.Zero) continue;
                if (PdfiumNative.FPDFPage_GetAnnotCount(page) > 0) pages.Add(p);
                PdfiumNative.FPDF_ClosePage(page);
            }
            return pages;
        }
    }

    /// <summary>Reads both once, away from the interface.</summary>
    internal void LoadReadingAids()
    {
        if (_attachedFiles is not null) return;
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return;
            var labels = new List<string>(PageCount);
            bool named = false;
            for (int i = 0; i < PageCount; i++)
            {
                int index = i;
                string label = ReadUtf16((buffer, size) => PdfiumNative.FPDF_GetPageLabel(_doc, index, buffer, size)).Trim();
                if (i == 0 && label.Length == 0 && PageCount > 200 && ReadUtf16((buffer, size) => PdfiumNative.FPDF_GetPageLabel(_doc, PageCount - 1, buffer, size)).Length == 0) break;
                named |= label.Length > 0 && label != (i + 1).ToString();
                labels.Add(label.Length > 0 ? label : (i + 1).ToString());
            }
            _pageLabels = named && labels.Count == PageCount ? labels : null;

            var names = new List<string>();
            int count = Math.Clamp(PdfiumNative.FPDFDoc_GetAttachmentCount(_doc), 0, 10_000);
            for (int i = 0; i < count; i++)
            {
                IntPtr file = PdfiumNative.FPDFDoc_GetAttachment(_doc, i);
                names.Add(SafeFileName(file == IntPtr.Zero ? "" : ReadUtf16((buffer, size) => PdfiumNative.FPDFAttachment_GetName(file, buffer, size)), i));
            }
            _attachedFiles = names;
        }
        if (PageCount == 0) return;
        int letters = GetPageCharCount(0);
        FirstPageNeedsOcr = letters < 15 ? !FirstPageIsEmpty() : (letters < 4000 && TextQualitySanitizer.EvaluateTextQuality(GetPageText(0)).NeedsOcrFallback);
    }

    // No picture and hardly any drawing: an empty page, not a scan
    private bool FirstPageIsEmpty()
    {
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return false;
            IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, 0);
            if (page == IntPtr.Zero) return false;
            try
            {
                const int Path = 2, FewLines = 40;
                int n = PdfiumNative.FPDFPage_CountObjects(page);
                return n <= FewLines && Enumerable.Range(0, n).All(i => PdfiumNative.FPDFPageObj_GetType(PdfiumNative.FPDFPage_GetObject(page, i)) <= Path);
            }
            finally { PdfiumNative.FPDF_ClosePage(page); }
        }
    }

    internal byte[] ReadAttachedFile(int index)
    {
        lock (PdfiumNative.SyncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            IntPtr file = PdfiumNative.FPDFDoc_GetAttachment(_doc, index);
            if (file == IntPtr.Zero || !PdfiumNative.FPDFAttachment_GetFile(file, null, 0, out uint size)) throw new InvalidOperationException("The attached file is damaged.");
            var data = new byte[size];
            if (size > 0 && !PdfiumNative.FPDFAttachment_GetFile(file, data, size, out _)) throw new InvalidOperationException("The attached file is damaged.");
            return data;
        }
    }

    // The name comes from the PDF: it may contain folders, signs Windows forbids, or reserved words
    internal static string SafeFileName(string name, int index)
    {
        name = name.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        name = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' ? '_' : c)).Trim(' ', '.');
        if (name.Length > 120) name = Path.GetFileNameWithoutExtension(name)[..Math.Min(100, Path.GetFileNameWithoutExtension(name).Length)] + (Path.GetExtension(name) is { Length: <= 12 } ext ? ext : "");
        string stem = name.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]))) name = "_" + name;
        return name.Length == 0 ? $"attached file {index + 1}" : name;
    }

    private static string ReadUtf16(Func<byte[]?, uint, uint> read)
    {
        uint size = read(null, 0);
        if (size is < 4 or > 100_000) return "";
        var buffer = new byte[size];
        read(buffer, size);
        return Encoding.Unicode.GetString(buffer, 0, (int)size - 2);
    }
}
