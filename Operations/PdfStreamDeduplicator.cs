using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace KoraKagaz;

public enum PdfCompressionProfileKind
{
    PureVector,
    VectorWithRepeatedAssets,
    HybridMixed,
    ScannedDocument,
    InteractiveFormOrProtected
}

public sealed record PdfCompressionProfile(
    PdfCompressionProfileKind Kind,
    string Label,
    string Detail,
    int PageCount,
    int ImageCount,
    int DuplicateImageCount,
    long DuplicateWasteBytes,
    long ImageBytes,
    long ContentAndFontBytes);

/// <summary>
/// Document-type-aware structural PDF compressor (PdfSharp + QPDF 11.9):
/// 1) Classifies every PDF (Vector+Repeated Assets, Scanned, Hybrid Mixed, Pure Vector, Interactive/Protected)
///    so compression adapts logically to the actual document content.
/// 2) Lossless pass: bottom-up fixpoint deduplication of identical immutable resources (/Image, /SMask, /Mask,
///    /FontFile*, /ToUnicode, /ICCBased, read-only /Form XObjects) + maximum Flate (SmallestSize) recompression
///    of content, font, and mask streams + QPDF Object Streams &amp; XRef Streams.
/// 3) Smart image pass: direct in-place indirect XObject optimization for BOTH opaque AND /SMask-paired images
///    (preserving /SMask transparency 100% intact!), auto-converting grayscale RGB -> DeviceGray, tuning DPI
///    and quality by image role (background /SMask watermark vs full-page scan vs small logo/seal), and
///    reporting smooth per-image progress.
/// </summary>
internal static class PdfStreamDeduplicator
{
    public sealed record DeduplicationResult(
        byte[] Bytes,
        int DuplicatesMerged,
        int StreamsRecompressed);

    public sealed record DirectImageOptResult(
        byte[] Bytes,
        int ImagesInspected,
        int ImagesOptimized,
        int GrayscaleConverted,
        int SmaskImagesOptimized,
        int SkippedExoticCount);

    public static PdfCompressionProfile AnalyzeProfile(PdfEngine engine)
    {
        if (engine.IsEncrypted || engine.HasInteractiveForm || engine.HasXfaForm)
        {
            string kindNote = engine.IsEncrypted ? "Encrypted PDF (permissions preserved)" : "Interactive Form PDF (fields preserved)";
            return new PdfCompressionProfile(
                PdfCompressionProfileKind.InteractiveFormOrProtected,
                "Form / Protected",
                kindNote,
                engine.PageCount, 0, 0, 0, 0, engine.FileLength);
        }

        try
        {
            return AnalyzeProfileFromBytes(engine.RawBytes, engine.OpenedPassword, engine.PageCount);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Compress", "Compression profile analysis failed; using the standard profile", ex.Message);
            return new PdfCompressionProfile(
                PdfCompressionProfileKind.HybridMixed,
                "Standard PDF",
                "Smart hybrid vector + image optimization",
                engine.PageCount, 0, 0, 0, 0, engine.FileLength);
        }
    }

    public static PdfCompressionProfile AnalyzeProfileFromBytes(byte[] pdfBytes, string? password, int knownPageCount = 0)
    {
        using PdfDocument doc = PdfOperations.OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Import);
        int pages = Math.Max(1, doc.PageCount > 0 ? doc.PageCount : knownPageCount);
        PdfObject[] allObjs = doc.Internals.GetAllObjects();

        int imgCount = 0;
        int smaskImgCount = 0;
        int largeOpaqueCount = 0;
        long imgBytes = 0;
        long otherBytes = 0;
        var seenImgKey = new HashSet<string>(StringComparer.Ordinal);
        int dupCount = 0;
        long dupWaste = 0;

        foreach (PdfObject obj in allObjs)
        {
            if (obj is not PdfDictionary dict || dict.Stream?.Value is not { Length: > 0 } raw) continue;
            string? subtype = dict.Elements.GetName("/Subtype");
            if (subtype == "/Image")
            {
                imgCount++;
                imgBytes += raw.Length;
                bool hasSmask = dict.Elements.ContainsKey("/SMask") || dict.Elements.ContainsKey("/Mask");
                if (hasSmask) smaskImgCount++;
                int w = dict.Elements.GetInteger("/Width");
                int h = dict.Elements.GetInteger("/Height");
                if (!hasSmask && Math.Max(w, h) >= 1200) largeOpaqueCount++;

                // Fast duplicate fingerprint on raw stream length + first/last bytes + SHA-256
                string fp = $"{w}x{h}:{raw.Length}:{Convert.ToHexString(SHA256.HashData(raw))}";
                if (!seenImgKey.Add(fp))
                {
                    dupCount++;
                    dupWaste += raw.Length;
                }
            }
            else
            {
                otherBytes += raw.Length;
            }
        }

        long totalStreamBytes = Math.Max(1, imgBytes + otherBytes);
        double imgShare = (double)imgBytes / totalStreamBytes;
        double dupShare = (double)dupWaste / Math.Max(1, pdfBytes.LongLength);

        if (dupCount >= 3 && dupShare >= 0.12)
        {
            return new PdfCompressionProfile(
                PdfCompressionProfileKind.VectorWithRepeatedAssets,
                "Vector + Repeated Watermarks",
                $"{dupCount} duplicate assets ({PdfOperations.FormatSizeShort(dupWaste)} waste) · Deduplication + watermark tuning",
                pages, imgCount, dupCount, dupWaste, imgBytes, otherBytes);
        }

        if (largeOpaqueCount >= Math.Max(1, (int)(pages * 0.60)) && imgShare >= 0.72)
        {
            return new PdfCompressionProfile(
                PdfCompressionProfileKind.ScannedDocument,
                "Scanned Document",
                $"{largeOpaqueCount} high-res scan pages ({imgShare * 100:0}% images) · DPI + grayscale scan optimization",
                pages, imgCount, dupCount, dupWaste, imgBytes, otherBytes);
        }

        if (imgBytes < Math.Max(16_384, (long)(pdfBytes.LongLength * 0.05)))
        {
            return new PdfCompressionProfile(
                PdfCompressionProfileKind.PureVector,
                "Pure Vector / Text",
                "Mostly vector text & tables · Lossless Flate + QPDF Object Streams",
                pages, imgCount, dupCount, dupWaste, imgBytes, otherBytes);
        }

