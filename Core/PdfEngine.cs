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

public sealed class PdfPasswordRequiredException : Exception
{
    public PdfPasswordRequiredException() : base("This PDF requires a password.") { }
}

public readonly record struct PdfPageSize(double WidthPt, double HeightPt);

public sealed record PdfMetadataInfo(
    string Title,
    string Author,
    string Subject,
    string Keywords,
    string Creator,
    string Producer,
    string CreationDate,
    string ModDate)
{
    public int PopulatedFieldCount =>
        new[] { Title, Author, Subject, Keywords, Creator, Producer, CreationDate, ModDate }
            .Count(v => !string.IsNullOrWhiteSpace(v));
}

public enum PrintScalingMode { FitToPrintable, ActualSize, ShrinkOversized, CustomPercent }
public enum PrintOrientationMode { Auto, Portrait, Landscape }
public enum PrintPaperSize { A4, Letter, Legal, Folio, A3, A5 }
public enum PrintLayoutMode { Standard, MultipleNUp, Booklet }
public enum PrintColorMode { Color, Grayscale, TonerSaver }

public sealed record PrintJobOptions(
    IReadOnlyList<int> PageIndices,
    PrintScalingMode Scaling = PrintScalingMode.FitToPrintable,
    int PagesPerSheet = 1,
    PrintOrientationMode Orientation = PrintOrientationMode.Auto,
    int Copies = 1,
    int DuplexMode = 0,
    int CustomScalePercent = 100,
    PrintPaperSize PaperSize = PrintPaperSize.A4,
    PrintLayoutMode LayoutMode = PrintLayoutMode.Standard,
    PrintColorMode ColorMode = PrintColorMode.Color,
    bool IncludeAnnotations = true,
    bool DrawPageBorders = false,
    bool DrawCropMarks = false,
    bool StampPrintFooter = false,
    double GutterMm = 0.0,
    int GutterEdge = 0,
    bool NUpVerticalOrder = false,
    bool Collate = true,
    bool ManualDuplex = false,
    string SourceFileName = "");

public readonly record struct PdfRect(double Left, double Top, double Right, double Bottom);

public sealed record StyledTextSpan(
    double Left,
    double Right,
    double Bottom,
    double Top,
    string Text,
    string FontName,
    double FontSizePt,
    bool IsBold,
    bool IsItalic,
    bool IsUnderline,
    string ColorHex,
    double BaselineY = double.NaN,
    double BaselineX = double.NaN,
    bool Slanted = false,
    double Turn = 0,
    bool WholeWord = false)
{
    public double EffectiveBaselineY => double.IsNaN(BaselineY) ? Bottom : BaselineY;
}

public readonly record struct VectorHLine(double X1, double X2, double Y, double Thickness, string ColorHex);
public readonly record struct VectorVLine(double X, double Y1, double Y2, double Thickness, string ColorHex);
public readonly record struct VectorFillRect(double Left, double Bottom, double Right, double Top, string FillHex);
public sealed record PageVectorGraphics(List<VectorHLine> HLines, List<VectorVLine> VLines, List<VectorFillRect> FillRects);
public sealed record PageEmbeddedImage(double Left, double Right, double Bottom, double Top, int PixelWidth, int PixelHeight, byte[] PngBytes);

public sealed record SearchMatch(
    int PageIndex,
    string Query,
    List<PdfRect> Rects,
    string Snippet = "",
    string? TabFileName = null,
    string? TabFilePath = null);

public sealed class BookmarkItem
{
    public string Title { get; init; } = string.Empty;
    public int PageIndex { get; init; } = -1;
    public double TargetY { get; init; } = double.NaN;
    public List<BookmarkItem> Children { get; } = [];
}

/// <summary>Exact affine transform between WPF DIPs and PDF page points (handles zoom, rotation, CropBox).</summary>
public readonly struct PageCoordMap
{
    private readonly double _dipW;
    private readonly double _dipH;
    private readonly double _ox, _oy;
    private readonly double _uxx, _uxy;
    private readonly double _vyx, _vyy;
    private readonly double _det;

    public bool IsValid => _det != 0;

    public PageCoordMap(double dipW, double dipH, Point originPdf, Point xAxisEndPdf, Point yAxisEndPdf)
    {
        _dipW = Math.Max(1.0, dipW);
        _dipH = Math.Max(1.0, dipH);
        _ox = originPdf.X;
        _oy = originPdf.Y;
        _uxx = xAxisEndPdf.X - _ox;
        _uxy = xAxisEndPdf.Y - _oy;
        _vyx = yAxisEndPdf.X - _ox;
        _vyy = yAxisEndPdf.Y - _oy;
        _det = _uxx * _vyy - _uxy * _vyx;
    }

    public Point DipToPdf(Point dip)
    {
        double u = dip.X / _dipW;
        double v = dip.Y / _dipH;
        return new Point(_ox + u * _uxx + v * _vyx, _oy + u * _uxy + v * _vyy);
    }

    public Point PdfToDip(double pdfX, double pdfY)
    {
        if (_det == 0) return new Point(0, 0);
        double dx = pdfX - _ox;
        double dy = pdfY - _oy;
        double u = (dx * _vyy - dy * _vyx) / _det;
        double v = (_uxx * dy - _uxy * dx) / _det;
        return new Point(u * _dipW, v * _dipH);
    }

    public Rect PdfRectToDip(PdfRect r)
    {
        Point p1 = PdfToDip(r.Left, r.Top);
        Point p2 = PdfToDip(r.Right, r.Bottom);
        Point p3 = PdfToDip(r.Left, r.Bottom);
        Point p4 = PdfToDip(r.Right, r.Top);
        double minX = Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X));
        double maxX = Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X));
        double minY = Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y));
        double maxY = Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y));
        return new Rect(minX, minY, Math.Max(1.5, maxX - minX), Math.Max(1.5, maxY - minY));
    }
}

public readonly record struct TextCharBox(
    int Index,
    uint Unicode,
    bool HasBox,
    double Left,
    double Right,
    double Bottom,
    double Top,
    int LineId)
{
    public double MidX => (Left + Right) * 0.5;
    public double MidY => (Bottom + Top) * 0.5;
    public double Height => Math.Max(1.0, Top - Bottom);
}

public sealed record TextLineSpan(
    int LineId,
    int FirstCharIndex,
    int LastCharIndex,
    double Left,
    double Right,
    double Bottom,
    double Top,
    List<int> VisibleCharIndices)
{
    public double MidY => (Bottom + Top) * 0.5;
    public double Height => Math.Max(1.0, Top - Bottom);
}

/// <summary>Cached per-page character boxes and visual lines for zero-lag, precision text selection.</summary>
public sealed class PageTextLayout
{
    public int PageIndex { get; }
    public int PageRotation { get; }
    public bool IsVerticalLines { get; }
    public int CharCount => Chars.Length;
    public TextCharBox[] Chars { get; }
    public List<TextLineSpan> Lines { get; }

    public PageTextLayout(int pageIndex, TextCharBox[] chars, List<TextLineSpan> lines, int pageRotation = 0)
    {
        PageIndex = pageIndex;
        Chars = chars;
        Lines = lines;
        PageRotation = ((pageRotation % 4) + 4) % 4;

        // Determine line axis from actual PDF user-space line geometry rather than /Rotate metadata alone,
        // because FPDFText_GetCharBox returns coordinates in unrotated PDF user space even on /Rotate 90/270 pages.
        int vertLines = 0, horizLines = 0;
        foreach (TextLineSpan ln in lines)
        {
            if (ln.VisibleCharIndices.Count < 2) continue;
            double w = ln.Right - ln.Left;
            double h = ln.Top - ln.Bottom;
            if (h > w * 1.15) vertLines++;
            else if (w > h * 1.15) horizLines++;
        }
        IsVerticalLines = vertLines > horizLines;
    }

    public bool IsOverText(Point pdfPt, double padPt = 5.0)
    {
        foreach (TextLineSpan line in Lines)
        {
            if (pdfPt.Y < line.Bottom - padPt || pdfPt.Y > line.Top + padPt) continue;
            if (pdfPt.X >= line.Left - padPt && pdfPt.X <= line.Right + padPt)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Tight hit-test for starting a selection (returns -1 on blank margins),
    /// or line-snapping hit-test while dragging (never loses track between lines or past line ends).
    /// </summary>
    public int HitTestChar(Point pdfPt, bool snapToNearest)
    {
        if (Lines.Count == 0) return -1;

        TextLineSpan? bestLine = null;
        double bestLineDist = double.MaxValue;

        foreach (TextLineSpan line in Lines)
        {
            double dy = pdfPt.Y < line.Bottom ? line.Bottom - pdfPt.Y
                      : pdfPt.Y > line.Top ? pdfPt.Y - line.Top
                      : 0.0;
            double dx = pdfPt.X < line.Left ? line.Left - pdfPt.X
                      : pdfPt.X > line.Right ? pdfPt.X - line.Right
                      : 0.0;

            if (!snapToNearest)
            {
                if (dy > 6.0 || dx > 6.0) continue;
            }

            // Strongly prioritize the line matching the cursor along the line cross-axis (Y on 0/180°, X on 90/270°).
            double score = IsVerticalLines ? (dx * 4.0 + dy) : (dy * 4.0 + dx);
            if (score < bestLineDist)
            {
                bestLineDist = score;
                bestLine = line;
            }
        }

        if (bestLine is null) return -1;

        int bestChar = bestLine.FirstCharIndex;
        double bestCharDist = double.MaxValue;

        foreach (int idx in bestLine.VisibleCharIndices)
        {
            ref readonly TextCharBox c = ref Chars[idx];
            double dx = pdfPt.X < c.Left ? c.Left - pdfPt.X
                      : pdfPt.X > c.Right ? pdfPt.X - c.Right
                      : 0.0;
            double dy = pdfPt.Y < c.Bottom ? c.Bottom - pdfPt.Y
                      : pdfPt.Y > c.Top ? pdfPt.Y - c.Top
                      : 0.0;
            double dist = IsVerticalLines ? (dy + dx * 0.5) : (dx + dy * 0.5);
            if (dist < bestCharDist)
            {
                bestCharDist = dist;
                bestChar = idx;
                if (dist == 0.0) break;
            }
        }

        return bestChar;
    }

    public (int Start, int End) ExpandRange(int charIndex, bool wholeLine)
    {
        if (charIndex < 0 || charIndex >= Chars.Length) return (-1, -1);

        if (wholeLine)
        {
            int lid = Chars[charIndex].LineId;
            if (lid >= 0 && lid < Lines.Count)
                return (Lines[lid].FirstCharIndex, Lines[lid].LastCharIndex);
        }

        bool IsWordChar(uint cp)
        {
            if (cp > char.MaxValue) return true;
            char ch = (char)cp;
            if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '\'')
                return true;
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            return cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
        }

        if (!IsWordChar(Chars[charIndex].Unicode))
            return (charIndex, charIndex);

        int start = charIndex;
        while (start > 0 && IsWordChar(Chars[start - 1].Unicode))
            start--;

        int end = charIndex;
        while (end + 1 < Chars.Length && IsWordChar(Chars[end + 1].Unicode))
            end++;

        return (start, end);
    }

    /// <summary>Merges selected characters into clean, uniform-height highlight bands per visual line.</summary>
    public List<PdfRect> BuildMergedSelectionRects(int startChar, int endChar)
    {
        var rects = new List<PdfRect>();
        if (Chars.Length == 0) return rects;

        int s = Math.Clamp(Math.Min(startChar, endChar), 0, Chars.Length - 1);
        int e = Math.Clamp(Math.Max(startChar, endChar), s, Chars.Length - 1);

        int activeLine = -1;
        double minL = 0, maxR = 0, minB = 0, maxT = 0;
        bool hasBand = false;

        void Flush()
        {
            if (!hasBand) return;
            // Use the full line's consistent cross-axis metrics so highlights never look jagged across ascenders/punctuation.
            if (activeLine >= 0 && activeLine < Lines.Count)
            {
                TextLineSpan ln = Lines[activeLine];
                if (IsVerticalLines)
                {
                    minL = Math.Min(minL, ln.Left);
                    maxR = Math.Max(maxR, ln.Right);
                }
                else
                {
                    minB = Math.Min(minB, ln.Bottom);
                    maxT = Math.Max(maxT, ln.Top);
                }
            }
            rects.Add(new PdfRect(minL, maxT, maxR, minB));
            hasBand = false;
        }

        for (int i = s; i <= e; i++)
        {
            ref readonly TextCharBox c = ref Chars[i];
            if (!c.HasBox) continue;

            bool extendsBand = false;
            if (hasBand && c.LineId == activeLine)
            {
                if (IsVerticalLines)
                {
                    double advTol = Math.Max(c.Right - c.Left, 8.0) * 5.5;
                    extendsBand = c.Bottom <= maxT + advTol && c.Top >= minB - advTol;
                }
                else
                {
                    double advTol = Math.Max(c.Height, 8.0) * 5.5;
                    extendsBand = c.Left <= maxR + advTol && c.Right >= minL - advTol;
                }
            }

            if (!hasBand)
            {
                activeLine = c.LineId;
                minL = c.Left;
                maxR = c.Right;
                minB = c.Bottom;
                maxT = c.Top;
                hasBand = true;
            }
            else if (extendsBand)
            {
                if (c.Left < minL) minL = c.Left;
                if (c.Right > maxR) maxR = c.Right;
                if (c.Bottom < minB) minB = c.Bottom;
                if (c.Top > maxT) maxT = c.Top;
            }
            else
            {
                Flush();
                activeLine = c.LineId;
                minL = c.Left;
                maxR = c.Right;
                minB = c.Bottom;
                maxT = c.Top;
                hasBand = true;
            }
        }

        Flush();
        return rects;
    }
}

public static class PdfiumLifetime
{
    private static bool _initialized;
    private static bool _resolverRegistered;
    internal static bool IsInitialized => _initialized;

