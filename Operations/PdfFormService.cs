using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace KoraKagaz;

public enum PdfFormFieldKind
{
    Text,
    CheckBox,
    RadioButton,
    ComboBox,
    ListBox
}

public sealed record PdfFormFieldInfo(
    int PageIndex,
    int AnnotIndex,
    string Name,
    string Tooltip,
    PdfFormFieldKind Kind,
    PdfRect Rect,
    string Value,
    bool IsChecked,
    string ExportValue,
    bool IsReadOnly,
    bool IsMultiline,
    IReadOnlyList<string> Options,
    int SelectedOptionIndex);

public sealed record PdfFormFieldEdit(
    int PageIndex,
    int AnnotIndex,
    PdfFormFieldKind Kind,
    string? TextValue = null,
    bool? CheckedValue = null,
    int? OptionIndex = null,
    PdfFormFieldInfo? Field = null);

public enum FormDesignerFieldType { Text, MultilineText, CheckBox, Dropdown, DateField, SignatureBox, RadioGroup }

public sealed record FormFieldDesignSpec(
    FormDesignerFieldType FieldType,
    string FieldName,
    string TooltipOrPlaceholder,
    int PageIndex,
    PdfRect Rect,
    string DefaultValue = "",
    string[]? DropdownOptions = null,
    bool IsRequired = false,
    bool IsReadOnly = false);

public sealed record PdfDocumentInspection(
    string FileName,
    long FileBytes,
    int PageCount,
    int PortraitPages,
    int LandscapePages,
    int DigitalPages,
    int ScannedImageOnlyPages,
    int EmbeddedImageCount,
    int FormFieldCount,
    int AnnotationCount,
    int BookmarkCount,
    int SignatureCount,
    bool IsEncrypted,
    string PageSizeSummary,
    PdfMetadataInfo Metadata);

public static class PdfFormService
{
    public static List<PdfFormFieldInfo> ReadAllFormFields(byte[] pdfBytes, string? password)
    {
        lock (PdfiumNative.SyncRoot)
        {
            IntPtr doc = LoadDocLocked(pdfBytes, password, out GCHandle bufPin);
            if (doc == IntPtr.Zero) return [];
            try
            {
                if (PdfiumNative.FPDF_GetFormType(doc) <= 0) return [];
                var ffi = new PdfiumNative.FPDF_FORMFILLINFO { version = 1 };
                GCHandle ffiPin = GCHandle.Alloc(ffi, GCHandleType.Pinned);
                IntPtr hForm = IntPtr.Zero;
                try
                {
                    hForm = PdfiumNative.FPDFDOC_InitFormFillEnvironment(doc, ffiPin.AddrOfPinnedObject());
                    if (hForm == IntPtr.Zero) return [];
                    int pageCount = PdfiumNative.FPDF_GetPageCount(doc);
                    return ReadAllFormFieldsLocked(doc, hForm, pageCount);
                }
                finally
                {
                    if (hForm != IntPtr.Zero) PdfiumNative.FPDFDOC_ExitFormFillEnvironment(hForm);
                    if (ffiPin.IsAllocated) ffiPin.Free();
                }
            }
            finally
            {
                PdfiumNative.FPDF_CloseDocument(doc);
                bufPin.Free();
            }
        }
    }

    internal static List<PdfFormFieldInfo> ReadAllFormFieldsLocked(IntPtr doc, IntPtr hForm, int pageCount)
    {
        var list = new List<PdfFormFieldInfo>();
        for (int p = 0; p < pageCount; p++)
        {
            IntPtr page = PdfiumNative.FPDF_LoadPage(doc, p);
            if (page == IntPtr.Zero) continue;
            PdfiumNative.FORM_OnAfterLoadPage(page, hForm);
            try
            {
                int annotCount = PdfiumNative.FPDFPage_GetAnnotCount(page);
                for (int i = 0; i < annotCount; i++)
                {
                    IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, i);
                    if (annot == IntPtr.Zero) continue;
                    try
                    {
                        if (PdfiumNative.FPDFAnnot_GetSubtype(annot) != PdfiumNative.FPDF_ANNOT_WIDGET)
                            continue;

                        int ftype = PdfiumNative.FPDFAnnot_GetFormFieldType(hForm, annot);
                        PdfFormFieldKind? kind = ftype switch
                        {
                            PdfiumNative.FPDF_FORMFIELD_TEXTFIELD => PdfFormFieldKind.Text,
                            PdfiumNative.FPDF_FORMFIELD_CHECKBOX => PdfFormFieldKind.CheckBox,
                            PdfiumNative.FPDF_FORMFIELD_RADIOBUTTON => PdfFormFieldKind.RadioButton,
                            PdfiumNative.FPDF_FORMFIELD_COMBOBOX => PdfFormFieldKind.ComboBox,
                            PdfiumNative.FPDF_FORMFIELD_LISTBOX => PdfFormFieldKind.ListBox,
                            _ => null
                        };
                        if (kind is null) continue;

                        if (!PdfiumNative.FPDFAnnot_GetRect(annot, out PdfiumNative.FS_RECTF r))
                            continue;
                        double l = Math.Min(r.Left, r.Right), ri = Math.Max(r.Left, r.Right);
                        double b = Math.Min(r.Bottom, r.Top), t = Math.Max(r.Bottom, r.Top);
                        if (ri - l < 2.0 || t - b < 2.0) continue;

                        int flags = PdfiumNative.FPDFAnnot_GetFormFieldFlags(hForm, annot);
                        bool readOnly = (flags & PdfiumNative.FPDF_FORMFLAG_READONLY) != 0;
                        bool multiline = (flags & PdfiumNative.FPDF_FORMFLAG_TEXT_MULTILINE) != 0;
                        string name = ReadFormStr(PdfiumNative.FPDFAnnot_GetFormFieldName, hForm, annot);
                        string tooltip = ReadFormStr(PdfiumNative.FPDFAnnot_GetFormFieldAlternateName, hForm, annot);
                        string val = ReadFormStr(PdfiumNative.FPDFAnnot_GetFormFieldValue, hForm, annot);
                        string expVal = ReadFormStr(PdfiumNative.FPDFAnnot_GetFormFieldExportValue, hForm, annot);
                        bool isChecked = kind is PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton
                            && PdfiumNative.FPDFAnnot_IsChecked(hForm, annot);

                        var opts = new List<string>();
                        int selIdx = -1;
                        if (kind is PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox)
                        {
                            int optCount = Math.Max(0, PdfiumNative.FPDFAnnot_GetOptionCount(hForm, annot));
                            for (int k = 0; k < optCount; k++)
                            {
                                string lbl = ReadOptionLabel(hForm, annot, k);
                                opts.Add(lbl);
                                if (selIdx < 0 && PdfiumNative.FPDFAnnot_IsOptionSelected(hForm, annot, k))
                                    selIdx = k;
                            }
                            if (selIdx < 0 && !string.IsNullOrEmpty(val))
                                selIdx = opts.FindIndex(o => string.Equals(o, val, StringComparison.OrdinalIgnoreCase));
                        }

                        list.Add(new PdfFormFieldInfo(
                            p, i, name, tooltip, kind.Value,
                            new PdfRect(l, t, ri, b),
                            val, isChecked, expVal, readOnly, multiline, opts, selIdx));
                    }
                    finally
                    {
                        PdfiumNative.FPDFPage_CloseAnnot(annot);
                    }
                }
            }
            finally
            {
                PdfiumNative.FORM_OnBeforeClosePage(page, hForm);
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
        return list;
    }

    /// <summary>The file knows fields by number only, and a change that came in between can shift the numbers.</summary>
    private static int NumberNowLocked(IntPtr page, IntPtr form, PdfFormFieldInfo field)
    {
        int count = PdfiumNative.FPDFPage_GetAnnotCount(page);
        foreach (int i in Enumerable.Range(0, count).OrderBy(i => Math.Abs(i - field.AnnotIndex)))
        {
            IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, i);
            if (annot == IntPtr.Zero) continue;
            try
            {
                // Buttons of one group have the same name, so the place counts too
                if (ReadFormStr(PdfiumNative.FPDFAnnot_GetFormFieldName, form, annot) == field.Name && PdfiumNative.FPDFAnnot_GetRect(annot, out PdfiumNative.FS_RECTF r)
                    && Math.Abs(Math.Min(r.Left, r.Right) - field.Rect.Left) + Math.Abs(Math.Max(r.Top, r.Bottom) - field.Rect.Top) < 2) return i;
            }
            finally { PdfiumNative.FPDFPage_CloseAnnot(annot); }
        }
        return -1;
    }

