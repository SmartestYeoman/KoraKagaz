using System.Globalization;
using System.IO;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace KoraKagaz;

/// <summary>
/// Some programs write a picture straight into the instructions of the page, scans of whole pages too. There it is packed badly and stored
/// again on every page. This gives it an object of its own, so that the other steps can store it once and pack it well. Proven page by page.
/// </summary>
internal static class PdfInlinePictures
{
    private const int WorthBytes = 1500, MostPlain = 256 << 20;

    public static byte[]? TryLift(byte[] pdf, CancellationToken ct = default)
    {
        try
        {
            using PdfDocument doc = PdfOperations.OpenSharpWithFallback(pdf, null, PdfDocumentOpenMode.Modify);
            var pictures = new Dictionary<string, PdfDictionary>();
            var done = new Dictionary<PdfDictionary, List<string>>(ReferenceEqualityComparer.Instance);
            foreach (PdfPage page in doc.Pages)
            {
                ct.ThrowIfCancellationRequested();
                foreach (PdfDictionary part in Parts(page))
                {
                    if (!done.TryGetValue(part, out List<string>? names))
                    {
                        done[part] = names = [];
                        if (Plain(part) is not { } old || Lift(old, doc, pictures, names) is not { } fresh) continue;
                        part.Stream!.Value = Zip(fresh);
                        part.Elements.SetName("/Filter", "/FlateDecode");
                        part.Elements.Remove("/DecodeParms");
                        part.Elements.SetInteger("/Length", part.Stream.Length);
                    }
                    if (names.Count == 0) continue;
                    if (Resources(page) is not { } resources) return null;
                    PdfDictionary? list = Get(resources, "/XObject");
                    if (list is null) resources.Elements["/XObject"] = list = new PdfDictionary(doc);
                    foreach (string name in names) list.Elements[name] = pictures[name].Reference!;
                }
            }
            if (pictures.Count == 0) return null;
            byte[] result = PdfOperations.SaveSharpToBytes(doc);
            if (PdfFontReducer.Difference(pdf, result, ct) is { } difference)
            {
                AppLogger.Warn("Compress", "Pictures inside the page text stay there", difference);
                return null;
            }
            AppLogger.Action("Compress", $"{Words.N(pictures.Count, "picture")} taken out of the page text");
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("Compress", "Pictures inside the page text stay there", ex.Message);
            return null;
        }
    }

    private static IEnumerable<PdfDictionary> Parts(PdfPage page)
    {
        PdfItem? c = page.Elements["/Contents"];
        if (c is PdfReference r) c = r.Value;
        if (c is PdfArray several) return [.. several.Elements.Select(i => (i is PdfReference x ? x.Value : i) as PdfDictionary).OfType<PdfDictionary>().Where(d => d.Stream is not null)];
        return c is PdfDictionary { Stream: not null } one ? [one] : [];
    }

    private static PdfDictionary? Get(PdfDictionary d, string key) => (d.Elements[key] is PdfReference r ? r.Value : d.Elements[key]) as PdfDictionary;

    private static PdfDictionary? Resources(PdfDictionary page)
    {
        for (int up = 0; page is not null && up < 40; up++)
        {
            if (Get(page, "/Resources") is { } found) return found;
            if (Get(page, "/Parent") is not { } parent) return null;
            page = parent;
        }
        return null;
    }

    private static byte[]? Plain(PdfDictionary part)
    {
        byte[] raw = part.Stream!.Value;
        PdfItem? filter = part.Elements["/Filter"] is PdfReference r ? r.Value : part.Elements["/Filter"];
        if (part.Elements.ContainsKey("/DecodeParms")) return null;
        if (filter is PdfArray { Elements.Count: 1 } one) filter = one.Elements[0];
        if (filter is null) return raw;
        if (filter is not PdfName { Value: "/FlateDecode" }) return null;
        using var z = new System.IO.Compression.ZLibStream(new MemoryStream(raw), System.IO.Compression.CompressionMode.Decompress);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[1 << 16];
        for (int n; (n = z.Read(buffer)) > 0;) { ms.Write(buffer, 0, n); if (ms.Length > MostPlain) return null; }
        return ms.ToArray();
    }

