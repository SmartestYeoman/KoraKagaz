using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace KoraKagaz;

public readonly record struct NativeResourceSnapshot(
    long HGlobalBuffers,
    long HGlobalBytes,
    long PdfiumDocs,
    long PdfiumPages,
    long PdfiumTextPages,
    long PdfiumBitmaps,
    long PdfiumForms,
    long PdfiumFonts,
    long PdfiumAnnots,
    long QpdfHandles,
    long DpapiBlobs)
{
    public long TotalOutstanding =>
        HGlobalBuffers + PdfiumDocs + PdfiumPages + PdfiumTextPages +
        PdfiumBitmaps + PdfiumForms + PdfiumFonts + PdfiumAnnots +
        QpdfHandles + DpapiBlobs;

    public string FormatSummary() =>
        $"total={TotalOutstanding} [HGlobal={HGlobalBuffers} ({HGlobalBytes} B), " +
        $"PdfiumDoc={PdfiumDocs}, Page={PdfiumPages}, TextPage={PdfiumTextPages}, " +
        $"Bitmap={PdfiumBitmaps}, Form={PdfiumForms}, Font={PdfiumFonts}, " +
        $"Annot={PdfiumAnnots}, Qpdf={QpdfHandles}, Dpapi={DpapiBlobs}]";
}

public static class NativeResourceTracker
{
    private static long _hGlobalBuffers, _hGlobalBytes, _pdfiumDocs, _pdfiumPages;
    private static long _pdfiumTextPages, _pdfiumBitmaps, _pdfiumForms, _pdfiumFonts;
    private static long _pdfiumAnnots, _qpdfHandles, _dpapiBlobs;

    internal static void OnHGlobalAlloc(long bytes) { Interlocked.Increment(ref _hGlobalBuffers); Interlocked.Add(ref _hGlobalBytes, bytes); }
    internal static void OnHGlobalFree(long bytes) { Interlocked.Decrement(ref _hGlobalBuffers); Interlocked.Add(ref _hGlobalBytes, -bytes); }
    internal static void OnPdfiumDocAcquire() => Interlocked.Increment(ref _pdfiumDocs);
    internal static void OnPdfiumDocRelease() => Interlocked.Decrement(ref _pdfiumDocs);
    internal static void OnPdfiumPageAcquire() => Interlocked.Increment(ref _pdfiumPages);
    internal static void OnPdfiumPageRelease() => Interlocked.Decrement(ref _pdfiumPages);
    internal static void OnPdfiumTextPageAcquire() => Interlocked.Increment(ref _pdfiumTextPages);
    internal static void OnPdfiumTextPageRelease() => Interlocked.Decrement(ref _pdfiumTextPages);
    internal static void OnPdfiumBitmapAcquire() => Interlocked.Increment(ref _pdfiumBitmaps);
    internal static void OnPdfiumBitmapRelease() => Interlocked.Decrement(ref _pdfiumBitmaps);
    internal static void OnPdfiumFormAcquire() => Interlocked.Increment(ref _pdfiumForms);
    internal static void OnPdfiumFormRelease() => Interlocked.Decrement(ref _pdfiumForms);
    internal static void OnPdfiumFontAcquire() => Interlocked.Increment(ref _pdfiumFonts);
    internal static void OnPdfiumFontRelease() => Interlocked.Decrement(ref _pdfiumFonts);
    internal static void OnPdfiumAnnotAcquire() => Interlocked.Increment(ref _pdfiumAnnots);
    internal static void OnPdfiumAnnotRelease() => Interlocked.Decrement(ref _pdfiumAnnots);
    internal static void OnQpdfAcquire() => Interlocked.Increment(ref _qpdfHandles);
    internal static void OnQpdfRelease() => Interlocked.Decrement(ref _qpdfHandles);
    internal static void OnDpapiBlobAcquire() => Interlocked.Increment(ref _dpapiBlobs);
    internal static void OnDpapiBlobRelease() => Interlocked.Decrement(ref _dpapiBlobs);

    public static NativeResourceSnapshot GetSnapshot() => new(
        Volatile.Read(ref _hGlobalBuffers), Volatile.Read(ref _hGlobalBytes),
        Volatile.Read(ref _pdfiumDocs), Volatile.Read(ref _pdfiumPages),
        Volatile.Read(ref _pdfiumTextPages), Volatile.Read(ref _pdfiumBitmaps),
        Volatile.Read(ref _pdfiumForms), Volatile.Read(ref _pdfiumFonts),
        Volatile.Read(ref _pdfiumAnnots), Volatile.Read(ref _qpdfHandles),
        Volatile.Read(ref _dpapiBlobs));

    public static void AssertZeroOutstanding(string context)
    {
        NativeResourceSnapshot snap = GetSnapshot();
        if (snap.TotalOutstanding != 0 || snap.HGlobalBytes != 0)
            throw new InvalidOperationException($"Native resource leak detected ({context}): {snap.FormatSummary()}");
    }
}

internal sealed class SafeHGlobalBuffer : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly int _length;

    private SafeHGlobalBuffer(IntPtr ptr, int length) : base(ownsHandle: true)
    {
        _length = length;
        SetHandle(ptr);
        NativeResourceTracker.OnHGlobalAlloc(length);
    }

    public int Length => _length;
    public IntPtr Pointer => IsInvalid || IsClosed ? IntPtr.Zero : handle;

    public static SafeHGlobalBuffer Alloc(int byteCount)
    {
        if (byteCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(byteCount), "Native buffer size must be positive.");
        return new SafeHGlobalBuffer(Marshal.AllocHGlobal(byteCount), byteCount);
    }

    public static SafeHGlobalBuffer FromBytes(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return FromBytes(data, 0, data.Length);
    }

    public static SafeHGlobalBuffer FromBytes(byte[] data, int offset, int length)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (offset < 0 || length <= 0 || offset + length > data.Length)
            throw new ArgumentOutOfRangeException(nameof(length), "Invalid slice for native buffer copy.");
        SafeHGlobalBuffer buf = Alloc(length);
        try { Marshal.Copy(data, offset, buf.handle, length); return buf; }
        catch { buf.Dispose(); throw; }
    }

    protected override bool ReleaseHandle()
    {
        if (handle != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(handle);
            NativeResourceTracker.OnHGlobalFree(_length);
        }
        return true;
    }
}
