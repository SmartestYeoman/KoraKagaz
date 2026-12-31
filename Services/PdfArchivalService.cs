using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace KoraKagaz;

public enum PdfAConformance { PdfA1b, PdfA2b }

public sealed record PdfAValidationReport(
    bool IsCompliant,
    string? DeclaredConformance,
    bool HasXmpMetadata,
    bool HasPdfAId,
    bool HasOutputIntentSrgb,
    bool HasProhibitedActions,
    bool IsEncrypted,
    List<string> Issues)
{
    /// <summary>For the window: what is missing in everyday words. The exact terms are in <see cref="Summary"/>.</summary>
    public string InWords
    {
        get
        {
            if (IsCompliant) return $"This PDF already is {DeclaredConformance}.";
            var parts = new List<string>();
            if (!HasXmpMetadata || !HasPdfAId) parts.Add("the PDF/A mark");
            if (!HasOutputIntentSrgb) parts.Add("the colour profile");
            if (Issues.Any(i => i.StartsWith("Fonts not embedded", StringComparison.Ordinal))) parts.Add("some fonts");
            string missing = parts.Count switch { 0 => "", 1 => parts[0], _ => $"{string.Join(", ", parts.Take(parts.Count - 1))} and {parts[^1]}" };
            string text = "Not PDF/A yet." + (missing.Length > 0 ? $" Missing: {missing}. They are added now." : "");
            if (HasProhibitedActions) text += " Scripts and sounds are removed, PDF/A does not allow them.";
            if (IsEncrypted) text += " The password is removed, PDF/A does not allow one.";
            return text;
        }
    }

    public string Summary => IsCompliant
        ? $"Compliant {DeclaredConformance} — XMP PDF/A ID + sRGB ICC OutputIntent verified, zero prohibited scripts/encryption."
        : $"Not PDF/A compliant ({Words.N(Issues.Count, "issue")}): {string.Join("; ", Issues)}";
}

/// <summary>
/// 100% offline ISO 19005-1 (PDF/A-1b) and ISO 19005-2 (PDF/A-2b) archival converter &amp; validator.
/// Embeds a valid sRGB v2.1 ICC OutputIntent, writes uncompressed PDF/A XMP metadata, strips encryption
/// and prohibited interactive scripts/multimedia, and optionally flattens annotations/forms.
/// </summary>
public static class PdfArchivalService
{
    private static readonly byte[] MinimalSrgbIccProfile = BuildMinimalSrgbIccProfile();

