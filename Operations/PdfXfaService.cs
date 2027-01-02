using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace KoraKagaz;

public enum XfaFieldKind
{
    Text,
    MultilineText,
    Numeric,
    Date,
    CheckBox,
    ChoiceList,
    RadioGroup
}

public sealed record XfaFieldInfo(
    string Key,
    string Name,
    string Section,
    string Caption,
    XfaFieldKind Kind,
    string Value,
    IReadOnlyList<string> Options,
    string OnValue = "1",
    string OffValue = "0",
    bool IsReadOnly = false)
{
    /// <summary>Where its value stands when the form itself says so: a path, or empty when the form keeps the field out of its data.</summary>
    internal string? Bound { get; init; }

    /// <summary>A list can show one thing and keep another ("Rajasthan" and "08"): what is kept, in the order of <see cref="Options"/>. Empty when both are the same.</summary>
    internal IReadOnlyList<string> Kept { get; init; } = [];

    internal string Shown(string kept) => Kept.Count > 0 && Kept.ToList().IndexOf(kept.Trim()) is >= 0 and var i ? Options[i] : kept;
    internal string ToKeep(string shown) => Kept.Count > 0 && Options.ToList().IndexOf(shown.Trim()) is >= 0 and var i ? Kept[i] : shown;
}

public sealed record XfaFormInfo(
    bool IsXfaOnly,
    string FormTitle,
    List<XfaFieldInfo> Fields);

/// <summary>
/// Pure C# Dynamic XFA XML Form Engine (zero external dependencies beyond PDFsharp + System.Xml.Linq).
/// Reads /AcroForm -> /XFA template &amp; datasets streams, writes filled XML data natively back into XFA PDFs,
/// syncs Hybrid XFA+AcroForm PDFs, and converts legacy XFA-only PDFs into standard editable AcroForm or flattened PDFs.
/// </summary>
public static class PdfXfaService
{
    private static readonly byte[] XfaMarker = Encoding.ASCII.GetBytes("/XFA");

