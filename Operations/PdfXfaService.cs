using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml;
using System.Xml.Linq;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using RadioButton = System.Windows.Controls.RadioButton;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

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
    bool IsReadOnly = false);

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

    public static XfaFormInfo? ParseXfa(byte[] pdfBytes, string? password)
    {
        if (!ContainsXfaMarker(pdfBytes)) return null;
        try
        {
            using var doc = OpenSharpForRead(pdfBytes, password);
            if (doc is null) return null;

            (string? templateXml, string? datasetsXml, bool hasAcroFields) = ExtractXfaStreams(doc);
            if (string.IsNullOrWhiteSpace(templateXml) && string.IsNullOrWhiteSpace(datasetsXml))
                return null;

            var dataValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var dataByLocalName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(datasetsXml))
                CollectDatasetValues(datasetsXml, dataValues, dataByLocalName);

            var fields = new List<XfaFieldInfo>();
            string title = "Dynamic XFA Form";

            if (!string.IsNullOrWhiteSpace(templateXml))
            {
                XDocument tDoc = ParseXmlSafe(templateXml, LoadOptions.None);
                XElement? rootSubform = tDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "subform");
                if (rootSubform is not null)
                {
                    string? rootName = rootSubform.Attribute("name")?.Value;
                    if (!string.IsNullOrWhiteSpace(rootName))
                        title = PrettifyName(rootName);
                    WalkTemplateNode(rootSubform, "", "", fields, dataValues, dataByLocalName);
                }
            }

            // Fallback: if template had no explicit <field> elements, expose <xfa:data> leaf elements directly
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
        catch (Exception ex)
        {
            AppLogger.Error("XFA", "ParseXfa failed", ex);
            return null;
        }
    }

    /// <summary>Updates &lt;xfa:datasets&gt;&lt;xfa:data&gt; XML directly inside the PDF's /XFA stream so standard XFA viewers &amp; govt portals read the new values natively.</summary>
    public static byte[] SaveXfaEdits(byte[] pdfBytes, string? password, IReadOnlyDictionary<string, string> updatedValues)
    {
        if (updatedValues.Count == 0 || !ContainsXfaMarker(pdfBytes)) return pdfBytes;
        var sw = Stopwatch.StartNew();

        using PdfDocument doc = OpenSharpForModify(pdfBytes, password);

        PdfDictionary? acroForm = ResolveDict(doc.Internals.Catalog.Elements["/AcroForm"]);
        if (acroForm is null) return pdfBytes;

        PdfItem? xfaItem = Resolve(acroForm.Elements["/XFA"]);
        if (xfaItem is PdfDictionary singleStream && singleStream.Stream is not null)
        {
            string xml = DecodeXmlBytes(ReadStreamBytes(singleStream));
            string updated = PatchDatasetsXml(xml, updatedValues, wrapInXdpDatasetsIfMissing: false);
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
                string updated = PatchDatasetsXml(xml, updatedValues, wrapInXdpDatasetsIfMissing: true);
                WriteStreamXml(datasetsStream, updated);
            }
            else
            {
                // Create a new datasets stream and insert into /XFA array before postamble
                string freshXml = PatchDatasetsXml("<xfa:datasets xmlns:xfa=\"http://www.xfa.org/schema/xfa-data/1.0/\"><xfa:data><form1/></xfa:data></xfa:datasets>", updatedValues, wrapInXdpDatasetsIfMissing: true);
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
            var ms2 = new MemoryStream(pdfBytes, 0, pdfBytes.Length, writable: false, publiclyVisible: true);
            return PdfReader.Open(ms2, string.Empty, PdfDocumentOpenMode.Modify);
        }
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
        catch { return dict.Stream.Value ?? []; }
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
            catch { return (fullXml, fullXml, hasAcroFields); }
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

    private static void CollectDatasetValues(string datasetsXml, Dictionary<string, string> byPath, Dictionary<string, string> byName)
    {
        try
        {
            XDocument doc = ParseXmlSafe(datasetsXml, LoadOptions.None);
            XElement? dataRoot = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "data") ?? doc.Root;
            if (dataRoot is null) return;

            void Walk(XElement el, string path, int siblingOccurrence = 0, int siblingTotal = 1)
            {
                string seg = siblingTotal > 1 ? $"{el.Name.LocalName}[{siblingOccurrence + 1}]" : el.Name.LocalName;
                string cur = string.IsNullOrEmpty(path) ? seg : $"{path}.{seg}";
                if (!el.HasElements)
                {
                    string val = el.Value.Trim();
                    byPath[cur] = val;
                    if (!byName.ContainsKey(el.Name.LocalName))
                        byName[el.Name.LocalName] = val;
                    return;
                }
                var children = el.Elements().ToList();
                var counts = children.GroupBy(c => c.Name.LocalName, StringComparer.OrdinalIgnoreCase)
                                     .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (XElement child in children)
                {
                    string ln = child.Name.LocalName;
                    int idx = seen.TryGetValue(ln, out int prev) ? prev : 0;
                    seen[ln] = idx + 1;
                    Walk(child, cur, idx, counts[ln]);
                }
            }
            foreach (XElement top in dataRoot.Elements())
                Walk(top, "");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("XFA", "CollectDatasetValues XML parse fallback", ex.Message);
        }
    }

    private static void WalkTemplateNode(
        XElement node,
        string pathPrefix,
        string sectionTitle,
        List<XfaFieldInfo> fields,
        Dictionary<string, string> dataByPath,
        Dictionary<string, string> dataByName,
        string? overrideNodePath = null)
    {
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

                int maxRepeat = 0;
                if (!string.IsNullOrEmpty(subBasePath))
                {
                    string prefixBracket = subBasePath + "[";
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
                        WalkTemplateNode(child, nextPath, repSection, fields, dataByPath, dataByName, overrideNodePath: repPath);
                    }
                }
                else
                {
                    WalkTemplateNode(child, nextPath, curSection, fields, dataByPath, dataByName);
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
                string val = LookupValue(gPath, gName, child, dataByPath, dataByName);
                bool readOnly = string.Equals(child.Attribute("access")?.Value, "readOnly", StringComparison.OrdinalIgnoreCase);
                fields.Add(new XfaFieldInfo(gPath, gName, curSection, caption, XfaFieldKind.RadioGroup, val, opts, IsReadOnly: readOnly));
            }
            else if (tag == "field")
            {
                XElement? ui = child.Elements().FirstOrDefault(e => e.Name.LocalName == "ui")?.Elements().FirstOrDefault();
                string uiKind = ui?.Name.LocalName ?? "textEdit";
                if (uiKind is "button" or "signature" or "imageEdit" or "barcode") continue;

                string fName = child.Attribute("name")?.Value ?? $"Field{fields.Count + 1}";
                string fPath = string.IsNullOrEmpty(nextPath) ? fName : $"{nextPath}.{fName}";
                string caption = ExtractCaption(child) ?? PrettifyName(fName);
                bool readOnly = string.Equals(child.Attribute("access")?.Value, "readOnly", StringComparison.OrdinalIgnoreCase);

                XfaFieldKind kind = uiKind switch
                {
                    "checkButton" => XfaFieldKind.CheckBox,
                    "choiceList" => XfaFieldKind.ChoiceList,
                    "dateTimeEdit" => XfaFieldKind.Date,
                    "numericEdit" => XfaFieldKind.Numeric,
                    _ => string.Equals(ui?.Attribute("multiLine")?.Value, "1", StringComparison.Ordinal) ? XfaFieldKind.MultilineText : XfaFieldKind.Text
                };

                var opts = new List<string>();
                string onVal = "1", offVal = "0";
                var allItems = child.Elements().Where(e => e.Name.LocalName == "items").ToList();
                if (allItems.Count > 0)
                {
                    XElement? saveItems = allItems.FirstOrDefault(e => string.Equals(e.Attribute("save")?.Value, "1", StringComparison.Ordinal));
                    XElement? dispItems = allItems.FirstOrDefault(e => !string.Equals(e.Attribute("save")?.Value, "1", StringComparison.Ordinal));
                    XElement chosen = kind == XfaFieldKind.CheckBox
                        ? (saveItems ?? allItems[0])
                        : (dispItems ?? saveItems ?? allItems[0]);

                    var itemTexts = chosen.Elements().Select(e => e.Value.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToList();
                    if (kind == XfaFieldKind.CheckBox)
                    {
                        if (itemTexts.Count >= 1) onVal = itemTexts[0];
                        if (itemTexts.Count >= 2) offVal = itemTexts[1];
                    }
                    else
                    {
                        opts.AddRange(itemTexts);
                    }
                }

                string val = LookupValue(fPath, fName, child, dataByPath, dataByName);
                fields.Add(new XfaFieldInfo(fPath, fName, curSection, caption, kind, val, opts, onVal, offVal, readOnly));
            }
        }
    }

    private static string? ExtractCaption(XElement el)
    {
        string? raw = el.Elements().FirstOrDefault(e => e.Name.LocalName == "caption")
            ?.Descendants().FirstOrDefault(e => e.Name.LocalName is "text" or "exData")?.Value?.Trim();
        return string.IsNullOrWhiteSpace(raw) ? null : raw.TrimEnd(':');
    }

    private static string LookupValue(string path, string name, XElement fieldEl, Dictionary<string, string> byPath, Dictionary<string, string> byName)
    {
        if (byPath.TryGetValue(path, out string? v1)) return v1;
        // For indexed repeating rows (e.g. BoardForm.DirectorRow[2].DIN), match only the same indexed suffix — never copy Row #1
        if (path.Contains('['))
        {
            int br = path.LastIndexOf('[');
            int dotBefore = br > 0 ? path.LastIndexOf('.', br) : -1;
            string indexedSuffix = dotBefore >= 0 ? path[dotBefore..] : "." + path;
            foreach (var kv in byPath)
                if (kv.Key.EndsWith(indexedSuffix, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            return fieldEl.Elements().FirstOrDefault(e => e.Name.LocalName == "value")?.Elements().FirstOrDefault()?.Value?.Trim() ?? string.Empty;
        }
        int firstDot = path.IndexOf('.');
        if (firstDot > 0)
        {
            string withoutRoot = "." + path[(firstDot + 1)..];
            foreach (var kv in byPath)
                if (kv.Key.EndsWith(withoutRoot, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        }
        string suffix = "." + name;
        int suffixHits = 0;
        string? singleSuffixVal = null;
        foreach (var kv in byPath)
        {
            if (kv.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                suffixHits++;
                singleSuffixVal = kv.Value;
            }
        }
        if (suffixHits == 1 && singleSuffixVal is not null) return singleSuffixVal;
        if (suffixHits == 0 && byName.TryGetValue(name, out string? v2)) return v2;
        return fieldEl.Elements().FirstOrDefault(e => e.Name.LocalName == "value")?.Elements().FirstOrDefault()?.Value?.Trim() ?? string.Empty;
    }

    private static string PatchDatasetsXml(string xml, IReadOnlyDictionary<string, string> updates, bool wrapInXdpDatasetsIfMissing)
    {
        XDocument doc = ParseXmlSafe(xml, LoadOptions.PreserveWhitespace);
        XElement? dataEl = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "data");
        if (dataEl is null)
        {
            if (!wrapInXdpDatasetsIfMissing) return xml;
            XNamespace xfaNs = "http://www.xfa.org/schema/xfa-data/1.0/";
            dataEl = new XElement(xfaNs + "data");
            if (doc.Root is null)
            {
                var dsRoot = new XElement(xfaNs + "datasets", dataEl);
                doc.Add(dsRoot);
            }
            else
            {
                doc.Root.Add(dataEl);
            }
        }

        var pathMap = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        var containerMap = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        var nameMap = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Index(XElement el, string path, int siblingOccurrence = 0, int siblingTotal = 1)
        {
            string seg = siblingTotal > 1 ? $"{el.Name.LocalName}[{siblingOccurrence + 1}]" : el.Name.LocalName;
            string cur = string.IsNullOrEmpty(path) ? seg : $"{path}.{seg}";
            if (!el.HasElements)
            {
                pathMap[cur] = el;
                nameCounts[el.Name.LocalName] = nameCounts.TryGetValue(el.Name.LocalName, out int prevCnt) ? prevCnt + 1 : 1;
                nameMap.TryAdd(el.Name.LocalName, el);
                return;
            }
            containerMap[cur] = el;
            var children = el.Elements().ToList();
            var counts = children.GroupBy(c => c.Name.LocalName, StringComparer.OrdinalIgnoreCase)
                                 .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (XElement c in children)
            {
                string ln = c.Name.LocalName;
                int idx = seen.TryGetValue(ln, out int prev) ? prev : 0;
                seen[ln] = idx + 1;
                Index(c, cur, idx, counts[ln]);
            }
        }
        foreach (XElement top in dataEl.Elements()) Index(top, "");

        XElement defaultContainer = dataEl.Elements().FirstOrDefault() ?? dataEl;
        foreach (var (key, val) in updates)
        {
            int lastDot = key.LastIndexOf('.');
            string localName = lastDot >= 0 ? key[(lastDot + 1)..] : key;
            string parentKey = lastDot > 0 ? key[..lastDot] : string.Empty;

            if (pathMap.TryGetValue(key, out XElement? exact))
            {
                exact.Value = val;
                continue;
            }

            if (key.Contains('['))
            {
                int br = key.LastIndexOf('[');
                int dotBefore = br > 0 ? key.LastIndexOf('.', br) : -1;
                string indexedSuffix = dotBefore >= 0 ? key[dotBefore..] : "." + key;
                XElement? repMatch = pathMap.FirstOrDefault(kv => kv.Key.EndsWith(indexedSuffix, StringComparison.OrdinalIgnoreCase)).Value;
                if (repMatch is not null)
                {
                    repMatch.Value = val;
                    continue;
                }
                XElement? repParent = !string.IsNullOrEmpty(parentKey)
                    ? (containerMap.TryGetValue(parentKey, out XElement? pExact)
                        ? pExact
                        : containerMap.FirstOrDefault(kv => kv.Key.EndsWith("." + (parentKey.Contains('.') ? parentKey[(parentKey.IndexOf('.') + 1)..] : parentKey), StringComparison.OrdinalIgnoreCase)).Value)
                    : null;
                (repParent ?? defaultContainer).Add(new XElement(SanitizeXmlName(localName), val));
                continue;
            }

            XElement? suffixEl = null;
            int firstDot = key.IndexOf('.');
            if (firstDot > 0)
            {
                string withoutRoot = "." + key[(firstDot + 1)..];
                suffixEl = pathMap.FirstOrDefault(kv => kv.Key.EndsWith(withoutRoot, StringComparison.OrdinalIgnoreCase)).Value;
            }
            if (suffixEl is not null)
            {
                suffixEl.Value = val;
            }
            else if (nameCounts.TryGetValue(localName, out int nc) && nc == 1 && nameMap.TryGetValue(localName, out XElement? uniqueByName))
            {
                uniqueByName.Value = val;
            }
            else
            {
                XElement targetParent = !string.IsNullOrEmpty(parentKey) && containerMap.TryGetValue(parentKey, out XElement? pCont)
                    ? pCont
                    : defaultContainer;
                targetParent.Add(new XElement(SanitizeXmlName(localName), val));
            }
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

// ===========================================================================
// Native Fluent XFA Dynamic Form Editor Dialog
// ===========================================================================
public sealed class XfaFormEditorDialog : FluentWindow
{
    private readonly XfaFormInfo _formInfo;
    private readonly Dictionary<string, Func<string>> _valueGetters = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string SearchKey, UIElement Row, TextBlock? SectionHeader)> _fieldRows = [];
    private readonly List<TextBlock> _sectionHeaders = [];
    private readonly TextBox _filterBox;

    public XfaSaveAction SelectedAction { get; private set; } = XfaSaveAction.Cancel;
    public Dictionary<string, string> UpdatedValues { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    public XfaFormEditorDialog(XfaFormInfo formInfo, string fileName)
    {
        _formInfo = formInfo;
        Grid body = DialogChrome.CreateShell(this, $"Dynamic XFA Form Editor — {fileName}", 760, 610, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var topStack = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var titleWrap = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };
        Border xfaBeta = DialogChrome.CreateBetaBadge(compact: true, margin: new Thickness(0, 0, 8, 0));
        DockPanel.SetDock(xfaBeta, Dock.Left);
        titleWrap.Children.Add(xfaBeta);
        titleWrap.Children.Add(new TextBlock
        {
            Text = $"{formInfo.FormTitle}  •  {formInfo.Fields.Count} dynamic XFA field(s) extracted from PDF XFA XML",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        topStack.Children.Add(titleWrap);
        _filterBox = new TextBox { FontSize = 12, Padding = new Thickness(8, 5, 8, 5) };
        var filterRow = new DockPanel();
        var flbl = new TextBlock { Text = "Filter fields:", FontSize = 11.5, Opacity = 0.78, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(flbl, Dock.Left);
        filterRow.Children.Add(flbl);
        filterRow.Children.Add(_filterBox);
        topStack.Children.Add(filterRow);
        Grid.SetRow(topStack, 0);
        body.Children.Add(topStack);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12) };
        var stack = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };

        string? lastSection = null;
        TextBlock? currentSecHdr = null;
        foreach (XfaFieldInfo field in formInfo.Fields)
        {
            if (!string.Equals(lastSection, field.Section, StringComparison.Ordinal))
            {
                currentSecHdr = new TextBlock
                {
                    Text = field.Section.ToUpperInvariant(),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Opacity = 0.72,
                    Margin = new Thickness(0, lastSection is null ? 2 : 12, 0, 6)
                };
                stack.Children.Add(currentSecHdr);
                _sectionHeaders.Add(currentSecHdr);
                lastSection = field.Section;
            }

            var rowCard = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 6)
            };
            rowCard.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
            rowCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var lbl = new TextBlock
            {
                Text = field.Caption,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(lbl, 0);
            rowGrid.Children.Add(lbl);

            UIElement editor;
            if (field.Kind == XfaFieldKind.CheckBox)
            {
                bool isOn = string.Equals(field.Value, field.OnValue, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(field.Value, "Yes", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(field.Value, "true", StringComparison.OrdinalIgnoreCase) ||
                            field.Value == "1";
                var chk = new CheckBox { Content = field.OnValue == "1" ? "Checked" : field.OnValue, IsChecked = isOn, IsEnabled = !field.IsReadOnly, VerticalAlignment = VerticalAlignment.Center };
                string onV = field.OnValue, offV = field.OffValue;
                _valueGetters[field.Key] = () => chk.IsChecked == true ? onV : offV;
                editor = chk;
            }
            else if (field.Kind == XfaFieldKind.ChoiceList && field.Options.Count > 0)
            {
                var cb = new ComboBox { IsEditable = true, IsEnabled = !field.IsReadOnly };
                foreach (string o in field.Options) cb.Items.Add(o);
                cb.Text = field.Value;
                _valueGetters[field.Key] = () => cb.Text;
                editor = cb;
            }
            else if (field.Kind == XfaFieldKind.RadioGroup && field.Options.Count > 0)
            {
                var wp = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                string groupId = "xfa_" + field.Key;
                var radios = new List<(RadioButton Rb, string Val)>();
                foreach (string opt in field.Options)
                {
                    var rb = new RadioButton
                    {
                        Content = opt,
                        GroupName = groupId,
                        IsChecked = string.Equals(opt, field.Value, StringComparison.OrdinalIgnoreCase),
                        IsEnabled = !field.IsReadOnly,
                        Margin = new Thickness(0, 0, 14, 2)
                    };
                    wp.Children.Add(rb);
                    radios.Add((rb, opt));
                }
                _valueGetters[field.Key] = () => radios.FirstOrDefault(x => x.Rb.IsChecked == true).Val ?? field.Value;
                editor = wp;
            }
            else
            {
                var tb = new TextBox
                {
                    Text = field.Value,
                    IsReadOnly = field.IsReadOnly,
                    AcceptsReturn = field.Kind == XfaFieldKind.MultilineText,
                    TextWrapping = field.Kind == XfaFieldKind.MultilineText ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    MinHeight = field.Kind == XfaFieldKind.MultilineText ? 54 : 30
                };
                _valueGetters[field.Key] = () => tb.Text;
                editor = tb;
            }

            Grid.SetColumn(editor, 2);
            rowGrid.Children.Add(editor);
            rowCard.Child = rowGrid;
            stack.Children.Add(rowCard);
            _fieldRows.Add(($"{field.Section} {field.Caption} {field.Name}", rowCard, currentSecHdr));
        }

        scroll.Content = stack;
        Grid.SetRow(scroll, 1);
        body.Children.Add(scroll);

        var footer = new DockPanel { LastChildFill = false };
        var leftBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var flatBtn = new Button { Content = "Convert & Flatten PDF", Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(0, 0, 6, 0), ToolTip = "Bake filled XFA form into a clean static vector PDF for portals & printing" };
        var stdBtn = new Button { Content = "Convert to Standard PDF", Padding = new Thickness(11, 6, 11, 6), ToolTip = "Convert to a standard editable AcroForm PDF (replaces 'Please wait...' fallback)" };
        leftBtns.Children.Add(stdBtn);
        leftBtns.Children.Add(flatBtn);
        DockPanel.SetDock(leftBtns, Dock.Left);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var saveXfaBtn = new Button { Content = "Save into XFA PDF", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        rightBtns.Children.Add(cancelBtn);
        rightBtns.Children.Add(saveXfaBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);

        footer.Children.Add(leftBtns);
        footer.Children.Add(rightBtns);
        Grid.SetRow(footer, 2);
        body.Children.Add(footer);

        _filterBox.TextChanged += (_, _) =>
        {
            string q = _filterBox.Text.Trim();
            var visibleSecs = new HashSet<TextBlock>();
            foreach (var (sKey, row, secHdr) in _fieldRows)
            {
                bool show = string.IsNullOrEmpty(q) || sKey.Contains(q, StringComparison.OrdinalIgnoreCase);
                row.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                if (show && secHdr is not null) visibleSecs.Add(secHdr);
            }
            foreach (TextBlock sh in _sectionHeaders)
                sh.Visibility = string.IsNullOrEmpty(q) || visibleSecs.Contains(sh) ? Visibility.Visible : Visibility.Collapsed;
        };

        void Finish(XfaSaveAction action)
        {
            UpdatedValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, getter) in _valueGetters)
                UpdatedValues[k] = getter();
            SelectedAction = action;
            DialogResult = true;
        }

        saveXfaBtn.Click += (_, _) => Finish(XfaSaveAction.SaveXfaXml);
        stdBtn.Click += (_, _) => Finish(XfaSaveAction.ConvertEditablePdf);
        flatBtn.Click += (_, _) => Finish(XfaSaveAction.ConvertFlattenedPdf);
    }
}