    public static byte[] ConvertToPdfA(
        byte[] pdfBytes,
        string? password,
        PdfAConformance conformance = PdfAConformance.PdfA2b,
        bool flattenAnnotations = true,
        string? titleOverride = null,
        string? authorOverride = null,
        CancellationToken ct = default)
    {
        if (pdfBytes is null || pdfBytes.Length == 0)
            throw new ArgumentException("PDF bytes cannot be empty.", nameof(pdfBytes));

        var sw = Stopwatch.StartNew();

        byte[] working = flattenAnnotations
            ? PdfOperations.FlattenAnnotations(pdfBytes, password, ct: ct)
            : pdfBytes;
        ct.ThrowIfCancellationRequested();

        // FlattenAnnotations saves via PDFium FPDF_SaveAsCopy, which preserves encryption.
        // Always unlock whenever the PDF is encrypted (PDF/A strictly forbids encryption), skipping Unlock only on unencrypted PDFs.
        bool needsUnlock = !string.IsNullOrEmpty(password);
        if (!needsUnlock)
        {
            try
            {
                using var probeEnc = PdfEngine.OpenBytes(working, "pdfa_enc_probe.pdf", "pdfa_enc_probe.pdf", password);
                needsUnlock = probeEnc.IsEncrypted;
            }
            catch (PdfPasswordRequiredException) { needsUnlock = true; }
            catch (Exception ex) { AppLogger.Warn("Archive", "Encryption probe skipped", ex.Message); }
        }
        if (needsUnlock)
            working = PdfOperations.Unlock(working, password);

        PdfDocument? importedSrc = null;
        PdfDocument? doc = conformance == PdfAConformance.PdfA1b ? null : TryOpenModify(working);
        if (doc is not null && conformance == PdfAConformance.PdfA1b && doc.Version > 14)
        {
            doc.Dispose();
            doc = null;
        }

        try
        {
            if (doc is null)
            {
                importedSrc = PdfOperations.OpenSharpWithFallback(working, null, PdfDocumentOpenMode.Import);
                doc = new PdfDocument();
                if (!string.IsNullOrWhiteSpace(importedSrc.Info.Title)) doc.Info.Title = importedSrc.Info.Title;
                if (!string.IsNullOrWhiteSpace(importedSrc.Info.Author)) doc.Info.Author = importedSrc.Info.Author;
                for (int i = 0; i < importedSrc.PageCount; i++)
                    doc.AddPage(importedSrc.Pages[i]);
            }

            using (doc)
            {
                int targetVer = conformance == PdfAConformance.PdfA1b ? 14 : 17;
                if (doc.Version < targetVer)
                    doc.Version = targetVer;
                doc.Options.CompressContentStreams = true;
                doc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;

                StripProhibitedArchivalEntries(doc, conformance);
                List<string> foreign = PdfFontEmbedder.EmbedMissingFonts(doc, CharactersOf(working));
                if (foreign.Count > 0) AppLogger.Warn("Archive", $"{foreign.Count} font(s) could not be embedded, so the copy is not marked as PDF/A");

                DateTime utcNow = DateTime.UtcNow;
                string title = !string.IsNullOrWhiteSpace(titleOverride) ? titleOverride.Trim() : (doc.Info.Title ?? string.Empty).Trim();
                string author = !string.IsNullOrWhiteSpace(authorOverride) ? authorOverride.Trim() : (doc.Info.Author ?? string.Empty).Trim();
                string producer = $"KoraKagaz v{AppUpdaterService.CurrentVersion} (ISO 19005 Offline Archival Engine)";
                string creatorTool = $"KoraKagaz v{AppUpdaterService.CurrentVersion}";

                if (!string.IsNullOrEmpty(title)) doc.Info.Title = title;
                if (!string.IsNullOrEmpty(author)) doc.Info.Author = author;
                doc.Info.Creator = creatorTool;
                doc.Info.CreationDate = utcNow;
                doc.Info.ModificationDate = utcNow;

                string xmpXml = BuildPdfAXmpPacket(foreign.Count == 0 ? conformance : null, title, author, creatorTool, producer, utcNow);
                var xmpStream = new PdfDictionary(doc);
                xmpStream.Elements["/Type"] = new PdfName("/Metadata");
                xmpStream.Elements["/Subtype"] = new PdfName("/XML");
                xmpStream.CreateStream(Encoding.UTF8.GetBytes(xmpXml));
                doc.Internals.AddObject(xmpStream);
                doc.Internals.Catalog.Elements["/Metadata"] = xmpStream.Reference!;

                var iccStream = new PdfDictionary(doc);
                iccStream.Elements["/N"] = new PdfInteger(3);
                iccStream.Elements["/Alternate"] = new PdfName("/DeviceRGB");
                iccStream.CreateStream(MinimalSrgbIccProfile);
                doc.Internals.AddObject(iccStream);

                var outputIntent = new PdfDictionary(doc);
                outputIntent.Elements["/Type"] = new PdfName("/OutputIntent");
                outputIntent.Elements["/S"] = new PdfName("/GTS_PDFA1");
                outputIntent.Elements["/OutputConditionIdentifier"] = new PdfString("sRGB IEC61966-2.1");
                outputIntent.Elements["/Info"] = new PdfString("sRGB IEC61966-2.1");
                outputIntent.Elements["/RegistryName"] = new PdfString("http://www.color.org");
                outputIntent.Elements["/DestOutputProfile"] = iccStream.Reference!;
                doc.Internals.AddObject(outputIntent);

                doc.Internals.Catalog.Elements["/OutputIntents"] = new PdfArray(doc, outputIntent.Reference!);

                int archivedPages = doc.PageCount;
                using (PdfEngine source = PdfEngine.OpenBytes(pdfBytes, "pdfa_src.pdf", "pdfa_src.pdf", password))
                    if (source.PageCount != archivedPages)
                        throw new InvalidDataException($"This PDF is damaged: only {archivedPages} of its {source.PageCount} pages can be read, so no archive copy was made.");
                using var outMs = new MemoryStream();
                doc.Save(outMs, closeStream: false);
                byte[] savedBytes = outMs.ToArray();
                // PDFsharp 6.2.4's PrepareForSave() unconditionally overwrites /Metadata with its own generic XMP packet.
                // Appending a 1-object ISO 32000 classic incremental update replaces the /Metadata object in-place with our pdfaid XMP.
                byte[] result = EnsurePdfAXmpMetadata(savedBytes, xmpXml);
                AppLogger.Action("Archive", $"Converted PDF to {(conformance == PdfAConformance.PdfA1b ? "PDF/A-1b" : "PDF/A-2b")} ({archivedPages} pg, flatten={flattenAnnotations}) in {sw.ElapsedMilliseconds}ms");
                return result;
            }
        }
        finally
        {
            importedSrc?.Dispose();
        }
    }