    /// <summary>Parses untrusted XFA XML with DTDs &amp; external entity resolution disabled to prevent XXE / entity-expansion DoS.</summary>
    internal static XDocument ParseXmlSafe(string xml, LoadOptions options = LoadOptions.None)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = 16_000_000
        };
        using var sr = new StringReader(xml);
        using var xr = XmlReader.Create(sr, settings);
        return XDocument.Load(xr, options);
    }

    /// <summary>Ultra-fast (<0.1ms) pre-check so non-XFA PDFs never pay PDFsharp parse overhead.</summary>
    public static bool ContainsXfaMarker(byte[]? pdfBytes)
        => pdfBytes is { Length: > 16 } && pdfBytes.AsSpan().IndexOf(XfaMarker) >= 0;

    public static XfaFormInfo? ParseXfaFromEngine(PdfEngine engine)
    {
        if (engine is null || !engine.HasXfaForm) return null;
        if (engine.HasMaterializedRawBytes)
            return ParseXfa(engine.RawBytes, engine.OpenedPassword);
        if (string.IsNullOrWhiteSpace(engine.FilePath) || !File.Exists(engine.FilePath))
            return null;

        try
        {
            using var doc = OpenSharpForReadFromFile(engine.FilePath, engine.OpenedPassword);
            if (doc is null) return null;
            return ParseXfaDocument(doc);
        }
        catch (Exception ex)
        {
            AppLogger.Error("XFA", "ParseXfaFromEngine failed", ex);
            return null;
        }
    }

    public static XfaFormInfo? ParseXfa(byte[] pdfBytes, string? password)
    {
        if (!ContainsXfaMarker(pdfBytes)) return null;
        try
        {
            using var doc = OpenSharpForRead(pdfBytes, password);
            if (doc is null) return null;
            return ParseXfaDocument(doc);
        }
        catch (Exception ex)
        {
            AppLogger.Error("XFA", "ParseXfa failed", ex);
            return null;
        }
    }

    private static XfaFormInfo? ParseXfaDocument(PdfDocument doc)
    {
        (string? templateXml, string? datasetsXml, bool hasAcroFields) = ExtractXfaStreams(doc);
        if (string.IsNullOrWhiteSpace(templateXml) && string.IsNullOrWhiteSpace(datasetsXml))
            return null;

        var dataValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var fields = new List<XfaFieldInfo>();
        string title = "Dynamic XFA Form";

        void ReadData(string formRoot)
        {
            if (string.IsNullOrWhiteSpace(datasetsXml)) return;
            try
            {
                XDocument d = ParseXmlSafe(datasetsXml, LoadOptions.None);
                if ((DataElement(d) ?? d.Root) is { } data) foreach ((string path, XElement at) in DataLeaves(data, formRoot)) dataValues[path] = at.Value.Trim();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("XFA", "The form's data cannot be read", ex.Message);
            }
        }

        if (!string.IsNullOrWhiteSpace(templateXml))
        {
            XDocument tDoc = ParseXmlSafe(templateXml, LoadOptions.None);
            XElement? rootSubform = tDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "subform");
            if (rootSubform is not null)
            {
                string? rootName = rootSubform.Attribute("name")?.Value;
                if (!string.IsNullOrWhiteSpace(rootName))
                    title = PrettifyName(rootName);
                ReadData(rootName ?? "");
                WalkTemplateNode(rootSubform, "", "", fields, dataValues, place: new DataPlace(rootName ?? "", Told: false));
                Dictionary<string, string> match = MatchBound(fields, [], dataValues.Keys);
                fields = [.. fields.Select(f => match.TryGetValue(f.Key, out string? path) ? f with { Value = f.Shown(dataValues[path]) } : f)];
            }
        }

        // Fallback: if template had no explicit <field> elements, expose <xfa:data> leaf elements directly
        if (fields.Count == 0 && dataValues.Count == 0) ReadData("");
        if (fields.Count == 0 && dataValues.Count > 0)
        {
            foreach (var kv in dataValues)
            {
                string shortName = kv.Key.Contains('.') ? kv.Key[(kv.Key.LastIndexOf('.') + 1)..] : kv.Key;
                fields.Add(new XfaFieldInfo(kv.Key, shortName, "Form Data", PrettifyName(shortName), XfaFieldKind.Text, kv.Value, []));
            }
        }

        if (fields.Count == 0) return null;
        return new XfaFormInfo(IsXfaOnly: !hasAcroFields, FormTitle: title, Fields: fields);
    }

    /// <summary>Updates &lt;xfa:datasets&gt;&lt;xfa:data&gt; XML directly inside the PDF's /XFA stream so standard XFA viewers &amp; govt portals read the new values natively.</summary>
    /// <summary>
    /// Values typed into the ordinary fields of a form that holds its data twice. Those fields are called "Form[0].#subform[1].Row[1].Name[0]":
    /// counted from 0, with parts that have no name. The form data count from 1.
    /// </summary>
    public static byte[] SaveFieldValues(byte[] pdfBytes, string? password, IReadOnlyDictionary<string, string> values)
    {
        if (ParseXfa(pdfBytes, password) is not { } info) return pdfBytes;
        static string Ours(string name) => string.Join('.', name.Split('.').Select(p =>
            Regex.Replace(p, @"\[(\d{1,6})\]$", m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is var n and > 0 ? $"[{n + 1}]" : "")));
        var named = values.GroupBy(v => Ours(v.Key)).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> match = MatchFields(named.Keys, info.Fields.Select(f => f.Key));
        if (match.Count < named.Count) throw new InvalidOperationException($"{named.Count - match.Count} field(s) have no counterpart in the form data.");
        return SaveXfaEdits(pdfBytes, password, match.ToDictionary(m => m.Value, m => InTheirWords(info.Fields.First(f => f.Key.Equals(m.Value, StringComparison.OrdinalIgnoreCase)), named[m.Key])));

        // The fields on the page say "Off" for an empty box; the form data has words of its own, such as 0 or No
        static string InTheirWords(XfaFieldInfo f, string value) => f.Kind switch
        {
            XfaFieldKind.CheckBox => value is "Off" or "" || value == f.OffValue && value != f.OnValue ? f.OffValue : f.OnValue,
            XfaFieldKind.RadioGroup when value.Length > 0 && f.Options.Count > 0 && !f.Options.Contains(value) => throw new InvalidOperationException($"The choice made for \"{f.Caption}\" has no counterpart in the form data."),
            _ => value,
        };
    }

    public static byte[] SaveXfaEdits(byte[] pdfBytes, string? password, IReadOnlyDictionary<string, string> updatedValues)
    {
        if (updatedValues.Count == 0 || !ContainsXfaMarker(pdfBytes)) return pdfBytes;
        var sw = Stopwatch.StartNew();

        XfaFormInfo? before = ParseXfa(pdfBytes, password);
        // Two fields can show the same value: the one that was changed counts, and the other follows
        foreach (var same in (before?.Fields ?? []).Where(f => f.Bound is { Length: > 0 }).GroupBy(f => f.Bound!.Replace("[1]", ""), StringComparer.OrdinalIgnoreCase).Where(g => g.Skip(1).Any()))
            if (same.LastOrDefault(f => updatedValues.TryGetValue(f.Key, out string? v) && v != f.Value) is { } changed)
                updatedValues = updatedValues.Where(u => !same.Any(f => f.Key == u.Key)).Concat(same.Select(f => KeyValuePair.Create(f.Key, updatedValues[changed.Key]))).ToDictionary();
        using PdfDocument doc = OpenSharpForModify(pdfBytes, password);

        PdfDictionary? acroForm = ResolveDict(doc.Internals.Catalog.Elements["/AcroForm"]);
        if (acroForm is null) return pdfBytes;

        PdfItem? xfaItem = Resolve(acroForm.Elements["/XFA"]);
        if (xfaItem is PdfDictionary singleStream && singleStream.Stream is not null)
        {
            string xml = DecodeXmlBytes(ReadStreamBytes(singleStream));
            string updated = PatchDatasetsXml(xml, updatedValues, before?.Fields ?? []);
            WriteStreamXml(singleStream, updated);
        }
        else if (xfaItem is PdfArray arr)
        {
            PdfDictionary? datasetsStream = null;
            for (int i = 0; i + 1 < arr.Elements.Count; i += 2)
            {
                string partName = (Resolve(arr.Elements[i]) as PdfString)?.Value ?? string.Empty;
                if (partName.Equals("datasets", StringComparison.OrdinalIgnoreCase))
                {
                    datasetsStream = ResolveDict(arr.Elements[i + 1]);
                    break;
                }
            }

            if (datasetsStream is not null && datasetsStream.Stream is not null)
            {
                string xml = DecodeXmlBytes(ReadStreamBytes(datasetsStream));
                string updated = PatchDatasetsXml(xml, updatedValues, before?.Fields ?? []);
                WriteStreamXml(datasetsStream, updated);
            }
            else
            {
                // Create a new datasets stream and insert into /XFA array before postamble
                string freshXml = PatchDatasetsXml("<xfa:datasets xmlns:xfa=\"http://www.xfa.org/schema/xfa-data/1.0/\"><xfa:data/></xfa:datasets>", updatedValues, before?.Fields ?? []);
                var newDict = new PdfDictionary(doc);
                newDict.CreateStream(Encoding.UTF8.GetBytes(freshXml));
                doc.Internals.AddObject(newDict);
                int insertIdx = arr.Elements.Count >= 2 ? arr.Elements.Count - 2 : arr.Elements.Count;
                arr.Elements.Insert(insertIdx, new PdfString("datasets"));
                arr.Elements.Insert(insertIdx + 1, newDict.Reference!);
            }
        }

        using var outMs = new MemoryStream();
        doc.Save(outMs, closeStream: false);
        byte[] result = outMs.ToArray();
        // These forms go to the authorities: every new value must read back from its own field, and no other field may have changed
        if (before is not null)
        {
            var now = ParseXfa(result, password)?.Fields.ToLookup(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase);
            foreach (XfaFieldInfo f in before.Fields)
            {
                string wanted = updatedValues.FirstOrDefault(u => u.Key.Equals(f.Key, StringComparison.OrdinalIgnoreCase)) is { Key: not null } u ? f.Shown(u.Value) : f.Value;
                if (now is null || !now[f.Key].Any() || now[f.Key].Any(v => Plain(v) != Plain(wanted)))
                    throw new InvalidOperationException($"The value of \"{f.Caption}\" cannot be written into this form without touching another field. Nothing was changed. Save it as a standard PDF instead.");
            }
            static string Plain(string? v) => (v ?? "").ReplaceLineEndings("\n").Trim();
        }
        AppLogger.Action("XFA", $"Saved {updatedValues.Count} field value(s) into native XFA datasets XML in {sw.ElapsedMilliseconds}ms");
        return result;
    }

    /// <summary>
    /// Converts a Dynamic XFA form (with current or edited values) into a crisp, multi-page standard
    /// AcroForm PDF (or flattened static vector PDF), eliminating the XFA "Please wait..." fallback page.
    /// </summary>
    public static byte[] ConvertXfaToStandardPdf(
        byte[] pdfBytes,
        string? password,
        IReadOnlyDictionary<string, string>? overrideValues = null,
        bool flatten = false)
    {
        XfaFormInfo? info = ParseXfa(pdfBytes, password);
        if (info is null || info.Fields.Count == 0)
            throw new InvalidOperationException("No XFA form fields were found in this PDF.");

        var sw = Stopwatch.StartNew();
        var mergedFields = info.Fields.Select(f =>
            overrideValues is not null && overrideValues.TryGetValue(f.Key, out string? v)
                ? f with { Value = v }
                : f).ToList();

        byte[] acroPdf = BuildMultiPageAcroFormPdf(info.FormTitle, mergedFields);
        byte[] finalPdf = flatten ? PdfOperations.FlattenAnnotations(acroPdf, null) : acroPdf;
        AppLogger.Action("XFA", $"Converted XFA ({mergedFields.Count} fields) -> standard {(flatten ? "flattened" : "editable AcroForm")} PDF in {sw.ElapsedMilliseconds}ms");
        return finalPdf;
    }

    /// <summary>Creates a real, standards-compliant XFA-only dynamic government form PDF for testing &amp; UI audit.</summary>
    public static byte[] CreateSyntheticXfaFormPdf()
    {
        const string templateXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<template xmlns=\"http://www.xfa.org/schema/xfa-template/3.3/\">" +
            "<subform name=\"MCA_Form_DIR3_KYC\" layout=\"tb\">" +
            "  <subform name=\"Director_Details\">" +
            "    <field name=\"DirectorName\"><caption><value><text>Director Full Name</text></value></caption><ui><textEdit/></ui></field>" +
            "    <field name=\"DINNumber\"><caption><value><text>Director Identification Number (DIN)</text></value></caption><ui><textEdit/></ui></field>" +
            "    <field name=\"PANNumber\"><caption><value><text>Income-Tax PAN</text></value></caption><ui><textEdit/></ui></field>" +
            "    <field name=\"VerificationDate\"><caption><value><text>Date of Filing</text></value></caption><ui><dateTimeEdit/></ui></field>" +
            "  </subform>" +
            "  <subform name=\"Compliance_Declaration\">" +
            "    <field name=\"ResidentCitizen\"><caption><value><text>Citizen &amp; Resident of India</text></value></caption><ui><checkButton/></ui><items><text>Yes</text><text>No</text></items></field>" +
            "    <field name=\"FilingCategory\"><caption><value><text>Filing Category</text></value></caption><ui><choiceList/></ui><items><text>Annual KYC</text><text>Update Mobile/Email</text><text>Resubmission</text></items></field>" +
            "    <exclGroup name=\"CertificationType\"><caption><value><text>Certifying Professional</text></value></caption>" +
            "      <field name=\"CA\"><caption><value><text>Chartered Accountant (CA)</text></value></caption><items><text>CA</text></items></field>" +
            "      <field name=\"CS\"><caption><value><text>Company Secretary (CS)</text></value></caption><items><text>CS</text></items></field>" +
            "    </exclGroup>" +
            "  </subform>" +
            "</subform></template>";

        const string datasetsXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<xfa:datasets xmlns:xfa=\"http://www.xfa.org/schema/xfa-data/1.0/\">" +
            "<xfa:data><MCA_Form_DIR3_KYC>" +
            "<Director_Details>" +
            "  <DirectorName>Arjun Mehta</DirectorName>" +
            "  <DINNumber>08123456</DINNumber>" +
            "  <PANNumber>ABCPE1234F</PANNumber>" +
            "  <VerificationDate>2026-12-15</VerificationDate>" +
            "</Director_Details>" +
            "<Compliance_Declaration>" +
            "  <ResidentCitizen>Yes</ResidentCitizen>" +
            "  <FilingCategory>Annual KYC</FilingCategory>" +
            "  <CertificationType>CA</CertificationType>" +
            "</Compliance_Declaration>" +
            "</MCA_Form_DIR3_KYC></xfa:data></xfa:datasets>";

        const string fallbackContent =
            "q 0.96 0.97 0.99 rg 40 600 515 180 re f 0.35 0.45 0.65 RG 1 w 40 600 515 180 re S Q\n" +
            "BT /F1 15 Tf 0.12 0.22 0.40 rg 60 742 Td (Please wait...) Tj ET\n" +
            "BT /F1 10.5 Tf 0.2 0.2 0.25 rg 60 714 Td (If this message is not eventually replaced by the proper contents of the document,) Tj " +
            "0 -18 Td (your PDF viewer may not be able to display this type of Dynamic XFA document.) Tj " +
            "0 -28 Td (KoraKagaz Native XFA Engine detected this form -- click 'Fill XFA Form...' above!) Tj ET\n";

        var sb = new StringBuilder();
        var offsets = new List<int> { 0 };
        void AddObj(int num, string body)
        {
            while (offsets.Count <= num) offsets.Add(0);
            offsets[num] = Encoding.ASCII.GetByteCount(sb.ToString());
            sb.Append(num).Append(" 0 obj\n").Append(body).Append("\nendobj\n");
        }

        sb.Append("%PDF-1.5\n");
        AddObj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 6 0 R >>");
        AddObj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        AddObj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>");
        AddObj(4, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        AddObj(5, $"<< /Length {Encoding.ASCII.GetByteCount(fallbackContent)} >>\nstream\n{fallbackContent}endstream");
        AddObj(6, "<< /Fields [] /XFA [ (template) 7 0 R (datasets) 8 0 R ] >>");
        AddObj(7, $"<< /Length {Encoding.UTF8.GetByteCount(templateXml)} >>\nstream\n{templateXml}\nendstream");
        AddObj(8, $"<< /Length {Encoding.UTF8.GetByteCount(datasetsXml)} >>\nstream\n{datasetsXml}\nendstream");

        int xrefPos = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
        for (int i = 1; i < offsets.Count; i++)
            sb.Append(offsets[i].ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        sb.Append($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    // --- Internal PDFsharp & XFA XML Helpers ---

    private static PdfDocument OpenSharpForModify(byte[] pdfBytes, string? password)
    {
        try
        {
            var ms = new MemoryStream(pdfBytes, 0, pdfBytes.Length, writable: false, publiclyVisible: true);
            return string.IsNullOrEmpty(password)
                ? PdfReader.Open(ms, PdfDocumentOpenMode.Modify)
                : PdfReader.Open(ms, password, PdfDocumentOpenMode.Modify);
        }
        catch when (password is null)
        {
            // Some files only open with an explicit empty password.
            var ms2 = new MemoryStream(pdfBytes, 0, pdfBytes.Length, writable: false, publiclyVisible: true);
            return PdfReader.Open(ms2, string.Empty, PdfDocumentOpenMode.Modify);
        }
    }

    private static PdfDocument? OpenSharpForReadFromFile(string filePath, string? password)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        foreach (var (mode, pwd) in new[]
        {
            (PdfDocumentOpenMode.Modify, password),
            (PdfDocumentOpenMode.Import, password),
            (PdfDocumentOpenMode.Import, string.Empty)
        })
        {
            if (pwd is "" && !string.IsNullOrEmpty(password)) continue;
            FileStream? fs = null;
            try
            {
                fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.RandomAccess);
                return pwd is null ? PdfReader.Open(fs, mode) : PdfReader.Open(fs, pwd, mode);
            }
            catch
            {
                // Try the next open mode; null tells the caller that none worked.
                fs?.Dispose();
            }
        }
        return null;
    }

    private static PdfDocument? OpenSharpForRead(byte[] pdfBytes, string? password)
    {
        if (pdfBytes is null || pdfBytes.Length == 0) return null;
        foreach (var (mode, pwd) in new[]
        {
            (PdfDocumentOpenMode.Modify, password),
            (PdfDocumentOpenMode.Import, password),
            (PdfDocumentOpenMode.Import, string.Empty)
        })
        {
            if (pwd is "" && !string.IsNullOrEmpty(password)) continue;
            MemoryStream? ms = null;
            try
            {
                ms = new MemoryStream(pdfBytes, 0, pdfBytes.Length, writable: false, publiclyVisible: true);
                return pwd is null ? PdfReader.Open(ms, mode) : PdfReader.Open(ms, pwd, mode);
            }
            catch
            {
                // Try the next open mode; null tells the caller that none worked.
                ms?.Dispose();
            }
        }
        return null;
    }

    private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;
    private static PdfDictionary? ResolveDict(PdfItem? item) => Resolve(item) as PdfDictionary;

    private static byte[] ReadStreamBytes(PdfDictionary dict)
    {
        if (dict.Stream is null) return [];
        try { return dict.Stream.UnfilteredValue; }
        catch { /* Undecodable filter: hand back the raw bytes, which the XML parser then rejects. */ return dict.Stream.Value ?? []; }
    }

    private static string DecodeXmlBytes(byte[] bytes)
    {
        if (bytes.Length == 0) return string.Empty;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2).Trim('\0', ' ', '\r', '\n');
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2).Trim('\0', ' ', '\r', '\n');
        int start = (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) ? 3 : 0;
        return Encoding.UTF8.GetString(bytes, start, bytes.Length - start).Trim('\0', ' ', '\r', '\n');
    }

    private static void WriteStreamXml(PdfDictionary dict, string xml)
    {
        byte[] encoded = Encoding.UTF8.GetBytes(xml);
        dict.Elements.Remove("/Filter");
        dict.Elements.Remove("/DecodeParms");
        if (dict.Stream is null) dict.CreateStream(encoded);
        else dict.Stream.Value = encoded;
        dict.Elements["/Length"] = new PdfInteger(encoded.Length);
    }

    private static (string? TemplateXml, string? DatasetsXml, bool HasAcroFields) ExtractXfaStreams(PdfDocument doc)
    {
        PdfDictionary? acroForm = ResolveDict(doc.Internals.Catalog.Elements["/AcroForm"]);
        if (acroForm is null) return (null, null, false);

        bool hasAcroFields = Resolve(acroForm.Elements["/Fields"]) is PdfArray fa && fa.Elements.Count > 0;
        PdfItem? xfaItem = Resolve(acroForm.Elements["/XFA"]);
        if (xfaItem is null) return (null, null, hasAcroFields);

        if (xfaItem is PdfDictionary singleStream)
        {
            string fullXml = DecodeXmlBytes(ReadStreamBytes(singleStream));
            try
            {
                XDocument xdp = ParseXmlSafe(fullXml, LoadOptions.None);
                string? tmpl = xdp.Descendants().FirstOrDefault(e => e.Name.LocalName == "template")?.ToString();
                string? ds = xdp.Descendants().FirstOrDefault(e => e.Name.LocalName == "datasets")?.ToString();
                return (tmpl, ds, hasAcroFields);
            }
            catch (Exception ex) { AppLogger.Warn("XFA", "XFA packet is not well-formed XML; passing it through unparsed", ex.Message); return (fullXml, fullXml, hasAcroFields); }
        }

        if (xfaItem is PdfArray arr)
        {
            string? tmpl = null, ds = null;
            for (int i = 0; i + 1 < arr.Elements.Count; i += 2)
            {
                string part = (Resolve(arr.Elements[i]) as PdfString)?.Value ?? string.Empty;
                PdfDictionary? st = ResolveDict(arr.Elements[i + 1]);
                if (st is null) continue;
                if (part.Equals("template", StringComparison.OrdinalIgnoreCase))
                    tmpl = DecodeXmlBytes(ReadStreamBytes(st));
                else if (part.Equals("datasets", StringComparison.OrdinalIgnoreCase))
                    ds = DecodeXmlBytes(ReadStreamBytes(st));
            }
            return (tmpl, ds, hasAcroFields);
        }

        return (null, null, hasAcroFields);
    }

    /// <summary>Every value the form holds, with its path. The root carries the name the form gives it, also when the data call it something else.</summary>
    private static List<(string Path, XElement At)> DataLeaves(XElement data, string formRoot)
    {
        var leaves = new List<(string, XElement)>();
        void Walk(XElement el, string path)
        {
            if (!el.HasElements) { leaves.Add((path, el)); return; }
            var counts = el.Elements().GroupBy(c => c.Name.LocalName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (XElement child in el.Elements())
            {
                string name = child.Name.LocalName;
                int nth = seen[name] = seen.GetValueOrDefault(name) + 1;
                Walk(child, counts[name] > 1 ? $"{path}.{name}[{nth}]" : $"{path}.{name}");
            }
        }
        XElement? first = data.Elements().FirstOrDefault();
        bool known = formRoot.Length == 0 || data.Elements().Any(e => e.Name.LocalName.Equals(formRoot, StringComparison.OrdinalIgnoreCase));
        foreach (XElement top in data.Elements()) Walk(top, !known && top == first ? formRoot : top.Name.LocalName);
        return leaves;
    }

    /// <summary>
    /// Which value belongs to which field. Reading and writing both go by this, so that what is shown is what gets changed.
    /// A value that could belong to several fields is given to none: a company's PAN must never show up as its auditor's.
    /// </summary>
    private static Dictionary<string, string> MatchFields(IEnumerable<string> fieldKeys, IEnumerable<string> dataPaths)
    {
        static string[] Parts(string path) => [.. path.Split('.').Select(x => x.EndsWith("[1]", StringComparison.Ordinal) ? x[..^3] : x)];
        static bool Within(string[] few, string[] many)
        {
            int i = 0;
            foreach (string m in many) if (i < few.Length && few[i].Equals(m, StringComparison.OrdinalIgnoreCase)) i++;
            return i == few.Length;
        }
        var keys = fieldKeys.Distinct(StringComparer.OrdinalIgnoreCase).Select(k => (Key: k, Parts: Parts(k))).ToList();
        var paths = dataPaths.Distinct(StringComparer.OrdinalIgnoreCase).Select(k => (Key: k, Parts: Parts(k))).ToList();
        var keysNamed = keys.ToLookup(k => k.Parts[^1], StringComparer.OrdinalIgnoreCase);
        var pathsNamed = paths.ToLookup(k => k.Parts[^1], StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var given = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var k in keys)
            foreach (var d in pathsNamed[k.Parts[^1]])
                if (d.Parts.Length == k.Parts.Length && Within(d.Parts, k.Parts)) { found[k.Key] = d.Key; given.Add(d.Key); break; }

        // One side has levels that the other leaves out, such as a page
        var likely = new List<(string Key, string Path)>();
        foreach (var k in keys.Where(k => !found.ContainsKey(k.Key)))
        {
            var fits = pathsNamed[k.Parts[^1]].Where(d => !given.Contains(d.Key) && (Within(d.Parts, k.Parts) || Within(k.Parts, d.Parts))).Take(2).ToList();
            if (fits.Count == 1) likely.Add((k.Key, fits[0].Key));
        }
        foreach (var g in likely.GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1)) { found[g.First().Key] = g.Key; given.Add(g.Key); }

        // The name alone, where form and data have it only once
        foreach (var k in keys.Where(k => !found.ContainsKey(k.Key) && keysNamed[k.Parts[^1]].Count() == 1))
            if (pathsNamed[k.Parts[^1]].Take(2).ToList() is [var only] && given.Add(only.Key)) found[k.Key] = only.Key;
        return found;
    }

    /// <summary>The same, and before it what the form says itself about where a value stands. Two fields may show the same value.</summary>
    private static Dictionary<string, string> MatchBound(IReadOnlyList<XfaFieldInfo> fields, IEnumerable<string> moreKeys, IEnumerable<string> dataPaths)
    {
        static string Plain(string path) => path.Replace("[1]", "");
        List<string> paths = [.. dataPaths];
        var byPath = paths.GroupBy(Plain, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var told = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (XfaFieldInfo f in fields) if (f.Bound is { Length: > 0 } bound && byPath.TryGetValue(Plain(bound), out string? path)) told[f.Key] = path;
        var bounds = fields.Where(f => f.Bound is not null).Select(f => f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var taken = told.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, path) in MatchFields(fields.Select(f => f.Key).Concat(moreKeys).Where(k => !bounds.Contains(k)), paths.Where(p => !taken.Contains(p)))) told[key] = path;
        return told;
    }

    /// <summary>The part of the data that a part of the form stands for. Told: the form says so itself, and it is not only the name that fits.</summary>
    private sealed record DataPlace(string Path, bool Told);

    /// <summary>
    /// Where the form says that a field or part has its value (bind match="dataRef" ref="$record.Company.Name"). Null when it says nothing about it, or says it in
    /// a way that is not understood; then the names decide as ever.
    /// </summary>
    private static string? BoundTo(XElement node, DataPlace at, string record)
    {
        XElement? bind = node.Elements().FirstOrDefault(e => e.Name.LocalName == "bind");
        string name = node.Attribute("name")?.Value ?? "", how = bind?.Attribute("match")?.Value ?? "once", to = bind?.Attribute("ref")?.Value.Trim() ?? "";
        if (how == "none") return "";
        if (how != "dataRef" || to.Length == 0) return at.Told && how == "once" && name.Length > 0 ? $"{at.Path}.{name}" : null;
        string from = at.Path;
        if (to.StartsWith("$record", StringComparison.Ordinal)) { from = record; to = to[7..]; }
        else if (to.StartsWith("$data.", StringComparison.Ordinal)) { from = record; to = to.IndexOf('.', 6) is var dot and > 0 ? to[dot..] : ""; }
        else if (to.StartsWith("$.", StringComparison.Ordinal)) to = to[1..];
        to = to.TrimStart('.');
        // They count from 0, the paths here from 1
        to = Regex.Replace(to, @"\[(\d{1,6}|\*)\]", m => m.Groups[1].Value is var n && n is not ("*" or "0") ? $"[{int.Parse(n, CultureInfo.InvariantCulture) + 1}]" : "");
        if (!Regex.IsMatch(to, @"^[\w\-]+(\[\d+\])?(\.[\w\-]+(\[\d+\])?)*$")) { AppLogger.Warn("XFA", "A field is tied to its value in a way that is not followed"); return null; }
        return from.Length == 0 ? to : $"{from}.{to}";
    }

    private static XElement? DataElement(XDocument doc) =>
        doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "data" && e.Name.NamespaceName.StartsWith("http://www.xfa.org/schema/xfa-data", StringComparison.Ordinal))
        ?? doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "data");

    private static void WalkTemplateNode(
        XElement node,
        string pathPrefix,
        string sectionTitle,
        List<XfaFieldInfo> fields,
        Dictionary<string, string> dataByPath,
        string? overrideNodePath = null,
        DataPlace? place = null,
        string? record = null)
    {
        place ??= new DataPlace("", Told: false);
        record ??= place.Path;
        string nodeName = node.Attribute("name")?.Value ?? string.Empty;
        string nextPath = !string.IsNullOrEmpty(overrideNodePath)
            ? overrideNodePath
            : (string.IsNullOrEmpty(nodeName)
                ? pathPrefix
                : (string.IsNullOrEmpty(pathPrefix) ? nodeName : $"{pathPrefix}.{nodeName}"));
        string curSection = !string.IsNullOrEmpty(overrideNodePath)
            ? sectionTitle
            : (!string.IsNullOrEmpty(nodeName) && !string.IsNullOrEmpty(pathPrefix)
                ? PrettifyName(nodeName)
                : (string.IsNullOrEmpty(sectionTitle) ? "General Details" : sectionTitle));

        foreach (XElement child in node.Elements())
        {
            string tag = child.Name.LocalName;
            if (tag == "subform")
            {
                string subName = child.Attribute("name")?.Value ?? string.Empty;
                string subBasePath = string.IsNullOrEmpty(subName) ? nextPath
                    : (string.IsNullOrEmpty(nextPath) ? subName : $"{nextPath}.{subName}");

                string? bound = subName.Length == 0 && !child.Elements().Any(e => e.Name.LocalName == "bind") ? null : BoundTo(child, place, record);
                DataPlace inside = bound is { Length: > 0 } ? new DataPlace(bound, Told: true) : place;

                int maxRepeat = 0;
                if ((bound is { Length: > 0 } ? bound : subBasePath) is { Length: > 0 } counted)
                {
                    string prefixBracket = counted + "[";
                    foreach (string k in dataByPath.Keys)
                    {
                        if (k.StartsWith(prefixBracket, StringComparison.OrdinalIgnoreCase))
                        {
                            int close = k.IndexOf(']', prefixBracket.Length);
                            if (close > prefixBracket.Length && int.TryParse(k[prefixBracket.Length..close], out int rIdx))
                                maxRepeat = Math.Max(maxRepeat, rIdx);
                        }
                    }
                }

                if (maxRepeat >= 2)
                {
                    for (int ri = 1; ri <= maxRepeat; ri++)
                    {
                        string repPath = $"{subBasePath}[{ri}]";
                        string repSection = $"{PrettifyName(subName)} #{ri}";
                        WalkTemplateNode(child, nextPath, repSection, fields, dataByPath, overrideNodePath: repPath, place: inside.Told && inside != place ? inside with { Path = $"{inside.Path}[{ri}]" } : inside, record: record);
                    }
                }
                else
                {
                    WalkTemplateNode(child, nextPath, curSection, fields, dataByPath, place: inside, record: record);
                }
            }
            else if (tag == "exclGroup")
            {
                string gName = child.Attribute("name")?.Value ?? $"Group{fields.Count + 1}";
                string gPath = string.IsNullOrEmpty(nextPath) ? gName : $"{nextPath}.{gName}";
                string caption = ExtractCaption(child) ?? PrettifyName(gName);
                var opts = new List<string>();
                foreach (XElement fChild in child.Elements().Where(e => e.Name.LocalName == "field"))
                {
                    string? itemVal = fChild.Descendants().FirstOrDefault(e => e.Name.LocalName == "items")?.Elements().FirstOrDefault()?.Value?.Trim();
                    string optVal = !string.IsNullOrEmpty(itemVal) ? itemVal : (fChild.Attribute("name")?.Value ?? ExtractCaption(fChild) ?? "");
                    if (!string.IsNullOrEmpty(optVal) && !opts.Contains(optVal)) opts.Add(optVal);
                }
                string val = DefaultOf(child);
                string? tied = BoundTo(child, place, record);
                bool readOnly = string.Equals(child.Attribute("access")?.Value, "readOnly", StringComparison.OrdinalIgnoreCase);
                fields.Add(new XfaFieldInfo(gPath, gName, curSection, caption, XfaFieldKind.RadioGroup, val, opts, IsReadOnly: readOnly || tied is "") { Bound = tied });
            }
            else if (tag == "field")
            {
                XElement? ui = child.Elements().FirstOrDefault(e => e.Name.LocalName == "ui")?.Elements().FirstOrDefault();
                string uiKind = ui?.Name.LocalName ?? "textEdit";
                if (uiKind is "button" or "signature" or "imageEdit" or "barcode") continue;

                string fName = child.Attribute("name")?.Value ?? $"Field{fields.Count + 1}";
                string fPath = string.IsNullOrEmpty(nextPath) ? fName : $"{nextPath}.{fName}";
                string caption = ExtractCaption(child) ?? PrettifyName(fName);
                string? tied = BoundTo(child, place, record);
                bool readOnly = string.Equals(child.Attribute("access")?.Value, "readOnly", StringComparison.OrdinalIgnoreCase);

                XfaFieldKind kind = uiKind switch
                {
                    "checkButton" => XfaFieldKind.CheckBox,
                    "choiceList" => XfaFieldKind.ChoiceList,
                    "dateTimeEdit" => XfaFieldKind.Date,
                    "numericEdit" => XfaFieldKind.Numeric,
                    _ => string.Equals(ui?.Attribute("multiLine")?.Value, "1", StringComparison.Ordinal) ? XfaFieldKind.MultilineText : XfaFieldKind.Text
                };

                var opts = new List<string>(); var kept = new List<string>();
                string onVal = "1", offVal = "0";
                var allItems = child.Elements().Where(e => e.Name.LocalName == "items").ToList();
                if (allItems.Count > 0)
                {
                    XElement? saveItems = allItems.FirstOrDefault(e => string.Equals(e.Attribute("save")?.Value, "1", StringComparison.Ordinal));
                    XElement? dispItems = allItems.FirstOrDefault(e => !string.Equals(e.Attribute("save")?.Value, "1", StringComparison.Ordinal));
                    XElement chosen = kind == XfaFieldKind.CheckBox
                        ? (saveItems ?? allItems[0])
                        : (dispItems ?? saveItems ?? allItems[0]);

                    if (kind == XfaFieldKind.ChoiceList && saveItems is not null && dispItems is not null)
                    {
                        // Lines without a text are left out of both, so that they stay side by side
                        List<(string Shown, string Kept)> both = [.. dispItems.Elements().Zip(saveItems.Elements(), (d, s) => (d.Value.Trim(), s.Value.Trim())).Where(p => p.Item1.Length > 0).DistinctBy(p => p.Item1)];
                        opts.AddRange(both.Select(p => p.Shown));
                        kept.AddRange(both.Select(p => p.Kept));
                    }
                    var itemTexts = chosen.Elements().Select(e => e.Value.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToList();
                    if (kind == XfaFieldKind.CheckBox)
                    {
                        if (itemTexts.Count >= 1) onVal = itemTexts[0];
                        if (itemTexts.Count >= 2) offVal = itemTexts[1];
                    }
                    else if (kept.Count == 0)
                    {
                        opts.AddRange(itemTexts);
                    }
                }

                var made = new XfaFieldInfo(fPath, fName, curSection, caption, kind, DefaultOf(child), opts, onVal, offVal, readOnly || tied is "") { Bound = tied, Kept = kept };
                fields.Add(made with { Value = made.Shown(made.Value) });
            }
        }
    }

    private static string? ExtractCaption(XElement el)
    {
        string? raw = el.Elements().FirstOrDefault(e => e.Name.LocalName == "caption")
            ?.Descendants().FirstOrDefault(e => e.Name.LocalName is "text" or "exData")?.Value?.Trim();
        return string.IsNullOrWhiteSpace(raw) ? null : raw.TrimEnd(':');
    }

    /// <summary>What the form itself puts into a field nobody has filled in.</summary>
    private static string DefaultOf(XElement field) =>
        field.Elements().FirstOrDefault(e => e.Name.LocalName == "value")?.Elements().FirstOrDefault()?.Value?.Trim() ?? string.Empty;

    private static string PatchDatasetsXml(string xml, IReadOnlyDictionary<string, string> updates, IReadOnlyList<XfaFieldInfo> fields)
    {
        XDocument doc = ParseXmlSafe(xml, LoadOptions.PreserveWhitespace);
        XElement? dataEl = DataElement(doc);
        if (dataEl is null)
        {
            // A form nobody has filled in yet
            XNamespace xfaNs = "http://www.xfa.org/schema/xfa-data/1.0/";
            dataEl = new XElement(xfaNs + "data");
            XElement root = doc.Root ?? throw new InvalidDataException("The form data of this PDF is empty.");
            XElement? sets = root.DescendantsAndSelf().FirstOrDefault(e => e.Name.LocalName == "datasets");
            if (sets is null) root.Add(new XElement(xfaNs + "datasets", dataEl)); else sets.Add(dataEl);
        }

        string formRoot = (fields.Count > 0 ? fields[0].Key : updates.Keys.First()).Split('.')[0];
        Dictionary<string, XElement> leaves = DataLeaves(dataEl, formRoot).ToDictionary(l => l.Path, l => l.At, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> match = MatchBound(fields, updates.Keys, leaves.Keys);
        var bound = fields.Where(f => f.Bound is { Length: > 0 }).GroupBy(f => f.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Bound!, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, shown) in updates)
        {
            string val = fields.FirstOrDefault(f => f.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } f ? f.ToKeep(shown) : shown;
            (match.TryGetValue(key, out string? path) ? leaves[path] : Made(bound.GetValueOrDefault(key) ?? key)).Value = val;
        }

        // A part nobody has filled in yet is made where the form has it
        XElement Made(string key)
        {
            XElement at = dataEl;
            string[] parts = key.Split('.');
            for (int i = 0; i < parts.Length; i++)
            {
                Match m = Regex.Match(parts[i], @"^(.*)\[(\d+)\]$");
                string name = SanitizeXmlName(m.Success ? m.Groups[1].Value : parts[i]);
                int nth = m.Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 1;
                if (i == 0 && parts.Length > 1 && at.Elements().Any() && !at.Elements().Any(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))) { at = at.Elements().First(); continue; }
                List<XElement> same = [.. at.Elements().Where(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))];
                while (same.Count < nth)
                {
                    var fresh = new XElement(at == dataEl ? name : at.Name.Namespace + name);
                    at.Add(fresh);
                    same.Add(fresh);
                }
                at = same[nth - 1];
            }
            return at;
        }
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    private static string SanitizeXmlName(string raw)
    {
        var sb = new StringBuilder();
        foreach (char c in raw)
            if (char.IsLetterOrDigit(c) || c is '_' or '-') sb.Append(c);
        if (sb.Length == 0 || char.IsDigit(sb[0]) || sb[0] == '-') sb.Insert(0, 'F');
        return sb.ToString();
    }

    private static string PrettifyName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Field";
        var sb = new StringBuilder();
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c is '_' or '-') { sb.Append(' '); continue; }
            if (i > 0 && char.IsUpper(c) && char.IsLower(raw[i - 1])) sb.Append(' ');
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static string PdfEsc(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c is '\\' or '(' or ')') sb.Append('\\').Append(c);
            else if (c >= 32 && c <= 126) sb.Append(c);
            else if (c is '\n' or '\r' or '\t') sb.Append(' ');
        }
        return sb.ToString();
    }

    /// <summary>Emits a crisp multi-page PDF 1.4 AcroForm document directly from parsed XFA fields.</summary>
    private static byte[] BuildMultiPageAcroFormPdf(string title, List<XfaFieldInfo> fields)
    {
        const double pageW = 595, pageH = 842;
        var pagesContent = new List<StringBuilder>();
        var pagesWidgets = new List<List<(XfaFieldInfo Field, double L, double B, double R, double T)>>();

        void StartNewPage(int pageNum)
        {
            var cs = new StringBuilder();
            cs.Append("q 0.11 0.25 0.45 rg 36 772 523 36 re f Q\n");
            cs.Append($"BT /F2 13 Tf 1 1 1 rg 48 785 Td ({PdfEsc(title)} - Page {pageNum}) Tj ET\n");
            pagesContent.Add(cs);
            pagesWidgets.Add([]);
        }

        StartNewPage(1);
        double y = 746;
        string lastSection = string.Empty;

        foreach (XfaFieldInfo f in fields)
        {
            double rowH = f.Kind == XfaFieldKind.MultilineText ? 54 : 30;
            bool needsSection = !string.Equals(lastSection, f.Section, StringComparison.Ordinal);
            double needed = rowH + (needsSection ? 26 : 0);

            if (y - needed < 54)
            {
                StartNewPage(pagesContent.Count + 1);
                y = 746;
                needsSection = true;
            }

            StringBuilder cs = pagesContent[^1];
            if (needsSection)
            {
                y -= 18;
                cs.Append(string.Create(CultureInfo.InvariantCulture, $"q 0.92 0.94 0.98 rg 36 {y - 4:0.0} 523 19 re f Q\n"));
                cs.Append(string.Create(CultureInfo.InvariantCulture, $"BT /F2 10.5 Tf 0.12 0.24 0.44 rg 44 {y + 2:0.0} Td ({PdfEsc(f.Section)}) Tj ET\n"));
                y -= 12;
                lastSection = f.Section;
            }

            double fieldTop = y;
            double fieldBot = y - (f.Kind == XfaFieldKind.MultilineText ? 44 : 22);
            double labelY = fieldBot + (fieldTop - fieldBot) * 0.32;
            string cap = f.Caption.Length > 34 ? f.Caption[..33] + "..." : f.Caption;
            cs.Append(string.Create(CultureInfo.InvariantCulture, $"BT /F1 9.8 Tf 0.12 0.14 0.18 rg 44 {labelY:0.0} Td ({PdfEsc(cap)}:) Tj ET\n"));

            if (f.Kind == XfaFieldKind.CheckBox)
                pagesWidgets[^1].Add((f, 238, fieldBot + 2, 256, fieldBot + 20));
            else
                pagesWidgets[^1].Add((f, 238, fieldBot, 548, fieldTop));

            y -= rowH;
        }

        // Assemble standard PDF 1.4 with Catalog, Pages, Fonts, Content Streams & AcroForm Widget Annotations
        var sb = new StringBuilder();
        var offsets = new List<int> { 0 };
        int nextObj = 1;
        int AllocObj() => nextObj++;
        void WriteObj(int num, string body)
        {
            while (offsets.Count <= num) offsets.Add(0);
            offsets[num] = Encoding.ASCII.GetByteCount(sb.ToString());
            sb.Append(num).Append(" 0 obj\n").Append(body).Append("\nendobj\n");
        }

        int catalogId = AllocObj();
        int pagesId = AllocObj();
        int fontRegId = AllocObj();
        int fontBoldId = AllocObj();
        int acroFormId = AllocObj();

        var pageIds = new List<int>();
        var allFieldObjIds = new List<int>();
        var pagePayload = new List<(int PageId, int ContentId, List<(int WidgetId, XfaFieldInfo Field, double L, double B, double R, double T)> Widgets)>();

        for (int p = 0; p < pagesContent.Count; p++)
        {
            int pid = AllocObj();
            int cid = AllocObj();
            pageIds.Add(pid);
            var wList = new List<(int, XfaFieldInfo, double, double, double, double)>();
            foreach (var w in pagesWidgets[p])
            {
                int wid = AllocObj();
                allFieldObjIds.Add(wid);
                wList.Add((wid, w.Field, w.L, w.B, w.R, w.T));
            }
            pagePayload.Add((pid, cid, wList));
        }

        sb.Append("%PDF-1.4\n");
        WriteObj(catalogId, $"<< /Type /Catalog /Pages {pagesId} 0 R /AcroForm {acroFormId} 0 R >>");
        WriteObj(pagesId, $"<< /Type /Pages /Kids [{string.Join(" ", pageIds.Select(id => $"{id} 0 R"))}] /Count {pageIds.Count} >>");
        WriteObj(fontRegId, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        WriteObj(fontBoldId, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>");
        WriteObj(acroFormId, $"<< /Fields [{string.Join(" ", allFieldObjIds.Select(id => $"{id} 0 R"))}] /NeedAppearances true /DR << /Font << /F1 {fontRegId} 0 R /F2 {fontBoldId} 0 R >> >> /DA (/F1 10 Tf 0 0 0 rg) >>");

        for (int p = 0; p < pagePayload.Count; p++)
        {
            var (pid, cid, widgets) = pagePayload[p];
            string annotsArr = string.Join(" ", widgets.Select(w => $"{w.WidgetId} 0 R"));
            WriteObj(pid, string.Create(CultureInfo.InvariantCulture, $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 {pageW:0} {pageH:0}] /Resources << /Font << /F1 {fontRegId} 0 R /F2 {fontBoldId} 0 R >> >> /Contents {cid} 0 R /Annots [{annotsArr}] >>"));
            string content = pagesContent[p].ToString();
            WriteObj(cid, $"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}endstream");

            int wCounter = 0;
            foreach (var (wid, field, l, b, r, t) in widgets)
            {
                wCounter++;
                string uniqueT = PdfEsc($"{field.Name}_{p}_{wCounter}");
                string rectStr = string.Create(CultureInfo.InvariantCulture, $"[{l:0.0} {b:0.0} {r:0.0} {t:0.0}]");
                int roFlag = field.IsReadOnly ? 1 : 0;
                if (field.Kind == XfaFieldKind.CheckBox)
                {
                    bool isOn = string.Equals(field.Value, field.OnValue, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(field.Value, "Yes", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(field.Value, "true", StringComparison.OrdinalIgnoreCase) ||
                                field.Value == "1";
                    string state = isOn ? "/Yes" : "/Off";
                    string roEntry = roFlag != 0 ? $" /Ff {roFlag}" : "";
                    WriteObj(wid, $"<< /Type /Annot /Subtype /Widget /FT /Btn{roEntry} /T ({uniqueT}) /TU ({PdfEsc(field.Caption)}) /V {state} /AS {state} /Rect {rectStr} /MK << /BC [0.25 0.35 0.55] /BG [0.96 0.98 1.0] /CA (4) >> /P {pid} 0 R >>");
                }
                else if (field.Kind is XfaFieldKind.ChoiceList or XfaFieldKind.RadioGroup && field.Options.Count > 0)
                {
                    string optList = string.Join(" ", field.Options.Select(o => $"({PdfEsc(o)})"));
                    int selIdx = field.Options.ToList().FindIndex(o => string.Equals(o, field.Value, StringComparison.OrdinalIgnoreCase));
                    string idxEntry = selIdx >= 0 ? $" /I [{selIdx}]" : "";
                    WriteObj(wid, $"<< /Type /Annot /Subtype /Widget /FT /Ch /Ff {131072 | roFlag} /T ({uniqueT}) /TU ({PdfEsc(field.Caption)}) /Opt [{optList}] /V ({PdfEsc(field.Value)}){idxEntry} /DA (/F1 10 Tf 0 0 0 rg) /Rect {rectStr} /MK << /BC [0.35 0.45 0.65] /BG [0.96 0.98 1.0] >> /P {pid} 0 R >>");
                }
                else
                {
                    int txFf = (field.Kind == XfaFieldKind.MultilineText ? 4096 : 0) | roFlag;
                    string ff = txFf != 0 ? $" /Ff {txFf}" : "";
                    WriteObj(wid, $"<< /Type /Annot /Subtype /Widget /FT /Tx{ff} /T ({uniqueT}) /TU ({PdfEsc(field.Caption)}) /V ({PdfEsc(field.Value)}) /DA (/F1 10 Tf 0 0 0 rg) /Rect {rectStr} /MK << /BC [0.35 0.45 0.65] /BG [0.96 0.98 1.0] >> /P {pid} 0 R >>");
                }
            }
        }

        int xrefPos = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
        for (int i = 1; i < offsets.Count; i++)
            sb.Append(offsets[i].ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        sb.Append($"trailer\n<< /Size {offsets.Count} /Root {catalogId} 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}

public enum XfaSaveAction { Cancel, SaveXfaXml, ConvertEditablePdf, ConvertFlattenedPdf }
