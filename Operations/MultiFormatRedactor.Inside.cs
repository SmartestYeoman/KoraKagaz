using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace KoraKagaz;

/// <summary>
/// Everything inside a Word or Excel file that is neither a paragraph nor a cell: shapes, charts, notes, lists to choose from, names for screen readers, pictures and
/// files laid into it. A place nobody searched is a leak, so every part of the package is looked at, whatever its name.
/// </summary>
public static partial class MultiFormatRedactor
{
    private static readonly HashSet<string> TextParts = new(StringComparer.OrdinalIgnoreCase) { ".xml", ".rels", ".vml", ".svg", ".txt" };
    /// <summary>Attributes that hold words of a person, not of the format.</summary>
    private static readonly HashSet<string> WordyAttributes = new(StringComparer.OrdinalIgnoreCase)
        { "descr", "title", "alt", "author", "displayName", "userId", "tooltip", "display", "name", "Target", "instr", "connection", "command", "sourceFile", "prompt", "promptTitle", "error", "errorTitle", "refersTo", "text", "href" };

    /// <summary>Things with a name that programs look up; it may not hold brackets or spaces.</summary>
    private static readonly HashSet<string> Named = new(StringComparer.Ordinal) { "table", "tableColumn", "definedName", "bookmarkStart", "pivotTableDefinition", "sheet", "style" };