    public static byte[] ApplyFormEdits(byte[] pdfBytes, string? password, IReadOnlyList<PdfFormFieldEdit> edits)
    {
        if (edits.Count == 0) return pdfBytes;
        var sw = Stopwatch.StartNew();

        lock (PdfiumNative.SyncRoot)
        {
            IntPtr doc = LoadDocLocked(pdfBytes, password, out GCHandle bufPin);
            if (doc == IntPtr.Zero)
                throw new InvalidOperationException("Failed to open PDF for form filling.");

            var ffi = new PdfiumNative.FPDF_FORMFILLINFO { version = 1 };
            GCHandle ffiPin = default;
            IntPtr hForm = IntPtr.Zero;
            try
            {
                ffiPin = GCHandle.Alloc(ffi, GCHandleType.Pinned);
                hForm = PdfiumNative.FPDFDOC_InitFormFillEnvironment(doc, ffiPin.AddrOfPinnedObject());
                if (hForm == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to initialize form fill environment.");

                var changed = new HashSet<string>(StringComparer.Ordinal);
                int pageCount = PdfiumNative.FPDF_GetPageCount(doc);
                foreach (var group in edits.GroupBy(e => e.PageIndex))
                {
                    int pIdx = group.Key;
                    if (pIdx < 0 || pIdx >= pageCount) continue;

                    IntPtr page = PdfiumNative.FPDF_LoadPage(doc, pIdx);
                    if (page == IntPtr.Zero) continue;
                    PdfiumNative.FORM_OnAfterLoadPage(page, hForm);
                    try
                    {
                        foreach (PdfFormFieldEdit edit in group)
                        {
                            IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, edit.Field is null ? edit.AnnotIndex : NumberNowLocked(page, hForm, edit.Field));
                            if (annot == IntPtr.Zero) throw new InvalidOperationException("This field is no longer on the page. Nothing was changed.");
                            try
                            {
                                changed.Add(ReadFormStr(PdfiumNative.FPDFAnnot_GetFormFieldName, hForm, annot));
                                switch (edit.Kind)
                                {
                                    case PdfFormFieldKind.Text:
                                    {
                                        if (PdfiumNative.FORM_SetFocusedAnnot(hForm, annot))
                                        {
                                            PdfiumNative.FORM_SelectAllText(hForm, page);
                                            PdfiumNative.FORM_ReplaceSelection(hForm, page, edit.TextValue ?? string.Empty);
                                            PdfiumNative.FORM_ForceToKillFocus(hForm);
                                        }
                                        else throw new InvalidOperationException("This field cannot be filled in. Nothing was changed.");
                                        break;
                                    }
                                    case PdfFormFieldKind.CheckBox:
                                    {
                                        bool cur = PdfiumNative.FPDFAnnot_IsChecked(hForm, annot);
                                        bool desired = edit.CheckedValue ?? !cur;
                                        if (cur != desired && PdfiumNative.FPDFAnnot_GetRect(annot, out PdfiumNative.FS_RECTF r))
                                        {
                                            double cx = (r.Left + r.Right) * 0.5;
                                            double cy = (r.Bottom + r.Top) * 0.5;
                                            PdfiumNative.FORM_OnLButtonDown(hForm, page, 0, cx, cy);
                                            PdfiumNative.FORM_OnLButtonUp(hForm, page, 0, cx, cy);
                                            PdfiumNative.FORM_ForceToKillFocus(hForm);
                                        }
                                        break;
                                    }
                                    case PdfFormFieldKind.RadioButton:
                                    {
                                        bool cur = PdfiumNative.FPDFAnnot_IsChecked(hForm, annot);
                                        if (!cur && PdfiumNative.FPDFAnnot_GetRect(annot, out PdfiumNative.FS_RECTF r))
                                        {
                                            double cx = (r.Left + r.Right) * 0.5;
                                            double cy = (r.Bottom + r.Top) * 0.5;
                                            PdfiumNative.FORM_OnLButtonDown(hForm, page, 0, cx, cy);
                                            PdfiumNative.FORM_OnLButtonUp(hForm, page, 0, cx, cy);
                                            PdfiumNative.FORM_ForceToKillFocus(hForm);
                                        }
                                        break;
                                    }
                                    case PdfFormFieldKind.ComboBox:
                                    case PdfFormFieldKind.ListBox:
                                    {
                                        if (edit.OptionIndex is int optIdx && optIdx >= 0 &&
                                            PdfiumNative.FORM_SetFocusedAnnot(hForm, annot))
                                        {
                                            PdfiumNative.FORM_SetIndexSelected(hForm, page, optIdx, true);
                                            PdfiumNative.FORM_ForceToKillFocus(hForm);
                                        }
                                        break;
                                    }
                                }
                            }
                            finally
                            {
                                PdfiumNative.FPDFPage_CloseAnnot(annot);
                            }
                        }
                    }
                    finally
                    {
                        PdfiumNative.FORM_OnBeforeClosePage(page, hForm);
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }

                byte[] saved = SaveDocLocked(doc);
                AppLogger.Action("Forms", $"Applied {edits.Count} AcroForm edit(s) (native PDFium) in {sw.ElapsedMilliseconds}ms");
                if (PdfXfaService.ContainsXfaMarker(saved))
                {
                    try
                    {
                        var syncVals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (PdfFormFieldInfo f in ReadAllFormFieldsLocked(doc, hForm, pageCount))
                        {
                            if (string.IsNullOrWhiteSpace(f.Name) || !changed.Contains(f.Name)) continue;
                            if (f.Kind == PdfFormFieldKind.RadioButton)
                            {
                                if (f.IsChecked)
                                    syncVals[f.Name] = !string.IsNullOrEmpty(f.ExportValue) ? f.ExportValue : f.Value;
                            }
                            else if (f.Kind == PdfFormFieldKind.CheckBox)
                            {
                                syncVals[f.Name] = f.IsChecked ? (string.IsNullOrEmpty(f.ExportValue) ? "Yes" : f.ExportValue) : "Off";
                            }
                            else
                            {
                                syncVals[f.Name] = f.Value;
                            }
                        }
                        if (syncVals.Count > 0)
                            saved = PdfXfaService.SaveFieldValues(saved, password, syncVals);
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("Forms", "The XFA copy of the form could not be filled in", ex.Message);
                        LeftOut.Say("This form holds its entries twice, and only one of the two could be filled in. Adobe Reader may show the old entries. Flatten Form prints what you typed onto the pages.");
                    }
                }
                return saved;
            }
            finally
            {
                if (hForm != IntPtr.Zero) PdfiumNative.FPDFDOC_ExitFormFillEnvironment(hForm);
                if (ffiPin.IsAllocated) ffiPin.Free();
                PdfiumNative.FPDF_CloseDocument(doc);
                if (bufPin.IsAllocated) bufPin.Free();
            }
        }
    }

    public static byte[] ClearAllFormFields(byte[] pdfBytes, string? password)
    {
        List<PdfFormFieldInfo> fields = ReadAllFormFields(pdfBytes, password);
        var edits = new List<PdfFormFieldEdit>();
        foreach (PdfFormFieldInfo f in fields)
        {
            if (f.IsReadOnly) continue;
            if (f.Kind == PdfFormFieldKind.Text && !string.IsNullOrEmpty(f.Value))
                edits.Add(new PdfFormFieldEdit(f.PageIndex, f.AnnotIndex, f.Kind, TextValue: ""));
            else if (f.Kind == PdfFormFieldKind.CheckBox && f.IsChecked)
                edits.Add(new PdfFormFieldEdit(f.PageIndex, f.AnnotIndex, f.Kind, CheckedValue: false));
        }
        return edits.Count == 0 ? pdfBytes : ApplyFormEdits(pdfBytes, password, edits);
    }

    public static PdfDocumentInspection InspectDocument(PdfEngine engine)
    {
        int portrait = 0, landscape = 0, digital = 0, scanned = 0, imgObjs = 0;
        var uniqueSizes = new HashSet<string>();

        byte[] raw = engine.RawBytes;
        string? pwd = engine.OpenedPassword;
        IntPtr doc = IntPtr.Zero;
        GCHandle pin = default;
        int n = 0;
        lock (PdfiumNative.SyncRoot)
        {
            doc = LoadDocLocked(raw, pwd, out pin);
            if (doc != IntPtr.Zero) n = PdfiumNative.FPDF_GetPageCount(doc);
        }
        if (doc != IntPtr.Zero)
        {
            try
            {
                // Yield SyncRoot between pages so viewport rendering never stalls during inspection
                static int CountImagesRecursive(IntPtr obj, int depth)
                {
                    if (depth > 4 || obj == IntPtr.Zero) return 0;
                    int t = PdfiumNative.FPDFPageObj_GetType(obj);
                    if (t == PdfiumNative.FPDF_PAGEOBJ_IMAGE) return 1;
                    if (t == PdfiumNative.FPDF_PAGEOBJ_FORM)
                    {
                        int sub = PdfiumNative.FPDFFormObj_CountObjects(obj);
                        int sum = 0;
                        for (int s = 0; s < sub; s++) sum += CountImagesRecursive(PdfiumNative.FPDFFormObj_GetObject(obj, s), depth + 1);
                        return sum;
                    }
                    return 0;
                }

                for (int p = 0; p < n && p < engine.PageSizes.Count; p++)
                {
                    PdfPageSize sz = engine.PageSizes[p];
                    if (sz.WidthPt > sz.HeightPt + 2.0) landscape++; else portrait++;
                    uniqueSizes.Add($"{Math.Round(sz.WidthPt / 72.0 * 25.4)} × {Math.Round(sz.HeightPt / 72.0 * 25.4)} mm");

                    lock (PdfiumNative.SyncRoot)
                    {
                        IntPtr page = PdfiumNative.FPDF_LoadPage(doc, p);
                        if (page == IntPtr.Zero) continue;
                        try
                        {
                            int objCnt = PdfiumNative.FPDFPage_CountObjects(page);
                            for (int o = 0; o < objCnt; o++)
                                imgObjs += CountImagesRecursive(PdfiumNative.FPDFPage_GetObject(page, o), 0);
                            IntPtr tp = PdfiumNative.FPDFText_LoadPage(page);
                            int chars = 0;
                            if (tp != IntPtr.Zero)
                            {
                                chars = PdfiumNative.FPDFText_CountChars(tp);
                                PdfiumNative.FPDFText_ClosePage(tp);
                            }
                            if (chars >= 10) digital++; else scanned++;
                        }
                        finally
                        {
                            PdfiumNative.FPDF_ClosePage(page);
                        }
                    }
                }
            }
            finally
            {
                lock (PdfiumNative.SyncRoot) { PdfiumNative.FPDF_CloseDocument(doc); }
                if (pin.IsAllocated) pin.Free();
            }
        }

        string sizeSummary = uniqueSizes.Count switch
        {
            0 => "Unknown",
            1 => uniqueSizes.First(),
            <= 3 => string.Join(", ", uniqueSizes),
            _ => $"{uniqueSizes.First()} + {Words.N(uniqueSizes.Count - 1, "other size")}"
        };

        return new PdfDocumentInspection(
            FileName: engine.FileName,
            FileBytes: engine.FileLength,
            PageCount: engine.PageCount,
            PortraitPages: portrait,
            LandscapePages: landscape,
            DigitalPages: digital,
            ScannedImageOnlyPages: scanned,
            EmbeddedImageCount: imgObjs,
            FormFieldCount: engine.ReadFormFields().Count,
            AnnotationCount: engine.ReadAllAnnotations().Count,
            BookmarkCount: engine.GetBookmarks().Count,
            SignatureCount: engine.SignatureCount,
            IsEncrypted: engine.IsEncrypted,
            PageSizeSummary: sizeSummary,
            Metadata: engine.ReadMetadata());
    }

    public static int ExtractAllEmbeddedImages(byte[] pdfBytes, string? password, string outputFolder, string baseName = "image")
    {
        Directory.CreateDirectory(outputFolder);
        string safeBase = string.IsNullOrWhiteSpace(baseName) ? "image" : baseName.Trim();
        foreach (char bad in Path.GetInvalidFileNameChars()) safeBase = safeBase.Replace(bad, '_');
        int exported = 0;

        IntPtr doc = IntPtr.Zero;
        GCHandle pin = default;
        int pageCount;
        lock (PdfiumNative.SyncRoot)
        {
            doc = LoadDocLocked(pdfBytes, password, out pin);
            if (doc == IntPtr.Zero)
                throw new InvalidOperationException("Failed to open PDF for image extraction.");
            pageCount = PdfiumNative.FPDF_GetPageCount(doc);
        }

        try
        {
            for (int p = 0; p < pageCount; p++)
            {
                var pageBitmaps = new List<(BitmapSource Seen, byte[]? Stored)>();
                lock (PdfiumNative.SyncRoot)
                {
                    IntPtr page = PdfiumNative.FPDF_LoadPage(doc, p);
                    if (page == IntPtr.Zero) continue;
                    try
                    {
                        void WalkExtractImages(IntPtr obj, int depth)
                        {
                            if (depth > 4 || obj == IntPtr.Zero) return;
                            int objType = PdfiumNative.FPDFPageObj_GetType(obj);
                            if (objType == PdfiumNative.FPDF_PAGEOBJ_FORM)
                            {
                                int subCnt = PdfiumNative.FPDFFormObj_CountObjects(obj);
                                for (int s = 0; s < subCnt; s++)
                                    WalkExtractImages(PdfiumNative.FPDFFormObj_GetObject(obj, s), depth + 1);
                                return;
                            }
                            if (objType != PdfiumNative.FPDF_PAGEOBJ_IMAGE) return;

                            IntPtr bmp = PdfiumPicture.DrawLocked(doc, page, obj, mostDpi: 0);
                            if (bmp == IntPtr.Zero) return;
                            try
                            {
                                int bw = PdfiumNative.FPDFBitmap_GetWidth(bmp);
                                int bh = PdfiumNative.FPDFBitmap_GetHeight(bmp);
                                int stride = PdfiumNative.FPDFBitmap_GetStride(bmp);
                                int fmt = PdfiumNative.FPDFBitmap_GetFormat(bmp);
                                IntPtr ptr = PdfiumNative.FPDFBitmap_GetBuffer(bmp);
                                if (bw < 4 || bh < 4 || stride <= 0 || ptr == IntPtr.Zero || fmt is < 1 or > 4) return;

                                PixelFormat pf = fmt switch
                                {
                                    1 => PixelFormats.Gray8,
                                    2 => PixelFormats.Bgr24,
                                    3 => PixelFormats.Bgr32,
                                    _ => PixelFormats.Bgra32
                                };
                                int minStride = (bw * pf.BitsPerPixel + 7) / 8;
                                long rawLen = (long)stride * bh;
                                if (stride < minStride || rawLen <= 0 || rawLen > 128L * 1024L * 1024L) return;

                                byte[] raw = new byte[(int)rawLen];
                                Marshal.Copy(ptr, raw, 0, raw.Length);
                                var src = BitmapSource.Create(bw, bh, 96, 96, pf, null, raw, stride);
                                src.Freeze();
                                pageBitmaps.Add((src, depth == 0 ? PdfiumPicture.StoredJpegLocked(obj) : null));
                            }
                            finally
                            {
                                PdfiumNative.FPDFBitmap_Destroy(bmp);
                            }
                        }

                        int objCnt = PdfiumNative.FPDFPage_CountObjects(page);
                        for (int o = 0; o < objCnt; o++)
                            WalkExtractImages(PdfiumNative.FPDFPage_GetObject(page, o), 0);
                    }
                    finally
                    {
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }

                // Encode and write outside SyncRoot so disk I/O never blocks viewport rendering
                foreach (var (seen, stored) in pageBitmaps)
                {
                    exported++;
                    byte[] file = PdfiumPicture.Encode(seen, stored);
                    string outPath = SafeFile.FreePath(outputFolder, $"{safeBase}_p{p + 1}_{exported:D3}.{(PdfiumPicture.IsJpeg(file) ? "jpg" : "png")}");
                    SafeFile.WriteViaTemp(outPath, tmpImg =>
                    {
                        using var fs = new FileStream(tmpImg, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough);
                        fs.Write(file);
                        fs.Flush(flushToDisk: true);
                    });
                }
            }
        }
        finally
        {
            lock (PdfiumNative.SyncRoot) { PdfiumNative.FPDF_CloseDocument(doc); }
            if (pin.IsAllocated) pin.Free();
        }
        AppLogger.Action("Inspector", $"Extracted {exported} embedded image(s) to '{outputFolder}'");
        return exported;
    }

    /// <summary>Adds interactive AcroForm fields (Text, Checkbox, Dropdown, Date) and clickable empty DSC Signature boxes (/FT /Sig) to any unsigned PDF.</summary>
    public static byte[] AddFormFieldsToPdf(byte[] pdfBytes, string? password, IReadOnlyList<FormFieldDesignSpec> specs)
    {
        if (specs.Count == 0) return pdfBytes;
        var sw = Stopwatch.StartNew();

        using var doc = PdfOperations.OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Modify);

        // Ensure /AcroForm exists on Catalog with /Fields, /DR Helvetica font & /NeedAppearances true
        PdfDictionary? acroForm = doc.Internals.Catalog.Elements.GetDictionary("/AcroForm");
        if (acroForm is null)
        {
            acroForm = new PdfDictionary(doc);
            doc.Internals.AddObject(acroForm);
            doc.Internals.Catalog.Elements["/AcroForm"] = acroForm.Reference!;
        }

        PdfArray? fieldsArr = acroForm.Elements.GetArray("/Fields");
        if (fieldsArr is null)
        {
            fieldsArr = new PdfArray(doc);
            acroForm.Elements["/Fields"] = fieldsArr;
        }

        // Ensure standard Helvetica /Helv font exists in /AcroForm /DR /Font
        var helvFont = new PdfDictionary(doc);
        helvFont.Elements["/Type"] = new PdfName("/Font");
        helvFont.Elements["/Subtype"] = new PdfName("/Type1");
        helvFont.Elements["/BaseFont"] = new PdfName("/Helvetica");
        doc.Internals.AddObject(helvFont);

        PdfDictionary? dr = acroForm.Elements.GetDictionary("/DR");
        if (dr is null)
        {
            dr = new PdfDictionary(doc);
            acroForm.Elements["/DR"] = dr;
        }
        PdfDictionary? drFonts = dr.Elements.GetDictionary("/Font");
        if (drFonts is null)
        {
            drFonts = new PdfDictionary(doc);
            dr.Elements["/Font"] = drFonts;
        }
        if (!drFonts.Elements.ContainsKey("/Helv"))
            drFonts.Elements["/Helv"] = helvFont.Reference!;

        acroForm.Elements["/NeedAppearances"] = new PdfBoolean(true);
        if (!acroForm.Elements.ContainsKey("/DA"))
            acroForm.Elements["/DA"] = new PdfString("/Helv 11 Tf 0 0 0 rg");

        bool addedAnySigField = false;
        int seq = 0;

        foreach (FormFieldDesignSpec sp in specs)
        {
            if (sp.PageIndex < 0 || sp.PageIndex >= doc.PageCount) continue;
            seq++;
            PdfPage page = doc.Pages[sp.PageIndex];
            PdfArray? annots = page.Elements.GetArray("/Annots");
            if (annots is null)
            {
                annots = new PdfArray(doc);
                page.Elements["/Annots"] = annots;
            }

            double l = Math.Min(sp.Rect.Left, sp.Rect.Right);
            double r = Math.Max(sp.Rect.Left, sp.Rect.Right);
            double b = Math.Min(sp.Rect.Bottom, sp.Rect.Top);
            double t = Math.Max(sp.Rect.Bottom, sp.Rect.Top);
            // Sizes as the reader sees them. The page may be stored sideways.
            int turn = ((page.Rotate / 90 % 4) + 4) % 4;
            bool onSide = turn % 2 == 1;
            double w = Math.Max(sp.FieldType == FormDesignerFieldType.CheckBox ? 14.0 : 48.0, onSide ? t - b : r - l);
            double h = Math.Max(sp.FieldType == FormDesignerFieldType.CheckBox ? 14.0 : 18.0, onSide ? r - l : t - b);
            if (turn is 1 or 2) l = r - (onSide ? h : w); else r = l + (onSide ? h : w);
            if (turn is 2 or 3) b = t - (onSide ? w : h); else t = b + (onSide ? w : h);

            string safeName = string.IsNullOrWhiteSpace(sp.FieldName) ? $"Field_{seq}_{Guid.NewGuid().ToString("N")[..4]}" : sp.FieldName.Trim();
            string safeTip = string.IsNullOrWhiteSpace(sp.TooltipOrPlaceholder) ? safeName : sp.TooltipOrPlaceholder.Trim();

            var widget = new PdfDictionary(doc);
            widget.Elements["/Type"] = new PdfName("/Annot");
            widget.Elements["/Subtype"] = new PdfName("/Widget");
            widget.Elements["/T"] = new PdfString(safeName);
            widget.Elements["/TU"] = new PdfString(safeTip);
            widget.Elements["/Rect"] = new PdfArray(doc, new PdfReal(l), new PdfReal(b), new PdfReal(r), new PdfReal(t));
            widget.Elements["/F"] = new PdfInteger(4); // Print
            widget.Elements["/P"] = page.Reference!;

            var mk = new PdfDictionary(doc);
            mk.Elements["/BC"] = new PdfArray(doc, new PdfReal(0.24), new PdfReal(0.42), new PdfReal(0.68));
            mk.Elements["/BG"] = new PdfArray(doc, new PdfReal(0.96), new PdfReal(0.98), new PdfReal(1.0));
            if (turn != 0) mk.Elements["/R"] = new PdfInteger(turn * 90);
            widget.Elements["/MK"] = mk;

            switch (sp.FieldType)
            {
                case FormDesignerFieldType.Text:
                case FormDesignerFieldType.MultilineText:
                case FormDesignerFieldType.DateField:
                    widget.Elements["/FT"] = new PdfName("/Tx");
                    widget.Elements["/DA"] = new PdfString("/Helv 11 Tf 0.08 0.10 0.14 rg");
                    int txFlags = (sp.FieldType == FormDesignerFieldType.MultilineText ? 4096 : 0)
                                | (sp.IsRequired ? 2 : 0)
                                | (sp.IsReadOnly ? 1 : 0);
                    if (txFlags != 0)
                        widget.Elements["/Ff"] = new PdfInteger(txFlags);
                    if (!string.IsNullOrEmpty(sp.DefaultValue))
                        widget.Elements["/V"] = new PdfString(sp.DefaultValue);
                    break;

                case FormDesignerFieldType.CheckBox:
                {
                    widget.Elements["/FT"] = new PdfName("/Btn");
                    int chkFlags = (sp.IsRequired ? 2 : 0) | (sp.IsReadOnly ? 1 : 0);
                    if (chkFlags != 0) widget.Elements["/Ff"] = new PdfInteger(chkFlags);
                    bool checkedDef = sp.DefaultValue.Equals("Yes", StringComparison.OrdinalIgnoreCase) || sp.DefaultValue.Equals("true", StringComparison.OrdinalIgnoreCase);
                    widget.Elements["/V"] = new PdfName(checkedDef ? "/Yes" : "/Off");
                    widget.Elements["/AS"] = new PdfName(checkedDef ? "/Yes" : "/Off");

                    string onCmd = string.Create(CultureInfo.InvariantCulture, $"q 0.96 0.98 1 rg 0 0 {w:0.##} {h:0.##} re f 0.15 0.42 0.78 RG 1.1 w 0.6 0.6 {w - 1.2:0.##} {h - 1.2:0.##} re S 0.10 0.36 0.72 RG 1.8 w 1 J 1 j {w * 0.22:0.##} {h * 0.48:0.##} m {w * 0.42:0.##} {h * 0.24:0.##} l {w * 0.80:0.##} {h * 0.76:0.##} l S Q");
                    string offCmd = string.Create(CultureInfo.InvariantCulture, $"q 0.98 0.99 1 rg 0 0 {w:0.##} {h:0.##} re f 0.35 0.45 0.62 RG 1.0 w 0.6 0.6 {w - 1.2:0.##} {h - 1.2:0.##} re S Q");

                    var apOn = CreateFormXObjectStream(doc, w, h, onCmd, helvFont.Reference, turn);
                    var apOff = CreateFormXObjectStream(doc, w, h, offCmd, helvFont.Reference, turn);
                    var apN = new PdfDictionary(doc);
                    apN.Elements["/Yes"] = apOn.Reference!;
                    apN.Elements["/Off"] = apOff.Reference!;
                    var ap = new PdfDictionary(doc);
                    ap.Elements["/N"] = apN;
                    widget.Elements["/AP"] = ap;
                    break;
                }

                case FormDesignerFieldType.Dropdown:
                {
                    widget.Elements["/FT"] = new PdfName("/Ch");
                    int ddFlags = 131072 | (sp.IsRequired ? 2 : 0) | (sp.IsReadOnly ? 1 : 0);
                    widget.Elements["/Ff"] = new PdfInteger(ddFlags);
                    widget.Elements["/DA"] = new PdfString("/Helv 11 Tf 0.08 0.10 0.14 rg");
                    string[] opts = sp.DropdownOptions is { Length: > 0 } ? sp.DropdownOptions : ["Option 1", "Option 2"];
                    var optArr = new PdfArray(doc);
                    foreach (string o in opts) optArr.Elements.Add(new PdfString(o.Trim()));
                    widget.Elements["/Opt"] = optArr;
                    string defVal = !string.IsNullOrWhiteSpace(sp.DefaultValue) ? sp.DefaultValue : opts[0].Trim();
                    widget.Elements["/V"] = new PdfString(defVal);
                    break;
                }

                case FormDesignerFieldType.RadioGroup:
                {
                    string[] rOpts = sp.DropdownOptions is { Length: >= 2 } ? sp.DropdownOptions : ["Option1", "Option2"];
                    string chosen = string.IsNullOrWhiteSpace(sp.DefaultValue) ? rOpts[0] : sp.DefaultValue.Trim();

                    var parentRadio = new PdfDictionary(doc);
                    parentRadio.Elements["/FT"] = new PdfName("/Btn");
                    parentRadio.Elements["/T"] = new PdfString(safeName);
                    parentRadio.Elements["/TU"] = new PdfString(safeTip);
                    int rFlags = 49152 | (sp.IsRequired ? 2 : 0) | (sp.IsReadOnly ? 1 : 0);
                    parentRadio.Elements["/Ff"] = new PdfInteger(rFlags);
                    var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var optKeys = new string[rOpts.Length];
                    int chosenIdx = -1;
                    for (int ri = 0; ri < rOpts.Length; ri++)
                    {
                        string cleaned = Regex.Replace(rOpts[ri].Trim(), @"[^A-Za-z0-9_]", "_").Trim('_');
                        string baseKey = string.IsNullOrEmpty(cleaned) ? $"Opt{ri + 1}" : cleaned;
                        string candidate = "/" + baseKey;
                        int dup = 2;
                        while (!usedKeys.Add(candidate)) candidate = $"/{baseKey}_{dup++}";
                        optKeys[ri] = candidate;
                        if (chosenIdx < 0 && string.Equals(rOpts[ri].Trim(), chosen, StringComparison.OrdinalIgnoreCase))
                            chosenIdx = ri;
                    }
                    if (chosenIdx < 0) chosenIdx = 0;
                    string chosenKey = optKeys[chosenIdx];
                    parentRadio.Elements["/V"] = new PdfName(chosenKey);
                    var kidsArr = new PdfArray(doc);
                    parentRadio.Elements["/Kids"] = kidsArr;
                    doc.Internals.AddObject(parentRadio);

                    double stepX = Math.Max(22.0, w / rOpts.Length);
                    double rSize = Math.Clamp(Math.Min(h, 16.0), 12.0, 18.0);
                    for (int ri = 0; ri < rOpts.Length; ri++)
                    {
                        string optKey = optKeys[ri];
                        bool isSel = ri == chosenIdx;

                        // Beside each other from the left, as seen; each circle on the lower edge
                        (double rx, double ry) = turn switch
                        {
                            1 => (r - rSize, b + ri * stepX),
                            2 => (r - ri * stepX - rSize, t - rSize),
                            3 => (l, t - ri * stepX - rSize),
                            _ => (l + ri * stepX, b),
                        };
                        var kid = new PdfDictionary(doc);
                        kid.Elements["/Type"] = new PdfName("/Annot");
                        kid.Elements["/Subtype"] = new PdfName("/Widget");
                        kid.Elements["/Parent"] = parentRadio.Reference!;
                        kid.Elements["/P"] = page.Reference!;
                        kid.Elements["/F"] = new PdfInteger(4);
                        kid.Elements["/Rect"] = new PdfArray(doc, new PdfReal(rx), new PdfReal(ry), new PdfReal(rx + rSize), new PdfReal(ry + rSize));
                        kid.Elements["/AS"] = new PdfName(isSel ? optKey : "/Off");

                        string onCmd = string.Create(CultureInfo.InvariantCulture, $"q 0.96 0.98 1 rg 0 0 {rSize:0.##} {rSize:0.##} re f 0.15 0.42 0.78 RG 1.1 w 1 1 {rSize - 2:0.##} {rSize - 2:0.##} re S 0.10 0.36 0.72 rg {rSize * 0.28:0.##} {rSize * 0.28:0.##} {rSize * 0.44:0.##} {rSize * 0.44:0.##} re f Q");
                        string offCmd = string.Create(CultureInfo.InvariantCulture, $"q 0.98 0.99 1 rg 0 0 {rSize:0.##} {rSize:0.##} re f 0.35 0.45 0.62 RG 1.0 w 1 1 {rSize - 2:0.##} {rSize - 2:0.##} re S Q");
                        var apOn = CreateFormXObjectStream(doc, rSize, rSize, onCmd, helvFont.Reference, turn);
                        var apOff = CreateFormXObjectStream(doc, rSize, rSize, offCmd, helvFont.Reference, turn);
                        var apN = new PdfDictionary(doc);
                        apN.Elements[optKey] = apOn.Reference!;
                        apN.Elements["/Off"] = apOff.Reference!;
                        var ap = new PdfDictionary(doc);
                        ap.Elements["/N"] = apN;
                        kid.Elements["/AP"] = ap;

                        doc.Internals.AddObject(kid);
                        kidsArr.Elements.Add(kid.Reference!);
                        annots.Elements.Add(kid.Reference!);
                    }
                    fieldsArr.Elements.Add(parentRadio.Reference!);
                    continue;
                }

                case FormDesignerFieldType.SignatureBox:
                {
                    addedAnySigField = true;
                    widget.Elements["/FT"] = new PdfName("/Sig");
                    string asciiLabel = new string($"Sign Here: {safeTip}".Select(ch => ch >= 32 && ch <= 126 && ch != '(' && ch != ')' && ch != '\\' ? ch : ' ').ToArray()).Trim();
                    if (asciiLabel.Length > 36) asciiLabel = asciiLabel[..35] + "...";
                    double fs = Math.Clamp(h * 0.22, 7.5, 11.0);
                    string sigApCmd = string.Create(CultureInfo.InvariantCulture,
                        $"q 0.965 0.985 1 rg 0 0 {w:0.##} {h:0.##} re f " +
                        $"0.20 0.45 0.78 RG 0.9 w [4 3] 0 d 0.8 0.8 {w - 1.6:0.##} {h - 1.6:0.##} re S [] 0 d " +
                        $"BT /Helv {fs:0.##} Tf 0.16 0.34 0.62 rg 10 {Math.Max(6.0, (h - fs) * 0.5):0.##} Td ({asciiLabel}) Tj ET Q");
                    var apSig = CreateFormXObjectStream(doc, w, h, sigApCmd, helvFont.Reference, turn);
                    var ap = new PdfDictionary(doc);
                    ap.Elements["/N"] = apSig.Reference!;
                    widget.Elements["/AP"] = ap;
                    break;
                }
            }

            doc.Internals.AddObject(widget);
            annots.Elements.Add(widget.Reference!);
            fieldsArr.Elements.Add(widget.Reference!);
        }

        if (addedAnySigField && !acroForm.Elements.ContainsKey("/SigFlags"))
            acroForm.Elements["/SigFlags"] = new PdfInteger(1); // SignaturesExist placeholder

        using var outMs = new MemoryStream();
        doc.Save(outMs, closeStream: false);
        AppLogger.Action("Forms", $"Added {specs.Count} designed form/DSC field(s) in {sw.ElapsedMilliseconds}ms");
        return outMs.ToArray();
    }

    private static PdfDictionary CreateFormXObjectStream(PdfDocument doc, double w, double h, string asciiContent, PdfReference? helvFontRef, int turn = 0)
    {
        var xobj = new PdfDictionary(doc);
        xobj.Elements["/Type"] = new PdfName("/XObject");
        xobj.Elements["/Subtype"] = new PdfName("/Form");
        xobj.Elements["/FormType"] = new PdfInteger(1);
        xobj.Elements["/BBox"] = new PdfArray(doc, new PdfReal(0), new PdfReal(0), new PdfReal(w), new PdfReal(h));
        if (turn != 0)
        {
            (int cos, int sin) = turn switch { 1 => (0, 1), 2 => (-1, 0), _ => (0, -1) };
            xobj.Elements["/Matrix"] = new PdfArray(doc, new PdfInteger(cos), new PdfInteger(sin), new PdfInteger(-sin), new PdfInteger(cos), new PdfInteger(0), new PdfInteger(0));
        }
        if (helvFontRef is not null)
        {
            var res = new PdfDictionary(doc);
            var fnt = new PdfDictionary(doc);
            fnt.Elements["/Helv"] = helvFontRef;
            res.Elements["/Font"] = fnt;
            xobj.Elements["/Resources"] = res;
        }
        xobj.CreateStream(Encoding.ASCII.GetBytes(asciiContent));
        doc.Internals.AddObject(xobj);
        return xobj;
    }

    public static byte[] CreateSyntheticFillableFormPdf()
    {
        var sb = new StringBuilder();
        var offsets = new List<int> { 0 };
        void AddObj(int num, string body)
        {
            while (offsets.Count <= num) offsets.Add(0);
            offsets[num] = Encoding.ASCII.GetByteCount(sb.ToString());
            sb.Append(num).Append(" 0 obj\n").Append(body).Append("\nendobj\n");
        }

        string pageContent =
            "q 0.11 0.25 0.45 rg 40 760 515 44 re f Q\n" +
            "BT /F1 15 Tf 1 1 1 rg 54 776 Td (MERIDIAN TRADING PVT LTD - INTERACTIVE FORM 15G) Tj ET\n" +
            "BT /F1 11 Tf 0.1 0.1 0.1 rg " +
            "50 726 Td (Assessee / Declarant Name:) Tj " +
            "0 -48 Td (Permanent Account Number \\(PAN\\):) Tj " +
            "0 -48 Td (Resident Taxpayer Status:) Tj " +
            "0 -48 Td (Assessment Year:) Tj " +
            "0 -48 Td (Tax Regime Option:) Tj " +
            "168 0 Td (Old Regime) Tj 95 0 Td (New Regime) Tj ET\n" +
            "0.75 0.78 0.84 RG 0.8 w 40 500 515 245 re S\n";

        sb.Append("%PDF-1.4\n");
        AddObj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 10 0 R >>");
        AddObj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        AddObj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R /Annots [6 0 R 7 0 R 8 0 R 9 0 R 12 0 R 13 0 R] >>");
        AddObj(4, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        AddObj(5, $"<< /Length {Encoding.ASCII.GetByteCount(pageContent)} >>\nstream\n{pageContent}endstream");
        AddObj(6, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (AssesseeName) /TU (Full Legal Name) /V (Meridian Trading Pvt Ltd) /DA (/F1 11 Tf 0 0 0 rg) /Rect [225 716 530 740] /MK << /BC [0.35 0.45 0.65] /BG [0.96 0.98 1.0] >> /P 3 0 R >>");
        AddObj(7, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (AssesseePAN) /TU (10-char PAN) /V (ABCPE1234F) /DA (/F1 11 Tf 0 0 0 rg) /Rect [225 668 400 692] /MK << /BC [0.35 0.45 0.65] /BG [0.96 0.98 1.0] >> /P 3 0 R >>");
        AddObj(8, "<< /Type /Annot /Subtype /Widget /FT /Btn /T (IsResident) /TU (Resident Indian Taxpayer) /V /Yes /AS /Yes /Rect [225 622 243 640] /MK << /BC [0.25 0.35 0.55] /BG [0.96 0.98 1.0] /CA (4) >> /P 3 0 R >>");
        AddObj(9, "<< /Type /Annot /Subtype /Widget /FT /Ch /Ff 131072 /T (AssessmentYear) /TU (Select Assessment Year) /Opt [(AY 2025-26) (AY 2026-27) (AY 2027-28)] /V (AY 2026-27) /I [1] /DA (/F1 11 Tf 0 0 0 rg) /Rect [225 572 390 596] /MK << /BC [0.35 0.45 0.65] /BG [0.96 0.98 1.0] >> /P 3 0 R >>");
        AddObj(10, "<< /Fields [6 0 R 7 0 R 8 0 R 9 0 R 11 0 R] /NeedAppearances true /DR << /Font << /F1 4 0 R >> >> /DA (/F1 11 Tf 0 0 0 rg) >>");
        AddObj(11, "<< /FT /Btn /Ff 49152 /T (TaxRegime) /TU (Choose Tax Regime) /V /New /Kids [12 0 R 13 0 R] >>");
        AddObj(12, "<< /Type /Annot /Subtype /Widget /Parent 11 0 R /Rect [196 526 212 542] /AS /Off /AP << /N << /Old 14 0 R /Off 15 0 R >> >> /MK << /BC [0.25 0.35 0.55] >> /P 3 0 R >>");
        AddObj(13, "<< /Type /Annot /Subtype /Widget /Parent 11 0 R /Rect [292 526 308 542] /AS /New /AP << /N << /New 14 0 R /Off 15 0 R >> >> /MK << /BC [0.25 0.35 0.55] >> /P 3 0 R >>");
        AddObj(14, "<< /Type /XObject /Subtype /Form /BBox [0 0 16 16] /Length 49 >>\nstream\n0.15 0.45 0.85 rg 3 3 10 10 re f 0 0 0 RG 1 1 14 14 re S\nendstream");
        AddObj(15, "<< /Type /XObject /Subtype /Form /BBox [0 0 16 16] /Length 26 >>\nstream\n0.3 0.3 0.3 RG 1 1 14 14 re S\nendstream");

        int xrefPos = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
        for (int i = 1; i < offsets.Count; i++)
            sb.Append(offsets[i].ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        sb.Append($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private delegate uint FormStrGetter(IntPtr hForm, IntPtr annot, ushort[]? buf, uint len);

    private static string ReadFormStr(FormStrGetter getter, IntPtr hForm, IntPtr annot)
    {
        uint bytes = getter(hForm, annot, null, 0);
        if (bytes <= 2) return string.Empty;
        var buf = new ushort[bytes / 2];
        uint got = getter(hForm, annot, buf, bytes);
        int chars = (int)(got / 2);
        while (chars > 0 && buf[chars - 1] == 0) chars--;
        if (chars <= 0) return string.Empty;
        var arr = new char[chars];
        for (int i = 0; i < chars; i++) arr[i] = (char)buf[i];
        return new string(arr);
    }

    private static string ReadOptionLabel(IntPtr hForm, IntPtr annot, int index)
    {
        uint bytes = PdfiumNative.FPDFAnnot_GetOptionLabel(hForm, annot, index, null, 0);
        if (bytes <= 2) return string.Empty;
        var buf = new ushort[bytes / 2];
        uint got = PdfiumNative.FPDFAnnot_GetOptionLabel(hForm, annot, index, buf, bytes);
        int chars = (int)(got / 2);
        while (chars > 0 && buf[chars - 1] == 0) chars--;
        if (chars <= 0) return string.Empty;
        var arr = new char[chars];
        for (int i = 0; i < chars; i++) arr[i] = (char)buf[i];
        return new string(arr);
    }

    private static IntPtr LoadDocLocked(byte[] pdfBytes, string? password, out GCHandle pin)
    {
        pin = default;
        if (pdfBytes is null || pdfBytes.Length == 0) return IntPtr.Zero;
        pin = GCHandle.Alloc(pdfBytes, GCHandleType.Pinned);
        IntPtr doc = PdfiumNative.FPDF_LoadMemDocument(pin.AddrOfPinnedObject(), pdfBytes.Length, password);
        if (doc == IntPtr.Zero) { pin.Free(); pin = default; }
        return doc;
    }

    private static byte[] SaveDocLocked(IntPtr doc)
    {
        using var ms = new MemoryStream(65536);
        byte[]? scratch = null;
        PdfiumNative.WriteBlockCallback writer = (_, pData, size) =>
        {
            if (size == 0) return 1;
            int len = checked((int)size);
            if (scratch is null || scratch.Length < len)
                scratch = new byte[Math.Max(len, 65536)];
            Marshal.Copy(pData, scratch, 0, len);
            ms.Write(scratch, 0, len);
            return 1;
        };
        var fw = new PdfiumNative.FPDF_FILEWRITE { Version = 1, WriteBlock = writer };
        bool ok = PdfiumNative.FPDF_SaveAsCopy(doc, ref fw, PdfiumNative.FPDF_NO_INCREMENTAL);
        GC.KeepAlive(writer);
        if (!ok) throw new InvalidOperationException("PDFium failed to save form document.");
        return ms.ToArray();
    }
}
