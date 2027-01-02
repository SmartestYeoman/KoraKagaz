using System.IO;

namespace KoraKagaz;

public sealed partial class PdfEngine
{
    // PDFium draws fields, also the stamp of a signature, only for documents with a form. A page that was taken into another document can keep
    // its fields without one; other readers show them. They are drawn from a copy that has an empty form.
    private PdfEngine? _withForm;
    private bool _withFormTried;

    private void DrawLooseFieldsLocked(IntPtr bitmap, IntPtr page, int pageIndex, int x, int y, int w, int h, int rot, int flags)
    {
        if (_formHandle != IntPtr.Zero || !HasFieldLocked(page)) return;
        if (!_withFormTried)
        {
            _withFormTried = true;
            try
            {
                if (PdfComposer.WithEmptyForm(PdfComposer.Prepare(RawBytes, OpenedPassword)) is { } copy) _withForm = OpenBytes(copy, FileName, FileName);
                AppLogger.Info("PDFium", $"The document has fields but no form; they are {(_withForm?._formHandle is null or 0 ? "not " : "")}drawn from a copy");
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or FormatException or ArgumentException or InvalidCastException or IOException or OutOfMemoryException)
            {
                AppLogger.Warn("PDFium", "Fields without a form cannot be shown", ex.Message);
            }
        }
        if (_withForm is not { _disposed: false } other || other._formHandle == IntPtr.Zero || pageIndex >= other.PageCount) return;
        IntPtr same = PdfiumNative.FPDF_LoadPage(other._doc, pageIndex);
        if (same == IntPtr.Zero) return;
        PdfiumNative.FORM_OnAfterLoadPage(same, other._formHandle);
        PdfiumNative.FPDF_FFLDraw(other._formHandle, bitmap, same, x, y, w, h, rot, flags);
        PdfiumNative.FORM_OnBeforeClosePage(same, other._formHandle);
        PdfiumNative.FPDF_ClosePage(same);
    }

    private static bool HasFieldLocked(IntPtr page)
    {
        int count = PdfiumNative.FPDFPage_GetAnnotCount(page);
        for (int i = 0; i < count; i++)
        {
            IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, i);
            if (annot == IntPtr.Zero) continue;
            int kind = PdfiumNative.FPDFAnnot_GetSubtype(annot);
            PdfiumNative.FPDFPage_CloseAnnot(annot);
            if (kind == PdfiumNative.FPDF_ANNOT_WIDGET) return true;
        }
        return false;
    }
}