    private static byte[] Zip(byte[] plain)
    {
        using var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Optimal, true)) z.Write(plain);
        return ms.ToArray();
    }

    private static bool Space(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;
    private static bool Ends(byte b) => Space(b) || b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    /// <summary>The instructions with the large pictures replaced by a call. Null when there are none, or when one cannot be measured exactly.</summary>
    internal static byte[]? Lift(byte[] s, PdfDocument doc, Dictionary<string, PdfDictionary> pictures, List<string> names)
    {
        using var result = new MemoryStream(s.Length);
        int copied = 0, i = 0;
        var mine = new List<(string Name, PdfDictionary Picture)>();
        while (i < s.Length)
        {
            byte b = s[i];
            if (Space(b)) { i++; continue; }
            if (b == '%') { while (i < s.Length && s[i] is not (10 or 13)) i++; continue; }
            if (b == '(')
            {
                int depth = 0;
                do { if (s[i] == '\\') i++; else if (s[i] == '(') depth++; else if (s[i] == ')') depth--; i++; } while (depth > 0 && i < s.Length);
                continue;
            }
            if (Ends(b) && b != '/') { i++; continue; }
            int from = i++;
            while (i < s.Length && !Ends(s[i])) i++;
            if (i - from != 2 || s[from] != 'B' || s[from + 1] != 'I') continue;

            // BI, then names and values, then ID, one space and the points
            var words = new List<string>();
            while (true)
            {
                while (i < s.Length && Space(s[i])) i++;
                if (i >= s.Length || words.Count > 60) return null;
                int at = i++;
                if (s[at] == '/' || !Ends(s[at])) while (i < s.Length && !Ends(s[i])) i++;
                else if (s[at] is not ((byte)'[' or (byte)']')) return null;
                string word = Encoding.Latin1.GetString(s, at, i - at);
                if (word == "ID") break;
                words.Add(word);
            }
            i++;
            if (Measure(words) is not { } m || i + m.Bytes > s.Length) return null;
            int end = i + (int)m.Bytes, e = end;
            while (e < s.Length && Space(s[e])) e++;
            if (e + 1 >= s.Length || s[e] != 'E' || s[e + 1] != 'I' || (e + 2 < s.Length && !Ends(s[e + 2]))) return null;
            if (m.Bytes >= WorthBytes)
            {
                byte[] points = s[i..end];
                string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([.. Encoding.Latin1.GetBytes(string.Join(' ', words)), .. points]));
                string name = "/KkPic" + key[..16];
                if (!pictures.ContainsKey(name) && !mine.Exists(x => x.Name == name)) mine.Add((name, Picture(doc, m, points)));
                if (!names.Contains(name)) names.Add(name);
                result.Write(s, copied, from - copied);
                result.Write(Encoding.ASCII.GetBytes(name + " Do"));
                copied = e + 2;
            }
            i = e + 2;
        }
        if (names.Count == 0) return null;
        foreach ((string name, PdfDictionary picture) in mine) { doc.Internals.AddObject(picture); pictures[name] = picture; }
        result.Write(s, copied, s.Length - copied);
        return result.ToArray();
    }

    private sealed record Shape(int Width, int Height, int Bits, bool Mask, string? Space, double[]? Decode, bool Smooth, long Bytes);

    /// <summary>Only what is known for certain: no packing inside, a plain colour space, nothing unknown.</summary>
    private static Shape? Measure(List<string> words)
    {
        int w = 0, h = 0, bits = 0; bool mask = false, smooth = false; string? space = null; double[]? decode = null;
        for (int i = 0; i + 1 < words.Count; i++)
        {
            string key = words[i], value = words[++i];
            switch (key)
            {
                case "/W" or "/Width": if (!int.TryParse(value, out w)) return null; break;
                case "/H" or "/Height": if (!int.TryParse(value, out h)) return null; break;
                case "/BPC" or "/BitsPerComponent": if (!int.TryParse(value, out bits)) return null; break;
                case "/IM" or "/ImageMask": mask = value == "true"; break;
                case "/I" or "/Interpolate": smooth = value == "true"; break;
                case "/CS" or "/ColorSpace": space = value switch { "/G" or "/DeviceGray" => "/DeviceGray", "/RGB" or "/DeviceRGB" => "/DeviceRGB", "/CMYK" or "/DeviceCMYK" => "/DeviceCMYK", _ => null }; if (space is null) return null; break;
                case "/D" or "/Decode":
                    if (value != "[") return null;
                    var all = new List<double>();
                    while (++i < words.Count && words[i] != "]") { if (!double.TryParse(words[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return null; all.Add(d); }
                    decode = [.. all];
                    break;
                default: return null;
            }
        }
        if (mask) { bits = 1; space = null; }
        if (w <= 0 || h <= 0 || w > 60000 || h > 60000 || bits is not (1 or 2 or 4 or 8) || (!mask && space is null)) return null;
        int colours = space switch { "/DeviceRGB" => 3, "/DeviceCMYK" => 4, _ => 1 };
        return new(w, h, bits, mask, space, decode, smooth, ((long)w * colours * bits + 7) / 8 * h);
    }

    private static PdfDictionary Picture(PdfDocument doc, Shape m, byte[] points)
    {
        var p = new PdfDictionary(doc);
        byte[] packed = Zip(points);
        p.CreateStream(packed);
        p.Elements.SetName("/Type", "/XObject");
        p.Elements.SetName("/Subtype", "/Image");
        p.Elements.SetInteger("/Width", m.Width);
        p.Elements.SetInteger("/Height", m.Height);
        p.Elements.SetInteger("/BitsPerComponent", m.Bits);
        if (m.Mask) p.Elements.SetBoolean("/ImageMask", true); else p.Elements.SetName("/ColorSpace", m.Space!);
        if (m.Smooth) p.Elements.SetBoolean("/Interpolate", true);
        if (m.Decode is not null) p.Elements["/Decode"] = new PdfArray(doc, [.. m.Decode.Select(d => d == Math.Floor(d) ? (PdfItem)new PdfInteger((int)d) : new PdfReal(d))]);
        p.Elements.SetName("/Filter", "/FlateDecode");
        p.Elements.SetInteger("/Length", packed.Length);
        return p;
    }
}