    public static PdfAValidationReport ValidatePdfA(byte[] pdfBytes, string? password = null)
    {
        var issues = new List<string>();
        bool isEncrypted = false;
        try
        {
            using var eng = PdfEngine.OpenBytes(pdfBytes, "pdfa_check.pdf", "pdfa_check.pdf", password);
            isEncrypted = eng.IsEncrypted;
        }
        catch (PdfPasswordRequiredException)
        {
            isEncrypted = true;
        }
        if (isEncrypted)
            issues.Add("Document is encrypted (PDF/A strictly prohibits encryption)");

        bool hasXmp = false;
        bool hasPdfAId = false;
        bool hasOutputIntent = false;
        bool hasProhibited = false;
        string? declared = null;

        try
        {
            using var ms = new MemoryStream(pdfBytes, writable: false);
            using PdfDocument doc = string.IsNullOrEmpty(password)
                ? PdfReader.Open(ms, PdfDocumentOpenMode.Import)
                : PdfReader.Open(ms, password, PdfDocumentOpenMode.Import);

            PdfDictionary cat = doc.Internals.Catalog;

            PdfDictionary? metaDict = ResolveDict(cat.Elements["/Metadata"]);
            if (metaDict?.Stream?.Value is { Length: > 0 } rawMeta)
            {
                hasXmp = true;
                byte[] decodedMeta;
                try { decodedMeta = metaDict.Stream.UnfilteredValue ?? rawMeta; }
                catch { /* Undecodable XMP: inspect the raw bytes instead. */ decodedMeta = rawMeta; }
                string xml = Encoding.UTF8.GetString(decodedMeta);
                var mPart = System.Text.RegularExpressions.Regex.Match(xml, @"pdfaid:part\s*(?:=\s*[""'](\d)[""']|>\s*(\d)\s*<)");
                var mConf = System.Text.RegularExpressions.Regex.Match(xml, @"pdfaid:conformance\s*(?:=\s*[""']([ABUabu])[""']|>\s*([ABUabu])\s*<)");
                if (mPart.Success && mConf.Success)
                {
                    string part = mPart.Groups[1].Success ? mPart.Groups[1].Value : mPart.Groups[2].Value;
                    string conf = (mConf.Groups[1].Success ? mConf.Groups[1].Value : mConf.Groups[2].Value).ToLowerInvariant();
                    hasPdfAId = true;
                    declared = $"PDF/A-{part}{conf}";
                }
            }
            if (!hasXmp) issues.Add("Missing /Metadata XMP stream");
            else if (!hasPdfAId) issues.Add("XMP metadata missing pdfaid:part / pdfaid:conformance declaration");

            if (ResolveItem(cat.Elements["/OutputIntents"]) is PdfArray oiArr)
            {
                for (int i = 0; i < oiArr.Elements.Count; i++)
                {
                    PdfDictionary? oi = ResolveDict(oiArr.Elements[i]);
                    if (oi is null) continue;
                    string sName = oi.Elements.GetName("/S");
                    PdfDictionary? prof = ResolveDict(oi.Elements["/DestOutputProfile"]);
                    if (sName.Equals("/GTS_PDFA1", StringComparison.Ordinal) && prof?.Stream?.Value is { Length: > 100 })
                    {
                        hasOutputIntent = true;
                        break;
                    }
                }
            }
            if (!hasOutputIntent) issues.Add("Missing /GTS_PDFA1 OutputIntent with embedded ICC color profile");

            if (cat.Elements.ContainsKey("/AA") || cat.Elements.ContainsKey("/JavaScript"))
                hasProhibited = true;
            if (ResolveDict(cat.Elements["/Names"]) is PdfDictionary names && names.Elements.ContainsKey("/JavaScript"))
                hasProhibited = true;
            if (ResolveDict(cat.Elements["/OpenAction"]) is PdfDictionary oa)
            {
                string actS = oa.Elements.GetName("/S");
                if (actS is "/JavaScript" or "/Launch" or "/Sound" or "/Movie") hasProhibited = true;
            }
            for (int pi = 0; pi < doc.PageCount && !hasProhibited; pi++)
            {
                PdfPage pg = doc.Pages[pi];
                if (pg.Elements.ContainsKey("/AA")) hasProhibited = true;
                if (ResolveItem(pg.Elements["/Annots"]) is PdfArray annots)
                {
                    for (int ai = 0; ai < annots.Elements.Count; ai++)
                    {
                        PdfDictionary? a = ResolveDict(annots.Elements[ai]);
                        if (a is null) continue;
                        string sub = a.Elements.GetName("/Subtype");
                        if (sub is "/Sound" or "/Movie" or "/RichMedia" or "/Screen") { hasProhibited = true; break; }
                        if (a.Elements.ContainsKey("/AA")) { hasProhibited = true; break; }
                    }
                }
            }
            List<string> notEmbedded = PdfFontEmbedder.MissingFonts(doc);
            if (notEmbedded.Count > 0) issues.Add($"Fonts not embedded: {string.Join(", ", notEmbedded.Take(5))}{(notEmbedded.Count > 5 ? $" and {notEmbedded.Count - 5} more" : "")}");
            if (hasProhibited) issues.Add("Contains prohibited JavaScript, Additional Actions (/AA), or multimedia annotations");
        }
        catch (Exception ex)
        {
            issues.Add($"Structure inspection error: {ex.Message}");
        }

        bool compliant = !isEncrypted && hasXmp && hasPdfAId && hasOutputIntent && !hasProhibited && issues.Count == 0;
        return new PdfAValidationReport(compliant, declared, hasXmp, hasPdfAId, hasOutputIntent, hasProhibited, isEncrypted, issues);
    }