        return new PdfCompressionProfile(
            PdfCompressionProfileKind.HybridMixed,
            "Hybrid Vector + Images",
            $"{Words.N(imgCount, "embedded image")} + vector text · Preserves text sharp while optimizing graphics",
            pages, imgCount, dupCount, dupWaste, imgBytes, otherBytes);
    }

    public static DeduplicationResult? TryDeduplicateAndRecompressLossless(
        byte[] pdfBytes,
        string? password,
        CancellationToken ct = default)
    {
        if (pdfBytes is null || pdfBytes.Length < 128) return null;

        var sw = Stopwatch.StartNew();
        try
        {
            using PdfDocument doc = PdfOperations.OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Modify);
            int expectedPages = doc.PageCount;
            if (expectedPages <= 0) return null;

            PdfObject[] allObjs = doc.Internals.GetAllObjects();
            if (allObjs.Length < 4) return null;

            // Collect protected IDs (page content streams, annotations, form widgets/appearances) that must never be merged,
            // and explicit safe resource IDs (/SMask, /Mask, /FontFile*, /ToUnicode, /ICCBased profiles).
            var forbiddenIds = new HashSet<PdfObjectID>();
            var safeResourceIds = new HashSet<PdfObjectID>();
            var pageContentRefCounts = new Dictionary<PdfObjectID, int>();
            var pageContentStreamIds = new HashSet<PdfObjectID>();
            bool isPdfA = doc.Internals.Catalog.Elements.ContainsKey("/OutputIntents");

            foreach (PdfObject obj in allObjs)
            {
                if (obj is not PdfDictionary dict) continue;

                string? typeName = dict.Elements.GetName("/Type");
                if (typeName is "/Page" or "/Pages" or "/Catalog" or "/Annot" or "/Sig" or "/StructElem" or "/ObjStm" or "/XRef")
                {
                    if (dict.Reference is not null) forbiddenIds.Add(dict.Reference.ObjectID);
                }

                // Strip optional obsolete page thumbnails (/Thumb) & private editor blobs (/PieceInfo) on non-PDF/A docs
                if (!isPdfA && typeName == "/Page")
                {
                    dict.Elements.Remove("/Thumb");
                    dict.Elements.Remove("/PieceInfo");
                }
                if (!isPdfA && typeName == "/Catalog")
                {
                    dict.Elements.Remove("/PieceInfo");
                }

                // Track page /Contents stream references so we can consolidate unshared multi-stream pages
                if (typeName == "/Page")
                {
                    PdfItem? contentsItem = dict.Elements["/Contents"];
                    if (contentsItem is PdfReference cr)
                    {
                        pageContentRefCounts[cr.ObjectID] = pageContentRefCounts.GetValueOrDefault(cr.ObjectID) + 1;
                        pageContentStreamIds.Add(cr.ObjectID);
                        if (cr.Value is PdfArray cArr)
                        {
                            for (int ci = 0; ci < cArr.Elements.Count; ci++)
                            {
                                if (cArr.Elements[ci] is PdfReference elemR)
                                {
                                    pageContentRefCounts[elemR.ObjectID] = pageContentRefCounts.GetValueOrDefault(elemR.ObjectID) + 1;
                                    pageContentStreamIds.Add(elemR.ObjectID);
                                }
                            }
                        }
                    }
                    else if (contentsItem is PdfArray cArr)
                    {
                        for (int ci = 0; ci < cArr.Elements.Count; ci++)
                        {
                            if (cArr.Elements[ci] is PdfReference elemR)
                            {
                                pageContentRefCounts[elemR.ObjectID] = pageContentRefCounts.GetValueOrDefault(elemR.ObjectID) + 1;
                                pageContentStreamIds.Add(elemR.ObjectID);
                            }
                        }
                    }
                }

                // Never merge page /Contents streams or widget /AP appearance streams
                CollectReferencedIds(dict.Elements["/Contents"], forbiddenIds);
                CollectReferencedIds(dict.Elements["/Annots"], forbiddenIds);
                CollectReferencedIds(dict.Elements["/Fields"], forbiddenIds);
                if (typeName == "/Annot" || dict.Elements.ContainsKey("/FT"))
                    CollectReferencedIds(dict.Elements["/AP"], forbiddenIds);

                // Explicitly safe immutable resource targets
                CollectDirectRefId(dict.Elements["/SMask"], safeResourceIds);
                CollectDirectRefId(dict.Elements["/Mask"], safeResourceIds);
                CollectDirectRefId(dict.Elements["/FontFile"], safeResourceIds);
                CollectDirectRefId(dict.Elements["/FontFile2"], safeResourceIds);
                CollectDirectRefId(dict.Elements["/FontFile3"], safeResourceIds);
                CollectDirectRefId(dict.Elements["/ToUnicode"], safeResourceIds);

                // /ColorSpace [/ICCBased N 0 R]
                if (dict.Elements["/ColorSpace"] is PdfArray csArr && csArr.Elements.Count >= 2 &&
                    csArr.Elements[0] is PdfName csName && csName.Value == "/ICCBased")
                {
                    CollectDirectRefId(csArr.Elements[1], safeResourceIds);
                }
            }

            // Step A0: Consolidate unshared multi-stream page /Contents arrays into a single Flate stream per page
            // (ISO 32000-1 §7.7.3.3 guarantees array concatenation with whitespace is identical; improves zlib dictionary sharing & drops extra stream objects)
            int streamsRecompressed = 0;
            for (int pi = 0; pi < doc.PageCount; pi++)
            {
                ct.ThrowIfCancellationRequested();
                PdfPage pg = doc.Pages[pi];
                PdfItem? cItem = pg.Elements["/Contents"];
                if (cItem is PdfReference cArrRef && cArrRef.Value is PdfArray indirectArr)
                    cItem = indirectArr;
                if (cItem is not PdfArray arr || arr.Elements.Count < 2) continue;

                bool allUnshared = true;
                var parts = new List<PdfDictionary>(arr.Elements.Count);
                foreach (PdfItem elem in arr.Elements)
                {
                    if (elem is not PdfReference er || er.Value is not PdfDictionary sDict ||
                        sDict.Stream?.Value is null || pageContentRefCounts.GetValueOrDefault(er.ObjectID) != 1 ||
                        sDict.Elements.ContainsKey("/DecodeParms"))
                    {
                        allUnshared = false;
                        break;
                    }
                    string? f = GetSingleFilterName(sDict);
                    if (f is not null && f != "/FlateDecode")
                    {
                        allUnshared = false;
                        break;
                    }
                    parts.Add(sDict);
                }
                if (!allUnshared || parts.Count < 2) continue;

                using var mergedMs = new MemoryStream();
                long origSum = 0;
                bool ok = true;
                for (int k = 0; k < parts.Count; k++)
                {
                    byte[] partRaw = parts[k].Stream.Value;
                    origSum += partRaw.Length;
                    string? f = GetSingleFilterName(parts[k]);
                    byte[]? plain;
                    if (f == "/FlateDecode")
                    {
                        if (!TryInflateFlate(partRaw, maxBytes: 16 * 1024 * 1024, out plain) || plain is null)
                        {
                            ok = false;
                            break;
                        }
                    }
                    else
                    {
                        plain = partRaw;
                    }
                    if (k > 0) mergedMs.WriteByte((byte)'\n');
                    mergedMs.Write(plain, 0, plain.Length);
                }
                if (!ok || mergedMs.Length == 0) continue;

                byte[] combinedPlain = CompactContentStreamBytes(mergedMs.ToArray());
                byte[] combinedDeflated = DeflateSmallest(combinedPlain);
                if (combinedDeflated.Length < origSum + 32)
                {
                    PdfDictionary host = parts[0];
                    host.Stream.Value = combinedDeflated;
                    host.Elements.SetName("/Filter", "/FlateDecode");
                    host.Elements.SetInteger("/Length", combinedDeflated.Length);
                    pg.Elements["/Contents"] = host.Reference!;
                    pageContentStreamIds.Remove(host.Reference!.ObjectID); // already compacted & max-flated
                    streamsRecompressed++;
                }
            }

            streamsRecompressed += RecodeBlackAndWhite(allObjs, ct);

            // Step A: Maximum Flate (CompressionLevel.SmallestSize) lossless recompression of non-image Flate/uncompressed streams
            // (page /Contents also gets safe 4-decimal float trimming outside strings; never touches /DCTDecode, /JPXDecode, /JBIG2Decode, or /DecodeParms).
            foreach (PdfObject obj in allObjs)
            {
                ct.ThrowIfCancellationRequested();
                if (obj is not PdfDictionary dict || dict.Stream?.Value is not { Length: > 0 } raw) continue;
                string? typeName = dict.Elements.GetName("/Type");
                if (typeName is "/ObjStm" or "/XRef" or "/Sig") continue;
                string? subtype = dict.Elements.GetName("/Subtype");
                if (subtype == "/XML" && isPdfA) continue;
                if (dict.Elements.ContainsKey("/DecodeParms")) continue;

                bool isPageContent = dict.Reference is not null && pageContentStreamIds.Contains(dict.Reference.ObjectID);
                string? filter = GetSingleFilterName(dict);
                if (filter == "/FlateDecode")
                {
                    if (raw.Length < 128 || raw.Length > 8_000_000) continue;
                    if (TryInflateFlate(raw, maxBytes: 32 * 1024 * 1024, out byte[]? inflated) && inflated is { Length: > 0 })
                    {
                        byte[] payload = isPageContent ? CompactContentStreamBytes(inflated) : inflated;
                        byte[] recomp = DeflateSmallest(payload);
                        if (recomp.Length + 8 < raw.Length)
                        {
                            dict.Stream.Value = recomp;
                            dict.Elements.SetInteger("/Length", recomp.Length);
                            streamsRecompressed++;
                        }
                    }
                }
                else if (filter is null && !dict.Elements.ContainsKey("/Filter") && subtype != "/Image")
                {
                    if (raw.Length < 256 || raw.Length > 8_000_000) continue;
                    byte[] payload = isPageContent ? CompactContentStreamBytes(raw) : raw;
                    byte[] comp = DeflateSmallest(payload);
                    if (comp.Length + 24 < raw.Length)
                    {
                        dict.Stream.Value = comp;
                        dict.Elements.SetName("/Filter", "/FlateDecode");
                        dict.Elements.SetInteger("/Length", comp.Length);
                        streamsRecompressed++;
                    }
                }
            }

            // Step B: Build list of candidate deduplicable immutable stream dictionaries
            var candidates = new List<PdfDictionary>();
            foreach (PdfObject obj in allObjs)
            {
                if (obj is not PdfDictionary dict || dict.Reference is null) continue;
                PdfObjectID id = dict.Reference.ObjectID;
                if (forbiddenIds.Contains(id)) continue;
                // Fonts and drawing states written anew for every part: until they are one, the parts that use them look different
                if (dict.Stream is null && dict.Elements.GetName("/Type") is ("/Font" or "/FontDescriptor" or "/ExtGState" or "/Encoding")) { candidates.Add(dict); continue; }
                if (dict.Stream?.Value is not { Length: > 0 }) continue;

                string? subtype = dict.Elements.GetName("/Subtype");
                bool isImage = subtype == "/Image";
                bool isFontStream = dict.Elements.ContainsKey("/Length1") ||
                                    subtype is "/Type1C" or "/CIDFontType0C" or "/OpenType";
                bool isSafeForm = subtype == "/Form" &&
                                  !dict.Elements.ContainsKey("/Annots") &&
                                  !dict.Elements.ContainsKey("/Fields") &&
                                  !dict.Elements.ContainsKey("/FT") &&
                                  !dict.Elements.ContainsKey("/V") &&
                                  !dict.Elements.ContainsKey("/T");

                if (isImage || isFontStream || isSafeForm || safeResourceIds.Contains(id))
                    candidates.Add(dict);
            }

            int totalMerged = 0;
            if (candidates.Count >= 2)
            {
                var streamHashById = new Dictionary<PdfObjectID, string>(candidates.Count);
                foreach (PdfDictionary cand in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    streamHashById[cand.Reference!.ObjectID] = ComputeStreamContentHash(cand);
                }

                var retiredIds = new HashSet<PdfObjectID>();

                // Bottom-up fixpoint: leaf /SMask & /FontFile merge first, then parent /Image, then /Form XObjects. Some programs put forms into forms a hundred deep
                for (int pass = 0; pass < 200; pass++)
                {
                    ct.ThrowIfCancellationRequested();
                    var canonicalByKey = new Dictionary<string, PdfDictionary>(StringComparer.Ordinal);
                    var remap = new Dictionary<PdfObjectID, PdfReference>();

                    foreach (PdfDictionary cand in candidates)
                    {
                        PdfObjectID id = cand.Reference!.ObjectID;
                        if (retiredIds.Contains(id)) continue;

                        string key = BuildCanonicalObjectKey(cand, streamHashById[id]);
                        if (canonicalByKey.TryGetValue(key, out PdfDictionary? existing))
                        {
                            if (cand.Stream is not null && cand.Stream.Value.Length < existing.Stream.Value.Length)
                            {
                                remap[existing.Reference!.ObjectID] = cand.Reference;
                                retiredIds.Add(existing.Reference.ObjectID);
                                canonicalByKey[key] = cand;
                            }
                            else
                            {
                                remap[id] = existing.Reference!;
                                retiredIds.Add(id);
                            }
                        }
                        else
                        {
                            canonicalByKey[key] = cand;
                        }
                    }

                    if (remap.Count == 0) break;

                    var flattened = new Dictionary<PdfObjectID, PdfReference>(remap.Count);
                    foreach (var kv in remap)
                    {
                        PdfReference target = kv.Value;
                        int hops = 0;
                        while (remap.TryGetValue(target.ObjectID, out PdfReference? next) && hops++ < 8)
                            target = next;
                        flattened[kv.Key] = target;
                    }

                    RewriteReferencesEverywhere(allObjs, doc.Internals.Catalog, flattened);
                    totalMerged += flattened.Count;
                }
            }

            if (totalMerged == 0 && streamsRecompressed == 0)
                return null;

            byte[] saved = PdfOperations.SaveSharpToBytes(doc);
            byte[] finalBytes = saved;
            byte[]? qpdfCompacted = QpdfNativeOptimizer.TryOptimizeLossless(saved, null);
            if (qpdfCompacted is { Length: > 64 } && qpdfCompacted.LongLength < finalBytes.LongLength)
                finalBytes = qpdfCompacted;

            if (finalBytes.LongLength >= pdfBytes.LongLength)
                return null;

            using (var verify = PdfEngine.OpenBytes(finalBytes, "dedup_verify.pdf", "dedup_verify.pdf", null))
            {
                if (verify.PageCount != expectedPages)
                {
                    AppLogger.Warn("Compress", $"Stream dedup page count mismatch ({verify.PageCount} vs {expectedPages}); reverted.");
                    return null;
                }
            }

            AppLogger.Action(
                "Compress",
                $"Lossless Dedup+MaxFlate+QPDF: merged {Words.N(totalMerged, "dup")}, recompressed {Words.N(streamsRecompressed, "stream")}, " +
                $"{pdfBytes.LongLength / 1024} KB -> {finalBytes.LongLength / 1024} KB in {sw.ElapsedMilliseconds}ms");
            return new DeduplicationResult(finalBytes, totalMerged, streamsRecompressed);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("Compress", "Lossless stream deduplication skipped", ex.Message);
            return null;
        }
    }

    public static DirectImageOptResult? TryOptimizeImagesInPlace(
        byte[] pdfBytes,
        string? password,
        int targetDpi,
        int jpegQuality,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (pdfBytes is null || pdfBytes.Length < 128) return null;

        var sw = Stopwatch.StartNew();
        int dpi = Math.Clamp(targetDpi, 72, 600);
        int quality = Math.Clamp(jpegQuality, 35, 95);

        try
        {
            using PdfDocument doc = PdfOperations.OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Modify);
            int expectedPages = doc.PageCount;
            if (expectedPages <= 0) return null;

            // Compute max page dimensions (in inches) as a safe upper ceiling for full-page images/watermarks
            double maxPageWIn = 8.5;
            double maxPageHIn = 11.7;
            for (int i = 0; i < doc.PageCount; i++)
            {
                double wIn = Math.Max(1.0, doc.Pages[i].Width.Point / 72.0);
                double hIn = Math.Max(1.0, doc.Pages[i].Height.Point / 72.0);
                if (wIn > maxPageWIn) maxPageWIn = wIn;
                if (hIn > maxPageHIn) maxPageHIn = hIn;
            }
            int maxLongSidePx = Math.Clamp((int)Math.Round(Math.Max(maxPageWIn, maxPageHIn) * dpi), 512, 4200);
            int maxShortSidePx = Math.Clamp((int)Math.Round(Math.Min(maxPageWIn, maxPageHIn) * dpi), 400, 3200);

            PdfObject[] allObjs = doc.Internals.GetAllObjects();

            // Never convert streams used as /SMask or /Mask targets into JPEG (masks must remain clean grayscale/1-bit Flate)
            var maskTargets = new HashSet<PdfObjectID>();
            var smaskRefCounts = new Dictionary<PdfObjectID, int>();
            foreach (PdfObject obj in allObjs)
            {
                if (obj is PdfDictionary d)
                {
                    if (d.Elements["/SMask"] is PdfReference smr)
                    {
                        maskTargets.Add(smr.ObjectID);
                        smaskRefCounts[smr.ObjectID] = smaskRefCounts.GetValueOrDefault(smr.ObjectID) + 1;
                    }
                    CollectDirectRefId(d.Elements["/Mask"], maskTargets);
                }
            }

            var imgDicts = new List<(PdfDictionary Dict, bool HasSmask)>();
            int inspected = 0;
            int skippedExotic = 0;
            int largeOpaqueCount = 0;

            foreach (PdfObject obj in allObjs)
            {
                if (obj is not PdfDictionary dict || dict.Reference is null) continue;
                if (dict.Elements.GetName("/Subtype") != "/Image") continue;
                UnpackJpeg(dict);
                if (dict.Stream?.Value is not { Length: > 0 } raw) continue;
                inspected++;

                if (maskTargets.Contains(dict.Reference.ObjectID)) continue;
                if (dict.Elements.GetBoolean("/ImageMask")) continue;
                // Skip hard chroma-key /Mask arrays or 1-bit stencil masks; soft-alpha /SMask IS safely supported!
                if (dict.Elements.ContainsKey("/Mask")) continue;

                bool hasSmask = dict.Elements.ContainsKey("/SMask");
                int w = dict.Elements.GetInteger("/Width");
                int h = dict.Elements.GetInteger("/Height");
                if (w <= 0 || h <= 0 || w > 16000 || h > 16000) continue;
                if (w <= 64 && h <= 64) continue;
                if (raw.Length < 6_144) continue;

                if (!hasSmask && Math.Max(w, h) >= 1200) largeOpaqueCount++;

                string? filter = GetSingleFilterName(dict);
                if (filter == "/DCTDecode" || filter == "/FlateDecode")
                {
                    imgDicts.Add((dict, hasSmask));
                }
                else
                {
                    skippedExotic++;
                }
            }

            if (imgDicts.Count == 0)
                return new DirectImageOptResult(pdfBytes, inspected, 0, 0, 0, skippedExotic);

            bool looksLikeScanDoc = largeOpaqueCount >= Math.Max(1, (int)(expectedPages * 0.55));
            int optimized = 0;
            int grayConverted = 0;
            int smaskOptimized = 0;

            for (int i = 0; i < imgDicts.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"Optimizing images ({i + 1}/{imgDicts.Count})...");

                (PdfDictionary dict, bool hasSmask) = imgDicts[i];
                byte[] raw = dict.Stream.Value;
                string? filter = GetSingleFilterName(dict);

                if (!TryDecodeImage(dict, filter!, raw, out BitmapSource? decoded, out bool isExotic) || decoded is null)
                {
                    if (isExotic) skippedExotic++;
                    continue;
                }

                int origW = decoded.PixelWidth;
                int origH = decoded.PixelHeight;
                if (origW <= 0 || origH <= 0) continue;

                // Classify image role so quality & resolution match the content logically:
                // - Small logo/seal (<= 500px): never downsample (keep crisp edges), higher JPEG quality.
                // - /SMask semi-transparent watermark/overlay: preserve /SMask reference intact, convert grayscale
                //   RGB -> DeviceGray, use clean slightly tighter DPI/quality (watermarks sit behind crisp vector text).
                // - Full-page scan/photo: downsample cleanly to targetDpi, auto-detect near-grayscale paper scans.
                bool isSmallLogo = Math.Max(origW, origH) <= 500;
                int effectiveDpi = hasSmask ? Math.Min(dpi, 120) : dpi;
                int effLongPx = Math.Clamp((int)Math.Round(Math.Max(maxPageWIn, maxPageHIn) * effectiveDpi), 480, 4200);
                int effShortPx = Math.Clamp((int)Math.Round(Math.Min(maxPageWIn, maxPageHIn) * effectiveDpi), 360, 3200);

                bool isLandscape = origW >= origH;
                int capW = isLandscape ? effLongPx : effShortPx;
                int capH = isLandscape ? effShortPx : effLongPx;
                double scale = isSmallLogo ? 1.0 : Math.Min(1.0, Math.Min((double)capW / origW, (double)capH / origH));
                bool shouldResize = scale < 0.90;

                BitmapSource processed = decoded;
                if (shouldResize)
                {
                    var scaled = new TransformedBitmap(processed, new ScaleTransform(scale, scale));
                    scaled.Freeze();
                    processed = scaled;
                }

                int chromaTolerance = looksLikeScanDoc ? 18 : 10;
                bool looksGray = processed.Format == PixelFormats.Gray8 || LooksEffectivelyGrayscale(processed, chromaTolerance);
                if (looksGray && processed.Format != PixelFormats.Gray8)
                {
                    var g8 = new FormatConvertedBitmap(processed, PixelFormats.Gray8, null, 0);
                    g8.Freeze();
                    processed = g8;
                }
                else if (!looksGray && processed.Format != PixelFormats.Bgr24 && processed.Format != PixelFormats.Bgr32)
                {
                    var bgr = new FormatConvertedBitmap(processed, PixelFormats.Bgr24, null, 0);
                    bgr.Freeze();
                    processed = bgr;
                }

                int effQuality = isSmallLogo
                    ? Math.Clamp(quality + 8, 65, 86)
                    : hasSmask
                        ? Math.Clamp(quality - 14, 42, 62)
                        : (looksGray ? Math.Clamp(quality - 6, 44, 82) : quality);

                var encoder = new JpegBitmapEncoder { QualityLevel = effQuality };
                encoder.Frames.Add(BitmapFrame.Create(processed));
                using var ms = new MemoryStream(Math.Max(4096, raw.Length / 3));
                encoder.Save(ms);
                byte[] jpeg = ms.ToArray();

                // Standard ISO 32000-1 [/FlateDecode /DCTDecode] pipeline: on watermarks, emblems, line-art,
                // and white-margin scans, Flate-wrapping repetitive JPEG macroblocks cuts size up to 50%+ with ZERO extra loss.
                // Skipped automatically on dense photos unless Flate beats raw JPEG by >= 5%.
                byte[] finalPayload = jpeg;
                bool useFlateWrap = false;
                if (jpeg.Length >= 2048 && jpeg.Length <= 4_000_000)
                {
                    byte[] flatedJpeg = DeflateSmallest(jpeg);
                    if (flatedJpeg.Length + 32 < (long)(jpeg.Length * 0.95))
                    {
                        finalPayload = flatedJpeg;
                        useFlateWrap = true;
                    }
                }

                // Require meaningful savings (>= 12% smaller, or >= 15% for small Flate logos)
                double minKeepRatio = isSmallLogo ? 0.85 : 0.88;
                if (finalPayload.Length < 64 || finalPayload.LongLength >= (long)(raw.LongLength * minKeepRatio))
                    continue;

                // Replace the indirect XObject stream IN PLACE — keeps /SMask intact and updates all referencing pages/Forms!
                dict.Stream.Value = finalPayload;
                dict.Elements.SetInteger("/Length", finalPayload.Length);
                if (useFlateWrap)
                {
                    var fltArr = new PdfArray(doc);
                    fltArr.Elements.Add(new PdfName("/FlateDecode"));
                    fltArr.Elements.Add(new PdfName("/DCTDecode"));
                    dict.Elements["/Filter"] = fltArr;
                }
                else
                {
                    dict.Elements.SetName("/Filter", "/DCTDecode");
                }
                dict.Elements.Remove("/DecodeParms");
                dict.Elements.Remove("/Decode");
                dict.Elements.SetInteger("/Width", processed.PixelWidth);
                dict.Elements.SetInteger("/Height", processed.PixelHeight);
                dict.Elements.SetInteger("/BitsPerComponent", 8);
                dict.Elements.SetName("/ColorSpace", looksGray ? "/DeviceGray" : "/DeviceRGB");

                // If this image exclusively owns a large (> 16 KB) /SMask and we downsampled the parent,
                // downsample the /SMask to match so alpha memory and file size both shrink cleanly.
                if (hasSmask && shouldResize && dict.Elements["/SMask"] is PdfReference smRef &&
                    smaskRefCounts.GetValueOrDefault(smRef.ObjectID) == 1 &&
                    smRef.Value is PdfDictionary smDict &&
                    smDict.Stream?.Value is { Length: > 16_384 } smRaw)
                {
                    TryDownsampleSmaskInPlace(smDict, smRaw, processed.PixelWidth, processed.PixelHeight);
                }

                optimized++;
                if (looksGray) grayConverted++;
                if (hasSmask) smaskOptimized++;
            }

            if (optimized == 0)
                return new DirectImageOptResult(pdfBytes, inspected, 0, 0, 0, skippedExotic);

            progress?.Report("Compacting PDF structure (QPDF)...");
            byte[] saved = PdfOperations.SaveSharpToBytes(doc);
            byte[] finalBytes = saved;
            byte[]? qpdfCompacted = QpdfNativeOptimizer.TryOptimizeLossless(saved, null);
            if (qpdfCompacted is { Length: > 64 } && qpdfCompacted.LongLength < finalBytes.LongLength)
                finalBytes = qpdfCompacted;

            if (finalBytes.LongLength >= pdfBytes.LongLength)
                return new DirectImageOptResult(pdfBytes, inspected, 0, 0, 0, skippedExotic);

            using (var verify = PdfEngine.OpenBytes(finalBytes, "imgopt_verify.pdf", "imgopt_verify.pdf", null))
            {
                if (verify.PageCount != expectedPages)
                    return new DirectImageOptResult(pdfBytes, inspected, 0, 0, 0, skippedExotic);
            }

            AppLogger.Action(
                "Compress",
                $"Direct XObject Image Opt ({dpi} DPI Q{quality}): {optimized}/{inspected} imgs (gray={grayConverted}, smask={smaskOptimized}), " +
                $"{pdfBytes.LongLength / 1024} KB -> {finalBytes.LongLength / 1024} KB in {sw.ElapsedMilliseconds}ms");
            return new DirectImageOptResult(finalBytes, inspected, optimized, grayConverted, smaskOptimized, skippedExotic);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("Compress", "Direct XObject image optimization fallback", ex.Message);
            return null;
        }
    }

    private static void TryDownsampleSmaskInPlace(PdfDictionary smDict, byte[] smRaw, int targetW, int targetH)
    {
        try
        {
            if (GetSingleFilterName(smDict) != "/FlateDecode") return;
            if (smDict.Elements.GetInteger("/BitsPerComponent") != 8) return;
            if (smDict.Elements.ContainsKey("/DecodeParms")) return;
            int w = smDict.Elements.GetInteger("/Width");
            int h = smDict.Elements.GetInteger("/Height");
            if (w <= targetW && h <= targetH) return;
            long expected = (long)w * h;
            if (expected <= 0 || expected > 32L * 1024 * 1024) return;
            if (!TryInflateFlate(smRaw, (int)expected, out byte[]? px) || px is null || px.Length < expected) return;

            var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Gray8, null, px, w);
            src.Freeze();
            var scaled = new TransformedBitmap(src, new ScaleTransform((double)targetW / w, (double)targetH / h));
            scaled.Freeze();
            int nw = scaled.PixelWidth;
            int nh = scaled.PixelHeight;
            byte[] dstPx = new byte[nw * nh];
            scaled.CopyPixels(dstPx, nw, 0);
            byte[] compressed = DeflateSmallest(dstPx);
            if (compressed.Length + 64 < smRaw.Length)
            {
                smDict.Stream.Value = compressed;
                smDict.Elements.SetInteger("/Length", compressed.Length);
                smDict.Elements.SetInteger("/Width", nw);
                smDict.Elements.SetInteger("/Height", nh);
                smDict.Elements.SetName("/Filter", "/FlateDecode");
                smDict.Elements.SetName("/ColorSpace", "/DeviceGray");
            }
        }
        catch { /* Keep original SMask untouched on any quirk */ }
    }

    /// <summary>Scans in pure black and white, coded anew without changing a point. Fax and Flate pictures get a third smaller and more.</summary>
    private static int RecodeBlackAndWhite(PdfObject[] all, CancellationToken ct)
    {
        List<PdfDictionary> pictures = [.. all.OfType<PdfDictionary>().Where(d => d.Stream?.Value is { Length: > 2048 } && d.Elements.GetName("/Subtype") == "/Image"
            && (d.Elements.GetInteger("/BitsPerComponent") == 1 || d.Elements.GetBoolean("/ImageMask")) && GetSingleFilterName(d) is "/CCITTFaxDecode" or "/FlateDecode")];
        int done = 0;
        Parallel.ForEach(pictures, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, picture =>
        {
            try
            {
                int w = picture.Elements.GetInteger("/Width"), h = picture.Elements.GetInteger("/Height"), row = (w + 7) / 8;
                if (w <= 0 || h <= 0 || (long)row * h > 64 << 20) return;
                byte[] now = picture.Stream.Value;
                byte[]? points;
                PdfDictionary? how;
                lock (all) how = picture.Elements.GetValue("/DecodeParms") switch { PdfArray { Elements.Count: 1 } one => one.Elements.GetDictionary(0), PdfDictionary d => d, _ => null };
                if (GetSingleFilterName(picture) == "/FlateDecode")
                {
                    if (how is not null || !TryInflateFlate(now, 64 << 20, out points)) return; // with a predictor: rare for one bit
                }
                else
                {
                    if (how is null || how.Elements.GetInteger("/Columns") != w || how.Elements.GetBoolean("/EncodedByteAlign")) return;
                    points = PdfComposer.Unfaxed(now, how.Elements.GetInteger("/K"), how.Elements.GetBoolean("/BlackIs1"), w, h);
                }
                // More data than that: several colours with one bit each
                if (points is null || points.Length < (long)row * h || points.Length > (long)row * h + 16) return;
                byte[] coded = Jbig2.Encode(points, w, h);
                if (coded.Length > now.Length * 0.97 || !Jbig2.IsExact(coded, points, w, h)) return;
                lock (all)
                {
                    picture.Stream.Value = coded;
                    picture.Elements.SetName("/Filter", "/JBIG2Decode");
                    picture.Elements.Remove("/DecodeParms");
                    picture.Elements.SetInteger("/Length", coded.Length);
                    done++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { AppLogger.Warn("Compress", "A black and white picture stays as it is", ex.Message); }
        });
        return done;
    }

    private static byte[] DeflateSmallest(byte[] uncompressed)
    {
        using var ms = new MemoryStream(Math.Max(256, uncompressed.Length / 2));
        using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            z.Write(uncompressed, 0, uncompressed.Length);
        return ms.ToArray();
    }

    /// <summary>
    /// Strict PDF-syntax-aware content stream compactor:
    /// - Never modifies bytes inside literal strings (...), hex strings &lt;...&gt;, /Names, or BI..ID..EI inline images.
    /// - Preserves 6 decimal places for small values (|v| &lt; 10, such as CTM scale matrices applied to 100,000-pt HTML canvases)
    ///   and 3 decimal places for coordinates (|v| &gt;= 10, 0.001 pt accuracy) while stripping redundant whitespace.
    /// </summary>
    private static byte[] CompactContentStreamBytes(byte[] src)
    {
        if (src.Length < 256) return src;
        // Skip streams containing inline images (BI ... ID ... EI) to guarantee 100% binary safety
        for (int k = 0; k + 2 < src.Length; k++)
        {
            if (src[k] == (byte)'B' && src[k + 1] == (byte)'I' &&
                (k == 0 || IsPdfDelimOrSpace(src[k - 1])) &&
                IsPdfDelimOrSpace(src[k + 2]))
            {
                return src;
            }
        }

        using var outMs = new MemoryStream(src.Length);
        int i = 0;
        int n = src.Length;
        bool lastWasSpace = false;

        while (i < n)
        {
            byte b = src[i];

            // Literal string (...) with nested parens and backslash escapes — copy verbatim!
            if (b == (byte)'(')
            {
                lastWasSpace = false;
                int depth = 1;
                outMs.WriteByte(b);
                i++;
                while (i < n && depth > 0)
                {
                    byte c = src[i++];
                    outMs.WriteByte(c);
                    if (c == (byte)'\\' && i < n)
                    {
                        outMs.WriteByte(src[i++]);
                    }
                    else if (c == (byte)'(') depth++;
                    else if (c == (byte)')') depth--;
                }
                continue;
            }

            // Hex string <...> or dictionary <<...>>
            if (b == (byte)'<')
            {
                lastWasSpace = false;
                if (i + 1 < n && src[i + 1] == (byte)'<')
                {
                    outMs.WriteByte((byte)'<');
                    outMs.WriteByte((byte)'<');
                    i += 2;
                    continue;
                }
                outMs.WriteByte(b);
                i++;
                while (i < n)
                {
                    byte c = src[i++];
                    outMs.WriteByte(c);
                    if (c == (byte)'>') break;
                }
                continue;
            }

            // PDF Comment %... to end of line
            if (b == (byte)'%')
            {
                while (i < n && src[i] != (byte)'\n' && src[i] != (byte)'\r') i++;
                if (!lastWasSpace) { outMs.WriteByte((byte)'\n'); lastWasSpace = true; }
                continue;
            }

            // PDF Name /... — copy verbatim
            if (b == (byte)'/')
            {
                lastWasSpace = false;
                outMs.WriteByte(b);
                i++;
                while (i < n && !IsPdfDelimOrSpace(src[i]))
                    outMs.WriteByte(src[i++]);
                continue;
            }

            // Whitespace collapse (preserve single newline or single space)
            if (b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n')
            {
                bool sawNewline = b == (byte)'\n' || b == (byte)'\r';
                i++;
                while (i < n && (src[i] == (byte)' ' || src[i] == (byte)'\t' || src[i] == (byte)'\r' || src[i] == (byte)'\n'))
                {
                    if (src[i] == (byte)'\n' || src[i] == (byte)'\r') sawNewline = true;
                    i++;
                }
                if (!lastWasSpace)
                {
                    outMs.WriteByte(sawNewline ? (byte)'\n' : (byte)' ');
                    lastWasSpace = true;
                }
                continue;
            }

            // Standalone numeric token with a decimal point
            bool prevBoundary = i == 0 || IsPdfDelimOrSpace(src[i - 1]);
            if (prevBoundary && (b == (byte)'-' || b == (byte)'+' || b == (byte)'.' || (b >= (byte)'0' && b <= (byte)'9')))
            {
                int start = i;
                int dotIdx = -1;
                int j = i;
                if (src[j] == (byte)'-' || src[j] == (byte)'+') j++;
                bool validNum = false;
                while (j < n)
                {
                    byte c = src[j];
                    if (c >= (byte)'0' && c <= (byte)'9') { validNum = true; j++; }
                    else if (c == (byte)'.' && dotIdx < 0) { dotIdx = j; j++; }
                    else break;
                }

                if (validNum && dotIdx >= 0 && (j == n || IsPdfDelimOrSpace(src[j])))
                {
                    int fracDigits = j - dotIdx - 1;
                    if (fracDigits > 3)
                    {
                        string numStr = Encoding.ASCII.GetString(src, start, j - start);
                        if (double.TryParse(numStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double val) &&
                            double.IsFinite(val))
                        {
                            // Keep 6 decimal places for |val| < 10 (CTM scale/rotation factors can multiply by 100,000+ pt on long HTML-to-PDF forms!)
                            // and 3 decimal places for |val| >= 10 (0.001 pt = 1/72000 inch accuracy).
                            int maxDecimals = Math.Abs(val) < 10.0 ? 6 : 3;
                            if (fracDigits > maxDecimals)
                            {
                                double rounded = Math.Round(val, maxDecimals, MidpointRounding.AwayFromZero);
                                if (rounded == 0) rounded = 0; // avoid "-0"
                                string fmt = maxDecimals == 6 ? "0.######" : "0.###";
                                string formatted = rounded.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture);
                                if (formatted.Length < numStr.Length)
                                {
                                    byte[] fb = Encoding.ASCII.GetBytes(formatted);
                                    outMs.Write(fb, 0, fb.Length);
                                    lastWasSpace = false;
                                    i = j;
                                    continue;
                                }
                            }
                        }
                    }
                }
            }

            lastWasSpace = false;
            outMs.WriteByte(b);
            i++;
        }

        return outMs.Length < src.Length ? outMs.ToArray() : src;
    }

    private static bool IsPdfDelimOrSpace(byte b) =>
        b <= 32 || b == (byte)'(' || b == (byte)')' || b == (byte)'<' || b == (byte)'>' ||
        b == (byte)'[' || b == (byte)']' || b == (byte)'{' || b == (byte)'}' ||
        b == (byte)'/' || b == (byte)'%';

    /// <summary>Some programs zip JPEG pictures once more. The JPEG alone is what can be made smaller.</summary>
    private static void UnpackJpeg(PdfDictionary dict)
    {
        PdfItem? f = dict.Elements["/Filter"];
        if (f is PdfReference r) f = r.Value;
        if (f is not PdfArray { Elements.Count: 2 } two || two.Elements[0] is not PdfName { Value: "/FlateDecode" } || two.Elements[1] is not PdfName { Value: "/DCTDecode" } || dict.Stream is null) return;
        PdfItem? parms = dict.Elements["/DecodeParms"];
        if (parms is PdfReference pr) parms = pr.Value;
        if (parms is PdfArray list && list.Elements.OfType<PdfItem>().Any(p => p is PdfDictionary or PdfReference) || parms is PdfDictionary) return;
        try
        {
            using var z = new ZLibStream(new MemoryStream(dict.Stream.Value, writable: false), CompressionMode.Decompress);
            using var ms = new MemoryStream();
            z.CopyTo(ms);
            byte[] jpg = ms.ToArray();
            if (jpg.Length < 4 || jpg[0] != 0xFF || jpg[1] != 0xD8) return;
            dict.Stream.Value = jpg;
            dict.Elements["/Filter"] = new PdfName("/DCTDecode");
            dict.Elements.Remove("/DecodeParms");
            dict.Elements.SetInteger("/Length", jpg.Length);
        }
        catch (InvalidDataException) { /* Damaged: the picture is kept as it is */ }
    }

    private static string? GetSingleFilterName(PdfDictionary dict)
    {
        PdfItem? flt = dict.Elements["/Filter"];
        if (flt is PdfReference r) flt = r.Value;
        if (flt is PdfName n) return n.Value;
        if (flt is PdfArray arr && arr.Elements.Count == 1)
        {
            PdfItem first = arr.Elements[0];
            if (first is PdfReference fr) first = fr.Value;
            if (first is PdfName fn) return fn.Value;
        }
        return null;
    }

    private static bool TryDecodeImage(
        PdfDictionary dict,
        string filter,
        byte[] raw,
        out BitmapSource? bmp,
        out bool isExotic)
    {
        bmp = null;
        isExotic = false;

        int bpc = dict.Elements.GetInteger("/BitsPerComponent");
        if (bpc != 8)
        {
            isExotic = true;
            return false;
        }

        // Direct /DeviceRGB or /DeviceGray (exotic /ICCBased, /Indexed, /DeviceCMYK defer to PDFium)
        PdfItem? cs = dict.Elements["/ColorSpace"];
        if (cs is PdfReference csRef) cs = csRef.Value;
        string? csName = cs is PdfName n ? n.Value : null;
        if (csName != "/DeviceRGB" && csName != "/DeviceGray")
        {
            isExotic = true;
            return false;
        }

        if (dict.Elements.ContainsKey("/Decode"))
        {
            isExotic = true;
            return false;
        }

        if (filter == "/DCTDecode")
        {
            try
            {
                using var ms = new MemoryStream(raw, writable: false);
                var dec = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (dec.Frames.Count == 0) return false;
                BitmapFrame frame = dec.Frames[0];
                if (frame.Format == PixelFormats.Cmyk32)
                {
                    isExotic = true;
                    return false;
                }
                BitmapSource frozen = frame;
                if (frozen.CanFreeze) frozen.Freeze();
                bmp = frozen;
                return true;
            }
            catch
            {
                // Unsupported image encoding: the image is kept untouched.
                isExotic = true;
                return false;
            }
        }

        if (filter == "/FlateDecode")
        {
            PdfItem? dp = dict.Elements["/DecodeParms"];
            if (dp is PdfReference dpr) dp = dpr.Value;
            if (dp is PdfDictionary dpDict && dpDict.Elements.GetInteger("/Predictor") > 1)
            {
                isExotic = true;
                return false;
            }

            int w = dict.Elements.GetInteger("/Width");
            int h = dict.Elements.GetInteger("/Height");
            int channels = csName == "/DeviceGray" ? 1 : 3;
            long expectedBytes = (long)w * h * channels;
            if (expectedBytes <= 0 || expectedBytes > 128L * 1024 * 1024) return false;

            if (!TryInflateFlate(raw, (int)expectedBytes, out byte[]? pixels) || pixels is null || pixels.Length < expectedBytes)
            {
                isExotic = true;
                return false;
            }

            PixelFormat fmt = channels == 1 ? PixelFormats.Gray8 : PixelFormats.Rgb24;
            var created = BitmapSource.Create(w, h, 96, 96, fmt, null, pixels, w * channels);
            created.Freeze();
            bmp = created;
            return true;
        }

        isExotic = true;
        return false;
    }

    private static bool TryInflateFlate(byte[] compressed, int maxBytes, out byte[]? uncompressed)
    {
        uncompressed = null;
        try
        {
            using var input = new MemoryStream(compressed, writable: false);
            using var z = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream(Math.Min(maxBytes, Math.Max(4096, compressed.Length * 3)));
            byte[] buf = new byte[16384];
            int total = 0;
            int read;
            while ((read = z.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > maxBytes + 65536) return false;
                output.Write(buf, 0, read);
            }
            uncompressed = output.ToArray();
            return true;
        }
        catch
        {
            // Undecodable stream: the original is kept untouched.
            return false;
        }
    }

    private static bool LooksEffectivelyGrayscale(BitmapSource bmp, int chromaTolerance = 10)
    {
        if (bmp.Format == PixelFormats.Gray8) return true;
        BitmapSource src = bmp.Format == PixelFormats.Bgr24 || bmp.Format == PixelFormats.Bgr32 || bmp.Format == PixelFormats.Rgb24
            ? bmp
            : new FormatConvertedBitmap(bmp, PixelFormats.Bgr24, null, 0);

        int w = src.PixelWidth;
        int h = src.PixelHeight;
        int bpp = src.Format == PixelFormats.Bgr32 ? 4 : 3;
        int stride = w * bpp;
        byte[] buf = new byte[stride];
        int stepY = Math.Max(1, h / 48);
        int stepX = Math.Max(1, w / 48);
        int colorPixels = 0;
        int sampled = 0;

        for (int y = 0; y < h; y += stepY)
        {
            src.CopyPixels(new System.Windows.Int32Rect(0, y, w, 1), buf, stride, 0);
            for (int x = 0; x < w; x += stepX)
            {
                int off = x * bpp;
                int c0 = buf[off];
                int c1 = buf[off + 1];
                int c2 = buf[off + 2];
                sampled++;
                int diff = Math.Max(Math.Abs(c0 - c1), Math.Max(Math.Abs(c1 - c2), Math.Abs(c0 - c2)));
                if (diff > chromaTolerance)
                {
                    colorPixels++;
                    if (colorPixels > Math.Max(4, sampled / 100))
                        return false;
                }
            }
        }
        return sampled > 0 && colorPixels <= Math.Max(2, sampled / 200);
    }

    private static string ComputeStreamContentHash(PdfDictionary dict)
    {
        if (dict.Stream is null) return "";
        byte[] raw = dict.Stream.Value;
        string? filter = GetSingleFilterName(dict);
        if (filter == "/FlateDecode" && raw.Length <= 2_000_000)
        {
            if (TryInflateFlate(raw, maxBytes: 16 * 1024 * 1024, out byte[]? inflated) && inflated is not null)
                return "U:" + Convert.ToHexString(SHA256.HashData(inflated));
        }
        return "R:" + Convert.ToHexString(SHA256.HashData(raw));
    }

    private static string BuildCanonicalObjectKey(PdfDictionary dict, string streamHash)
    {
        var sb = new StringBuilder(256);
        sb.Append(streamHash).Append('|');
        AppendCanonicalDict(sb, dict, excludeLength: true, depth: 0);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static void AppendCanonicalDict(StringBuilder sb, PdfDictionary dict, bool excludeLength, int depth)
    {
        if (depth > 8) { sb.Append("{...}"); return; }
        sb.Append('{');
        string[] keys = dict.Elements.Keys.ToArray();
        Array.Sort(keys, StringComparer.Ordinal);
        foreach (string k in keys)
        {
            if (excludeLength && k == "/Length") continue;
            sb.Append(k).Append('=');
            AppendCanonicalItem(sb, dict.Elements[k], depth + 1);
            sb.Append(';');
        }
        sb.Append('}');
    }

    private static void AppendCanonicalItem(StringBuilder sb, PdfItem? item, int depth)
    {
        if (item is null || item is PdfNull) { sb.Append("null"); return; }
        switch (item)
        {
            case PdfReference r:
                sb.Append("R:").Append(r.ObjectID.ObjectNumber).Append(':').Append(r.ObjectID.GenerationNumber);
                break;
            case PdfName n:
                sb.Append("N:").Append(n.Value);
                break;
            case PdfInteger i:
                sb.Append("I:").Append(i.Value);
                break;
            case PdfLongInteger li:
                sb.Append("L:").Append(li.Value);
                break;
            case PdfReal d:
                sb.Append("D:").Append(d.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                break;
            case PdfBoolean b:
                sb.Append(b.Value ? "B:1" : "B:0");
                break;
            case PdfString s:
                sb.Append("S:").Append(s.Value);
                break;
            case PdfArray arr:
                sb.Append('[');
                for (int i = 0; i < arr.Elements.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    AppendCanonicalItem(sb, arr.Elements[i], depth + 1);
                }
                sb.Append(']');
                break;
            case PdfDictionary sub:
                AppendCanonicalDict(sb, sub, excludeLength: false, depth: depth + 1);
                break;
            default:
                sb.Append(item.ToString());
                break;
        }
    }

    private static void RewriteReferencesEverywhere(
        PdfObject[] allObjs,
        PdfDictionary catalog,
        Dictionary<PdfObjectID, PdfReference> remap)
    {
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        RewriteItem(catalog, remap, visited);
        foreach (PdfObject obj in allObjs)
            RewriteItem(obj, remap, visited);
    }

    private static void RewriteItem(PdfItem? item, Dictionary<PdfObjectID, PdfReference> remap, HashSet<object> visited)
    {
        if (item is null) return;
        if (item is PdfDictionary dict)
        {
            if (!visited.Add(dict)) return;
            string[] keys = dict.Elements.Keys.ToArray();
            foreach (string k in keys)
            {
                PdfItem? val = dict.Elements[k];
                if (val is PdfReference r && remap.TryGetValue(r.ObjectID, out PdfReference? canon))
                {
                    dict.Elements[k] = canon;
                }
                else
                {
                    RewriteItem(val, remap, visited);
                }
            }
        }
        else if (item is PdfArray arr)
        {
            if (!visited.Add(arr)) return;
            for (int i = 0; i < arr.Elements.Count; i++)
            {
                PdfItem? val = arr.Elements[i];
                if (val is PdfReference r && remap.TryGetValue(r.ObjectID, out PdfReference? canon))
                {
                    arr.Elements[i] = canon;
                }
                else
                {
                    RewriteItem(val, remap, visited);
                }
            }
        }
    }

    private static void CollectDirectRefId(PdfItem? item, HashSet<PdfObjectID> set)
    {
        if (item is PdfReference r) set.Add(r.ObjectID);
    }

    private static void CollectReferencedIds(PdfItem? item, HashSet<PdfObjectID> set)
    {
        if (item is PdfReference r)
        {
            set.Add(r.ObjectID);
            if (r.Value is PdfArray arr)
                CollectReferencedIds(arr, set);
            else if (r.Value is PdfDictionary d)
            {
                foreach (string k in d.Elements.Keys)
                    CollectDirectRefId(d.Elements[k], set);
            }
        }
        else if (item is PdfArray arr)
        {
            for (int i = 0; i < arr.Elements.Count; i++)
                CollectDirectRefId(arr.Elements[i], set);
        }
        else if (item is PdfDictionary d)
        {
            foreach (string k in d.Elements.Keys)
                CollectDirectRefId(d.Elements[k], set);
        }
    }
}