    public static void Initialize()
    {
        lock (PdfiumNative.SyncRoot)
        {
            if (_initialized) return;
            if (!_resolverRegistered)
            {
                _resolverRegistered = true;
                NativeLibrary.SetDllImportResolver(typeof(PdfiumNative).Assembly, (name, _, _) =>
                {
                    if (!name.Equals("pdfium", StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
                    string baseDir = AppContext.BaseDirectory;
                    string[] candidates =
                    [
                        Path.Combine(baseDir, "pdfium.dll"),
                        Path.Combine(baseDir, "runtimes", "win-x64", "native", "pdfium.dll"),
                        Path.Combine(baseDir, "x64", "pdfium.dll")
                    ];
                    foreach (string path in candidates)
                    {
                        if (File.Exists(path) && NativeLibrary.TryLoad(path, out IntPtr handle))
                            return handle;
                    }
                    return IntPtr.Zero;
                });
            }
            PdfiumNative.FPDF_InitLibrary();
            _initialized = true;
        }
    }

    // Never unloaded: another thread may still draw a page, and that ends the app with a crash. Windows frees the memory when the process ends.
}

public sealed partial class PdfEngine : IDisposable
{
    private const uint FpdfErrPassword = 4;
    private const int FpdfAnnot = 0x01;
    private const int FpdfLcdText = 0x02;
    private const int FpdfForceHalftone = 0x400; // FPDF_RENDER_FORCEHALFTONE (smooth bicubic image resampling)
    private const int FpdfPrinting = 0x800;
    private const int CoordScale = 10;
    private const int MaxCachedLayouts = 8;

    public static bool LockOpenFilesAgainstDelete { get; set; } = false;
    private static long s_nextInstanceId;

    public long InstanceId { get; } = Interlocked.Increment(ref s_nextInstanceId);

    // Per-engine cached viewer metadata (eliminates redundant re-parsing on tab switches; auto-freed on Dispose)
    internal List<PdfAnnotInfo>? CachedAnnotations;
    internal List<BookmarkItem>? CachedBookmarks;
    internal List<PdfFormFieldInfo>? CachedFormFields;
    internal XfaFormInfo? CachedXfaForm;
    internal bool HasCachedMetadata;
    internal List<SignatureVerificationResult>? CachedVerifiedSignatures;
    /// <summary>The issuers' servers were asked about this document's certificates.</summary>
    internal bool SignaturesCheckedOnline;
    internal bool SignedBarClosed;
    internal List<UnsignedSigFieldInfo>? CachedUnsignedSigFields;
    internal bool HasCachedUnsignedSigFields;

    private IntPtr _doc;
    private SafeHGlobalBuffer? _memBuf;
    private FileStream? _fileStream;
    private FileStream? _deleteGuardStream;
    private readonly object _lockHandleSync = new();
    private GCHandle _fileAccessPin;
    private PdfiumNative.GetBlockCallback? _getBlockKeepAlive;
    private byte[]? _rawBytes;
    private readonly object _rawBytesSync = new();
    private string? _contentHash;
    private readonly object _hashSync = new();
    private IntPtr _formHandle;
    private GCHandle _formInfoPin;
    private volatile bool _disposed;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, PageTextLayout> _layoutCache = new();
    private readonly LinkedList<int> _layoutLru = new();
    private string? _appliedLegacyDscKey;
    private bool _hasLegacyDscRenderPatch;

    public string FilePath { get; }
    public string FileName { get; }
    public long FileLength { get; }
    public string? CachedContentHash => _contentHash;
    public bool HasMaterializedRawBytes => _rawBytes is not null;
    public DateTime? DiskLastWriteUtc { get; private set; }
    public bool IsFileBackedStreaming => _fileStream is not null;
    public bool HasOpenFileLock => _fileStream is not null || _deleteGuardStream is not null;

    public string ContentHash
    {
        get
        {
            string? cached = _contentHash;
            if (cached is not null) return cached;
            lock (_hashSync)
            {
                if (_contentHash is not null) return _contentHash;
                byte[]? rb = _rawBytes;
                if (rb is not null)
                {
                    _contentHash = ComputeBytesSha256(rb);
                    return _contentHash;
                }
                FileStream? fs = _fileStream;
                if (fs is not null && !_disposed)
                {
                    try
                    {
                        lock (fs)
                        {
                            long savedPos = fs.Position;
                            fs.Position = 0;
                            string h = Convert.ToHexString(SHA256.HashData(fs));
                            fs.Position = savedPos;
                            _contentHash = h;
                            return _contentHash;
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("PdfEngine", "Streaming SHA-256 fallback to path", ex.Message);
                    }
                }
                _contentHash = !string.IsNullOrEmpty(FilePath) && File.Exists(FilePath)
                    ? ComputeFileSha256(FilePath)
                    : string.Empty;
                return _contentHash;
            }
        }
    }

    public static string ComputeBytesSha256(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes));

    public static string ComputeFileSha256(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    /// <summary>
    /// Swaps ONLY the internal PDFium render document when a legacy /n1 signature stamp (ITBA/TRACES/MCA)
    /// is verified Valid or Invalid, replacing the yellow "?" with a crisp vector green checkmark or red cross
    /// while keeping RawBytes 100% original and untouched. Returns true if the render document changed.
    /// </summary>
    public bool ApplyVerifiedLegacyDscAppearances(IReadOnlyList<SignatureVerificationResult> verified, byte[]? sourcePdfBytes = null)
    {
        if (_disposed || SignatureCount <= 0 || verified.Count == 0) return false;
        string key = string.Join("|", verified.Select(v => $"{v.Index}:{(int)v.Verdict}:{v.FieldName}"));
        if (string.Equals(_appliedLegacyDscKey, key, StringComparison.Ordinal))
            return false;

        byte[] origRaw = sourcePdfBytes ?? _rawBytes ?? ReadFileBytesWithoutCaching();
        if (origRaw.Length == 0) return false;
        byte[]? patched = PdfSignatureService.BuildLegacyN1PatchedRenderBytes(origRaw, OpenedPassword, verified);
        if (patched is null && !_hasLegacyDscRenderPatch)
        {
            _appliedLegacyDscKey = key;
            return false;
        }

        byte[] targetBuf = patched ?? origRaw;
        string? targetPwd = patched is not null ? null : OpenedPassword;
        if (targetBuf.Length == 0) return false;

        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return false;
            SafeHGlobalBuffer? newMem = null;
            IntPtr newDoc = IntPtr.Zero;
            try
            {
                newMem = SafeHGlobalBuffer.FromBytes(targetBuf);
                newDoc = PdfiumNative.FPDF_LoadMemDocument(newMem.Pointer, targetBuf.Length, targetPwd);
                if (newDoc == IntPtr.Zero && targetPwd is null && !string.IsNullOrEmpty(OpenedPassword))
                    newDoc = PdfiumNative.FPDF_LoadMemDocument(newMem.Pointer, targetBuf.Length, OpenedPassword);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("DSC", "Failed to build patched legacy DSC render document", ex.Message);
                if (newDoc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(newDoc);
                newMem?.Dispose();
                return false;
            }

            if (newDoc == IntPtr.Zero) { newMem.Dispose(); return false; }

            if (_formHandle != IntPtr.Zero) { PdfiumNative.FPDFDOC_ExitFormFillEnvironment(_formHandle); _formHandle = IntPtr.Zero; }
            if (_formInfoPin.IsAllocated) _formInfoPin.Free();
            if (_doc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(_doc);
            _memBuf?.Dispose(); _memBuf = null;
            if (_fileAccessPin.IsAllocated) _fileAccessPin.Free();
            _getBlockKeepAlive = null;
            if (_fileStream is not null)
            {
                FileStream fsToClose = _fileStream;
                _fileStream = null;
                lock (_rawBytesSync)
                {
                    try { fsToClose.Dispose(); }
                    catch (Exception ex) { AppLogger.Warn("PdfEngine", "Stream dispose warning during DSC swap", ex.Message); }
                }
            }

            _doc = newDoc;
            _memBuf = newMem;
            if (FormType > 0)
            {
                var ffi = new PdfiumNative.FPDF_FORMFILLINFO { version = 1 };
                _formInfoPin = GCHandle.Alloc(ffi, GCHandleType.Pinned);
                _formHandle = PdfiumNative.FPDFDOC_InitFormFillEnvironment(_doc, _formInfoPin.AddrOfPinnedObject());
                if (_formHandle == IntPtr.Zero && _formInfoPin.IsAllocated) _formInfoPin.Free();
            }
            _hasLegacyDscRenderPatch = patched is not null;
            _appliedLegacyDscKey = key;
            return true;
        }
    }

    internal byte[] ReadFileBytesWithoutCaching()
    {
        byte[]? cached = _rawBytes;
        if (cached is not null) return cached;
        if (_disposed) return [];

        FileStream? fs = _fileStream;
        if (fs is not null)
        {
            lock (_rawBytesSync)
            {
                if (_rawBytes is not null) return _rawBytes;
                if (_fileStream is not null)
                {
                    lock (_fileStream)
                    {
                        long len = _fileStream.Length;
                        if (len <= 0 || len > int.MaxValue) return [];
                        long savedPos = _fileStream.Position;
                        byte[] buf = new byte[(int)len];
                        _fileStream.Position = 0;
                        int off = 0;
                        while (off < buf.Length)
                        {
                            int n = _fileStream.Read(buf, off, buf.Length - off);
                            if (n <= 0) break;
                            off += n;
                        }
                        _fileStream.Position = savedPos;
                        return off == buf.Length ? buf : buf[..off];
                    }
                }
            }
        }
        return !string.IsNullOrEmpty(FilePath) && File.Exists(FilePath)
            ? File.ReadAllBytes(FilePath)
            : [];
    }

    private static FileStream? TryAcquireDeleteGuardStream(string? filePath)
    {
        if (!LockOpenFilesAgainstDelete || string.IsNullOrWhiteSpace(filePath) || !Path.IsPathRooted(filePath))
            return null;
        if (MainWindow.IsSyntheticOrTempPath(filePath))
            return null;
        try
        {
            if (!File.Exists(filePath)) return null;
            // Read-only OS handle WITHOUT FileShare.Delete: Windows Explorer prompts "file is open in KoraKagaz"
            // if the user attempts to delete/rename it while open, while other readers/in-place writers stay permitted.
            return new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("PdfEngine", $"Could not acquire open-file delete guard for '{Path.GetFileName(filePath)}'", ex.Message);
            return null;
        }
    }

    public void ReleaseOpenFileLock()
    {
        lock (_lockHandleSync)
        {
            if (_deleteGuardStream is not null)
            {
                try { _deleteGuardStream.Dispose(); }
                catch (Exception ex) { AppLogger.Warn("PdfEngine", "Delete guard dispose warning", ex.Message); }
                _deleteGuardStream = null;
            }
        }
    }

    public void ReacquireOpenFileLock()
    {
        if (_disposed || _fileStream is not null) return;
        lock (_lockHandleSync)
        {
            if (_disposed || _fileStream is not null) return;
            if (!LockOpenFilesAgainstDelete)
            {
                if (_deleteGuardStream is not null)
                {
                    try { _deleteGuardStream.Dispose(); }
                    catch (Exception ex) { AppLogger.Warn("PdfEngine", "Delete guard dispose warning", ex.Message); }
                    _deleteGuardStream = null;
                }
                return;
            }
            if (_deleteGuardStream is null)
                _deleteGuardStream = TryAcquireDeleteGuardStream(FilePath);
        }
    }

    public byte[] DetachFileStreamForOverwrite()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ReleaseOpenFileLock();
        byte[] bytes = RawBytes;
        if (bytes.Length == 0) return bytes;
        lock (PdfiumNative.SyncRoot)
        {
            if (!_disposed && _fileStream is not null)
            {
                SafeHGlobalBuffer newMem = SafeHGlobalBuffer.FromBytes(bytes);
                IntPtr newDoc = IntPtr.Zero;
                try { newDoc = PdfiumNative.FPDF_LoadMemDocument(newMem.Pointer, bytes.Length, OpenedPassword); }
                catch { newMem.Dispose(); throw; }
                if (newDoc != IntPtr.Zero)
                {
                    if (_formHandle != IntPtr.Zero) { PdfiumNative.FPDFDOC_ExitFormFillEnvironment(_formHandle); _formHandle = IntPtr.Zero; }
                    if (_formInfoPin.IsAllocated) _formInfoPin.Free();
                    if (_doc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(_doc);
                    _memBuf?.Dispose(); _memBuf = null;
                    if (_fileAccessPin.IsAllocated) _fileAccessPin.Free();
                    _getBlockKeepAlive = null;
                    FileStream fsToClose = _fileStream;
                    _fileStream = null;
                    lock (_rawBytesSync)
                    {
                        try { fsToClose.Dispose(); }
                        catch (Exception ex) { AppLogger.Warn("PdfEngine", "Stream dispose warning during detach", ex.Message); }
                    }
                    _doc = newDoc;
                    _memBuf = newMem;
                    if (FormType > 0)
                    {
                        var ffi = new PdfiumNative.FPDF_FORMFILLINFO { version = 1 };
                        _formInfoPin = GCHandle.Alloc(ffi, GCHandleType.Pinned);
                        _formHandle = PdfiumNative.FPDFDOC_InitFormFillEnvironment(_doc, _formInfoPin.AddrOfPinnedObject());
                if (_formHandle == IntPtr.Zero && _formInfoPin.IsAllocated) _formInfoPin.Free();
                    }
                }
                else
                {
                    uint loadErr = PdfiumNative.FPDF_GetLastError();
                    newMem.Dispose();
                    AppLogger.Error("PdfEngine", $"DetachFileStreamForOverwrite failed to reload memory PDF (PDFium error {loadErr})");
                    throw new InvalidOperationException($"Could not release file handle before saving (PDFium error {loadErr}). Try Save As instead.");
                }
            }
        }
        return bytes;
    }

    public void RefreshDiskLastWriteUtc(string path)
    {
        try { DiskLastWriteUtc = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null; }
        catch (Exception ex)
        {
            AppLogger.Warn("PdfEngine", "Could not read disk last-write timestamp", ex.Message);
            DiskLastWriteUtc = null;
        }
    }

    internal void PreserveDiskLastWriteUtc(DateTime? utc) => DiskLastWriteUtc = utc;

    public byte[] RawBytes
    {
        get
        {
            byte[]? cached = _rawBytes;
            if (cached is not null) return cached;
            lock (_rawBytesSync)
            {
                if (_rawBytes is not null) return _rawBytes;
                ObjectDisposedException.ThrowIf(_disposed, this);
                FileStream? fs = _fileStream;
                if (fs is not null)
                {
                    lock (fs)
                    {
                        long len = fs.Length;
                        byte[] buf = new byte[checked((int)len)];
                        fs.Position = 0;
                        int off = 0;
                        while (off < buf.Length)
                        {
                            int n = fs.Read(buf, off, buf.Length - off);
                            if (n <= 0) break;
                            off += n;
                        }
                        _rawBytes = off == buf.Length ? buf : buf[..off];
                        return _rawBytes;
                    }
                }
                _rawBytes = !string.IsNullOrEmpty(FilePath) && File.Exists(FilePath)
                    ? File.ReadAllBytes(FilePath)
                    : [];
                return _rawBytes;
            }
        }
    }

    public string? OpenedPassword { get; }
    public bool IsEncrypted { get; }
    public uint DocumentPermissions { get; }
    public int SignatureCount { get; }
    public int FormType { get; }
    public bool HasInteractiveForm => FormType > 0;
    public bool HasXfaForm => FormType is 2 or 3 || (_rawBytes is not null && PdfXfaService.ContainsXfaMarker(_rawBytes));
    public int PageCount { get; }
    public IReadOnlyList<PdfPageSize> PageSizes { get; }

    private PdfEngine(
        string filePath,
        string fileName,
        byte[]? rawBytes,
        long fileLength,
        string? openedPassword,
        IntPtr doc,
        SafeHGlobalBuffer? memBuf,
        FileStream? fileStream = null,
        GCHandle fileAccessPin = default,
        PdfiumNative.GetBlockCallback? getBlockKeepAlive = null,
        IReadOnlyList<PdfPageSize>? knownPageSizes = null,
        PdfEngine? carryLayoutsFrom = null,
        int invalidatedPage = -1,
        string? precomputedHash = null)
    {
        FilePath = filePath;
        FileName = fileName;
        LogPrivacy.Hide(fileName);
        _rawBytes = rawBytes;
        FileLength = fileLength;
        _contentHash = !string.IsNullOrEmpty(precomputedHash) ? precomputedHash : null;
        RefreshDiskLastWriteUtc(filePath);
        OpenedPassword = openedPassword;
        _doc = doc;
        _memBuf = memBuf;
        _fileStream = fileStream;
        _fileAccessPin = fileAccessPin;
        _getBlockKeepAlive = getBlockKeepAlive;

        lock (PdfiumNative.SyncRoot)
        {
            try
            {
                IsEncrypted = PdfiumNative.FPDF_GetSecurityHandlerRevision(_doc) >= 0;
                DocumentPermissions = PdfiumNative.FPDF_GetDocPermissions(_doc);
                SignatureCount = Math.Max(0, PdfiumNative.FPDF_GetSignatureCount(_doc));
                FormType = PdfiumNative.FPDF_GetFormType(_doc);
                if (FormType > 0)
                {
                    var ffi = new PdfiumNative.FPDF_FORMFILLINFO { version = 1 };
                    _formInfoPin = GCHandle.Alloc(ffi, GCHandleType.Pinned);
                    _formHandle = PdfiumNative.FPDFDOC_InitFormFillEnvironment(_doc, _formInfoPin.AddrOfPinnedObject());
                if (_formHandle == IntPtr.Zero && _formInfoPin.IsAllocated) _formInfoPin.Free();
                }
                PageCount = PdfiumNative.FPDF_GetPageCount(_doc);
                if (knownPageSizes is not null && knownPageSizes.Count == PageCount)
                {
                    PageSizes = knownPageSizes;
                }
                else
                {
                    var sizes = new List<PdfPageSize>(PageCount);
                    for (int i = 0; i < PageCount; i++)
                    {
                        if (PdfiumNative.FPDF_GetPageSizeByIndex(_doc, i, out double w, out double h) != 0 && w > 0 && h > 0)
                        {
                            sizes.Add(new PdfPageSize(w, h));
                            continue;
                        }
                        IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, i);
                        if (page != IntPtr.Zero)
                        {
                            try { double pw = PdfiumNative.FPDF_GetPageWidth(page); double ph = PdfiumNative.FPDF_GetPageHeight(page); sizes.Add(new PdfPageSize(pw > 0 ? pw : 612, ph > 0 ? ph : 792)); }
                            finally { PdfiumNative.FPDF_ClosePage(page); }
                        }
                        else
                        {
                            sizes.Add(new PdfPageSize(612, 792));
                        }
                    }
                    PageSizes = sizes;
                }
            }
            catch
            {
                if (_formHandle != IntPtr.Zero) { PdfiumNative.FPDFDOC_ExitFormFillEnvironment(_formHandle); _formHandle = IntPtr.Zero; }
                if (_formInfoPin.IsAllocated) _formInfoPin.Free();
                throw;
            }
        }

        // Preserve cached text layouts for untouched pages on fast single-page edits / Undo / Redo
        if (carryLayoutsFrom is not null && carryLayoutsFrom.PageCount == PageCount)
        {
            foreach (var kvp in carryLayoutsFrom._layoutCache)
            {
                if (invalidatedPage < 0 || kvp.Key != invalidatedPage)
                {
                    _layoutCache[kvp.Key] = kvp.Value;
                    _layoutLru.AddLast(kvp.Key);
                }
            }
            foreach (var kvp in carryLayoutsFrom._pageCorners)
                if (invalidatedPage < 0 || kvp.Key.Page != invalidatedPage) _pageCorners[kvp.Key] = kvp.Value;
        }
    }

    public static PdfEngine OpenFile(string filePath, string? password = null, long streamThresholdBytes = -1)
    {
        var fi = new FileInfo(filePath);
        if (!fi.Exists)
            throw new FileNotFoundException("PDF file not found.", filePath);
        if (fi.Length == 0)
            throw new InvalidDataException("PDF file is empty.");

        long effectiveThreshold = streamThresholdBytes >= 0
            ? streamThresholdBytes
            : HardwareProfile.Current.StreamThresholdBytes;

        // Stream large PDFs directly from disk via FPDF_LoadCustomDocument (avoids 2x managed+unmanaged RAM duplication!)
        if (fi.Length >= effectiveThreshold && fi.Length <= uint.MaxValue)
            return OpenStreamingFile(filePath, fi.Length, password);

        byte[] bytes = File.ReadAllBytes(filePath);
        PdfEngine eng = OpenBytes(bytes, filePath, Path.GetFileName(filePath), password);
        eng.ReacquireOpenFileLock();
        return eng;
    }

    private static PdfEngine OpenStreamingFile(string filePath, long fileLen, string? password)
    {
        FileStream? fs = null;
        GCHandle accessPin = default;
        IntPtr doc = IntPtr.Zero;
        try
        {
            FileShare share = (LockOpenFilesAgainstDelete && !MainWindow.IsSyntheticOrTempPath(filePath))
                ? FileShare.ReadWrite
                : (FileShare.ReadWrite | FileShare.Delete);
            fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, share, 65536, FileOptions.RandomAccess);
            byte[] scratch = new byte[65536];
            PdfiumNative.GetBlockCallback getBlock = (_, position, pBuf, size) =>
            {
                if (size == 0 || pBuf == IntPtr.Zero) return 1;
                try
                {
                    int req = checked((int)size);
                    lock (fs)
                    {
                        if (position + (long)req > fs.Length) return 0;
                        if (scratch.Length < req)
                            scratch = new byte[Math.Max(req, 65536)];
                        fs.Position = position;
                        int total = 0;
                        while (total < req)
                        {
                            int n = fs.Read(scratch, total, req - total);
                            if (n <= 0) return 0;
                            total += n;
                        }
                        Marshal.Copy(scratch, 0, pBuf, total);
                        return 1;
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("PDFium", "Reading a block of the open file failed; PDFium will treat it as unreadable", ex.Message);
                    return 0;
                }
            };

            var fileAccess = new PdfiumNative.FPDF_FILEACCESS
            {
                FileLen = (uint)fileLen,
                GetBlock = Marshal.GetFunctionPointerForDelegate(getBlock),
                Param = IntPtr.Zero
            };
            accessPin = GCHandle.Alloc(fileAccess, GCHandleType.Pinned);

            uint err = 0;
            lock (PdfiumNative.SyncRoot)
            {
                doc = PdfiumNative.FPDF_LoadCustomDocument(accessPin.AddrOfPinnedObject(), password);
                if (doc == IntPtr.Zero)
                    err = PdfiumNative.FPDF_GetLastError();
            }

            if (doc == IntPtr.Zero)
            {
                if (err == FpdfErrPassword)
                    throw new PdfPasswordRequiredException();
                throw new InvalidDataException(DescribeOpenError(err));
            }
            ThrowIfNoPages(doc);

            AppLogger.Action("Open", $"Opened '{Path.GetFileName(filePath)}' via zero-copy disk streaming ({fileLen / (1024.0 * 1024.0):0.0} MB)");
            return new PdfEngine(filePath, Path.GetFileName(filePath), rawBytes: null, fileLength: fileLen, password, doc, null, fs, accessPin, getBlock);
        }
        catch
        {
            if (doc != IntPtr.Zero)
                lock (PdfiumNative.SyncRoot) { PdfiumNative.FPDF_CloseDocument(doc); }
            if (accessPin.IsAllocated) accessPin.Free();
            fs?.Dispose();
            throw;
        }
    }

    public static PdfEngine OpenBytes(
        byte[] data,
        string filePath,
        string fileName,
        string? password = null,
        IReadOnlyList<PdfPageSize>? knownPageSizes = null,
        PdfEngine? carryLayoutsFrom = null,
        int invalidatedPage = -1)
    {
        if (data.Length == 0)
            throw new InvalidDataException("PDF file is empty.");

        SafeHGlobalBuffer memBuf = SafeHGlobalBuffer.FromBytes(data);
        IntPtr doc = IntPtr.Zero;
        try
        {
            uint err = 0;

            lock (PdfiumNative.SyncRoot)
            {
                doc = PdfiumNative.FPDF_LoadMemDocument(memBuf.Pointer, data.Length, password);
                if (doc == IntPtr.Zero)
                    err = PdfiumNative.FPDF_GetLastError();
            }

            if (doc == IntPtr.Zero)
            {
                if (err == FpdfErrPassword)
                    throw new PdfPasswordRequiredException();
                throw new InvalidDataException(DescribeOpenError(err));
            }
            ThrowIfNoPages(doc);

            return new PdfEngine(filePath, fileName, data, data.LongLength, password, doc, memBuf, knownPageSizes: knownPageSizes, carryLayoutsFrom: carryLayoutsFrom, invalidatedPage: invalidatedPage);
        }
        catch
        {
            if (doc != IntPtr.Zero)
                lock (PdfiumNative.SyncRoot) { PdfiumNative.FPDF_CloseDocument(doc); }
            memBuf.Dispose();
            throw;
        }
    }


    public PageCoordMap GetPageCoordMap(int pageIndex, double dipWidth, double dipHeight, int rotationSteps)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (TryGetPageCoordMap(pageIndex, dipWidth, dipHeight, rotationSteps, out PageCoordMap map)) return map;
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return default;
            IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return default;
            try { KeepCorners(page, pageIndex, NormalizeRot(rotationSteps)); }
            finally { PdfiumNative.FPDF_ClosePage(page); }
        }
        TryGetPageCoordMap(pageIndex, dipWidth, dipHeight, rotationSteps, out map);
        return map;
    }

    /// <summary>A place on the page as it is seen, in points from the upper left corner, in the units of the file. The page may be stored sideways or cut out of a bigger sheet.</summary>
    public PdfRect SeenToPdf(int pageIndex, Rect seen)
    {
        PageCoordMap map = GetPageCoordMap(pageIndex, PageSizes[pageIndex].WidthPt, PageSizes[pageIndex].HeightPt, 0);
        Point a = map.DipToPdf(seen.TopLeft), b = map.DipToPdf(seen.BottomRight);
        return new PdfRect(Math.Min(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.X, b.X), Math.Min(a.Y, b.Y));
    }

    /// <summary>The same for a box given by its distance from the left and lower edge, as seen.</summary>
    public PdfRect SeenToPdf(int pageIndex, double left, double bottom, double width, double height) =>
        SeenToPdf(pageIndex, new Rect(left, PageSizes[pageIndex].HeightPt - bottom - height, width, height));

    /// <summary>The way back: where something in the file is seen on the page.</summary>
    public Rect PdfToSeen(int pageIndex, PdfRect r) =>
        GetPageCoordMap(pageIndex, PageSizes[pageIndex].WidthPt, PageSizes[pageIndex].HeightPt, 0).PdfRectToDip(r);

    /// <summary>A box of this size around a point, both as seen, moved inwards so that it stays on the page.</summary>
    public PdfRect PlaceOnPage(int pageIndex, Point seenCentre, double width, double height, double edge)
    {
        PdfPageSize page = PageSizes[pageIndex];
        return SeenToPdf(pageIndex, new Rect(
            Math.Clamp(seenCentre.X - width * 0.5, edge, Math.Max(edge, page.WidthPt - width - edge)),
            Math.Clamp(seenCentre.Y - height * 0.5, edge, Math.Max(edge, page.HeightPt - height - edge)), width, height));
    }

    public Point PdfToSeen(int pageIndex, Point pdf) =>
        GetPageCoordMap(pageIndex, PageSizes[pageIndex].WidthPt, PageSizes[pageIndex].HeightPt, 0).PdfToDip(pdf.X, pdf.Y);

    // The corners of a page in PDF units. They do not depend on the zoom, and every drawing of a page leaves them here.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int Page, int Rot), (Point O, Point X, Point Y)> _pageCorners = new();

    /// <summary>Never waits and never reads the page: false if the page was not drawn yet. Reading one page can take a second, so the interface asks here.</summary>
    public bool TryGetPageCoordMap(int pageIndex, double dipWidth, double dipHeight, int rotationSteps, out PageCoordMap map)
    {
        bool known = _pageCorners.TryGetValue((pageIndex, NormalizeRot(rotationSteps)), out var at);
        map = known ? new PageCoordMap(dipWidth, dipHeight, at.O, at.X, at.Y) : default;
        return known;
    }

    private void KeepCorners(IntPtr page, int pageIndex, int rot)
    {
        if (_pageCorners.ContainsKey((pageIndex, rot))) return;
        const int Side = 1_000_000;
        PdfiumNative.FPDF_DeviceToPage(page, 0, 0, Side, Side, rot, 0, 0, out double ox, out double oy);
        PdfiumNative.FPDF_DeviceToPage(page, 0, 0, Side, Side, rot, Side, 0, out double xx, out double xy);
        PdfiumNative.FPDF_DeviceToPage(page, 0, 0, Side, Side, rot, 0, Side, out double yx, out double yy);
        _pageCorners[(pageIndex, rot)] = (new Point(ox, oy), new Point(xx, xy), new Point(yx, yy));
    }

    /// <summary>Lock-free UI-thread lookup so hover/scroll never blocks waiting on background PDFium rendering.</summary>
    public bool TryGetCachedTextLayout(int pageIndex, out PageTextLayout? layout)
    {
        if (_disposed) { layout = null; return false; }
        return _layoutCache.TryGetValue(pageIndex, out layout);
    }

    public PageTextLayout GetTextLayout(int pageIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_layoutCache.TryGetValue(pageIndex, out PageTextLayout? fastHit))
            return fastHit;

        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return new PageTextLayout(pageIndex, [], []);
            if (_layoutCache.TryGetValue(pageIndex, out PageTextLayout? cached))
            {
                _layoutLru.Remove(pageIndex);
                _layoutLru.AddFirst(pageIndex);
                return cached;
            }

            PageTextLayout built = BuildTextLayoutLocked(pageIndex);
            _layoutCache[pageIndex] = built;
            _layoutLru.AddFirst(pageIndex);
            while (_layoutLru.Count > MaxCachedLayouts)
            {
                int evict = _layoutLru.Last!.Value;
                _layoutLru.RemoveLast();
                _layoutCache.TryRemove(evict, out _);
            }
            return built;
        }
    }