    private static bool IsTextPart(string entry) => TextParts.Contains(Path.GetExtension(entry)) && !entry.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase);

    /// <summary>Old drawings (VML) are often no proper XML. Any other part that is not is damaged, and a number cut into pieces in it would not be found.</summary>
    private static bool MustBeXml(string entry) => Path.GetExtension(entry).ToLowerInvariant() is ".xml" or ".rels";

    private static XDocument? ReadXml(byte[] part)
    {
        try
        {
            using var ms = new MemoryStream(part, writable: false);
            using var reader = System.Xml.XmlReader.Create(ms, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Ignore, XmlResolver = null, CloseInput = false });
            return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (System.Xml.XmlException) { return null; }
    }

    /// <summary>Text that is read as one: a paragraph or a cell can be cut into many pieces.</summary>
    private static IEnumerable<List<XText>> TextGroups(XDocument xml)
    {
        // The number of a shared text is no text
        static bool Number(XText t) => t.Parent is { Name.LocalName: "v" } v && v.Parent?.Attribute("t")?.Value is "s" or "b";
        var taken = new HashSet<XText>();
        foreach (XElement p in xml.Descendants().Where(e => e.Name.LocalName is "p" or "si" or "is" or "text" or "rich"))
        {
            // The innermost paragraph counts: a text box stands inside the paragraph that holds it
            List<XText> own = [.. p.DescendantNodes().OfType<XText>().Where(t => !string.IsNullOrEmpty(t.Value) && !Number(t) && t.Ancestors().First(a => a.Name.LocalName is "p" or "si" or "is" or "text" or "rich") == p)];
            if (own.Count == 0) continue;
            taken.UnionWith(own);
            // Struck-out text of a tracked change stands right beside the new text, but is not one word with it
            foreach (var kind in own.GroupBy(t => t.Parent!.Name.LocalName)) yield return [.. kind];
        }
        foreach (XText t in xml.DescendantNodes().OfType<XText>())
            if (!taken.Contains(t) && !Number(t) && !string.IsNullOrWhiteSpace(t.Value)) yield return [t];
    }

    private static IEnumerable<XAttribute> Wordy(XDocument xml) =>
        xml.Descendants().Attributes().Where(a => !a.IsNamespaceDeclaration && a.Value.Length >= 4
            && (WordyAttributes.Contains(a.Name.LocalName) || a.Name.LocalName == "val" && a.Parent!.Name.LocalName is "docVar" or "alias" or "tag"));

    /// <summary>The words of a package outside its paragraphs and cells, line by line, with the part they stand in.</summary>
    private static List<(string Place, string Text)> OtherWords(byte[] package, List<string>? unread = null)
    {
        var found = new List<(string, string)>();
        long read = 0;
        using var za = new ZipArchive(new MemoryStream(package, writable: false), ZipArchiveMode.Read);
        foreach (ZipArchiveEntry e in za.Entries)
        {
            string at = e.FullName.Replace('\\', '/');
            // Cells are read by their meaning elsewhere; the properties are taken out in any case
            if (!IsTextPart(at) || at.StartsWith("docProps/", StringComparison.OrdinalIgnoreCase) || at.Contains("/theme/", StringComparison.OrdinalIgnoreCase)) continue;
            using Stream s = e.Open();
            byte[] part = ReadEntryCapped(s, ref read);
            if (ReadXml(part) is not { } xml) { if (MustBeXml(at)) unread?.Add(e.Name); found.Add((PlaceName(at), DecodeTextDetectEncoding(part, out _))); continue; }
            bool sheet = at.Contains("/worksheets/sheet", StringComparison.OrdinalIgnoreCase);
            foreach (List<XText> g in TextGroups(xml))
                if (!sheet || g[0].Parent?.Name.LocalName is not ("v" or "f" or "t")) found.Add((PlaceName(at), WithoutLayoutSigns(string.Concat(g.Select(t => t.Value)), g[0].Parent)));
            foreach (string v in Wordy(xml).Select(a => a.Value).Distinct()) found.Add((PlaceName(at), Unescaped(v)));
        }
        return found;
    }

    /// <summary>"&amp;L" and the like in the header of a sheet say where the words go. Beside a number they hide it.</summary>
    private static string WithoutLayoutSigns(string s, XElement? at = null) =>
        at is null || at.Name.LocalName.EndsWith("Header", StringComparison.Ordinal) || at.Name.LocalName.EndsWith("Footer", StringComparison.Ordinal) ? LayoutSigns().Replace(s, " ") : s;

    [System.Text.RegularExpressions.GeneratedRegex("""&(?:"[^"]*"|K[0-9A-Fa-f]{6}|\d{1,3}|[A-Za-z&])""")]
    private static partial System.Text.RegularExpressions.Regex LayoutSigns();

    private static string Unescaped(string s) { try { return s.Contains('%') ? Uri.UnescapeDataString(s) : s; } catch (UriFormatException) { return s; } }

    private static string PlaceName(string entry)
    {
        string low = entry.ToLowerInvariant();
        return low.Contains("/charts/") ? "Chart" : low.Contains("/diagrams/") ? "Diagram" : low.Contains("comment") || low.Contains("person") ? "Comment" : low.Contains("drawing") ? "Shape"
            : low.EndsWith(".rels", StringComparison.Ordinal) || low.Contains("externallink") ? "Link" : low.Contains("/tables/") ? "Table" : low.Contains("/worksheets/") ? "Sheet settings" : "Other parts";
    }

    /// <summary>Pictures and files laid into a document go through the same search as those that lie beside it.</summary>
    private static async Task ScanInsideAsync(BulkRedactionFileItem item, PiiScanOptions options, int depth, CancellationToken ct)
    {
        var seen = new HashSet<string>(item.Matches.Select(m => $"{m.Category}|{m.MatchedText}"), StringComparer.OrdinalIgnoreCase);
        var unread = new List<string>();
        foreach ((string place, string text) in OtherWords(item.SourceBytes, unread))
            foreach (TextPiiMatch m in PdfRedaction.ScanTextForPii(text, options))
                if (seen.Add($"{m.Category}|{m.MatchedText}"))
                    item.Matches.Add(new BulkRedactionMatch { RelativePath = item.RelativePath, FileKind = item.FileKind, LocationLabel = place, Category = m.Category, MatchedText = m.MatchedText });

        long read = 0;
        using var za = new ZipArchive(new MemoryStream(item.SourceBytes, writable: false), ZipArchiveMode.Read);
        foreach (ZipArchiveEntry e in za.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string at = e.FullName.Replace('\\', '/'), ext = Path.GetExtension(at).ToLowerInvariant();
            if (e.Name.Length == 0 || IsTextPart(at) || at.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase)) continue;
            if (ext is ".odttf" or ".fntdata" or ".ttf" or ".psmdcp" || at.Contains("/printerSettings/", StringComparison.OrdinalIgnoreCase)) continue;
            string kind = ClassifyFileKind(at);
            using Stream s = e.Open();
            var inner = new BulkRedactionFileItem { RelativePath = $"{item.RelativePath} › {e.Name}", FileKind = kind, SourceBytes = ReadEntryCapped(s, ref read) };
            if (kind == "CopyThrough" || depth >= 3) { unread.Add(e.Name); continue; }
            await ScanItemAsync(inner, options, depth + 1, ct).ConfigureAwait(false);
            if (inner.Warning is not null) unread.Add(e.Name);
            item.Inside.Add((e.FullName, inner));
            item.Matches.AddRange(inner.Matches);
        }
        if (unread.Count > 0) item.Warning ??= $"Something inside cannot be searched: {string.Join(", ", unread.Take(3))}{(unread.Count > 3 ? $" and {unread.Count - 3} more" : "")}";
    }

    /// <summary>Puts the replacements into every part of the package, and the cleaned pictures and files back in their places.</summary>
    private static byte[] ReplaceInside(byte[] package, List<(string Find, string Replace)> pairs, IReadOnlyDictionary<string, byte[]> parts, bool restoring, out bool changed)
    {
        changed = false;
        using var ms = new MemoryStream();
        ms.Write(package);
        using (var za = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
        {
            long read = 0;
            foreach (ZipArchiveEntry e in za.Entries.ToList())
            {
                byte[]? now = parts.GetValueOrDefault(e.FullName);
                if (now is null && pairs.Count > 0 && IsTextPart(e.FullName))
                {
                    byte[] was;
                    using (Stream s = e.Open()) was = ReadEntryCapped(s, ref read);
                    if (ReadXml(was) is { } xml)
                    {
                        if (ReplaceInXml(xml, pairs, links: !restoring && e.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)))
                        {
                            using var o = new MemoryStream();
                            using (var w = System.Xml.XmlWriter.Create(o, new System.Xml.XmlWriterSettings { Encoding = new UTF8Encoding(false), OmitXmlDeclaration = xml.Declaration is null })) xml.Save(w);
                            now = o.ToArray();
                        }
                    }
                    else if (MustBeXml(e.FullName)) throw new InvalidDataException($"{e.Name} in it is damaged, so it cannot be searched");
                    else
                    {
                        string text = DecodeTextDetectEncoding(was, out Encoding enc), clean = ApplyPairs(text, pairs);
                        if (clean != text) now = [.. enc.GetPreamble(), .. enc.GetBytes(clean)];
                    }
                }
                if (now is null) continue;
                changed = true;
                using Stream to = e.Open();
                to.SetLength(0);
                to.Write(now);
            }
        }
        return ms.ToArray();
    }

    /// <summary>The words back in every part, also in the files laid into the document. What was painted over in a picture is gone for good.</summary>
    private static byte[] RestoreInside(byte[] package, List<(string Find, string Replace)> pairs, out bool changed)
    {
        var parts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long read = 0;
        using (var za = new ZipArchive(new MemoryStream(package, writable: false), ZipArchiveMode.Read))
            foreach (ZipArchiveEntry e in za.Entries.Where(e => Path.GetExtension(e.Name).ToLowerInvariant() is ".docx" or ".xlsx" or ".csv"))
            {
                using Stream s = e.Open();
                byte[] was = ReadEntryCapped(s, ref read);
                int hits = 0;
                byte[] now = RestoreBytesByExt(was, Path.GetExtension(e.Name), pairs, ref hits);
                if (hits > 0) parts[e.FullName] = now;
            }
        return ReplaceInside(package, pairs, parts, restoring: true, out changed);
    }

    private static bool ReplaceInXml(XDocument xml, List<(string Find, string Replace)> pairs, bool links)
    {
        bool changed = false;
        foreach (XComment c in xml.DescendantNodes().OfType<XComment>().Where(c => ApplyPairs(c.Value, pairs) != c.Value).ToList()) { c.Remove(); changed = true; }
        foreach (List<XText> g in TextGroups(xml).ToList())
        {
            string whole = string.Concat(g.Select(t => t.Value)), clean = ApplyPairs(whole, pairs);
            if (clean == whole) continue;
            changed = true;
            foreach (XText t in g) t.Value = ApplyPairs(t.Value, pairs);
            if (string.Concat(g.Select(t => t.Value)) == clean) continue;
            g[0].Value = clean;
            foreach (XText t in g.Skip(1)) t.Value = "";
        }
        foreach (XAttribute a in Wordy(xml).ToList())
        {
            string clean = ApplyPairs(a.Value, pairs);
            if (clean == a.Value && Unescaped(a.Value) is var plain && plain != a.Value && ApplyPairs(plain, pairs) is var other && other != plain) clean = other;
            if (clean == a.Value) continue;
            changed = true;
            // An address with brackets in it is none, and Word would not open the file
            a.Value = links && a.Name.LocalName == "Target" ? "https://redacted.invalid/"
                : a.Name.LocalName is "name" or "displayName" && Named.Contains(a.Parent!.Name.LocalName) && a.Parent.Name.LocalName != "tableColumn" ? string.Concat(clean.Select(ch => char.IsLetterOrDigit(ch) || ch == '.' ? ch : '_')) : clean;
        }
        return changed;
    }

    /// <summary>Cleaned copies of the pictures and files inside, by their place in the package.</summary>
    private static Dictionary<string, byte[]> CleanInside(BulkRedactionFileItem item, List<BulkRedactionMatch> selected, Func<string, string, string> resolver, CancellationToken ct)
    {
        var parts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach ((string entry, BulkRedactionFileItem inner) in item.Inside)
        {
            var words = selected.Where(m => inner.Matches.Contains(m) || inner.FileKind is "Word" or "Excel" or "Text").ToList();
            List<string> known = [.. selected.Where(m => m.Category != "QR Code").Select(m => m.MatchedText.Trim()).Where(t => t.Length >= 4).Distinct(StringComparer.OrdinalIgnoreCase)];
            byte[] clean = RedactItem(inner, words, known, resolver, ct, out _);
            if (!ReferenceEquals(clean, inner.SourceBytes)) parts[entry] = clean;
        }
        return parts;
    }

    /// <summary>What no longer may stand anywhere: also when it is cut into pieces, or written with signs of the web.</summary>
    private static bool StillThere(byte[] part, List<string> terms)
    {
        bool Has(string text) => terms.Exists(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
        if (ReadXml(part) is not { } xml) return DecodeTextDetectEncoding(part, out _) is var raw && (Has(raw) || Has(System.Net.WebUtility.HtmlDecode(raw)) || Has(Unescaped(raw)));
        // A short term can be part of a cell's address, so there only attributes with words count
        return TextGroups(xml).Any(g => Has(string.Concat(g.Select(t => t.Value)))) || Wordy(xml).Any(a => Has(a.Value) || Has(Unescaped(a.Value)))
            || xml.Descendants().Attributes().Any(a => a.Value.Length >= 6 && terms.Exists(t => t.Length >= 6 && a.Value.Contains(t, StringComparison.OrdinalIgnoreCase)))
            || xml.DescendantNodes().OfType<XComment>().Any(c => Has(c.Value));
    }

    /// <summary>
    /// A photo without what the camera or a program wrote about it: place, name, time, a small copy of the picture from before. The picture itself stays bit for bit as it is.
    /// Only which way is up is kept. Returns the same array when there is nothing to take out.
    /// </summary>
    internal static byte[] WithoutPhotoDetails(byte[] file)
    {
        var kept = new MemoryStream(file.Length);
        bool dropped = false;
        if (file.Length > 4 && file[0] == 0xFF && file[1] == 0xD8)
        {
            int turn = Orientation(file), at = 2;
            kept.Write(file, 0, 2);
            while (at + 4 <= file.Length && file[at] == 0xFF)
            {
                int marker = file[at + 1];
                if (marker == 0xDA) break;
                if (marker is 0xFF) { at++; continue; }
                int length = 2 + (file[at + 2] << 8 | file[at + 3]);
                if (at + length > file.Length) return file;
                // APP1 (Exif, XMP), APP13 (Photoshop), remarks. APP2 is the colour profile, APP14 says how the colours are stored
                bool wordy = marker is 0xE1 or 0xED or 0xFE || marker is >= 0xE3 and <= 0xEC or 0xEF;
                if (wordy) dropped = true; else kept.Write(file, at, length);
                at += length;
            }
            if (!dropped) return file;
            kept.Write(file, at, file.Length - at);
            if (turn <= 1) return kept.ToArray();
            byte[] exif = [0xFF, 0xE1, 0x00, 0x22, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0, (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)turn, 0, 0, 0, 0, 0, 0];
            byte[] rest = kept.ToArray();
            return [rest[0], rest[1], .. exif, .. rest[2..]];
        }
        if (file.Length > 20 && file[0] == 0x89 && file[1] == 'P' && file[2] == 'N' && file[3] == 'G')
        {
            kept.Write(file, 0, 8);
            for (int at = 8; at + 12 <= file.Length;)
            {
                int length = file[at] << 24 | file[at + 1] << 16 | file[at + 2] << 8 | file[at + 3];
                if (length < 0 || at + 12L + length > file.Length) return file;
                string kind = Encoding.ASCII.GetString(file, at + 4, 4);
                if (kind is "tEXt" or "zTXt" or "iTXt" or "eXIf" or "tIME") dropped = true; else kept.Write(file, at, length + 12);
                at += length + 12;
            }
            return dropped ? kept.ToArray() : file;
        }
        return file;
    }

    private static int Orientation(byte[] file)
    {
        try
        {
            using var ms = new MemoryStream(file, writable: false);
            return BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0].Metadata is BitmapMetadata m
                && m.ContainsQuery("System.Photo.Orientation") && m.GetQuery("System.Photo.Orientation") is ushort o && o <= 8 ? o : 1;
        }
        catch (Exception ex) { AppLogger.Warn("BulkRedact", "Which way is up could not be read", ex.Message); return 1; }
    }
}