    private static HashSet<int> CharactersOf(byte[] pdf)
    {
        var used = new HashSet<int>(Enumerable.Range(32, 224));
        using var engine = PdfEngine.OpenBytes(pdf, "pdfa_text.pdf", "pdfa_text.pdf");
        for (int p = 0; p < engine.PageCount; p++) foreach (Rune r in engine.GetPageText(p).EnumerateRunes()) if (!Rune.IsControl(r)) used.Add(r.Value);
        return used;
    }

    private static void StripProhibitedArchivalEntries(PdfDocument doc, PdfAConformance conformance)
    {
        PdfDictionary cat = doc.Internals.Catalog;
        cat.Elements.Remove("/AA");
        cat.Elements.Remove("/JavaScript");
        cat.Elements.Remove("/NeedsRendering");
        cat.Elements.Remove("/XFA");

        if (ResolveDict(cat.Elements["/OpenAction"]) is PdfDictionary oa)
        {
            string actS = oa.Elements.GetName("/S");
            if (actS is "/JavaScript" or "/Launch" or "/Sound" or "/Movie")
                cat.Elements.Remove("/OpenAction");
        }
        if (ResolveDict(cat.Elements["/Names"]) is PdfDictionary names)
        {
            names.Elements.Remove("/JavaScript");
            if (conformance == PdfAConformance.PdfA1b)
                names.Elements.Remove("/EmbeddedFiles");
        }

        for (int pi = 0; pi < doc.PageCount; pi++)
        {
            PdfPage pg = doc.Pages[pi];
            pg.Elements.Remove("/AA");
            if (ResolveItem(pg.Elements["/Annots"]) is PdfArray annots)
            {
                for (int ai = annots.Elements.Count - 1; ai >= 0; ai--)
                {
                    PdfDictionary? a = ResolveDict(annots.Elements[ai]);
                    if (a is null) continue;
                    string sub = a.Elements.GetName("/Subtype");
                    if (sub is "/Sound" or "/Movie" or "/RichMedia" or "/Screen" or "/FileAttachment")
                    {
                        annots.Elements.RemoveAt(ai);
                        continue;
                    }
                    a.Elements.Remove("/AA");
                    if (ResolveDict(a.Elements["/A"]) is PdfDictionary act && act.Elements.GetName("/S") is "/JavaScript" or "/Launch")
                        a.Elements.Remove("/A");
                }
            }
        }
    }