    private PageTextLayout BuildTextLayoutLocked(int pageIndex)
    {
        IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
        if (page == IntPtr.Zero) return new PageTextLayout(pageIndex, [], []);
        IntPtr textPage = IntPtr.Zero;
        try
        {
            int pageRot = ((PdfiumNative.FPDFPage_GetRotation(page) % 4) + 4) % 4;
            bool verticalLines = pageRot is 1 or 3;

            textPage = PdfiumNative.FPDFText_LoadPage(page);
            if (textPage == IntPtr.Zero) return new PageTextLayout(pageIndex, [], [], pageRot);

            int count = PdfiumNative.FPDFText_CountChars(textPage);
            if (count <= 0) return new PageTextLayout(pageIndex, [], [], pageRot);

            var chars = new TextCharBox[count];
            var lines = new List<TextLineSpan>();

            int curLineId = -1;
            int curLineAxis = 0; // 0 = undetermined (1 char), 1 = horizontal (X-stepping), 2 = vertical (Y-stepping)
            double curMinL = 0, curMaxR = 0, curMinB = 0, curMaxT = 0;
            int curFirst = -1, curLast = -1;
            List<int>? curIndices = null;

            void CommitLine()
            {
                if (curLineId < 0 || curIndices is null || curIndices.Count == 0) return;
                lines.Add(new TextLineSpan(curLineId, curFirst, curLast, curMinL, curMaxR, curMinB, curMaxT, curIndices));
            }

            for (int i = 0; i < count; i++)
            {
                uint cp = PdfiumNative.FPDFText_GetUnicode(textPage, i);
                bool ok = PdfiumNative.FPDFText_GetCharBox(textPage, i, out double l, out double r, out double b, out double t);
                bool isControl = cp == '\r' || cp == '\n' || cp == 0;
                bool hasBox = ok && !isControl && (r > l + 0.05) && (t > b + 0.05);

                if (!hasBox)
                {
                    if (cp == '\r' || cp == '\n')
                    {
                        CommitLine();
                        curLineId = -1;
                        curLineAxis = 0;
                        curIndices = null;
                    }
                    chars[i] = new TextCharBox(i, cp, false, 0, 0, 0, 0, curLineId);
                    continue;
                }

                bool sameLine = false;
                if (curLineId >= 0 && curIndices is not null)
                {
                    // Horizontal candidate (X-stepping in PDF user space — standard for 0/90/180/270 /Rotate pages)
                    double midY = (b + t) * 0.5;
                    double chH = Math.Max(1.0, t - b);
                    double lineMidY = (curMinB + curMaxT) * 0.5;
                    double lineH = Math.Max(1.0, curMaxT - curMinB);
                    double tolY = Math.Max(lineH, chH) * 0.65;
                    bool yMatches = Math.Abs(midY - lineMidY) <= tolY
                        || (b >= curMinB - lineH * 0.35 && t <= curMaxT + lineH * 0.25);
                    double stepTolH = Math.Max(lineH, chH);
                    bool notBigJumpH = pageRot == 2
                        ? (r >= curMinL - stepTolH * 5.0 && l <= curMaxR + stepTolH * 5.0)
                        : (l >= curMaxR - stepTolH * 2.0 && l <= curMaxR + stepTolH * 5.0);
                    bool horizMatch = yMatches && notBigJumpH;

                    // Vertical candidate (Y-stepping in PDF user space — rotated text matrices / vertical labels)
                    double midX = (l + r) * 0.5;
                    double chW = Math.Max(1.0, r - l);
                    double lineMidX = (curMinL + curMaxR) * 0.5;
                    double lineW = Math.Max(1.0, curMaxR - curMinL);
                    double tolX = Math.Max(lineW, chW) * 0.65;
                    bool xMatches = Math.Abs(midX - lineMidX) <= tolX
                        || (l >= curMinL - lineW * 0.35 && r <= curMaxR + lineW * 0.25);
                    double stepTolV = Math.Max(lineW, chW);
                    bool notBigJumpV = b <= curMaxT + stepTolV * 5.0 && t >= curMinB - stepTolV * 5.0;
                    bool vertMatch = xMatches && notBigJumpV;

                    if (curLineAxis == 1)
                    {
                        sameLine = horizMatch;
                    }
                    else if (curLineAxis == 2)
                    {
                        sameLine = vertMatch;
                    }
                    else
                    {
                        if (horizMatch && !vertMatch)
                        {
                            curLineAxis = 1;
                            sameLine = true;
                        }
                        else if (vertMatch && !horizMatch)
                        {
                            curLineAxis = 2;
                            sameLine = true;
                        }
                        else if (horizMatch && vertMatch)
                        {
                            double dx = Math.Abs(midX - lineMidX);
                            double dy = Math.Abs(midY - lineMidY);
                            curLineAxis = dx > dy + 0.1 ? 1 : dy > dx + 0.1 ? 2 : (verticalLines ? 2 : 1);
                            sameLine = true;
                        }
                    }
                }

                if (!sameLine)
                {
                    CommitLine();
                    curLineId = lines.Count;
                    curLineAxis = 0;
                    curMinL = l;
                    curMaxR = r;
                    curMinB = b;
                    curMaxT = t;
                    curFirst = i;
                    curLast = i;
                    curIndices = [i];
                }
                else
                {
                    if (l < curMinL) curMinL = l;
                    if (r > curMaxR) curMaxR = r;
                    if (b < curMinB) curMinB = b;
                    if (t > curMaxT) curMaxT = t;
                    curLast = i;
                    curIndices!.Add(i);
                }

                chars[i] = new TextCharBox(i, cp, true, l, r, b, t, curLineId);
            }

            CommitLine();
            return new PageTextLayout(pageIndex, chars, lines, pageRot);
        }
        finally
        {
            if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    /// <summary>Normalizes embedded PDF/PostScript font names (e.g. BCDEEE+TimesNewRomanPS-BoldMT) to clean Windows Word font families.</summary>
    /// <summary>Fonts whose letters are bars. Taken over as letters, a bar code would be lost.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"3 ?of ?9|code ?-?(39|93|128)|bar ?code|\bEAN|IDAutomation|\bQR", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    internal static partial System.Text.RegularExpressions.Regex BarCodeFont();

    internal static string NormalizeFontFamily(string rawPdfFont)
    {
        if (string.IsNullOrWhiteSpace(rawPdfFont)) return "Calibri";
        string s = rawPdfFont.Trim();

        // Strip 6-letter PDF subset prefix like "ABCDEE+"
        int plus = s.IndexOf('+');
        if (plus >= 1 && plus <= 8 && plus + 1 < s.Length)
            s = s[(plus + 1)..];

        // Strip comma or hyphen style suffixes
        int comma = s.IndexOf(',');
        if (comma > 0) s = s[..comma];

        string[] stripSuffixes =
        [
            "-BoldItalicMT", "-BoldOblique", "-BoldItalic", "-SemiBoldItalic", "-MediumItalic", "-LightItalic",
            "-ExtraBoldItalic", "-BlackItalic", "-DemiBoldItalic", "-BoldMT", "-ItalicMT", "-RegularMT",
            "-ExtraBold", "-SemiBold", "-Semibold", "-DemiBold", "-UltraBold", "-Bold", "-Italic", "-Oblique",
            "-Regular", "-Roman", "-Medium", "-Light", "-Thin", "-Black", "-Heavy", "-Demi", "-Book",
            "BoldItalic", "BoldOblique", "PS-BoldItalicMT", "PS-BoldMT", "PS-ItalicMT", "PSMT", "MT", "Std", "Pro"
        ];
        bool stripped = true;
        while (stripped)
        {
            stripped = false;
            foreach (string suf in stripSuffixes)
            {
                if (s.EndsWith(suf, StringComparison.OrdinalIgnoreCase) && s.Length > suf.Length + 2)
                {
                    s = s[..^suf.Length].TrimEnd('-', '_', ' ');
                    stripped = true;
                    break;
                }
            }
        }
        s = s.TrimEnd('-', '_', ' ');

        string compact = s.Replace(" ", "").Replace("-", "").Replace("_", "").ToLowerInvariant();
        if (compact.StartsWith("timesnewroman", StringComparison.Ordinal) || compact is "times" or "timesroman" or "nimbusromno9l" or "liberationserif" or "freeserif" or "dejavuserif" or "notoserif")
            return "Times New Roman";
        if (compact.StartsWith("helvetica", StringComparison.Ordinal) || compact.StartsWith("nimbussan", StringComparison.Ordinal))
            return "Helvetica";
        if (compact.StartsWith("arial", StringComparison.Ordinal) || compact.StartsWith("liberationsans", StringComparison.Ordinal) || compact.StartsWith("freesans", StringComparison.Ordinal) || compact.StartsWith("dejavusans", StringComparison.Ordinal) || compact.StartsWith("roboto", StringComparison.Ordinal) || compact.StartsWith("opensans", StringComparison.Ordinal) || compact.StartsWith("lato", StringComparison.Ordinal) || compact.StartsWith("inter", StringComparison.Ordinal) || compact.StartsWith("notosans", StringComparison.Ordinal) || compact.StartsWith("arimo", StringComparison.Ordinal) || compact.StartsWith("carlito", StringComparison.Ordinal))
            return compact.StartsWith("carlito", StringComparison.Ordinal) ? "Calibri" : "Arial";
        if (compact.StartsWith("caladea", StringComparison.Ordinal) || compact.StartsWith("cambria", StringComparison.Ordinal)) return "Cambria";
        if (compact.StartsWith("tinos", StringComparison.Ordinal)) return "Times New Roman";
        if (compact.StartsWith("cousine", StringComparison.Ordinal) || compact.StartsWith("liberationmono", StringComparison.Ordinal) || compact.StartsWith("dejavusansmono", StringComparison.Ordinal) || compact.StartsWith("nimbusmono", StringComparison.Ordinal))
            return "Courier New";
        if (compact.StartsWith("calibri", StringComparison.Ordinal)) return "Calibri";
        if (compact.StartsWith("cambria", StringComparison.Ordinal)) return "Cambria";
        if (compact.StartsWith("georgia", StringComparison.Ordinal)) return "Georgia";
        if (compact.StartsWith("garamond", StringComparison.Ordinal)) return "Garamond";
        if (compact.StartsWith("bookantiqua", StringComparison.Ordinal)) return "Book Antiqua";
        if (compact.StartsWith("bookmanoldstyle", StringComparison.Ordinal) || compact.StartsWith("bookman", StringComparison.Ordinal)) return "Bookman Old Style";
        if (compact.StartsWith("palatino", StringComparison.Ordinal)) return "Palatino Linotype";
        if (compact.StartsWith("courier", StringComparison.Ordinal)) return "Courier New";
        if (compact.StartsWith("consolas", StringComparison.Ordinal)) return "Consolas";
        if (compact.StartsWith("segoeui", StringComparison.Ordinal)) return "Segoe UI";
        if (compact.StartsWith("tahoma", StringComparison.Ordinal)) return "Tahoma";
        if (compact.StartsWith("verdana", StringComparison.Ordinal)) return "Verdana";
        if (compact.StartsWith("trebuchet", StringComparison.Ordinal)) return "Trebuchet MS";
        if (compact.StartsWith("centurygothic", StringComparison.Ordinal)) return "Century Gothic";
        if (compact.StartsWith("centuryschoolbook", StringComparison.Ordinal) || compact == "century") return "Century";
        if (compact.StartsWith("aptos", StringComparison.Ordinal)) return "Aptos";
        if (compact.StartsWith("mangal", StringComparison.Ordinal)) return "Mangal";
        if (compact.StartsWith("nirmala", StringComparison.Ordinal)) return "Nirmala UI";
        if (compact.StartsWith("symbol", StringComparison.Ordinal)) return "Symbol";

        // Split CamelCase cleanly (e.g. "FranklinGothic" -> "Franklin Gothic")
        var sb = new StringBuilder(s.Length + 4);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (i > 0 && char.IsUpper(c) && char.IsLower(s[i - 1]))
                sb.Append(' ');
            sb.Append(c);
        }
        string cleaned = sb.ToString().Trim();
        return cleaned.Length > 0 ? cleaned : "Calibri";
    }

    /// <summary>
    /// Extracts visually positioned text spans with exact PDFium stream spacing, real normalized FontName,
    /// font size, bold/italic/underline flags, and fill color for high-fidelity Word/Excel conversion.
    /// Slanted text such as a diagonal watermark comes as pieces of its own, marked <see cref="StyledTextSpan.Slanted"/>,
    /// because its letters lie between the letters of the table below it.
    /// </summary>
    public List<StyledTextSpan> GetStyledTextRuns(int pageIndex, PageVectorGraphics? vectors = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var spans = new List<StyledTextSpan>();
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return spans;
            IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return spans;
            IntPtr textPage = IntPtr.Zero;
            try
            {
                textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage == IntPtr.Zero) return spans;
                int count = PdfiumNative.FPDFText_CountChars(textPage);
                if (count <= 0) return spans;

                int pageRot = ((PdfiumNative.FPDFPage_GetRotation(page) % 4) + 4) % 4;
                bool useVisualMap = pageRot != 0;
                double visW = Math.Max(1.0, PdfiumNative.FPDF_GetPageWidth(page));
                double visH = Math.Max(1.0, PdfiumNative.FPDF_GetPageHeight(page));
                PageCoordMap visMap = default;
                List<VectorHLine>? visHLines = vectors?.HLines;
                List<VectorVLine>? visVLines = vectors?.VLines;

                if (useVisualMap)
                {
                    int sw = Math.Max(1, (int)Math.Round(visW * CoordScale));
                    int sh = Math.Max(1, (int)Math.Round(visH * CoordScale));
                    PdfiumNative.FPDF_DeviceToPage(page, 0, 0, sw, sh, 0, 0, 0, out double ox0, out double oy0);
                    PdfiumNative.FPDF_DeviceToPage(page, 0, 0, sw, sh, 0, sw, 0, out double xx0, out double xy0);
                    PdfiumNative.FPDF_DeviceToPage(page, 0, 0, sw, sh, 0, 0, sh, out double yx0, out double yy0);
                    visMap = new PageCoordMap(visW, visH, new Point(ox0, oy0), new Point(xx0, xy0), new Point(yx0, yy0));
                    useVisualMap = visMap.IsValid;
                    if (useVisualMap && vectors is not null)
                    {
                        var vh = new List<VectorHLine>();
                        var vv = new List<VectorVLine>();
                        foreach (VectorHLine h in vectors.HLines)
                        {
                            Point a = visMap.PdfToDip(h.X1, h.Y);
                            Point bPt = visMap.PdfToDip(h.X2, h.Y);
                            double ay = visH - a.Y, by = visH - bPt.Y;
                            if (Math.Abs(ay - by) <= 2.0) vh.Add(new VectorHLine(Math.Min(a.X, bPt.X), Math.Max(a.X, bPt.X), (ay + by) * 0.5, h.Thickness, h.ColorHex));
                            else if (Math.Abs(a.X - bPt.X) <= 2.0) vv.Add(new VectorVLine((a.X + bPt.X) * 0.5, Math.Min(ay, by), Math.Max(ay, by), h.Thickness, h.ColorHex));
                        }
                        foreach (VectorVLine v in vectors.VLines)
                        {
                            Point a = visMap.PdfToDip(v.X, v.Y1);
                            Point bPt = visMap.PdfToDip(v.X, v.Y2);
                            double ay = visH - a.Y, by = visH - bPt.Y;
                            if (Math.Abs(a.X - bPt.X) <= 2.0) vv.Add(new VectorVLine((a.X + bPt.X) * 0.5, Math.Min(ay, by), Math.Max(ay, by), v.Thickness, v.ColorHex));
                            else if (Math.Abs(ay - by) <= 2.0) vh.Add(new VectorHLine(Math.Min(a.X, bPt.X), Math.Max(a.X, bPt.X), (ay + by) * 0.5, v.Thickness, v.ColorHex));
                        }
                        visHLines = vh;
                        visVLines = vv;
                    }
                }

                var sb = new StringBuilder();
                double curL = 0, curR = 0, curB = 0, curT = 0, curBaseX = 0, curBaseY = 0;
                double curVL = 0, curVR = 0, curVB = 0, curVT = 0, curVBaseY = 0;
                string curFont = "Calibri";
                double curFontSize = 10.0;
                bool curBold = false, curItalic = false;
                string curColor = "1F1F1F";
                double prevVR = double.MinValue;
                bool pendingSpace = false;
                var slanted = new StringBuilder();
                double sL = 0, sR = 0, sB = 0, sT = 0, sSize = 0, sTurn = 0, sAcross = 0;
                string sFont = "Arial";
                bool sBold = false;
                bool sideNotes = HasSideNotes(textPage, count, pageRot);
                string sColor = "";
                byte[] fontBuf = new byte[128];

                void Flush()
                {
                    string txt = sb.ToString().Trim();
                    if (txt.Length > 0 && curR > curL)
                    {
                        bool isUnderline = visHLines is not null && HasUnderlineSegment(visHLines, curVL, curVR, curVB, curVBaseY);
                        spans.Add(new StyledTextSpan(curL, curR, curB, curT, txt, curFont, curFontSize, curBold, curItalic, isUnderline, curColor, curBaseY, curBaseX));
                    }
                    sb.Clear();
                    pendingSpace = false;
                }

                void FlushSlanted()
                {
                    string txt = slanted.ToString().Trim();
                    if (txt.Length > 0) spans.Add(new StyledTextSpan(sL, sR, sB, sT, txt, sFont, sSize, sBold, false, false, sColor, Slanted: true, Turn: sTurn));
                    slanted.Clear();
                }

                for (int i = 0; i < count; i++)
                {
                    uint cp = PdfiumNative.FPDFText_GetUnicode(textPage, i);
                    if (cp == '\r' || cp == '\n' || cp == 0)
                    {
                        Flush();
                        prevVR = double.MinValue;
                        continue;
                    }
                    if (cp == ' ' || cp == '\t' || cp == 0x00A0)
                    {
                        if (sb.Length > 0) pendingSpace = true;
                        if (slanted.Length > 0 && slanted[^1] != ' ') slanted.Append(' ');
                        continue;
                    }

                    bool ok = PdfiumNative.FPDFText_GetCharBox(textPage, i, out double l, out double r, out double b, out double t);
                    float angle = PdfiumNative.FPDFText_GetCharAngle(textPage, i);
                    if (IsSlanted(angle) || sideNotes && Quarter(angle, pageRot) != 0)
                    {
                        if (!ok) continue;
                        Flush();
                        prevVR = double.MinValue;
                        double size = PdfiumNative.FPDFText_GetFontSize(textPage, i);
                        if (PdfiumNative.FPDFText_GetMatrix(textPage, i, out var sm) && size * Math.Sqrt((double)sm.C * sm.C + (double)sm.D * sm.D) is > 2 and < 800 and double real) size = real;
                        double across = PdfiumNative.FPDFText_GetCharOrigin(textPage, i, out double sox, out double soy) ? sox * Math.Sin(angle) + soy * Math.Cos(angle) : sAcross;
                        string ink = PdfiumNative.FPDFText_GetFillColor(textPage, i, out uint sr, out uint sg, out uint sbl, out _) ? $"{sr:X2}{sg:X2}{sbl:X2}" : "1F1F1F";
                        double reach = Math.Max(size, Math.Max(r - l, t - b)) * 2.5;
                        if (slanted.Length > 0 && (ink != sColor || Math.Abs(size - sSize) > 1 || Math.Abs(across - sAcross) > size * 0.6 || l > sR + reach || r < sL - reach || b > sT + reach || t < sB - reach)) FlushSlanted();
                        if (slanted.Length == 0)
                        {
                            (sL, sR, sB, sT, sSize, sColor, sAcross) = (l, r, b, t, size, ink, across);
                            sTurn = ((angle * 180 / Math.PI + 90 * pageRot) % 360 + 360) % 360;
                            uint n = PdfiumNative.FPDFText_GetFontInfo(textPage, i, fontBuf, (uint)fontBuf.Length, out _);
                            string name = n > 1 ? Encoding.UTF8.GetString(fontBuf, 0, (int)Math.Min(n, (uint)fontBuf.Length)).TrimEnd('\0') : "Arial";
                            (sFont, sBold) = (NormalizeFontFamily(name), name.Contains("Bold", StringComparison.OrdinalIgnoreCase));
                        }
                        else (sL, sR, sB, sT) = (Math.Min(sL, l), Math.Max(sR, r), Math.Min(sB, b), Math.Max(sT, t));
                        slanted.Append(cp <= char.MaxValue ? ((char)cp).ToString() : cp <= 0x10FFFF ? char.ConvertFromUtf32((int)cp) : "");
                        continue;
                    }
                    if (!ok || r <= l + 0.02 || t <= b + 0.02) continue;
                    bool hasOrig = PdfiumNative.FPDFText_GetCharOrigin(textPage, i, out double ox, out double oy);
                    double baseX = hasOrig ? ox : l;
                    double baseY = hasOrig ? oy : b;

                    double vl = l, vr = r, vb = b, vt = t, vBaseY = baseY;
                    if (useVisualMap)
                    {
                        Point p1 = visMap.PdfToDip(l, b);
                        Point p2 = visMap.PdfToDip(r, t);
                        Point p3 = visMap.PdfToDip(l, t);
                        Point p4 = visMap.PdfToDip(r, b);
                        vl = Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X));
                        vr = Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X));
                        double topDip = Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y));
                        double botDip = Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y));
                        vt = visH - topDip;
                        vb = visH - botDip;
                        vBaseY = hasOrig ? (visH - visMap.PdfToDip(baseX, baseY).Y) : vb;
                    }

                    double fontSize = PdfiumNative.FPDFText_GetFontSize(textPage, i);
                    double visualGlyphH = Math.Max(1.0, vt - vb);
                    try
                    {
                        if (PdfiumNative.FPDFText_GetMatrix(textPage, i, out var cm))
                        {
                            double sy = Math.Sqrt((double)cm.C * cm.C + (double)cm.D * cm.D);
                            if (sy > 0.05 && sy < 200.0 && Math.Abs(sy - 1.0) > 0.03)
                            {
                                double cand = fontSize * sy;
                                if (Math.Abs(cand - visualGlyphH * 1.15) < Math.Abs(fontSize - visualGlyphH * 1.15))
                                    fontSize = cand;
                            }
                        }
                    }
                    catch (EntryPointNotFoundException) { /* Optional PDFium export: keep the default */ }
                    if (fontSize < 3.0 || fontSize > 144.0) fontSize = Math.Max(6.0, visualGlyphH * 1.25);

                    int charWeight = -1;
                    try { charWeight = PdfiumNative.FPDFText_GetFontWeight(textPage, i); }
                    catch (EntryPointNotFoundException) { /* Optional PDFium export: keep the default */ }

                    string fontFamily = "Calibri";
                    bool isBold = charWeight >= 600;
                    bool isItalic = false;
                    uint fLen = PdfiumNative.FPDFText_GetFontInfo(textPage, i, fontBuf, (uint)fontBuf.Length, out int fFlags);
                    if (fLen > 1)
                    {
                        string fname = Encoding.UTF8.GetString(fontBuf, 0, (int)Math.Min(fLen, (uint)fontBuf.Length)).TrimEnd('\0');
                        fontFamily = NormalizeFontFamily(fname);
                        isBold = isBold
                              || fname.Contains("Bold", StringComparison.OrdinalIgnoreCase)
                              || fname.Contains("Black", StringComparison.OrdinalIgnoreCase)
                              || fname.Contains("Heavy", StringComparison.OrdinalIgnoreCase)
                              || fname.Contains("Demi", StringComparison.OrdinalIgnoreCase)
                              || fname.Contains("Semibold", StringComparison.OrdinalIgnoreCase)
                              || (fFlags & 0x00040000) != 0;
                        isItalic = fname.Contains("Italic", StringComparison.OrdinalIgnoreCase)
                                || fname.Contains("Oblique", StringComparison.OrdinalIgnoreCase)
                                || (fFlags & 0x00000040) != 0;
                    }

                    string colorHex = "1F1F1F";
                    if (PdfiumNative.FPDFText_GetFillColor(textPage, i, out uint cr, out uint cg, out uint cb, out _))
                        colorHex = $"{cr:X2}{cg:X2}{cb:X2}";

                    string glyphText = cp <= char.MaxValue
                        ? ((char)cp).ToString()
                        : (cp <= 0x10FFFF ? char.ConvertFromUtf32((int)cp) : " ");

                    if (sb.Length == 0)
                    {
                        curL = l; curR = r; curB = b; curT = t; curBaseX = baseX; curBaseY = baseY;
                        curVL = vl; curVR = vr; curVB = vb; curVT = vt; curVBaseY = vBaseY;
                        curFont = fontFamily; curFontSize = fontSize; curBold = isBold; curItalic = isItalic; curColor = colorHex;
                        sb.Append(glyphText);
                        prevVR = vr;
                        pendingSpace = false;
                        continue;
                    }

                    double lineH = Math.Max(curVT - curVB, vt - vb);
                    double gap = vl - prevVR;
                    double yOverlap = Math.Min(curVT, vt) - Math.Max(curVB, vb);
                    double minH = Math.Max(1.0, Math.Min(curVT - curVB, vt - vb));
                    bool sameLine = Math.Abs(vBaseY - curVBaseY) <= Math.Max(curFontSize * 0.30, 2.8)
                                 || (yOverlap / minH >= 0.48 && Math.Abs(vBaseY - curVBaseY) <= Math.Max(curFontSize * 0.55, 4.5));
                    double colGap = Math.Max(curFontSize * 1.45, 7.0);
                    bool styleChanged = isBold != curBold || isItalic != curItalic
                                     || !string.Equals(fontFamily, curFont, StringComparison.OrdinalIgnoreCase)
                                     || Math.Abs(fontSize - curFontSize) > 1.0
                                     || !string.Equals(colorHex, curColor, StringComparison.OrdinalIgnoreCase);

                    bool crossesVBorder = visVLines is not null && CrossesVerticalDivider(visVLines, prevVR, vl, Math.Min(curVB, vb), Math.Max(curVT, vt));

                    if (!sameLine || crossesVBorder || gap > colGap || gap < -Math.Max(lineH * 1.5, 8.0) || styleChanged)
                    {
                        Flush();
                        curL = l; curR = r; curB = b; curT = t; curBaseX = baseX; curBaseY = baseY;
                        curVL = vl; curVR = vr; curVB = vb; curVT = vt; curVBaseY = vBaseY;
                        curFont = fontFamily; curFontSize = fontSize; curBold = isBold; curItalic = isItalic; curColor = colorHex;
                        sb.Append(glyphText);
                        prevVR = vr;
                        pendingSpace = false;
                        continue;
                    }

                    if (pendingSpace || gap > Math.Max(curFontSize * 0.42, 3.0))
                    {
                        if (sb.Length > 0 && sb[^1] != ' ')
                            sb.Append(' ');
                    }

                    sb.Append(glyphText);
                    if (l < curL) curL = l;
                    if (r > curR) curR = r;
                    if (b < curB) curB = b;
                    if (t > curT) curT = t;
                    if (vl < curVL) curVL = vl;
                    if (vr > curVR) curVR = vr;
                    if (vb < curVB) curVB = vb;
                    if (vt > curVT) curVT = vt;
                    prevVR = vr;
                    pendingSpace = false;
                }

                Flush();
                FlushSlanted();
                return spans;
            }
            finally
            {
                if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>More than 12 degrees off any upright direction. Recognised text on a crooked scan stays below that.</summary>
    private static bool IsSlanted(float angle)
    {
        if (angle < 0) return false; // PDFium could not tell
        double quarter = Math.PI / 2, off = angle % quarter;
        return Math.Min(off, quarter - off) > 12 * Math.PI / 180;
    }

    /// <summary>0 when a letter stands upright on the page as it is seen, else the number of quarter turns.</summary>
    private static int Quarter(float angle, int pageRotation) => angle < 0 ? 0 : ((int)Math.Round(angle / (Math.PI / 2)) + pageRotation) % 4;

    /// <summary>Some text on an otherwise upright page stands on its side, for instance in the margin.</summary>
    private static bool HasSideNotes(IntPtr textPage, int count, int pageRotation)
    {
        int turned = 0, upright = 0;
        for (int i = 0; i < count; i++)
        {
            if (PdfiumNative.FPDFText_GetUnicode(textPage, i) <= ' ') continue;
            if (Quarter(PdfiumNative.FPDFText_GetCharAngle(textPage, i), pageRotation) == 0) upright++; else turned++;
        }
        return turned > 0 && turned < upright;
    }

    private static bool CrossesVerticalDivider(List<VectorVLine> vLines, double prevR, double nextL, double minB, double maxT)
    {
        if (vLines.Count == 0) return false;
        double xLo = Math.Min(prevR, nextL) - 0.6;
        double xHi = Math.Max(prevR, nextL) + 0.6;
        double midY = (minB + maxT) * 0.5;
        for (int i = 0; i < vLines.Count; i++)
        {
            VectorVLine v = vLines[i];
            if (v.X >= xLo && v.X <= xHi && v.Y1 <= midY + 1.2 && v.Y2 >= midY - 1.2)
                return true;
        }
        return false;
    }

    private static bool HasUnderlineSegment(List<VectorHLine> hLines, double l, double r, double b, double baseline)
    {
        double w = r - l;
        if (w < 6.0) return false;
        foreach (VectorHLine hl in hLines)
        {
            if (hl.Thickness > 2.0) continue;
            // Underline sits within 0.2..3.5pt below text bottom and spans most of the run (not a full-width table rule)
            double dy = b - hl.Y;
            // Letters like g reach below the line, so the baseline counts too
            if ((dy < -1.0 || dy > 3.5) && baseline - hl.Y is < 0.2 or > 3.5) continue;
            double overlap = Math.Min(r, hl.X2) - Math.Max(l, hl.X1);
            double lineLen = hl.X2 - hl.X1;
            if (overlap >= w * 0.80 && lineLen <= w * 1.45)
                return true;
        }
        return false;
    }

    /// <summary>Extracts horizontal/vertical ruling lines and shaded rectangles from native PDF vector paths for exact table detection.</summary>
    public PageVectorGraphics GetPageVectorGraphics(int pageIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var hLines = new List<VectorHLine>();
        var vLines = new List<VectorVLine>();
        var fillRects = new List<VectorFillRect>();

        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return new PageVectorGraphics(hLines, vLines, fillRects);
            IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return new PageVectorGraphics(hLines, vLines, fillRects);
            try
            {
                int objCount = PdfiumNative.FPDFPage_CountObjects(page);
                PdfRect area = PdfiumNative.FPDF_GetPageBoundingBox(page, out var box) ? new PdfRect(box.Left, box.Top, box.Right, box.Bottom) : new PdfRect(-1e6, 1e6, 1e6, -1e6);
                for (int i = 0; i < objCount; i++)
                {
                    IntPtr obj = PdfiumNative.FPDFPage_GetObject(page, i);
                    if (obj == IntPtr.Zero) continue;
                    InspectVectorObjectLocked(obj, PdfiumNative.FS_MATRIX.Identity, hLines, vLines, fillRects, depth: 0, area);
                }
                if (fillRects.Any(IsNearlyBlack)) UseSeenColoursLocked(page, fillRects);
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }
        }

        return new PageVectorGraphics(hLines, vLines, fillRects);
    }

    private static bool IsNearlyBlack(VectorFillRect f) => f.FillHex.Length == 6 && f.FillHex[0] <= '2' && f.FillHex[2] <= '2' && f.FillHex[4] <= '2';

    /// <summary>PDFium reports an area filled with a pattern as black. Black areas get the colour that is really seen; white ones are none.</summary>
    private static void UseSeenColoursLocked(IntPtr page, List<VectorFillRect> fills)
    {
        int w = Math.Clamp((int)PdfiumNative.FPDF_GetPageWidth(page), 1, 2000), h = Math.Clamp((int)PdfiumNative.FPDF_GetPageHeight(page), 1, 2000);
        IntPtr bmp = PdfiumNative.FPDFBitmap_Create(w, h, 0);
        if (bmp == IntPtr.Zero) return;
        try
        {
            PdfiumNative.FPDFBitmap_FillRect(bmp, 0, 0, w, h, 0xFFFFFFFF);
            PdfiumNative.FPDF_RenderPageBitmap(bmp, page, 0, 0, w, h, 0, 0);
            IntPtr px = PdfiumNative.FPDFBitmap_GetBuffer(bmp);
            int stride = PdfiumNative.FPDFBitmap_GetStride(bmp);
            for (int i = fills.Count - 1; i >= 0; i--)
            {
                if (!IsNearlyBlack(fills[i])) continue;
                var seen = new Dictionary<int, int>();
                for (int s = 0; s < 225; s++)
                {
                    double x = fills[i].Left + (fills[i].Right - fills[i].Left) * (s % 15 + 0.5) / 15, y = fills[i].Bottom + (fills[i].Top - fills[i].Bottom) * (s / 15 + 0.5) / 15;
                    if (!PdfiumNative.FPDF_PageToDevice(page, 0, 0, w, h, 0, x, y, out int dx, out int dy) || dx < 0 || dy < 0 || dx >= w || dy >= h) continue;
                    int colour = Marshal.ReadInt32(px, dy * stride + dx * 4) & 0xFFFFFF;
                    seen[colour] = seen.GetValueOrDefault(colour) + 1;
                }
                if (seen.Count == 0) continue;
                int most = seen.MaxBy(p => p.Value).Key;
                if ((most >> 16) > 248 && (most >> 8 & 255) > 248 && (most & 255) > 248) fills.RemoveAt(i);
                else fills[i] = fills[i] with { FillHex = most.ToString("X6", CultureInfo.InvariantCulture) };
            }
        }
        finally { PdfiumNative.FPDFBitmap_Destroy(bmp); }
    }

    /// <summary>The part of <paramref name="area"/> in which the object can be seen. Web browsers draw a long page whole on every PDF page and cut it.</summary>
    private static PdfRect VisibleAreaLocked(IntPtr obj, PdfiumNative.FS_MATRIX parentMat, PdfRect area)
    {
        IntPtr clip = PdfiumNative.FPDFPageObj_GetClipPath(obj);
        int paths = clip == IntPtr.Zero ? 0 : PdfiumNative.FPDFClipPath_CountPaths(clip);
        for (int p = 0; p < paths && p < 64; p++)
        {
            double l = double.MaxValue, b = double.MaxValue, r = double.MinValue, t = double.MinValue;
            int count = PdfiumNative.FPDFClipPath_CountPathSegments(clip, p);
            if (count is < 2 or > 5000) continue;
            for (int s = 0; s < count; s++)
            {
                IntPtr seg = PdfiumNative.FPDFClipPath_GetPathSegment(clip, p, s);
                if (seg == IntPtr.Zero || !PdfiumNative.FPDFPathSegment_GetPoint(seg, out float x, out float y)) continue;
                (double px, double py) = parentMat.Transform(x, y);
                (l, b, r, t) = (Math.Min(l, px), Math.Min(b, py), Math.Max(r, px), Math.Max(t, py));
            }
            if (l <= r) area = new PdfRect(Math.Max(area.Left, l), Math.Min(area.Top, t), Math.Min(area.Right, r), Math.Max(area.Bottom, b));
        }
        return area;
    }

    private static void InspectVectorObjectLocked(
        IntPtr obj,
        PdfiumNative.FS_MATRIX parentMat,
        List<VectorHLine> hLines,
        List<VectorVLine> vLines,
        List<VectorFillRect> fillRects,
        int depth,
        PdfRect area)
    {
        if (depth > 4) return;
        area = VisibleAreaLocked(obj, parentMat, area);
        // Rules on the very edge still count
        double areaL = area.Left - 1, areaR = area.Right + 1, areaB = area.Bottom - 1, areaT = area.Top + 1;
        if (areaL >= areaR || areaB >= areaT) return;
        void AddH(VectorHLine h)
        {
            (double x1, double x2) = (Math.Max(h.X1, areaL), Math.Min(h.X2, areaR));
            if (x2 - x1 >= 3.5 && h.Y >= areaB && h.Y <= areaT) hLines.Add(h with { X1 = x1, X2 = x2 });
        }
        void AddV(VectorVLine v)
        {
            (double y1, double y2) = (Math.Max(v.Y1, areaB), Math.Min(v.Y2, areaT));
            if (y2 - y1 >= 3.5 && v.X >= areaL && v.X <= areaR) vLines.Add(v with { Y1 = y1, Y2 = y2 });
        }
        void AddFill(VectorFillRect f)
        {
            (double l, double b, double r, double t) = (Math.Max(f.Left, area.Left), Math.Max(f.Bottom, area.Bottom), Math.Min(f.Right, area.Right), Math.Min(f.Top, area.Top));
            if (r - l >= 3 && t - b >= 3) fillRects.Add(f with { Left = l, Bottom = b, Right = r, Top = t });
        }
        int type = PdfiumNative.FPDFPageObj_GetType(obj);

        if (type == PdfiumNative.FPDF_PAGEOBJ_FORM)
        {
            PdfiumNative.FS_MATRIX fm = PdfiumNative.FPDFPageObj_GetMatrix(obj, out var m) ? PdfiumNative.FS_MATRIX.Multiply(m, parentMat) : parentMat;
            int subCount = PdfiumNative.FPDFFormObj_CountObjects(obj);
            for (int i = 0; i < subCount; i++)
            {
                IntPtr child = PdfiumNative.FPDFFormObj_GetObject(obj, i);
                if (child != IntPtr.Zero)
                    InspectVectorObjectLocked(child, fm, hLines, vLines, fillRects, depth + 1, area);
            }
            return;
        }

        if (type != PdfiumNative.FPDF_PAGEOBJ_PATH) return;
        if (!PdfiumNative.FPDFPath_GetDrawMode(obj, out int fillMode, out bool stroke)) return;
        if (fillMode == 0 && !stroke) return;

        string strokeHex = "000000";
        bool strokeVisible = false;
        if (stroke && PdfiumNative.FPDFPageObj_GetStrokeColor(obj, out uint sr, out uint sg, out uint sb, out uint sa) && sa > 20)
        {
            strokeHex = $"{sr:X2}{sg:X2}{sb:X2}";
            strokeVisible = !(sr > 248 && sg > 248 && sb > 248);
        }

        string fillHex = "FFFFFF";
        bool fillVisible = false;
        if (fillMode != 0 && PdfiumNative.FPDFPageObj_GetFillColor(obj, out uint fr, out uint fg, out uint fb, out uint fa) && fa > 20)
        {
            fillHex = $"{fr:X2}{fg:X2}{fb:X2}";
            fillVisible = !(fr > 248 && fg > 248 && fb > 248);
        }

        PdfiumNative.FS_MATRIX mat = PdfiumNative.FPDFPageObj_GetMatrix(obj, out var localM)
            ? PdfiumNative.FS_MATRIX.Multiply(localM, parentMat)
            : parentMat;

        int segCount = PdfiumNative.FPDFPath_CountSegments(obj);
        if (segCount >= 2 && segCount <= 65536)
        {
            double curX = 0, curY = 0, subStartX = 0, subStartY = 0;
            bool hasCur = false;
            bool subHasCurve = false;
            var subPoints = new List<(double X, double Y)>();

            void AddEdge(double x1, double y1, double x2, double y2)
            {
                double dx = Math.Abs(x2 - x1);
                double dy = Math.Abs(y2 - y1);
                if (dy <= 1.2 && dx >= 3.5)
                    AddH(new VectorHLine(Math.Min(x1, x2), Math.Max(x1, x2), (y1 + y2) * 0.5, 0.75, strokeHex));
                else if (dx <= 1.2 && dy >= 3.5)
                    AddV(new VectorVLine((x1 + x2) * 0.5, Math.Min(y1, y2), Math.Max(y1, y2), 0.75, strokeHex));
            }

            void FinalizeSubPath()
            {
                // Keep straight-edged rectangles/rules inside arbitrarily large compound paths; skip curved logos/clipart
                if (!subHasCurve && subPoints.Count >= 3 && subPoints.Count <= 12)
                {
                    double minX = subPoints[0].X, maxX = minX;
                    double minY = subPoints[0].Y, maxY = minY;
                    for (int k = 1; k < subPoints.Count; k++)
                    {
                        double x = subPoints[k].X, y = subPoints[k].Y;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                    double w = maxX - minX, h = maxY - minY;

                    if (fillVisible)
                    {
                        if (h <= 3.0 && w >= 6.0)
                            AddH(new VectorHLine(minX, maxX, (minY + maxY) * 0.5, Math.Max(0.5, h), fillHex));
                        else if (w <= 3.0 && h >= 3.5)
                            AddV(new VectorVLine((minX + maxX) * 0.5, minY, maxY, Math.Max(0.5, w), fillHex));
                        else if (w >= 12.0 && h >= 4.0)
                            AddFill(new VectorFillRect(minX, minY, maxX, maxY, fillHex));
                    }
                }
                subPoints.Clear();
                subHasCurve = false;
            }

            for (int s = 0; s < segCount; s++)
            {
                IntPtr seg = PdfiumNative.FPDFPath_GetPathSegment(obj, s);
                if (seg == IntPtr.Zero) continue;
                int segType = PdfiumNative.FPDFPathSegment_GetType(seg);
                if (!PdfiumNative.FPDFPathSegment_GetPoint(seg, out float rx, out float ry)) continue;
                (double px, double py) = mat.Transform(rx, ry);
                bool close = PdfiumNative.FPDFPathSegment_GetClose(seg);

                if (segType == PdfiumNative.FPDF_SEGMENT_MOVETO)
                {
                    FinalizeSubPath();
                    curX = subStartX = px;
                    curY = subStartY = py;
                    hasCur = true;
                    subPoints.Add((px, py));
                }
                else if (segType == PdfiumNative.FPDF_SEGMENT_LINETO && hasCur)
                {
                    if (strokeVisible) AddEdge(curX, curY, px, py);
                    curX = px; curY = py;
                    if (subPoints.Count <= 13) subPoints.Add((px, py));
                    if (close)
                    {
                        if (strokeVisible) AddEdge(curX, curY, subStartX, subStartY);
                        FinalizeSubPath();
                    }
                }
                else
                {
                    subHasCurve = true;
                    curX = px; curY = py;
                    hasCur = true;
                    if (close) FinalizeSubPath();
                }
            }
            FinalizeSubPath();
        }
        else if (fillVisible && depth == 0 && PdfiumNative.FPDFPageObj_GetBounds(obj, out float bl, out float bb, out float br, out float bt))
        {
            double w = br - bl, h = bt - bb;
            if (h <= 3.0 && w >= 6.0) AddH(new VectorHLine(bl, br, (bb + bt) * 0.5, Math.Max(0.5, h), fillHex));
            else if (w <= 3.0 && h >= 3.5) AddV(new VectorVLine((bl + br) * 0.5, bb, bt, Math.Max(0.5, w), fillHex));
            else if (w >= 12.0 && h >= 8.0) AddFill(new VectorFillRect(bl, bb, br, bt, fillHex));
        }
    }

    /// <summary>True when one picture covers the page, as on a scan.</summary>
    public bool IsScan(int pageIndex) => ReadPictures(pageIndex).Covered >= 0.8;

    /// <summary>What share of the page is pictures, how sharp the largest is, and whether they are all pure black and white.</summary>
    public (double Covered, double Dpi, bool BlackAndWhite) ReadPictures(int pageIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (PdfiumNative.SyncRoot)
        {
            IntPtr page = _disposed ? IntPtr.Zero : PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return (0, 0, false);
            try
            {
                double area = PdfiumNative.FPDF_GetPageWidth(page) * PdfiumNative.FPDF_GetPageHeight(page), covered = 0, dpi = 0, largest = 0;
                bool bilevel = true;
                for (int i = PdfiumNative.FPDFPage_CountObjects(page) - 1; i >= 0; i--)
                {
                    IntPtr obj = PdfiumNative.FPDFPage_GetObject(page, i);
                    if (PdfiumNative.FPDFPageObj_GetType(obj) == PdfiumNative.FPDF_PAGEOBJ_IMAGE && PdfiumNative.FPDFPageObj_GetBounds(obj, out float l, out float b, out float r, out float t))
                    {
                        covered += (double)(r - l) * (t - b);
                        if (!PdfiumNative.FPDFImageObj_GetImageMetadata(obj, page, out var about)) { bilevel = false; continue; }
                        if ((double)(r - l) * (t - b) is var size && size > largest) { largest = size; dpi = Math.Max(about.HorizontalDpi, about.VerticalDpi); }
                        bilevel &= about.BitsPerPixel == 1;
                    }
                }
                return (covered / Math.Max(1, area), dpi, bilevel && covered > 0);
            }
            finally { PdfiumNative.FPDF_ClosePage(page); }
        }
    }

    /// <summary>Extracts embedded raster images (logos, charts, signatures, diagrams) with exact PDF page bounds for Word export.</summary>
    public List<PageEmbeddedImage> GetPageEmbeddedImages(int pageIndex, bool skipFullPageBackdrop = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var images = new List<PageEmbeddedImage>();
        if (pageIndex < 0 || pageIndex >= PageSizes.Count) return images;

        PdfPageSize pageSize = PageSizes[pageIndex];
        double pageArea = Math.Max(1.0, pageSize.WidthPt * pageSize.HeightPt);

        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return images;
            IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return images;
            try
            {
                void WalkImageObj(IntPtr obj, PdfiumNative.FS_MATRIX parentMat, int depth, PdfRect? overridePageRect = null)
                {
                    if (depth > 4 || obj == IntPtr.Zero) return;
                    int objType = PdfiumNative.FPDFPageObj_GetType(obj);

                    if (objType == PdfiumNative.FPDF_PAGEOBJ_FORM)
                    {
                        PdfiumNative.FS_MATRIX fm = PdfiumNative.FPDFPageObj_GetMatrix(obj, out var m)
                            ? PdfiumNative.FS_MATRIX.Multiply(m, parentMat)
                            : parentMat;
                        int subCnt = PdfiumNative.FPDFFormObj_CountObjects(obj);
                        for (int s = 0; s < subCnt; s++)
                            WalkImageObj(PdfiumNative.FPDFFormObj_GetObject(obj, s), fm, depth + 1, overridePageRect);
                        return;
                    }

                    if (objType != PdfiumNative.FPDF_PAGEOBJ_IMAGE) return;

                    double bl, br, bb, bt;
                    if (overridePageRect is PdfRect ov)
                    {
                        bl = Math.Min(ov.Left, ov.Right);
                        br = Math.Max(ov.Left, ov.Right);
                        bb = Math.Min(ov.Bottom, ov.Top);
                        bt = Math.Max(ov.Bottom, ov.Top);
                    }
                    else
                    {
                        if (!PdfiumNative.FPDFPageObj_GetBounds(obj, out float rbl, out float rbb, out float rbr, out float rbt))
                            return;
                        (double x1, double y1) = parentMat.Transform(rbl, rbb);
                        (double x2, double y2) = parentMat.Transform(rbr, rbt);
                        (double x3, double y3) = parentMat.Transform(rbl, rbt);
                        (double x4, double y4) = parentMat.Transform(rbr, rbb);
                        bl = Math.Min(Math.Min(x1, x2), Math.Min(x3, x4));
                        br = Math.Max(Math.Max(x1, x2), Math.Max(x3, x4));
                        bb = Math.Min(Math.Min(y1, y2), Math.Min(y3, y4));
                        bt = Math.Max(Math.Max(y1, y2), Math.Max(y3, y4));
                    }

                    double wPt = br - bl;
                    double hPt = bt - bb;
                    if (wPt < 16.0 || hPt < 16.0) return;

                    if (skipFullPageBackdrop && (wPt * hPt) / pageArea >= 0.85)
                        return;

                    IntPtr bmp = PdfiumNative.FPDFImageObj_GetRenderedBitmap(_doc, page, obj);
                    if (bmp == IntPtr.Zero)
                        bmp = PdfiumNative.FPDFImageObj_GetBitmap(obj);
                    if (bmp == IntPtr.Zero) return;
                    try
                    {
                        int bw = PdfiumNative.FPDFBitmap_GetWidth(bmp);
                        int bh = PdfiumNative.FPDFBitmap_GetHeight(bmp);
                        int stride = PdfiumNative.FPDFBitmap_GetStride(bmp);
                        IntPtr ptr = PdfiumNative.FPDFBitmap_GetBuffer(bmp);
                        if (bw < 8 || bh < 8 || stride <= 0 || ptr == IntPtr.Zero) return;

                        int fmtCode = PdfiumNative.FPDFBitmap_GetFormat(bmp);
                        if (fmtCode is < 1 or > 4) return;
                        PixelFormat pf = fmtCode switch
                        {
                            1 => PixelFormats.Gray8,
                            2 => PixelFormats.Bgr24,
                            3 => PixelFormats.Bgr32,
                            _ => PixelFormats.Bgra32
                        };

                        long rawByteCount = (long)stride * bh;
                        if (rawByteCount <= 0 || rawByteCount > 128L * 1024L * 1024L) return;
                        byte[] raw = new byte[(int)rawByteCount];
                        Marshal.Copy(ptr, raw, 0, raw.Length);
                        var src = BitmapSource.Create(bw, bh, 96, 96, pf, null, raw, stride);
                        src.Freeze();

                        using var ms = new MemoryStream();
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(src));
                        enc.Save(ms);
                        images.Add(new PageEmbeddedImage(bl, br, bb, bt, bw, bh, ms.ToArray()));
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("PDFium", $"Skipped unreadable embedded image on p.{pageIndex + 1}", ex.Message);
                    }
                    finally
                    {
                        PdfiumNative.FPDFBitmap_Destroy(bmp);
                    }
                }

                int objCount = PdfiumNative.FPDFPage_CountObjects(page);
                for (int i = 0; i < objCount; i++)
                    WalkImageObj(PdfiumNative.FPDFPage_GetObject(page, i), PdfiumNative.FS_MATRIX.Identity, depth: 0);

                // Also inspect Stamp annotations (e.g., pasted scans/logos/seals from KoraKagaz AddImage or third-party PDF tools)
                int annotCount = PdfiumNative.FPDFPage_GetAnnotCount(page);
                for (int ai = 0; ai < annotCount; ai++)
                {
                    IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, ai);
                    if (annot == IntPtr.Zero) continue;
                    try
                    {
                        if (PdfiumNative.FPDFAnnot_GetSubtype(annot) != PdfiumNative.FPDF_ANNOT_STAMP) continue;
                        if (!PdfiumNative.FPDFAnnot_GetRect(annot, out var ar)) continue;
                        var aRect = new PdfRect(ar.Left, ar.Top, ar.Right, ar.Bottom);
                        int aObjCount = PdfiumNative.FPDFAnnot_GetObjectCount(annot);
                        for (int oi = 0; oi < aObjCount; oi++)
                            WalkImageObj(PdfiumNative.FPDFAnnot_GetObject(annot, oi), PdfiumNative.FS_MATRIX.Identity, depth: 0, overridePageRect: aRect);
                    }
                    finally
                    {
                        PdfiumNative.FPDFPage_CloseAnnot(annot);
                    }
                }
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }
        }

        return images;
    }

    public int GetPageCharCount(int pageIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return 0;
            IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return 0;
            IntPtr textPage = IntPtr.Zero;
            try
            {
                textPage = PdfiumNative.FPDFText_LoadPage(page);
                return textPage == IntPtr.Zero ? 0 : Math.Max(0, PdfiumNative.FPDFText_CountChars(textPage));
            }
            finally
            {
                if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>Returns true if the page contains at least one text object and every text object is invisible (3 Tr OCR layer).</summary>
    public bool HasOnlyInvisibleText(int pageIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed || pageIndex < 0 || pageIndex >= PageCount) return false;
            IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return false;
            try
            {
                int textObjects = 0;
                bool hasVisible = false;
                void Walk(IntPtr obj, int depth)
                {
                    if (hasVisible || depth > 4 || obj == IntPtr.Zero) return;
                    int type = PdfiumNative.FPDFPageObj_GetType(obj);
                    if (type == PdfiumNative.FPDF_PAGEOBJ_TEXT)
                    {
                        textObjects++;
                        if (PdfiumNative.FPDFTextObj_GetTextRenderMode(obj) != PdfiumNative.FPDF_TEXTRENDERMODE_INVISIBLE)
                            hasVisible = true;
                    }
                    else if (type == PdfiumNative.FPDF_PAGEOBJ_FORM)
                    {
                        int sub = PdfiumNative.FPDFFormObj_CountObjects(obj);
                        for (int s = 0; s < sub && !hasVisible; s++)
                            Walk(PdfiumNative.FPDFFormObj_GetObject(obj, s), depth + 1);
                    }
                }
                int count = PdfiumNative.FPDFPage_CountObjects(page);
                for (int i = 0; i < count && !hasVisible; i++)
                    Walk(PdfiumNative.FPDFPage_GetObject(page, i), 0);
                return textObjects > 0 && !hasVisible;
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>Plain-language reason for a failed open: what happened and what to do next.</summary>
    private static void ThrowIfNoPages(IntPtr doc)
    {
        lock (PdfiumNative.SyncRoot)
            if (PdfiumNative.FPDF_GetPageCount(doc) > 0) return;
        throw new InvalidDataException("No pages can be found in this PDF. It is probably damaged. Ask the sender for a fresh copy, or download it again.");
    }

    private static string DescribeOpenError(uint err) => err switch
    {
        3 => "This file is damaged or is not really a PDF, so it cannot be opened. Ask the sender for a fresh copy, or download it again. (PDFium error 3)",
        5 => "This PDF is protected with a security method that KoraKagaz does not support. Open it in the program that created it and save a copy without that protection. (PDFium error 5)",
        _ => $"This PDF could not be opened. Close other programs that may be using it and try again. (PDFium error {err})"
    };

    public string GetPageText(int pageIndex)
    {
        int total = GetPageCharCount(pageIndex);
        return total > 0 ? GetTextRange(pageIndex, 0, total) : string.Empty;
    }

    public string GetTextRange(int pageIndex, int startIndex, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count <= 0) return string.Empty;

        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return string.Empty;
            IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return string.Empty;
            IntPtr textPage = IntPtr.Zero;
            try
            {
                textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage == IntPtr.Zero) return string.Empty;
                int total = PdfiumNative.FPDFText_CountChars(textPage);
                if (total <= 0) return string.Empty;

                if (startIndex >= total) return string.Empty;
                int start = Math.Max(0, startIndex);
                int effCount = startIndex < 0 ? count + startIndex : count;
                int len = Math.Clamp(effCount, 0, total - start);
                if (len <= 0) return string.Empty;

                var buf = new ushort[len + 2];
                int written = PdfiumNative.FPDFText_GetText(textPage, start, len, buf);
                if (written <= 1) return string.Empty;
                return Utf16BufferToString(buf, written - 1).TrimEnd('\0').Replace('\u00A0', ' ');
            }
            finally
            {
                if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    public string GetBoundedTextFromDipRect(int pageIndex, Rect dipRect, double dipWidth, double dipHeight, int rotationSteps)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        PageCoordMap map = GetPageCoordMap(pageIndex, dipWidth, dipHeight, rotationSteps);
        if (!map.IsValid) return string.Empty;

        Point p1 = map.DipToPdf(dipRect.TopLeft);
        Point p2 = map.DipToPdf(dipRect.BottomRight);
        double left = Math.Min(p1.X, p2.X);
        double right = Math.Max(p1.X, p2.X);
        double bottom = Math.Min(p1.Y, p2.Y);
        double top = Math.Max(p1.Y, p2.Y);

        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return string.Empty;
            IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return string.Empty;
            IntPtr textPage = IntPtr.Zero;
            try
            {
                textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage == IntPtr.Zero) return string.Empty;

                int needed = PdfiumNative.FPDFText_GetBoundedText(textPage, left, top, right, bottom, null, 0);
                if (needed <= 0) return string.Empty;

                var buf = new ushort[needed + 2];
                int written = PdfiumNative.FPDFText_GetBoundedText(textPage, left, top, right, bottom, buf, buf.Length);
                if (written <= 0) return string.Empty;
                return Utf16BufferToString(buf, written).TrimEnd('\0').Replace('\u00A0', ' ');
            }
            finally
            {
                if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    public List<SearchMatch> Search(string query, bool matchCase = false, CancellationToken ct = default)
        => SearchAdvanced(query, matchCase, wholeWord: false, useRegex: false, ct);

    public List<SearchMatch> SearchAdvanced(
        string query,
        bool matchCase = false,
        bool wholeWord = false,
        bool useRegex = false,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var results = new List<SearchMatch>();
        if (string.IsNullOrWhiteSpace(query)) return results;

        // Fast native PDFium path when plain substring search is requested (no regex/whole-word)
        if (!useRegex && !wholeWord)
        {
            uint flags = matchCase ? 1u : 0u;
            for (int i = 0; i < PageCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                lock (PdfiumNative.SyncRoot)
                {
                    if (_disposed) break;
                    IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, i);
                    if (page == IntPtr.Zero) continue;
                    IntPtr textPage = IntPtr.Zero;
                    IntPtr find = IntPtr.Zero;
                    try
                    {
                        textPage = PdfiumNative.FPDFText_LoadPage(page);
                        if (textPage == IntPtr.Zero) continue;

                        find = PdfiumNative.FPDFText_FindStart(textPage, query, flags, 0);
                        if (find == IntPtr.Zero) continue;

                        int totalChars = -1;
                        while (PdfiumNative.FPDFText_FindNext(find))
                        {
                            int idx = PdfiumNative.FPDFText_GetSchResultIndex(find);
                            int len = PdfiumNative.FPDFText_GetSchCount(find);
                            int rectCount = PdfiumNative.FPDFText_CountRects(textPage, idx, len);

                            var rects = new List<PdfRect>(Math.Max(1, rectCount));
                            for (int r = 0; r < rectCount; r++)
                            {
                                if (PdfiumNative.FPDFText_GetRect(textPage, r, out double l, out double t, out double ri, out double b))
                                    rects.Add(new PdfRect(l, t, ri, b));
                            }

                            if (rects.Count > 0)
                            {
                                if (totalChars < 0) totalChars = PdfiumNative.FPDFText_CountChars(textPage);
                                string snippet = ExtractSnippetFromTextPageLocked(textPage, totalChars, idx, len);
                                results.Add(new SearchMatch(i, query, rects, snippet, FileName, FilePath));
                            }
                        }
                    }
                    finally
                    {
                        if (find != IntPtr.Zero) PdfiumNative.FPDFText_FindClose(find);
                        if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }
            }
            return results;
        }

        // Power Search path: Whole-Word and/or Regex search with exact PDF character quad mapping
        string pattern = useRegex ? query : System.Text.RegularExpressions.Regex.Escape(query);
        if (wholeWord)
            pattern = $@"(?<!\w)(?:{pattern})(?!\w)";

        var rxOpts = System.Text.RegularExpressions.RegexOptions.CultureInvariant;
        if (!matchCase) rxOpts |= System.Text.RegularExpressions.RegexOptions.IgnoreCase;
        var rx = new System.Text.RegularExpressions.Regex(pattern, rxOpts, TimeSpan.FromMilliseconds(1500));

        for (int i = 0; i < PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            PageTextLayout layout = GetTextLayout(i);
            if (layout.CharCount == 0) continue;

            var sb = new StringBuilder(layout.CharCount);
            var charIdxMap = new List<int>(layout.CharCount);
            for (int c = 0; c < layout.CharCount; c++)
            {
                uint u = layout.Chars[c].Unicode;
                if (u == 0) continue;
                char ch = u <= char.MaxValue ? (char)u : ' ';
                if (ch is '\r' or '\n' or '\t' or '\u00A0') ch = ' ';
                sb.Append(ch);
                charIdxMap.Add(c);
            }
            string pageText = sb.ToString();
            if (string.IsNullOrWhiteSpace(pageText)) continue;

            try
            {
                foreach (System.Text.RegularExpressions.Match m in rx.Matches(pageText))
                {
                    ct.ThrowIfCancellationRequested();
                    if (m.Length == 0) continue;
                    int startLayoutIdx = charIdxMap[m.Index];
                    int endLayoutIdx = charIdxMap[Math.Min(charIdxMap.Count - 1, m.Index + m.Length - 1)];
                    List<PdfRect> rects = layout.BuildMergedSelectionRects(startLayoutIdx, endLayoutIdx);
                    if (rects.Count == 0) continue;

                    string snippet = BuildCleanSnippet(pageText, m.Index, m.Length);
                    results.Add(new SearchMatch(i, m.Value, rects, snippet, FileName, FilePath));
                    if (results.Count >= 2000) return results;
                }
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                AppLogger.Warn("Search", $"Regex search timed out on page {i + 1}");
            }
        }
        return results;
    }

    private static string ExtractSnippetFromTextPageLocked(IntPtr textPage, int totalChars, int matchIndex, int matchLen)
    {
        if (totalChars <= 0) return string.Empty;
        int start = Math.Max(0, matchIndex - 32);
        int end = Math.Min(totalChars, matchIndex + Math.Max(1, matchLen) + 40);
        int count = end - start;
        if (count <= 0) return string.Empty;

        var buf = new ushort[count + 1];
        int written = PdfiumNative.FPDFText_GetText(textPage, start, count, buf);
        if (written <= 1) return string.Empty;
        var chars = new char[written - 1];
        for (int k = 0; k < chars.Length; k++) chars[k] = (char)buf[k];
        string raw = new string(chars);
        string compact = CollapseSnippetWhitespace(raw);
        if (start > 0) compact = "…" + compact;
        if (end < totalChars) compact += "…";
        return compact;
    }

    private static string BuildCleanSnippet(string pageText, int index, int length)
    {
        int start = Math.Max(0, index - 32);
        int end = Math.Min(pageText.Length, index + length + 40);
        string compact = CollapseSnippetWhitespace(pageText[start..end]);
        if (start > 0) compact = "…" + compact;
        if (end < pageText.Length) compact += "…";
        return compact;
    }

    private static string CollapseSnippetWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool prevWs = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevWs && sb.Length > 0) { sb.Append(' '); prevWs = true; }
            }
            else
            {
                sb.Append(c);
                prevWs = false;
            }
        }
        return sb.ToString().Trim();
    }

    public List<BookmarkItem> GetBookmarks()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (PdfiumNative.SyncRoot)
        {
            return _disposed ? [] : ReadBookmarkLevel(IntPtr.Zero, 0, []);
        }
    }

    private List<BookmarkItem> ReadBookmarkLevel(IntPtr parent, int depth, HashSet<IntPtr> visited)
    {
        var items = new List<BookmarkItem>();
        if (depth > 16) return items;

        IntPtr bm = PdfiumNative.FPDFBookmark_GetFirstChild(_doc, parent);
        while (bm != IntPtr.Zero && visited.Add(bm))
        {
            uint len = PdfiumNative.FPDFBookmark_GetTitle(bm, null, 0);
            string title = "(Untitled)";
            if (len > 2)
            {
                var buf = new byte[len];
                PdfiumNative.FPDFBookmark_GetTitle(bm, buf, len);
                title = Encoding.Unicode.GetString(buf).TrimEnd('\0');
            }

            IntPtr dest = PdfiumNative.FPDFBookmark_GetDest(_doc, bm);
            if (dest == IntPtr.Zero)
            {
                IntPtr action = PdfiumNative.FPDFBookmark_GetAction(bm);
                if (action != IntPtr.Zero)
                    dest = PdfiumNative.FPDFAction_GetDest(_doc, action);
            }
            int pageIndex = dest != IntPtr.Zero ? PdfiumNative.FPDFDest_GetDestPageIndex(_doc, dest) : -1;
            double targetY = double.NaN;
            if (dest != IntPtr.Zero &&
                PdfiumNative.FPDFDest_GetLocationInPage(dest, out _, out bool hasY, out _, out _, out float dy, out _) &&
                hasY && float.IsFinite(dy))
            {
                targetY = dy;
            }

            var node = new BookmarkItem { Title = title, PageIndex = pageIndex, TargetY = targetY };
            node.Children.AddRange(ReadBookmarkLevel(bm, depth + 1, visited));
            items.Add(node);

            bm = PdfiumNative.FPDFBookmark_GetNextSibling(_doc, bm);
        }
        return items;
    }

    public DocumentPaginator CreatePaginator(int startPageZeroBased, int endPageZeroBased, Size printableSize, int rotationSteps = 0)
    {
        int s = Math.Clamp(startPageZeroBased, 0, Math.Max(0, PageCount - 1));
        int e = Math.Clamp(endPageZeroBased, s, Math.Max(0, PageCount - 1));
        int[] indices = PageCount == 0 ? [] : Enumerable.Range(s, e - s + 1).ToArray();
        return new PdfPrintPaginator(this, new PrintJobOptions(indices), printableSize, rotationSteps);
    }

    public DocumentPaginator CreatePaginator(PrintJobOptions options, Size printableSize, int rotationSteps = 0, IReadOnlyList<int>? explicitSides = null)
        => new PdfPrintPaginator(this, options, printableSize, rotationSteps, explicitSides);

    /// <summary>The pages for a printer: every sheet is wide or tall as the preview shows it. The margin is what the printer cannot reach.</summary>
    internal PdfPrintPaginator CreatePrinterPaginator(PrintJobOptions options, Size paper, int rotationSteps, IReadOnlyList<int>? explicitSides = null, double marginPx = 0, Action<int>? onSide = null)
        => new(this, options, new Size(Math.Min(paper.Width, paper.Height), Math.Max(paper.Width, paper.Height)), rotationSteps, explicitSides, perSheet: true, marginPx, onSide);

    public PdfMetadataInfo ReadMetadata()
    {
        if (_disposed || _doc == IntPtr.Zero)
            return new PdfMetadataInfo("", "", "", "", "", "", "", "");
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed || _doc == IntPtr.Zero)
                return new PdfMetadataInfo("", "", "", "", "", "", "", "");
            return new PdfMetadataInfo(
                ReadMetaTagLocked(_doc, "Title"),
                ReadMetaTagLocked(_doc, "Author"),
                ReadMetaTagLocked(_doc, "Subject"),
                ReadMetaTagLocked(_doc, "Keywords"),
                ReadMetaTagLocked(_doc, "Creator"),
                ReadMetaTagLocked(_doc, "Producer"),
                ReadMetaTagLocked(_doc, "CreationDate"),
                ReadMetaTagLocked(_doc, "ModDate"));
        }
    }

    internal static string ReadMetaTagLocked(IntPtr doc, string tag)
    {
        uint bytes = PdfiumNative.FPDF_GetMetaText(doc, tag, null, 0);
        if (bytes <= 2) return string.Empty;
        var buf = new ushort[bytes / 2];
        uint got = PdfiumNative.FPDF_GetMetaText(doc, tag, buf, bytes);
        int chars = (int)(got / 2);
        while (chars > 0 && buf[chars - 1] == 0) chars--;
        return chars > 0 ? Utf16BufferToString(buf, chars) : string.Empty;
    }


    public List<PdfPageLinkInfo> ReadPageLinks(int pageIndex)
    {
        var list = new List<PdfPageLinkInfo>();
        if (_disposed || pageIndex < 0 || pageIndex >= PageCount) return list;
        bool needsExtendedActionScan = false;
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed || _doc == IntPtr.Zero) return list;
            IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return list;
            try
            {
                int startPos = 0;
                int linkIdx = 0;
                while (PdfiumNative.FPDFLink_Enumerate(page, ref startPos, out IntPtr link) && link != IntPtr.Zero)
                {
                    if (!PdfiumNative.FPDFLink_GetAnnotRect(link, out PdfiumNative.FS_RECTF rf))
                    {
                        linkIdx++;
                        continue;
                    }
                    double l = Math.Min(rf.Left, rf.Right), r = Math.Max(rf.Left, rf.Right);
                    double b = Math.Min(rf.Bottom, rf.Top), t = Math.Max(rf.Bottom, rf.Top);
                    if (r - l < 1.0 || t - b < 1.0)
                    {
                        linkIdx++;
                        continue;
                    }
                    var rect = new PdfRect(l, t, r, b);

                    string? uri = null;
                    int targetPage = -1;
                    double targetY = double.NaN;
                    IntPtr action = PdfiumNative.FPDFLink_GetAction(link);
                    if (action != IntPtr.Zero)
                    {
                        uint actType = PdfiumNative.FPDFAction_GetType(action);
                        if (actType == PdfiumNative.PDFACTION_URI)
                        {
                            uint need = PdfiumNative.FPDFAction_GetURIPath(_doc, action, null, 0);
                            if (need > 1 && need <= 16384)
                            {
                                var buf = new byte[need];
                                uint got = PdfiumNative.FPDFAction_GetURIPath(_doc, action, buf, need);
                                int len = (int)Math.Min(got, (uint)buf.Length);
                                while (len > 0 && buf[len - 1] == 0) len--;
                                if (len > 0) uri = Encoding.UTF8.GetString(buf, 0, len).Trim();
                            }
                        }
                        else if (actType == PdfiumNative.PDFACTION_GOTO)
                        {
                            IntPtr dest = PdfiumNative.FPDFAction_GetDest(_doc, action);
                            if (dest != IntPtr.Zero)
                            {
                                targetPage = PdfiumNative.FPDFDest_GetDestPageIndex(_doc, dest);
                                if (PdfiumNative.FPDFDest_GetLocationInPage(dest, out _, out bool hasY, out _, out _, out float dy, out _) && hasY && float.IsFinite(dy))
                                    targetY = dy;
                            }
                        }
                    }

                    if (uri is null && targetPage < 0)
                    {
                        IntPtr dest = PdfiumNative.FPDFLink_GetDest(_doc, link);
                        if (dest != IntPtr.Zero)
                        {
                            targetPage = PdfiumNative.FPDFDest_GetDestPageIndex(_doc, dest);
                            if (PdfiumNative.FPDFDest_GetLocationInPage(dest, out _, out bool hasY, out _, out _, out float dy, out _) && hasY && float.IsFinite(dy))
                                targetY = dy;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(uri))
                        list.Add(new PdfPageLinkInfo(linkIdx, pageIndex, rect, true, uri, uri, -1));
                    else if (targetPage >= 0 && targetPage < PageCount)
                        list.Add(new PdfPageLinkInfo(linkIdx, pageIndex, rect, false, $"Go to Page {targetPage + 1}", null, targetPage, targetY));
                    else
                        needsExtendedActionScan = true; // Unresolved /Named, /JavaScript, or named /Dest link

                    linkIdx++;
                }

                // Check if this page hosts any AcroForm PushButton widgets (used by ITD 143(1) "Click here for English version", etc.)
                if (!needsExtendedActionScan && _formHandle != IntPtr.Zero)
                {
                    PdfiumNative.FORM_OnAfterLoadPage(page, _formHandle);
                    try
                    {
                        int annotCount = PdfiumNative.FPDFPage_GetAnnotCount(page);
                        for (int a = 0; a < annotCount; a++)
                        {
                            IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, a);
                            if (annot == IntPtr.Zero) continue;
                            try
                            {
                                if (PdfiumNative.FPDFAnnot_GetSubtype(annot) == PdfiumNative.FPDF_ANNOT_WIDGET &&
                                    PdfiumNative.FPDFAnnot_GetFormFieldType(_formHandle, annot) == PdfiumNative.FPDF_FORMFIELD_PUSHBUTTON)
                                {
                                    needsExtendedActionScan = true;
                                    break;
                                }
                            }
                            finally { PdfiumNative.FPDFPage_CloseAnnot(annot); }
                        }
                    }
                    finally { PdfiumNative.FORM_OnBeforeClosePage(page, _formHandle); }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Links", $"ReadPageLinks failed on page {pageIndex + 1}", ex.Message);
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }
        }

        // Supplement with extended PDF dictionary resolver ONLY when PDFium encountered an unresolved link or PushButton widget
        if (needsExtendedActionScan)
        {
            try
            {
                List<PdfPageLinkInfo> extra = PdfOperations.ResolveExtendedPageLinks(this, pageIndex);
                foreach (PdfPageLinkInfo candidate in extra)
                {
                    bool duplicate = list.Any(existing =>
                        Math.Abs(existing.Rect.Left - candidate.Rect.Left) < 3.0 &&
                        Math.Abs(existing.Rect.Right - candidate.Rect.Right) < 3.0 &&
                        Math.Abs(existing.Rect.Bottom - candidate.Rect.Bottom) < 3.0 &&
                        Math.Abs(existing.Rect.Top - candidate.Rect.Top) < 3.0);
                    if (!duplicate)
                        list.Add(candidate with { Index = list.Count });
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Links", $"Extended link scan skipped on page {pageIndex + 1}", ex.Message);
            }
        }
        return list;
    }

    internal (int PageIndex, double TargetY) TryResolveNamedDestViaPdfium(string destName)
    {
        if (_disposed || _doc == IntPtr.Zero || string.IsNullOrWhiteSpace(destName))
            return (-1, double.NaN);
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed || _doc == IntPtr.Zero) return (-1, double.NaN);
            IntPtr dest = PdfiumNative.FPDF_GetNamedDestByName(_doc, destName);
            if (dest == IntPtr.Zero) return (-1, double.NaN);
            int pg = PdfiumNative.FPDFDest_GetDestPageIndex(_doc, dest);
            double ty = double.NaN;
            if (PdfiumNative.FPDFDest_GetLocationInPage(dest, out _, out bool hasY, out _, out _, out float dy, out _) && hasY && float.IsFinite(dy))
                ty = dy;
            return (pg, ty);
        }
    }

    public List<PdfAnnotInfo> ReadPageAnnotations(int pageIndex)
    {
        if (_disposed || pageIndex < 0 || pageIndex >= PageCount) return [];
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed || _doc == IntPtr.Zero) return [];
            IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero) return [];
            try
            {
                return PdfOperations.ReadPageAnnotationsFromPageLocked(page, pageIndex);
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    public List<PdfAnnotInfo> ReadAllAnnotations()
    {
        if (_disposed) return [];
        var all = new List<PdfAnnotInfo>();
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed || _doc == IntPtr.Zero) return all;
            for (int p = 0; p < PageCount; p++)
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, p);
                if (page == IntPtr.Zero) continue;
                try
                {
                    all.AddRange(PdfOperations.ReadPageAnnotationsFromPageLocked(page, p));
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }
        }
        return all;
    }

    public List<PdfFormFieldInfo> ReadFormFields()
    {
        if (_disposed || _doc == IntPtr.Zero || _formHandle == IntPtr.Zero) return [];
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed || _doc == IntPtr.Zero || _formHandle == IntPtr.Zero) return [];
            return PdfFormService.ReadAllFormFieldsLocked(_doc, _formHandle, PageCount);
        }
    }

    /// <summary>
    /// Scans unsigned /FT /Sig placeholder fields directly on this open PDFium document without materializing RawBytes
    /// or allocating a duplicate native document buffer. Releases SyncRoot between pages so viewport rendering stays responsive.
    /// </summary>
    public List<UnsignedSigFieldInfo> ListUnsignedSignatureFields()
    {
        var results = new List<UnsignedSigFieldInfo>();
        if (_disposed || _doc == IntPtr.Zero || _formHandle == IntPtr.Zero) return results;
        int count = PageCount;
        for (int p = 0; p < count; p++)
        {
            if (_disposed) break;
            lock (PdfiumNative.SyncRoot)
            {
                if (_disposed || _doc == IntPtr.Zero || _formHandle == IntPtr.Zero) break;
                PdfSignatureService.ScanUnsignedSignatureFieldsOnPageLocked(_doc, _formHandle, p, results);
            }
        }
        return results;
    }

    /// <summary>
    /// Reads raw PDF signature objects and signed widget bounds directly from this open PDFium document
    /// without allocating a duplicate unmanaged memory buffer.
    /// </summary>
    internal (List<(byte[] Contents, int[] ByteRange, string SubFilter, string Reason, string Time)> RawSigs, List<(int PageIndex, PdfRect? Rect, string FieldName)> Widgets) ReadRawSignaturesAndWidgets()
    {
        var rawSigs = new List<(byte[] Contents, int[] ByteRange, string SubFilter, string Reason, string Time)>();
        var sigWidgets = new List<(int PageIndex, PdfRect? Rect, string FieldName)>();
        if (_disposed || _doc == IntPtr.Zero) return (rawSigs, sigWidgets);

        int sigCount = 0;
        int pageCount = 0;
        bool hasForm = false;
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed || _doc == IntPtr.Zero) return (rawSigs, sigWidgets);
            sigCount = PdfSignatureService.ReadRawSignaturesFromDocLocked(_doc, rawSigs);
            pageCount = PageCount;
            hasForm = _formHandle != IntPtr.Zero;
        }

        if (sigCount > 0 && hasForm)
        {
            for (int p = 0; p < pageCount; p++)
            {
                if (_disposed) break;
                lock (PdfiumNative.SyncRoot)
                {
                    if (_disposed || _doc == IntPtr.Zero || _formHandle == IntPtr.Zero) break;
                    PdfSignatureService.ScanSignedWidgetsOnPageLocked(_doc, _formHandle, p, sigWidgets);
                }
            }
        }
        return (rawSigs, sigWidgets);
    }

    ~PdfEngine() => Dispose(disposing: false);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            PdfViewControl.EvictGlobalPageCacheForEngine(InstanceId);
            ReleaseOpenFileLock();
        }
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return;
            _disposed = true;
            _layoutCache.Clear();
            _layoutLru.Clear();
            if (_formHandle != IntPtr.Zero && (disposing || PdfiumLifetime.IsInitialized))
            {
                PdfiumNative.FPDFDOC_ExitFormFillEnvironment(_formHandle);
                _formHandle = IntPtr.Zero;
            }
            if (_formInfoPin.IsAllocated)
            {
                _formInfoPin.Free();
            }
            if (_doc != IntPtr.Zero && (disposing || PdfiumLifetime.IsInitialized))
            {
                PdfiumNative.FPDF_CloseDocument(_doc);
                _doc = IntPtr.Zero;
            }
            if (_memBuf is not null) { _memBuf.Dispose(); _memBuf = null; }
            if (_fileAccessPin.IsAllocated)
            {
                _fileAccessPin.Free();
            }
            _getBlockKeepAlive = null;
            FileStream? fsToClose = _fileStream;
            _fileStream = null;
            if (fsToClose is not null)
            {
                lock (_rawBytesSync)
                {
                    try { fsToClose.Dispose(); }
                    catch (Exception ex) { AppLogger.Warn("PdfEngine", "Streaming file handle dispose warning", ex.Message); }
                }
            }
        }
    }

    internal sealed class PdfPrintPaginator : DocumentPaginator
    {
        private readonly PdfEngine _engine;
        private readonly PrintJobOptions _options;
        private readonly int _rot;
        private readonly int _sheetCount;
        private Size _pageSize;

        private readonly int[] _sideSequence;
        private readonly bool _perSheet;
        private readonly double _marginPx;
        private readonly Action<int>? _onSide;

        public PdfPrintPaginator(PdfEngine engine, PrintJobOptions options, Size pageSize, int rotationSteps, IReadOnlyList<int>? explicitSides = null, bool perSheet = false, double marginPx = 0, Action<int>? onSide = null)
        {
            _perSheet = perSheet;
            _marginPx = marginPx;
            _onSide = onSide;
            _engine = engine;
            _options = options;
            _rot = NormalizeRot(rotationSteps);
            _pageSize = pageSize;
            int total = ComputeTotalPrintSides(options);
            _sideSequence = explicitSides is not null
                ? explicitSides.Where(s => s >= 0 && s < total).ToArray()
                : Enumerable.Range(0, total).ToArray();
            _sheetCount = _sideSequence.Length;
        }

        public override bool IsPageCountValid => true;
        public override int PageCount => _sheetCount;
        public override Size PageSize { get => _pageSize; set => _pageSize = value; }
        public override IDocumentPaginatorSource? Source => null;

        /// <summary>Is the paper of this page wide? Both sides of one sheet share the direction of the front: a printer cannot turn paper halfway.</summary>
        public bool IsPaperLandscape(int pageNumber)
        {
            int side = _sideSequence[pageNumber];
            return ResolveSheetLandscape(_engine, _options, _options.DuplexMode != 0 ? side - side % 2 : side, _rot);
        }

        public override DocumentPage GetPage(int pageNumber)
        {
            if (pageNumber < 0 || pageNumber >= _sheetCount) return DocumentPage.Missing;
            int targetSide = _sideSequence[pageNumber];
            var visual = new DrawingVisual();
            if (!_perSheet)
            {
                using DrawingContext plain = visual.RenderOpen();
                DrawSheetOntoContext(_engine, plain, _options, targetSide, _pageSize, _rot, renderDpi: 300.0);
                plain.Close();
                return new DocumentPage(visual, _pageSize, new Rect(_pageSize), new Rect(_pageSize));
            }

            static Size Turn(Size s, bool wide) => wide ? new Size(s.Height, s.Width) : s;
            bool paperWide = IsPaperLandscape(pageNumber), sideWide = ResolveSheetLandscape(_engine, _options, targetSide, _rot);
            Size paper = Turn(_pageSize, paperWide), canvas = Turn(_pageSize, sideWide);
            // Only what is fitted to the paper moves off the edge. "Actual size" and a fixed percentage stay exact.
            bool fitted = GetEffectiveSlotsPerSide(_options) > 1 || _options.Scaling is PrintScalingMode.FitToPrintable or PrintScalingMode.ShrinkOversized;
            double m = fitted ? Math.Clamp(_marginPx, 0, 60) : 0;
            using (DrawingContext dc = visual.RenderOpen())
            {
                if (paperWide != sideWide)
                {
                    dc.PushTransform(new TranslateTransform(paper.Width, 0));
                    dc.PushTransform(new RotateTransform(90));
                }
                if (m > 0) dc.PushTransform(new TranslateTransform(m, m));
                DrawSheetOntoContext(_engine, dc, _options, targetSide, new Size(canvas.Width - 2 * m, canvas.Height - 2 * m), _rot, renderDpi: 300.0);
            }
            _onSide?.Invoke(pageNumber + 1);
            return new DocumentPage(visual, paper, new Rect(paper), new Rect(paper));
        }
    }
}
