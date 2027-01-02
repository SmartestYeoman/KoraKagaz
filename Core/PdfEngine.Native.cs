using System.Security.Cryptography;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;


internal static class PdfiumNative
{
    public static readonly object SyncRoot = new();
    private const string Dll = "pdfium";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_InitLibrary();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDF_GetLastError();

    [DllImport(Dll, EntryPoint = "FPDF_LoadMemDocument", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_LoadMemDocument_Raw(IntPtr dataBuf, int size, [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);
    public static IntPtr FPDF_LoadMemDocument(IntPtr dataBuf, int size, string? password) { IntPtr h = FPDF_LoadMemDocument_Raw(dataBuf, size, password); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumDocAcquire(); return h; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int GetBlockCallback(IntPtr param, uint position, IntPtr pBuf, uint size);

    [StructLayout(LayoutKind.Sequential)]
    public struct FPDF_FILEACCESS
    {
        public uint FileLen;
        public IntPtr GetBlock;
        public IntPtr Param;
    }

    [DllImport(Dll, EntryPoint = "FPDF_LoadCustomDocument", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_LoadCustomDocument_Raw(IntPtr pFileAccess, [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);
    public static IntPtr FPDF_LoadCustomDocument(IntPtr pFileAccess, string? password) { IntPtr h = FPDF_LoadCustomDocument_Raw(pFileAccess, password); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumDocAcquire(); return h; }

    [DllImport(Dll, EntryPoint = "FPDF_CloseDocument", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_CloseDocument_Raw(IntPtr document);
    public static void FPDF_CloseDocument(IntPtr document) { if (document == IntPtr.Zero) return; FPDF_CloseDocument_Raw(document); NativeResourceTracker.OnPdfiumDocRelease(); }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDF_GetSecurityHandlerRevision(IntPtr document);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDF_GetDocPermissions(IntPtr document);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDF_GetPageCount(IntPtr document);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDF_GetPageSizeByIndex(IntPtr document, int pageIndex, out double width, out double height);

    [DllImport(Dll, EntryPoint = "FPDF_LoadPage", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_LoadPage_Raw(IntPtr document, int pageIndex);
    public static IntPtr FPDF_LoadPage(IntPtr document, int pageIndex) { IntPtr h = FPDF_LoadPage_Raw(document, pageIndex); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumPageAcquire(); return h; }

    [DllImport(Dll, EntryPoint = "FPDF_ClosePage", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_ClosePage_Raw(IntPtr page);
    public static void FPDF_ClosePage(IntPtr page) { if (page == IntPtr.Zero) return; FPDF_ClosePage_Raw(page); NativeResourceTracker.OnPdfiumPageRelease(); }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern double FPDF_GetPageWidth(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern double FPDF_GetPageHeight(IntPtr page);

    [DllImport(Dll, EntryPoint = "FPDFBitmap_Create", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFBitmap_Create_Raw(int width, int height, int alpha);
    public static IntPtr FPDFBitmap_Create(int width, int height, int alpha) { IntPtr h = FPDFBitmap_Create_Raw(width, height, alpha); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumBitmapAcquire(); return h; }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    // Drawing in steps (fpdf_progressive.h): PDFium asks between two steps whether it should stop
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int NeedToPauseNow(IntPtr pause);

    [StructLayout(LayoutKind.Sequential)]
    public struct IFSDK_PAUSE { public int Version; public IntPtr NeedToPauseNow; public IntPtr User; }

    public const int FPDF_RENDER_TOBECONTINUED = 1;
    public const int FPDF_RENDER_DONE = 2;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDF_RenderPageBitmap_Start(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags, ref IFSDK_PAUSE pause);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_RenderPage_Close(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDF_PageToDevice(IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, double pageX, double pageY, out int deviceX, out int deviceY);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFBitmap_GetBuffer(IntPtr bitmap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFBitmap_GetStride(IntPtr bitmap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFBitmap_GetWidth(IntPtr bitmap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFBitmap_GetHeight(IntPtr bitmap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFBitmap_GetFormat(IntPtr bitmap);

    [DllImport(Dll, EntryPoint = "FPDFBitmap_Destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFBitmap_Destroy_Raw(IntPtr bitmap);
    public static void FPDFBitmap_Destroy(IntPtr bitmap) { if (bitmap == IntPtr.Zero) return; FPDFBitmap_Destroy_Raw(bitmap); NativeResourceTracker.OnPdfiumBitmapRelease(); }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_DeviceToPage(IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int deviceX, int deviceY, out double pageX, out double pageY);

    [DllImport(Dll, EntryPoint = "FPDFText_LoadPage", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFText_LoadPage_Raw(IntPtr page);
    public static IntPtr FPDFText_LoadPage(IntPtr page) { IntPtr h = FPDFText_LoadPage_Raw(page); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumTextPageAcquire(); return h; }

    [DllImport(Dll, EntryPoint = "FPDFText_GetCharAngle", CallingConvention = CallingConvention.Cdecl)]
    public static extern float FPDFText_GetCharAngle(IntPtr textPage, int index);

    [DllImport(Dll, EntryPoint = "FPDFText_ClosePage", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFText_ClosePage_Raw(IntPtr textPage);
    public static void FPDFText_ClosePage(IntPtr textPage) { if (textPage == IntPtr.Zero) return; IndicOrder.Forget(textPage); FPDFText_ClosePage_Raw(textPage); NativeResourceTracker.OnPdfiumTextPageRelease(); }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFText_CountChars(IntPtr textPage);

    [DllImport(Dll, EntryPoint = "FPDFText_GetUnicode", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDFText_GetUnicode_Raw(IntPtr textPage, int index);
    /// <summary>Some programs store every hyphen as a "soft" one, a sign other programs may leave out. It is drawn on the page, so it is a hyphen: 01-04-2026 must not become 01042026.</summary>
    public static uint FPDFText_GetUnicode(IntPtr textPage, int index)
    {
        uint c = StoredLetter(textPage, index);
        return IndicOrder.IsIndic(c) && IndicOrder.Of(textPage).Changed.TryGetValue(index, out var right) ? right.Read : c;
    }
    /// <summary>The letter as the file has it, which for Hindi can be in the order it is drawn.</summary>
    internal static uint StoredLetter(IntPtr textPage, int index) => FPDFText_GetUnicode_Raw(textPage, index) is var c && c is 0x00AD or LineEndHyphen ? '-' : c;
    /// <summary>What PDFium gives for a hyphen at the end of a line whose word goes on in the next one. In a whole text it stands as U+FFFE.</summary>
    private const uint LineEndHyphen = 2;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFText_GetCharBox(IntPtr textPage, int index, out double left, out double right, out double bottom, out double top);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFText_GetCharOrigin(IntPtr textPage, int index, out double x, out double y);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern double FPDFText_GetFontSize(IntPtr textPage, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFText_GetFontInfo(IntPtr textPage, int index, [Out] byte[]? buffer, uint buflen, out int flags);

    /// <summary>The text object of the page to which a letter belongs.</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFText_GetTextObject(IntPtr textPage, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFText_GetFontWeight(IntPtr textPage, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFText_GetMatrix(IntPtr textPage, int index, out FS_MATRIX matrix);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFText_GetFillColor(IntPtr textPage, int index, out uint r, out uint g, out uint b, out uint a);

    [DllImport(Dll, EntryPoint = "FPDFText_GetText", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_GetText_Raw(IntPtr textPage, int startIndex, int count, [Out] ushort[] result);
    public static int FPDFText_GetText(IntPtr textPage, int startIndex, int count, ushort[] result)
    {
        int written = FPDFText_GetText_Raw(textPage, startIndex, count, result);
        for (int i = 0; i < written - 1; i++) if (result[i] is (ushort)LineEndHyphen or 0xFFFE) result[i] = '-';
        if (!Array.Exists(result, c => IndicOrder.IsIndic(c)) || IndicOrder.Of(textPage).Changed is not { Count: > 0 } changed) return written;
        // Only when every letter stands where it is expected: PDFium can leave out some that it counts
        for (int i = 0; i < written - 1; i++) if (changed.TryGetValue(startIndex + i, out var was) && was.Stored != result[i]) return written;
        for (int i = 0; i < written - 1; i++) if (changed.TryGetValue(startIndex + i, out var right)) result[i] = (ushort)right.Read;
        return written;
    }

    [DllImport(Dll, EntryPoint = "FPDFText_GetBoundedText", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_GetBoundedText_Raw(IntPtr textPage, double left, double top, double right, double bottom, [Out] ushort[]? buffer, int buflen);
    public static int FPDFText_GetBoundedText(IntPtr textPage, double left, double top, double right, double bottom, ushort[]? buffer, int buflen)
    {
        int written = FPDFText_GetBoundedText_Raw(textPage, left, top, right, bottom, buffer, buflen);
        if (buffer is not null && Array.Exists(buffer, c => IndicOrder.IsIndic(c)) && IndicOrder.Of(textPage).Fonts is { Count: > 0 } fonts) InOrder(buffer, Math.Min(written, buflen), fonts.Values.Any(f => f.Left), fonts.Values.Any(f => f.Above));
        return written;
    }
    private static void InOrder(ushort[] text, int count, bool left, bool above)
    {
        uint[] held = [.. text.Take(count).Select(c => (uint)c)];
        if (IndicOrder.Order(held, left, above) is { } order) for (int i = 0; i < count; i++) text[i] = (ushort)held[order[i]];
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFText_FindStart(IntPtr textPage, [MarshalAs(UnmanagedType.LPWStr)] string findWhat, uint flags, int startIndex);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFText_FindNext(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFText_GetSchResultIndex(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFText_GetSchCount(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFText_FindClose(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFText_CountRects(IntPtr textPage, int startIndex, int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFText_GetRect(IntPtr textPage, int rectIndex, out double left, out double top, out double right, out double bottom);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFBookmark_GetFirstChild(IntPtr document, IntPtr bookmark);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFBookmark_GetNextSibling(IntPtr document, IntPtr bookmark);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFBookmark_GetTitle(IntPtr bookmark, [Out] byte[]? buffer, uint buflen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFBookmark_GetDest(IntPtr document, IntPtr bookmark);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFBookmark_GetAction(IntPtr bookmark);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFAction_GetDest(IntPtr document, IntPtr action);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFDest_GetDestPageIndex(IntPtr document, IntPtr dest);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFDest_GetLocationInPage(
        IntPtr dest,
        [MarshalAs(UnmanagedType.Bool)] out bool hasXVal,
        [MarshalAs(UnmanagedType.Bool)] out bool hasYVal,
        [MarshalAs(UnmanagedType.Bool)] out bool hasZoomVal,
        out float x,
        out float y,
        out float zoom);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_GetNamedDestByName(IntPtr document, [MarshalAs(UnmanagedType.LPStr)] string name);

    // --- Native Lossless Document Creation, Import & Save (fpdf_ppo.h, fpdf_save.h) ---

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDF_GetPageBoundingBox(IntPtr page, out FS_RECTF rect);

    /// <summary>The area an object is cut to. Belongs to the object and is not closed.</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFPageObj_GetClipPath(IntPtr pageObject);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFClipPath_CountPaths(IntPtr clipPath);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFClipPath_CountPathSegments(IntPtr clipPath, int pathIndex);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFClipPath_GetPathSegment(IntPtr clipPath, int pathIndex, int segmentIndex);

    [StructLayout(LayoutKind.Sequential)]
    public struct FS_RECTF
    {
        public float Left;
        public float Top;
        public float Right;
        public float Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FS_QUADPOINTSF
    {
        public float X1, Y1;
        public float X2, Y2;
        public float X3, Y3;
        public float X4, Y4;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int WriteBlockCallback(IntPtr pThis, IntPtr pData, uint size);

    [StructLayout(LayoutKind.Sequential)]
    public struct FPDF_FILEWRITE
    {
        public int Version;
        public WriteBlockCallback WriteBlock;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FS_POINTF
    {
        public float X;
        public float Y;
    }

    public const uint FPDF_NO_INCREMENTAL = 2;
    public const int FPDF_ANNOT_TEXT = 1;
    public const int FPDF_ANNOT_LINK = 2;
    public const int FPDF_ANNOT_FREETEXT = 3;
    public const int FPDF_ANNOT_LINE = 4;
    public const int FPDF_ANNOT_SQUARE = 5;
    public const int FPDF_ANNOT_CIRCLE = 6;
    public const int FPDF_ANNOT_HIGHLIGHT = 9;
    public const int FPDF_ANNOT_UNDERLINE = 10;
    public const int FPDF_ANNOT_SQUIGGLY = 11;
    public const int FPDF_ANNOT_STRIKEOUT = 12;
    public const int FPDF_ANNOT_STAMP = 13;
    public const int FPDF_ANNOT_INK = 15;
    public const int FPDF_ANNOT_POPUP = 16;
    public const int FPDF_ANNOT_WIDGET = 20;
    public const int FPDFANNOT_COLORTYPE_Color = 0;
    public const int FPDFANNOT_COLORTYPE_InteriorColor = 1;
    public const int FPDF_ANNOT_APPEARANCEMODE_NORMAL = 0;
    public const int FPDF_FILLMODE_ALTERNATE = 1;

    [DllImport(Dll, EntryPoint = "FPDF_CreateNewDocument", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_CreateNewDocument_Raw();
    public static IntPtr FPDF_CreateNewDocument() { IntPtr h = FPDF_CreateNewDocument_Raw(); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumDocAcquire(); return h; }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDF_ImportPagesByIndex(
        IntPtr destDoc,
        IntPtr srcDoc,
        int[]? pageIndices,
        uint length,
        int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDF_CopyViewerPreferences(IntPtr destDoc, IntPtr srcDoc);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDF_SaveAsCopy(IntPtr document, ref FPDF_FILEWRITE pFileWrite, uint flags);

    // --- Native Page Rotation & Vector Content Editing (fpdf_edit.h) ---

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPage_GetRotation(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFPage_SetRotation(IntPtr page, int rotate);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFPageObj_CreateNewRect(float x, float y, float w, float h);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFPageObj_CreateNewPath(float x, float y);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPath_MoveTo(IntPtr path, float x, float y);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPath_BezierTo(IntPtr path, float x1, float y1, float x2, float y2, float x3, float y3);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPath_LineTo(IntPtr path, float x, float y);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPath_Close(IntPtr path);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFPageObj_NewImageObj(IntPtr document);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFImageObj_SetBitmap(IntPtr pages, int count, IntPtr imageObject, IntPtr bitmap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFImageObj_SetMatrix(IntPtr imageObject, double a, double b, double c, double d, double e, double f);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPageObj_SetFillColor(IntPtr pageObject, uint r, uint g, uint b, uint a);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPageObj_SetStrokeColor(IntPtr pageObject, uint r, uint g, uint b, uint a);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPageObj_SetStrokeWidth(IntPtr pageObject, float width);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPath_SetDrawMode(IntPtr path, int fillmode, [MarshalAs(UnmanagedType.Bool)] bool stroke);

    [DllImport(Dll, EntryPoint = "FPDFText_LoadStandardFont", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFText_LoadStandardFont_Raw(IntPtr document, [MarshalAs(UnmanagedType.LPStr)] string font);
    public static IntPtr FPDFText_LoadStandardFont(IntPtr document, string font) { IntPtr h = FPDFText_LoadStandardFont_Raw(document, font); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumFontAcquire(); return h; }

    public const int FPDF_FONT_TYPE1 = 1;
    public const int FPDF_FONT_TRUETYPE = 2;
    public const int FPDF_PAGEOBJ_TEXT = 1;

    [DllImport(Dll, EntryPoint = "FPDFText_LoadFont", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFText_LoadFont_Raw(IntPtr document, byte[] data, uint size, int fontType, [MarshalAs(UnmanagedType.Bool)] bool cid);
    public static IntPtr FPDFText_LoadFont(IntPtr document, byte[] data, uint size, int fontType, bool cid) { IntPtr h = FPDFText_LoadFont_Raw(document, data, size, fontType, cid); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumFontAcquire(); return h; }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPage_RemoveObject(IntPtr page, IntPtr pageObject);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFPageObj_Destroy(IntPtr pageObject);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFTextObj_GetFontSize(IntPtr textObject, out float size);

    [DllImport(Dll, EntryPoint = "FPDFTextObj_GetText", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDFTextObj_GetText_Raw(IntPtr textObject, IntPtr textPage, [Out] ushort[]? buffer, uint length);
    public static uint FPDFTextObj_GetText(IntPtr textObject, IntPtr textPage, ushort[]? buffer, uint length)
    {
        uint bytes = FPDFTextObj_GetText_Raw(textObject, textPage, buffer, length);
        if (buffer is not null && Array.Exists(buffer, c => IndicOrder.IsIndic(c)) && IndicOrder.Of(textPage).Fonts.TryGetValue(FPDFTextObj_GetFont(textObject), out var way)) InOrder(buffer, (int)Math.Min(buffer.Length, bytes / 2), way.Left, way.Above);
        return bytes;
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFFont_GetGlyphWidth(IntPtr font, uint glyph, float fontSize, out float width);

    [DllImport(Dll, EntryPoint = "FPDFFont_Close", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFFont_Close_Raw(IntPtr font);
    public static void FPDFFont_Close(IntPtr font) { if (font == IntPtr.Zero) return; FPDFFont_Close_Raw(font); NativeResourceTracker.OnPdfiumFontRelease(); }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFPageObj_CreateTextObj(IntPtr document, IntPtr font, float fontSize);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFText_SetText(IntPtr textObject, [MarshalAs(UnmanagedType.LPWStr)] string text);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPageObj_GetBounds(IntPtr pageObject, out float left, out float bottom, out float right, out float top);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFPageObj_Transform(IntPtr pageObject, double a, double b, double c, double d, double e, double f);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFPage_InsertObject(IntPtr page, IntPtr pageObject);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPage_GenerateContent(IntPtr page);

    // --- Page Boxes, Flattening & Metadata (fpdf_transformpage.h, fpdf_flatten.h, fpdf_doc.h) ---

    public const int FLAT_NORMALDISPLAY = 0;
    public const int FLAT_PRINT = 1;
    public const int FLATTEN_FAIL = 0;
    public const int FLATTEN_SUCCESS = 1;
    public const int FLATTEN_NOTHINGTODO = 2;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPage_GetMediaBox(IntPtr page, out float left, out float bottom, out float right, out float top);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPage_GetCropBox(IntPtr page, out float left, out float bottom, out float right, out float top);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDFPage_SetCropBox(IntPtr page, float left, float bottom, float right, float top);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPage_Flatten(IntPtr page, int nFlag);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDF_GetMetaText(IntPtr document, [MarshalAs(UnmanagedType.LPStr)] string tag, [Out] ushort[]? buffer, uint buflen);

    // --- Interactive AcroForm (fpdf_formfill.h, fpdf_annot.h) ---

    public const int FPDF_FORMFIELD_UNKNOWN = 0;
    public const int FPDF_FORMFIELD_PUSHBUTTON = 1;
    public const int FPDF_FORMFIELD_CHECKBOX = 2;
    public const int FPDF_FORMFIELD_RADIOBUTTON = 3;
    public const int FPDF_FORMFIELD_COMBOBOX = 4;
    public const int FPDF_FORMFIELD_LISTBOX = 5;
    public const int FPDF_FORMFIELD_TEXTFIELD = 6;
    public const int FPDF_FORMFIELD_SIGNATURE = 7;
    public const int FPDF_FORMFLAG_READONLY = 1 << 0;
    public const int FPDF_FORMFLAG_TEXT_MULTILINE = 1 << 12;
    public const int FPDF_PAGEOBJ_IMAGE = 3;
    public const int FPDF_PAGEOBJ_SHADING = 4;

    // Size=512 (zero-initialized) safely covers full PDFium v161+ FPDF_FORMFILLINFO (v1 + v2/XFA callback slots)
    [StructLayout(LayoutKind.Explicit, Size = 512)]
    public struct FPDF_FORMFILLINFO
    {
        [FieldOffset(0)] public int version;
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDF_GetFormType(IntPtr document);

    [DllImport(Dll, EntryPoint = "FPDFDOC_InitFormFillEnvironment", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFDOC_InitFormFillEnvironment_Raw(IntPtr document, IntPtr formInfo);
    public static IntPtr FPDFDOC_InitFormFillEnvironment(IntPtr document, IntPtr formInfo) { IntPtr h = FPDFDOC_InitFormFillEnvironment_Raw(document, formInfo); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumFormAcquire(); return h; }

    [DllImport(Dll, EntryPoint = "FPDFDOC_ExitFormFillEnvironment", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFDOC_ExitFormFillEnvironment_Raw(IntPtr hHandle);
    public static void FPDFDOC_ExitFormFillEnvironment(IntPtr hHandle) { if (hHandle == IntPtr.Zero) return; FPDFDOC_ExitFormFillEnvironment_Raw(hHandle); NativeResourceTracker.OnPdfiumFormRelease(); }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FORM_OnAfterLoadPage(IntPtr page, IntPtr hHandle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FORM_OnBeforeClosePage(IntPtr page, IntPtr hHandle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_FFLDraw(IntPtr hHandle, IntPtr bitmap, IntPtr page, int start_x, int start_y, int size_x, int size_y, int rotate, int flags);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFAnnot_GetFormFieldType(IntPtr hHandle, IntPtr annot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFAnnot_GetFormFieldFlags(IntPtr hHandle, IntPtr annot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFAnnot_GetFormFieldName(IntPtr hHandle, IntPtr annot, [Out] ushort[]? buffer, uint buflen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFAnnot_GetFormFieldAlternateName(IntPtr hHandle, IntPtr annot, [Out] ushort[]? buffer, uint buflen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFAnnot_GetFormFieldValue(IntPtr hHandle, IntPtr annot, [Out] ushort[]? buffer, uint buflen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFAnnot_GetFormFieldExportValue(IntPtr hHandle, IntPtr annot, [Out] ushort[]? buffer, uint buflen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_IsChecked(IntPtr hHandle, IntPtr annot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFAnnot_GetOptionCount(IntPtr hHandle, IntPtr annot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFAnnot_GetOptionLabel(IntPtr hHandle, IntPtr annot, int index, [Out] ushort[]? buffer, uint buflen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_IsOptionSelected(IntPtr hHandle, IntPtr annot, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FORM_SetFocusedAnnot(IntPtr hHandle, IntPtr annot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FORM_ForceToKillFocus(IntPtr hHandle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FORM_SelectAllText(IntPtr hHandle, IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FORM_ReplaceSelection(IntPtr hHandle, IntPtr page, [MarshalAs(UnmanagedType.LPWStr)] string wsText);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FORM_SetIndexSelected(IntPtr hHandle, IntPtr page, int index, [MarshalAs(UnmanagedType.Bool)] bool selected);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FORM_OnLButtonDown(IntPtr hHandle, IntPtr page, int modifier, double page_x, double page_y);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FORM_OnLButtonUp(IntPtr hHandle, IntPtr page, int modifier, double page_x, double page_y);

    // --- Embedded Image Extraction & In-Place Optimization ---

    public const int FPDFBitmap_Gray = 1;
    public const int FPDFBitmap_BGR = 2;
    public const int FPDFBitmap_BGRx = 3;
    public const int FPDFBitmap_BGRA = 4;

    [DllImport(Dll, EntryPoint = "FPDFImageObj_GetRenderedBitmap", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFImageObj_GetRenderedBitmap_Raw(IntPtr document, IntPtr page, IntPtr image_object);
    public static IntPtr FPDFImageObj_GetRenderedBitmap(IntPtr document, IntPtr page, IntPtr image_object) { IntPtr h = FPDFImageObj_GetRenderedBitmap_Raw(document, page, image_object); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumBitmapAcquire(); return h; }

    [DllImport(Dll, EntryPoint = "FPDFImageObj_GetBitmap", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFImageObj_GetBitmap_Raw(IntPtr image_object);
    public static IntPtr FPDFImageObj_GetBitmap(IntPtr image_object) { IntPtr h = FPDFImageObj_GetBitmap_Raw(image_object); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumBitmapAcquire(); return h; }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFImageObj_GetImagePixelSize(IntPtr image_object, out uint width, out uint height);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFImageObj_GetImageDataRaw(IntPtr image_object, [Out] byte[]? buffer, uint buflen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFImageObj_LoadJpegFileInline(IntPtr[]? pages, int count, IntPtr image_object, ref FPDF_FILEACCESS file_access);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPageObj_HasTransparency(IntPtr page_object);

    // --- Native Annotations (fpdf_annot.h) ---

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPage_GetAnnotCount(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFAnnot_GetFlags(IntPtr annot);

    [DllImport(Dll, EntryPoint = "FPDFPage_GetAnnot", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFPage_GetAnnot_Raw(IntPtr page, int index);
    public static IntPtr FPDFPage_GetAnnot(IntPtr page, int index) { IntPtr h = FPDFPage_GetAnnot_Raw(page, index); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumAnnotAcquire(); return h; }

    [DllImport(Dll, EntryPoint = "FPDFPage_CreateAnnot", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFPage_CreateAnnot_Raw(IntPtr page, int subtype);
    public static IntPtr FPDFPage_CreateAnnot(IntPtr page, int subtype) { IntPtr h = FPDFPage_CreateAnnot_Raw(page, subtype); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumAnnotAcquire(); return h; }

    [DllImport(Dll, EntryPoint = "FPDFPage_CloseAnnot", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFPage_CloseAnnot_Raw(IntPtr annot);
    public static void FPDFPage_CloseAnnot(IntPtr annot) { if (annot == IntPtr.Zero) return; FPDFPage_CloseAnnot_Raw(annot); NativeResourceTracker.OnPdfiumAnnotRelease(); }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPage_RemoveAnnot(IntPtr page, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFAnnot_GetSubtype(IntPtr annot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_HasKey(IntPtr annot, [MarshalAs(UnmanagedType.LPStr)] string key);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_SetColor(IntPtr annot, int colorType, uint r, uint g, uint b, uint a);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_SetFlags(IntPtr annot, int flags);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_SetRect(IntPtr annot, ref FS_RECTF rect);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_GetRect(IntPtr annot, out FS_RECTF rect);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_AppendAttachmentPoints(IntPtr annot, ref FS_QUADPOINTSF quadPoints);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_SetStringValue(
        IntPtr annot,
        [MarshalAs(UnmanagedType.LPStr)] string key,
        [MarshalAs(UnmanagedType.LPWStr)] string value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFAnnot_GetStringValue(
        IntPtr annot,
        [MarshalAs(UnmanagedType.LPStr)] string key,
        [Out] byte[]? buffer,
        uint buflen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_GetColor(IntPtr annot, int colorType, out uint r, out uint g, out uint b, out uint a);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_SetBorder(IntPtr annot, float horizontalRadius, float verticalRadius, float borderWidth);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_GetBorder(IntPtr annot, out float horizontalRadius, out float verticalRadius, out float borderWidth);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_SetAP(IntPtr annot, int appearanceMode, [MarshalAs(UnmanagedType.LPWStr)] string? value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_AppendObject(IntPtr annot, IntPtr pageObj);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFAnnot_GetObjectCount(IntPtr annot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFAnnot_GetObject(IntPtr annot, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern UIntPtr FPDFAnnot_CountAttachmentPoints(IntPtr annot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_GetAttachmentPoints(IntPtr annot, UIntPtr quadIndex, out FS_QUADPOINTSF quadPoints);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_SetAttachmentPoints(IntPtr annot, UIntPtr quadIndex, ref FS_QUADPOINTSF quadPoints);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFAnnot_AddInkStroke(IntPtr annot, [In] FS_POINTF[] points, UIntPtr pointCount);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAnnot_RemoveInkList(IntPtr annot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFAnnot_GetInkListCount(IntPtr annot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFAnnot_GetInkListPath(IntPtr annot, uint pathIndex, [Out] FS_POINTF[]? buffer, uint length);

    // --- Invisible OCR Text Mode (fpdf_edit.h) ---

    public const int FPDF_TEXTRENDERMODE_FILL_STROKE = 2;
    public const int FPDF_TEXTRENDERMODE_INVISIBLE = 3;

    [StructLayout(LayoutKind.Sequential)]
    public struct FPDF_IMAGEOBJ_METADATA { public uint Width, Height; public float HorizontalDpi, VerticalDpi; public uint BitsPerPixel; public int ColorSpace, MarkedContentId; }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFImageObj_GetImageMetadata(IntPtr imageObject, IntPtr page, out FPDF_IMAGEOBJ_METADATA metadata);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFTextObj_GetFont(IntPtr textObject);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern UIntPtr FPDFFont_GetBaseFontName(IntPtr font, [Out] byte[]? buffer, UIntPtr length);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern UIntPtr FPDFFont_GetFamilyName(IntPtr font, [Out] byte[]? buffer, UIntPtr length);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFFont_GetFlags(IntPtr font);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFFont_GetWeight(IntPtr font);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFFont_GetIsEmbedded(IntPtr font);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFFont_GetFontData(IntPtr font, [Out] byte[]? buffer, UIntPtr length, out UIntPtr size);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFFont_GetItalicAngle(IntPtr font, out int angle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFTextObj_SetTextRenderMode(IntPtr textObject, int renderMode);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFTextObj_GetTextRenderMode(IntPtr textObject);

    // --- Digital Signature Inspection (fpdf_signature.h) ---

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDF_GetSignatureCount(IntPtr document);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_GetSignatureObject(IntPtr document, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFSignatureObj_GetContents(IntPtr signature, [Out] byte[]? buffer, uint length);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFSignatureObj_GetByteRange(IntPtr signature, [Out] int[]? buffer, uint length);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFSignatureObj_GetSubFilter(IntPtr signature, [Out] byte[]? buffer, uint length);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFSignatureObj_GetReason(IntPtr signature, [Out] byte[]? buffer, uint length);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFSignatureObj_GetTime(IntPtr signature, [Out] byte[]? buffer, uint length);

    // --- Native Vector Path & Form Object Inspection (fpdf_edit.h) ---

    public const int FPDF_PAGEOBJ_PATH = 2;
    public const int FPDF_PAGEOBJ_FORM = 5;
    public const int FPDF_SEGMENT_LINETO = 0;
    public const int FPDF_SEGMENT_MOVETO = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct FS_MATRIX
    {
        public float A, B, C, D, E, F;
        public static FS_MATRIX Identity => new() { A = 1, B = 0, C = 0, D = 1, E = 0, F = 0 };
        public (double X, double Y) Transform(double x, double y) => (A * x + C * y + E, B * x + D * y + F);
        public static FS_MATRIX Multiply(FS_MATRIX m1, FS_MATRIX m2) => new()
        {
            A = m1.A * m2.A + m1.B * m2.C,
            B = m1.A * m2.B + m1.B * m2.D,
            C = m1.C * m2.A + m1.D * m2.C,
            D = m1.C * m2.B + m1.D * m2.D,
            E = m1.E * m2.A + m1.F * m2.C + m2.E,
            F = m1.E * m2.B + m1.F * m2.D + m2.F
        };
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDF_GetPageLabel(IntPtr document, int pageIndex, [Out] byte[]? buffer, uint size);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFDoc_GetAttachmentCount(IntPtr document);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFDoc_GetAttachment(IntPtr document, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFAttachment_GetName(IntPtr attachment, [Out] byte[]? buffer, uint size);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFAttachment_GetFile(IntPtr attachment, [Out] byte[]? buffer, uint size, out uint needed);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPage_CountObjects(IntPtr page);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFPage_GetObject(IntPtr page, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPageObj_GetType(IntPtr pageObject);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPageObj_GetMatrix(IntPtr pageObject, out FS_MATRIX matrix);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPageObj_GetFillColor(IntPtr pageObject, out uint r, out uint g, out uint b, out uint a);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPageObj_GetStrokeColor(IntPtr pageObject, out uint r, out uint g, out uint b, out uint a);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPageObj_GetStrokeWidth(IntPtr pageObject, out float width);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPath_GetDrawMode(IntPtr path, out int fillmode, [MarshalAs(UnmanagedType.Bool)] out bool stroke);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPath_CountSegments(IntPtr path);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFPath_GetPathSegment(IntPtr path, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFPathSegment_GetType(IntPtr segment);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPathSegment_GetPoint(IntPtr segment, out float x, out float y);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFPathSegment_GetClose(IntPtr segment);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int FPDFFormObj_CountObjects(IntPtr formObject);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFFormObj_GetObject(IntPtr formObject, int index);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFFormObj_RemoveObject(IntPtr formObject, IntPtr pageObject);

    // --- Native Clickable Hyperlink Inspection (fpdf_doc.h) ---

    public const uint PDFACTION_UNSUPPORTED = 0;
    public const uint PDFACTION_GOTO = 1;
    public const uint PDFACTION_REMOTEGOTO = 2;
    public const uint PDFACTION_URI = 3;
    public const uint PDFACTION_LAUNCH = 4;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFLink_Enumerate(IntPtr page, ref int startPos, out IntPtr linkAnnot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FPDFLink_GetAnnotRect(IntPtr linkAnnot, out FS_RECTF rect);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFLink_GetAction(IntPtr linkAnnot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDFLink_GetDest(IntPtr document, IntPtr linkAnnot);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFAction_GetType(IntPtr action);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint FPDFAction_GetURIPath(IntPtr document, IntPtr action, [Out] byte[]? buffer, uint buflen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_NewXObjectFromPage(IntPtr dest, IntPtr source, int pageIndex);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void FPDF_CloseXObject(IntPtr xobject);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr FPDF_NewFormObjectFromXObject(IntPtr xobject);

    [DllImport(Dll, EntryPoint = "FPDFPage_New", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFPage_New_Raw(IntPtr document, int pageIndex, double width, double height);
    public static IntPtr FPDFPage_New(IntPtr document, int pageIndex, double width, double height) { IntPtr h = FPDFPage_New_Raw(document, pageIndex, width, height); if (h != IntPtr.Zero) NativeResourceTracker.OnPdfiumPageAcquire(); return h; }
}