    private static string BuildPdfAXmpPacket(PdfAConformance? conformance, string title, string author, string creatorTool, string producer, DateTime utcNow)
    {
        string part = conformance == PdfAConformance.PdfA1b ? "1" : "2";
        string isoDate = utcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        string safeTitle = WebUtility.HtmlEncode(string.IsNullOrEmpty(title) ? "Untitled Document" : title);
        string safeAuthor = WebUtility.HtmlEncode(author);
        string safeCreator = WebUtility.HtmlEncode(creatorTool);
        string safeProducer = WebUtility.HtmlEncode(producer);
        string docId = $"uuid:{Guid.NewGuid()}";
        string instId = $"uuid:{Guid.NewGuid()}";

        var sb = new StringBuilder(1400);
        sb.AppendLine("<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>");
        sb.AppendLine("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">");
        sb.AppendLine("  <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">");
        if (conformance is not null) // never claim a standard the file does not meet
        {
            sb.AppendLine("    <rdf:Description rdf:about=\"\" xmlns:pdfaid=\"http://www.aiim.org/pdfa/ns/id/\">");
            sb.AppendLine($"      <pdfaid:part>{part}</pdfaid:part>");
            sb.AppendLine("      <pdfaid:conformance>B</pdfaid:conformance>");
            sb.AppendLine("    </rdf:Description>");
        }
        sb.AppendLine("    <rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\">");
        sb.AppendLine("      <dc:format>application/pdf</dc:format>");
        sb.AppendLine($"      <dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\">{safeTitle}</rdf:li></rdf:Alt></dc:title>");
        if (!string.IsNullOrEmpty(safeAuthor))
            sb.AppendLine($"      <dc:creator><rdf:Seq><rdf:li>{safeAuthor}</rdf:li></rdf:Seq></dc:creator>");
        sb.AppendLine("    </rdf:Description>");
        sb.AppendLine("    <rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\">");
        sb.AppendLine($"      <xmp:CreatorTool>{safeCreator}</xmp:CreatorTool>");
        sb.AppendLine($"      <xmp:CreateDate>{isoDate}</xmp:CreateDate>");
        sb.AppendLine($"      <xmp:ModifyDate>{isoDate}</xmp:ModifyDate>");
        sb.AppendLine("    </rdf:Description>");
        sb.AppendLine("    <rdf:Description rdf:about=\"\" xmlns:pdf=\"http://ns.adobe.com/pdf/1.3/\">");
        sb.AppendLine($"      <pdf:Producer>{safeProducer}</pdf:Producer>");
        sb.AppendLine("    </rdf:Description>");
        sb.AppendLine("    <rdf:Description rdf:about=\"\" xmlns:xmpMM=\"http://ns.adobe.com/xap/1.0/mm/\">");
        sb.AppendLine($"      <xmpMM:DocumentID>{docId}</xmpMM:DocumentID>");
        sb.AppendLine($"      <xmpMM:InstanceID>{instId}</xmpMM:InstanceID>");
        sb.AppendLine("    </rdf:Description>");
        sb.AppendLine("  </rdf:RDF>");
        sb.AppendLine("</x:xmpmeta>");
        sb.Append("<?xpacket end=\"w\"?>");
        return sb.ToString();
    }

    internal static byte[] BuildMinimalSrgbIccProfile()
    {
        static void WriteBE32(byte[] buf, int off, uint v)
        {
            buf[off] = (byte)(v >> 24);
            buf[off + 1] = (byte)(v >> 16);
            buf[off + 2] = (byte)(v >> 8);
            buf[off + 3] = (byte)v;
        }
        static void WriteBE16(byte[] buf, int off, ushort v)
        {
            buf[off] = (byte)(v >> 8);
            buf[off + 1] = (byte)v;
        }
        static void WriteAscii(byte[] buf, int off, string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            Buffer.BlockCopy(b, 0, buf, off, b.Length);
        }
        static byte[] MakeXyzTag(double x, double y, double z)
        {
            byte[] t = new byte[20];
            WriteAscii(t, 0, "XYZ ");
            WriteBE32(t, 8, (uint)(int)Math.Round(x * 65536.0));
            WriteBE32(t, 12, (uint)(int)Math.Round(y * 65536.0));
            WriteBE32(t, 16, (uint)(int)Math.Round(z * 65536.0));
            return t;
        }
        static byte[] MakeTextTag(string s)
        {
            byte[] txt = Encoding.ASCII.GetBytes(s + "\0");
            byte[] t = new byte[8 + txt.Length];
            WriteAscii(t, 0, "text");
            Buffer.BlockCopy(txt, 0, t, 8, txt.Length);
            return t;
        }
        static byte[] MakeDescTag(string s)
        {
            byte[] txt = Encoding.ASCII.GetBytes(s + "\0");
            byte[] t = new byte[12 + txt.Length + 78];
            WriteAscii(t, 0, "desc");
            WriteBE32(t, 8, (uint)txt.Length);
            Buffer.BlockCopy(txt, 0, t, 12, txt.Length);
            return t;
        }
        // The exact sRGB curve. A plain power of 2.2 comes close, but made pages up to 7 of 255 steps darker.
        static byte[] MakeSrgbCurveTag()
        {
            const int points = 1024;
            byte[] t = new byte[12 + points * 2];
            WriteAscii(t, 0, "curv");
            WriteBE32(t, 8, points);
            for (int i = 0; i < points; i++)
            {
                double v = i / (points - 1.0);
                WriteBE16(t, 12 + i * 2, (ushort)Math.Round(65535 * (v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4))));
            }
            return t;
        }

        byte[] desc = MakeDescTag("sRGB IEC61966-2.1");
        byte[] cprt = MakeTextTag("Public Domain sRGB v2.1 (KoraKagaz)");
        byte[] wtpt = MakeXyzTag(0.95045, 1.00000, 1.08905);
        byte[] rXYZ = MakeXyzTag(0.43607, 0.22249, 0.01392);
        byte[] gXYZ = MakeXyzTag(0.38515, 0.71687, 0.09708);
        byte[] bXYZ = MakeXyzTag(0.14307, 0.06061, 0.71410);
        byte[] trc = MakeSrgbCurveTag();

        (string Sig, byte[] Data, bool ShareLast)[] tags =
        [
            ("desc", desc, false),
            ("cprt", cprt, false),
            ("wtpt", wtpt, false),
            ("rXYZ", rXYZ, false),
            ("gXYZ", gXYZ, false),
            ("bXYZ", bXYZ, false),
            ("rTRC", trc, false),
            ("gTRC", trc, true),
            ("bTRC", trc, true),
        ];

        int tagTableStart = 128;
        int dataCursor = tagTableStart + 4 + tags.Length * 12;
        var entries = new (string Sig, int Off, int Len)[tags.Length];
        var payload = new List<byte>();
        int trcSharedOff = 0;

        for (int i = 0; i < tags.Length; i++)
        {
            if (tags[i].ShareLast)
            {
                entries[i] = (tags[i].Sig, trcSharedOff, tags[i].Data.Length);
                continue;
            }
            int off = dataCursor + payload.Count;
            if (tags[i].Sig == "rTRC") trcSharedOff = off;
            entries[i] = (tags[i].Sig, off, tags[i].Data.Length);
            payload.AddRange(tags[i].Data);
            while (payload.Count % 4 != 0) payload.Add(0);
        }

        int totalSize = dataCursor + payload.Count;
        byte[] icc = new byte[totalSize];
        WriteBE32(icc, 0, (uint)totalSize);
        WriteBE32(icc, 8, 0x02100000);
        WriteAscii(icc, 12, "mntr");
        WriteAscii(icc, 16, "RGB ");
        WriteAscii(icc, 20, "XYZ ");
        WriteBE16(icc, 24, 2026); WriteBE16(icc, 26, 1); WriteBE16(icc, 28, 1);
        WriteAscii(icc, 36, "acsp");
        WriteAscii(icc, 40, "MSFT");
        WriteBE32(icc, 68, (uint)(int)Math.Round(0.9642 * 65536.0));
        WriteBE32(icc, 72, (uint)(int)Math.Round(1.0000 * 65536.0));
        WriteBE32(icc, 76, (uint)(int)Math.Round(0.8249 * 65536.0));

        WriteBE32(icc, tagTableStart, (uint)entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            int pos = tagTableStart + 4 + i * 12;
            WriteAscii(icc, pos, entries[i].Sig);
            WriteBE32(icc, pos + 4, (uint)entries[i].Off);
            WriteBE32(icc, pos + 8, (uint)entries[i].Len);
        }
        Buffer.BlockCopy(payload.ToArray(), 0, icc, dataCursor, payload.Count);

        byte[] md5 = MD5.HashData(icc);
        Buffer.BlockCopy(md5, 0, icc, 84, 16);
        return icc;
    }

    private static PdfDocument? TryOpenModify(byte[] bytes)
    {
        try { return PdfReader.Open(new MemoryStream(bytes, writable: false), PdfDocumentOpenMode.Modify); }
        catch { /* Null tells the caller that PDFsharp cannot open this file. */ return null; }
    }

    /// <summary>
    /// Verifies that the saved PDF's /Metadata XMP stream retains pdfaid:part; if PDFsharp's PrepareForSave()
    /// replaced /Metadata with a generic XMP packet, appends a clean 1-object ISO 32000 classic incremental update
    /// redefining that exact /Metadata object with our uncompressed UTF-8 ISO 19005 XMP packet.
    /// </summary>
    private static byte[] EnsurePdfAXmpMetadata(byte[] savedBytes, string xmpXml)
    {
        int metaObjNum = 0;
        int rootObjNum = 0;
        using (var checkMs = new MemoryStream(savedBytes, writable: false))
        using (PdfDocument checkDoc = PdfReader.Open(checkMs, PdfDocumentOpenMode.Import))
        {
            PdfDictionary cat = checkDoc.Internals.Catalog;
            rootObjNum = cat.Reference?.ObjectNumber ?? 0;
            if (cat.Elements["/Metadata"] is PdfReference mRef)
            {
                metaObjNum = mRef.ObjectNumber;
                if (mRef.Value is PdfDictionary md && md.Stream?.Value is { Length: > 0 } raw)
                {
                    byte[] decoded;
                    try { decoded = md.Stream.UnfilteredValue ?? raw; }
                    catch { /* Undecodable XMP: inspect the raw bytes instead. */ decoded = raw; }
                    string curXml = Encoding.UTF8.GetString(decoded);
                    if (curXml.Contains("pdfaid:part", StringComparison.OrdinalIgnoreCase))
                        return savedBytes;
                }
            }
        }

        if (metaObjNum <= 0 || rootObjNum <= 0)
            return savedBytes;

        int tailLen = Math.Min(savedBytes.Length, 4096);
        string tail = Encoding.Latin1.GetString(savedBytes, savedBytes.Length - tailLen, tailLen);

        var mStart = Regex.Matches(tail, @"startxref\s+(\d+)");
        var mSize = Regex.Matches(tail, @"/Size\s+(\d+)");
        if (mStart.Count == 0 || mSize.Count == 0)
            return savedBytes;

        long prevXref = long.Parse(mStart[^1].Groups[1].Value, CultureInfo.InvariantCulture);
        int origSize = int.Parse(mSize[^1].Groups[1].Value, CultureInfo.InvariantCulture);
        int newSize = Math.Max(origSize, metaObjNum + 1);

        var mInfo = Regex.Matches(tail, @"/Info\s+(\d+\s+\d+\s+R)");
        string infoEntry = mInfo.Count > 0 ? $" /Info {mInfo[^1].Groups[1].Value}" : string.Empty;

        var mId = Regex.Matches(tail, @"/ID\s*\[\s*(<[^>]+>)\s*(<[^>]+>)\s*\]");
        string secondId = $"<{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}>";
        string firstId = mId.Count > 0 ? mId[^1].Groups[1].Value : secondId;

        byte[] xmpBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(xmpXml);
        using var ms = new MemoryStream(savedBytes.Length + xmpBytes.Length + 512);
        ms.Write(savedBytes, 0, savedBytes.Length);
        if (savedBytes.Length > 0 && savedBytes[^1] != (byte)'\n')
            ms.WriteByte((byte)'\n');

        void WriteAscii(string s)
        {
            byte[] b = Encoding.Latin1.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }

        long objOffset = ms.Position;
        WriteAscii($"{metaObjNum} 0 obj\n<< /Type /Metadata /Subtype /XML /Length {xmpBytes.Length} >>\nstream\n");
        ms.Write(xmpBytes, 0, xmpBytes.Length);
        WriteAscii("\nendstream\nendobj\n");

        long newXrefPos = ms.Position;
        WriteAscii("xref\n");
        WriteAscii($"{metaObjNum} 1\n");
        WriteAscii($"{objOffset.ToString("D10", CultureInfo.InvariantCulture)} 00000 n \n");
        WriteAscii($"trailer\n<< /Size {newSize} /Root {rootObjNum} 0 R{infoEntry} /ID [{firstId} {secondId}] /Prev {prevXref} >>\n");
        WriteAscii($"startxref\n{newXrefPos}\n%%EOF\n");
        return ms.ToArray();
    }

    private static PdfItem? ResolveItem(PdfItem? item) => item is PdfReference r ? r.Value : item;
    private static PdfDictionary? ResolveDict(PdfItem? item) => ResolveItem(item) as PdfDictionary;
}
