using System.Buffers.Binary;
using System.IO;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace KoraKagaz;

/// <summary>
/// Cuts complete TrueType fonts inside a PDF down to the letters the document uses. Programs often store whole fonts (Arial alone
/// has about 4,000 letters), so a one-page letter can be a megabyte. Letters keep their number, so nothing else in the file changes.
/// Every page is drawn before and after; if one pixel or one letter of text differs, the original is kept.
/// </summary>
internal static class PdfFontReducer
{
    /// <summary>Fonts below this size are left alone: there is nothing to win.</summary>
    private const int WorthBytes = 4_000;

    private sealed class CannotTellException(string why) : Exception(why);

    private sealed class FontUse { public readonly HashSet<int> Codes = []; }

    /// <summary>The smaller file, or null when there is nothing to win or the result could not be proven equal.</summary>
    public static byte[]? TryReduce(byte[] pdf, CancellationToken ct = default) => Reduce(pdf, joinCopies: true, ct) ?? Reduce(pdf, joinCopies: false, ct);

    private static byte[]? Reduce(byte[] pdf, bool joinCopies, CancellationToken ct)
    {
        try
        {
            using PdfDocument doc = PdfOperations.OpenSharpWithFallback(pdf, null, PdfDocumentOpenMode.Modify);
            PdfDictionary[] all = Dictionaries(doc);
            if (!all.Any(d => Get<PdfDictionary>(d, "/FontFile2") is { Stream.Length: > WorthBytes })) return null;

            Dictionary<PdfDictionary, FontUse> used = FindCodes(all, ct);
            HashSet<PdfDictionary> forTyping = FieldFonts(doc);
            var programs = new Dictionary<PdfDictionary, (HashSet<int> Glyphs, List<PdfDictionary> Fonts, bool ByNumber, bool Locked)>();
            foreach (PdfDictionary font in all)
            {
                if (font.Elements.GetName("/Type") != "/Font" && !font.Elements.ContainsKey("/BaseFont")) continue;
                if (font.Elements.GetName("/Subtype") is "/CIDFontType2" or "/CIDFontType0") continue; // reached through its Type0 font
                PdfDictionary holder = Descendant(font) ?? font;
                if (Get<PdfDictionary>(holder, "/FontDescriptor") is not { } desc || Get<PdfDictionary>(desc, "/FontFile2") is not { Stream: not null } file) continue;
                if (!programs.TryGetValue(file, out var entry)) entry = ([0], [], false, false);
                entry.Fonts.Add(font);
                HashSet<int>? glyphs = forTyping.Contains(font) ? null : Glyphs(font, holder, file, used.GetValueOrDefault(font)?.Codes ?? []);
                if (glyphs is null) entry.Locked = true; else entry.Glyphs.UnionWith(glyphs);
                entry.ByNumber |= holder != font;
                programs[file] = entry;
            }
            // A descriptor that no font leads to may be used in a way unknown here
            foreach (PdfDictionary d in all)
                if (Get<PdfDictionary>(d, "/FontFile2") is { } f && !programs.ContainsKey(f)) programs[f] = ([], [], false, true);

            // In an archive file (PDF/A) a font named as a part needs a further list of its letters, so the name stays there
            bool archive = doc.Internals.Catalog.Elements.ContainsKey("/OutputIntents");
            int saved = 0, count = 0, joined = 0;
            var copies = new Dictionary<string, List<(byte[] Cut, HashSet<int> Glyphs, PdfDictionary File, List<PdfDictionary> Fonts)>>();
            foreach (var (file, (glyphs, fonts, byNumber, locked)) in programs)
            {
                ct.ThrowIfCancellationRequested();
                if (locked || file.Stream!.Length < WorthBytes || Data(file) is not { } old) continue;
                bool onlyByNumber = byNumber && fonts.TrueForAll(f => Descendant(f) is not null);
                if (Cut(old, glyphs, keepNames: !onlyByNumber) is not { } fresh) continue;
                if (joinCopies && onlyByNumber)
                {
                    // Many programs store the same font again for every page. One is enough when all letters in use are the same.
                    List<(byte[] Cut, HashSet<int> Glyphs, PdfDictionary File, List<PdfDictionary> Fonts)> same = copies.TryGetValue(Kind(fresh), out var known) ? known : copies[Kind(fresh)] = [];
                    int at = same.FindIndex(s => Join(s.Cut, fresh) is not null);
                    if (at < 0) same.Add((fresh, [.. glyphs], file, [.. fonts]));
                    else
                    {
                        (byte[] cut, HashSet<int> all1, PdfDictionary first, List<PdfDictionary> users) = same[at];
                        all1.UnionWith(glyphs); users.AddRange(fonts);
                        same[at] = (Join(cut, fresh)!, all1, first, users);
                        foreach (PdfDictionary font in fonts) Get<PdfDictionary>(Descendant(font)!, "/FontDescriptor")!.Elements["/FontFile2"] = first.Reference!;
                        saved += file.Stream.Length;
                        joined++;
                    }
                    continue;
                }
                byte[] packed = Zip(fresh);
                if (packed.Length > file.Stream.Length * 0.97) continue;
                saved += file.Stream.Length - packed.Length;
                count++;
                file.Stream.Value = packed;
                file.Elements["/Filter"] = new PdfName("/FlateDecode");
                file.Elements.Remove("/DecodeParms");
                file.Elements.SetInteger("/Length", packed.Length);
                file.Elements.SetInteger("/Length1", fresh.Length);
                if (!archive) foreach (PdfDictionary font in fonts) MarkAsPart(font, fresh);
            }
            foreach (var (cut, _, file, fonts) in copies.Values.SelectMany(c => c))
            {
                byte[] fresh = Shortened(cut), packed = Zip(fresh);
                bool several = fonts.Select(f => Get<PdfDictionary>(Descendant(f)!, "/FontDescriptor")).Distinct().Count() > 1;
                if (!several && packed.Length > file.Stream!.Length * 0.97) continue;
                saved += file.Stream!.Length - packed.Length;
                count++;
                file.Stream.Value = packed;
                file.Elements["/Filter"] = new PdfName("/FlateDecode");
                file.Elements.Remove("/DecodeParms");
                file.Elements.SetInteger("/Length", packed.Length);
                file.Elements.SetInteger("/Length1", fresh.Length);
                if (!archive) foreach (PdfDictionary font in fonts) MarkAsPart(font, fresh);
            }
            if (count == 0 || saved < Math.Max(4096, pdf.Length / 100)) return null; // drawing every page twice has to pay

            byte[] result = PdfOperations.SaveSharpToBytes(doc);
            if (QpdfNativeOptimizer.TryOptimizeLossless(result, null) is { Length: > 100 } tight && tight.Length < result.Length) result = tight;
            if (result.Length >= pdf.Length) return null;
            if (Difference(pdf, result, ct) is { } difference)
            {
                AppLogger.Warn("Compress", "Fonts were left as they are", difference);
                return null;
            }
            AppLogger.Action("Compress", $"{Words.N(count, "font")} reduced to the letters in use, {joined} further {(joined == 1 ? "copy" : "copies")} joined: {pdf.Length / 1024} KB -> {result.Length / 1024} KB");
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("Compress", "Fonts were left as they are", ex.Message);
            return null;
        }
    }

    /// <summary>Every dictionary of the file, also those that stand inside others: many programs write a font and its description as one object.</summary>
    private static PdfDictionary[] Dictionaries(PdfDocument doc)
    {
        var found = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        var open = new Stack<PdfItem?>(doc.Internals.GetAllObjects());
        while (open.TryPop(out PdfItem? item))
        {
            if (item is PdfDictionary d) { if (found.Add(d)) foreach (PdfItem? i in d.Elements.Values) open.Push(i); }
            else if (item is PdfArray a) foreach (PdfItem i in a.Elements) open.Push(i);
        }
        return [.. found];
    }

    /// <summary>"ABCDEF+Arial" tells other programs that the font is not complete, so that they do not type with it.</summary>
    private static void MarkAsPart(PdfDictionary font, byte[] program)
    {
        string tag = $"/{PdfFontEmbedder.Tag(program)}+";
        foreach (var (d, key) in new[] { (font, "/BaseFont"), (Descendant(font), "/BaseFont"), (Get<PdfDictionary>(Descendant(font) ?? font, "/FontDescriptor"), "/FontName") })
            if (d is not null && d.Elements.GetName(key) is { Length: > 1 } n && !(n.Length > 8 && n[7] == '+')) d.Elements.SetName(key, tag + n.TrimStart('/'));
    }

    /// <summary>The font with only the letters of a text, and a table that knows only those. The whole font when that is not possible.</summary>
    internal static byte[] ForText(byte[] font, string? text)
    {
        try
        {
            if (text is null || text.Any(char.IsSurrogate)) return font;
            List<Dictionary<int, int>> tables = CodeTables(SingleByteFont.Read(font).GetValueOrDefault("cmap"));
            var codes = new SortedDictionary<int, int>();
            foreach (char c in text.Concat(Enumerable.Range(32, 95).Select(c => (char)c)).Distinct()) // digits and Latin letters may be filled in later, as in "page 3 of 7"
                foreach (Dictionary<int, int> t in tables)
                    if (t.TryGetValue(c, out int g) && g != 0) { codes[c] = g; break; }
            return codes.Count > 0 && Cut(font, codes.Values, keepNames: true, SingleByteFont.CodeTable([.. codes.Select(k => (k.Key, k.Value))], 1, 0)) is { } small ? small : font;
        }
        catch (Exception ex) { AppLogger.Warn("Fonts", "The whole font is used", ex.Message); return font; }
    }

    // ---- What is used ---------------------------------------------------------------------------------------------------------

    /// <summary>Reads every content stream of the file: pages, forms, patterns, drawn letters and the looks of notes and fields.</summary>
    private static Dictionary<PdfDictionary, FontUse> FindCodes(PdfDictionary[] all, CancellationToken ct)
    {
        var used = new Dictionary<PdfDictionary, FontUse>(ReferenceEqualityComparer.Instance);
        foreach (PdfDictionary d in all)
        {
            ct.ThrowIfCancellationRequested();
            if (d.Elements.GetName("/Type") == "/Page") Read(PageContent(d), Inherited(d, "/Resources"), used);
            else if (d.Stream is not null && (d.Elements.GetName("/Subtype") == "/Form" || d.Elements.GetInteger("/PatternType") == 1)) Read(Data(d) ?? throw new CannotTellException("a form cannot be read"), Get<PdfDictionary>(d, "/Resources"), used);
            else if (Get<PdfDictionary>(d, "/CharProcs") is { } letters)
                foreach (string name in letters.Elements.Keys)
                    if (Get<PdfDictionary>(letters, name) is { } letter) Read(Data(letter) ?? throw new CannotTellException("a drawn letter cannot be read"), Get<PdfDictionary>(d, "/Resources"), used);
            // A font set through a graphics state is rare; its codes are not followed
            if (d.Elements.GetName("/Type") == "/ExtGState" && d.Elements.ContainsKey("/Font")) throw new CannotTellException("a font is set by a graphics state");
        }
        return used;
    }

    private static byte[] PageContent(PdfDictionary page)
    {
        PdfItem? c = page.Elements["/Contents"];
        if (c is PdfReference r) c = r.Value;
        if (c is PdfDictionary one) return Data(one) ?? throw new CannotTellException("a page cannot be read");
        if (c is not PdfArray many) return [];
        using var ms = new MemoryStream();
        foreach (PdfItem i in many.Elements)
        {
            if ((i is PdfReference ir ? ir.Value : i) is not PdfDictionary part) continue;
            ms.Write(Data(part) ?? throw new CannotTellException("a page cannot be read"));
            ms.WriteByte((byte)'\n');
        }
        return ms.ToArray();
    }

    private static PdfDictionary? Inherited(PdfDictionary page, string key)
    {
        PdfDictionary? d = page;
        for (int i = 0; d is not null && i < 64; i++, d = Get<PdfDictionary>(d, "/Parent"))
            if (Get<PdfDictionary>(d, key) is { } found) return found;
        return null;
    }

    private static void Read(byte[] s, PdfDictionary? resources, Dictionary<PdfDictionary, FontUse> used)
    {
        PdfDictionary? fonts = resources is null ? null : Get<PdfDictionary>(resources, "/Font");
        PdfDictionary? font = null;
        var saved = new Stack<PdfDictionary?>();
        string name = "";
        var texts = new List<byte[]>();
        int i = 0;
        while (i < s.Length)
        {
            byte b = s[i];
            if (IsSpace(b) || b is (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)')') { i++; continue; }
            if (b == '%') { while (i < s.Length && s[i] is not ((byte)'\n' or (byte)'\r')) i++; continue; }
            if (b == '(') { texts.Add(Literal(s, ref i)); continue; }
            if (b == '<')
            {
                if (i + 1 < s.Length && s[i + 1] == '<') { i += 2; continue; }
                texts.Add(Hex(s, ref i));
                continue;
            }
            if (b == '>') { i++; continue; }
            int from = i++;
            while (i < s.Length && !IsSpace(s[i]) && s[i] is not ((byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'/' or (byte)'%' or (byte)'{' or (byte)'}')) i++;
            if (b == '/') { name = Encoding.Latin1.GetString(s, from, i - from); continue; }
            if (b is (byte)'-' or (byte)'+' or (byte)'.' || char.IsAsciiDigit((char)b)) continue;
            string op = Encoding.Latin1.GetString(s, from, i - from);
            switch (op)
            {
                case "q": saved.Push(font); break;
                case "Q": if (saved.Count > 0) font = saved.Pop(); break;
                case "Tf":
                    font = fonts is null ? null : Get<PdfDictionary>(fonts, name) ?? Get<PdfDictionary>(fonts, Plain(name));
                    if (font is null) throw new CannotTellException("a font name leads nowhere");
                    break;
                case "Tj" or "TJ" or "'" or "\"":
                    if (texts.Count == 0) break;
                    if (font is null) throw new CannotTellException("text without a font");
                    if (!used.TryGetValue(font, out FontUse? use)) used[font] = use = new FontUse();
                    bool two = font.Elements.GetName("/Subtype") == "/Type0";
                    foreach (byte[] t in texts)
                        if (two) for (int k = 0; k < t.Length; k += 2) use.Codes.Add(t[k] << 8 | (k + 1 < t.Length ? t[k + 1] : 0));
                        else foreach (byte c in t) use.Codes.Add(c);
                    break;
                case "BI": i = AfterPicture(s, i); break;
            }
            texts.Clear();
        }
    }

    /// <summary>Past a picture that stands in the content itself. Its end is the first " EI " after which readable text follows.</summary>
    private static int AfterPicture(byte[] s, int i)
    {
        int at = s.AsSpan(i).IndexOf("ID"u8);
        if (at < 0) return s.Length;
        for (i += at + 3; i + 2 < s.Length; i++)
        {
            if (s[i] != 'E' || s[i + 1] != 'I' || !IsSpace(s[i - 1]) || !(i + 2 >= s.Length || IsSpace(s[i + 2]))) continue;
            ReadOnlySpan<byte> next = s.AsSpan(i + 2, Math.Min(24, s.Length - i - 2));
            bool readable = true;
            foreach (byte b in next) if (b > 126 || b < 32 && !IsSpace(b)) readable = false;
            if (readable) return i + 2;
        }
        return s.Length;
    }

    private static bool IsSpace(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;

    private static string Plain(string name)
    {
        if (!name.Contains('#')) return name;
        var sb = new StringBuilder();
        for (int i = 0; i < name.Length; i++)
            if (name[i] == '#' && i + 2 < name.Length && Uri.IsHexDigit(name[i + 1]) && Uri.IsHexDigit(name[i + 2])) { sb.Append((char)Convert.ToInt32(name.Substring(i + 1, 2), 16)); i += 2; }
            else sb.Append(name[i]);
        return sb.ToString();
    }

    private static byte[] Literal(byte[] s, ref int i)
    {
        var o = new List<byte>();
        int depth = 1;
        for (i++; i < s.Length; i++)
        {
            byte b = s[i];
            if (b == '(') depth++;
            else if (b == ')' && --depth == 0) { i++; break; }
            else if (b == '\r') { if (i + 1 < s.Length && s[i + 1] == '\n') i++; b = (byte)'\n'; }
            else if (b == '\\' && i + 1 < s.Length)
            {
                b = s[++i];
                if (b is >= (byte)'0' and <= (byte)'7')
                {
                    int v = b - '0';
                    for (int k = 0; k < 2 && i + 1 < s.Length && s[i + 1] is >= (byte)'0' and <= (byte)'7'; k++) v = v * 8 + s[++i] - '0';
                    o.Add((byte)v);
                    continue;
                }
                if (b == '\r') { if (i + 1 < s.Length && s[i + 1] == '\n') i++; continue; }
                if (b == '\n') continue;
                b = b switch { (byte)'n' => 10, (byte)'r' => 13, (byte)'t' => 9, (byte)'b' => 8, (byte)'f' => 12, _ => b };
            }
            o.Add(b);
        }
        return [.. o];
    }

    private static byte[] Hex(byte[] s, ref int i)
    {
        var o = new List<byte>();
        int half = -1;
        for (i++; i < s.Length && s[i] != '>'; i++)
        {
            if (!Uri.IsHexDigit((char)s[i])) continue;
            int v = Convert.ToInt32(((char)s[i]).ToString(), 16);
            if (half < 0) half = v; else { o.Add((byte)(half << 4 | v)); half = -1; }
        }
        if (half >= 0) o.Add((byte)(half << 4));
        i++;
        return [.. o];
    }

    /// <summary>Fonts with which fields are filled in later must keep all letters.</summary>
    private static HashSet<PdfDictionary> FieldFonts(PdfDocument doc)
    {
        var set = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        if (Get<PdfDictionary>(doc.Internals.Catalog, "/AcroForm") is { } form && Get<PdfDictionary>(form, "/DR") is { } dr && Get<PdfDictionary>(dr, "/Font") is { } fonts)
            foreach (string k in fonts.Elements.Keys)
                if (Get<PdfDictionary>(fonts, k) is { } f) set.Add(f);
        return set;
    }

    // ---- From codes to letters of the font -----------------------------------------------------------------------------------

    /// <summary>All letters the codes may lead to. Too many is harmless. Null: cannot be told.</summary>
    private static HashSet<int>? Glyphs(PdfDictionary font, PdfDictionary holder, PdfDictionary file, HashSet<int> codes)
    {
        var glyphs = new HashSet<int> { 0 };
        if (holder != font)
        {
            if (font.Elements.GetName("/Encoding") is not ("/Identity-H" or "/Identity-V")) return null;
            byte[]? map = Get<PdfDictionary>(holder, "/CIDToGIDMap") is { } m ? Data(m) : null;
            if (map is null && holder.Elements.ContainsKey("/CIDToGIDMap") && holder.Elements.GetName("/CIDToGIDMap") != "/Identity") return null;
            foreach (int c in codes) glyphs.Add(map is null ? c : c * 2 + 1 < map.Length ? map[c * 2] << 8 | map[c * 2 + 1] : 0);
            return glyphs;
        }
        if (font.Elements.GetName("/Subtype") != "/TrueType" || Data(file) is not { } program) return null;

        var tables = SingleByteFont.Read(program);
        var names = PostNames(tables.GetValueOrDefault("post"));
        var differences = new Dictionary<int, string>();
        if (Get<PdfDictionary>(font, "/Encoding") is { } enc && Get<PdfArray>(enc, "/Differences") is { } list)
        {
            int at = 0;
            foreach (PdfItem i in list.Elements)
                if (i is PdfInteger n) at = n.Value;
                else if (i is PdfName g) differences[at++] = g.Value.TrimStart('/');
        }
        Encoding win = CodePagesEncodingProvider.Instance.GetEncoding(1252)!, mac = CodePagesEncodingProvider.Instance.GetEncoding(10000)!;
        var subtables = CodeTables(tables.GetValueOrDefault("cmap"));
        foreach (int c in codes)
        {
            var wanted = new HashSet<int> { c, 0xF000 + c, 0xF100 + c, 0xF200 + c };
            byte[] one = [(byte)c];
            var letters = new HashSet<string> { win.GetString(one), mac.GetString(one) };
            if (differences.TryGetValue(c, out string? name))
            {
                if (names.TryGetValue(name, out int byName)) glyphs.Add(byName);
                if (PdfFontEmbedder.OfGlyph(name) is { } letter) letters.Add(letter);
                else if (byName == 0) return null;
            }
            foreach (string l in letters)
            {
                if (l.Length == 0) continue;
                wanted.Add(char.ConvertToUtf32(l, 0));
                if (mac.GetBytes(l) is [var back]) wanted.Add(back);
            }
            foreach (Dictionary<int, int> t in subtables)
                foreach (int w in wanted)
                    if (t.TryGetValue(w, out int g)) glyphs.Add(g);
            if (subtables.Count == 0) glyphs.Add(c);
        }
        return glyphs;
    }

    private static Dictionary<string, int> PostNames(byte[]? post)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        if (post is null || post.Length < 34 || BinaryPrimitives.ReadUInt32BigEndian(post) != 0x00020000) return map;
        int n = U16(post, 32), at = 34 + n * 2;
        var own = new List<string>();
        while (at < post.Length && at + 1 + post[at] <= post.Length) { own.Add(Encoding.Latin1.GetString(post, at + 1, post[at])); at += 1 + post[at]; }
        for (int g = 0; g < n && 34 + g * 2 + 1 < post.Length; g++)
            if (U16(post, 34 + g * 2) - 258 is >= 0 and var k && k < own.Count) map.TryAdd(own[k], g);
        return map; // the 258 standard names all have a Unicode value and are found through that
    }

    private static int U16(byte[] b, int at) => at >= 0 && at + 1 < b.Length ? b[at] << 8 | b[at + 1] : 0;

    private static List<Dictionary<int, int>> CodeTables(byte[]? cmap)
    {
        var list = new List<Dictionary<int, int>>();
        if (cmap is null) return list;
        for (int i = 0, n = U16(cmap, 2); i < n; i++)
        {
            int o = (int)BinaryPrimitives.ReadUInt32BigEndian(cmap.AsSpan(4 + i * 8 + 4));
            var map = new Dictionary<int, int>();
            switch (U16(cmap, o))
            {
                case 0:
                    for (int c = 0; c < 256 && o + 6 + c < cmap.Length; c++) map[c] = cmap[o + 6 + c];
                    break;
                case 4:
                    int seg = U16(cmap, o + 6) / 2, ends = o + 14, starts = ends + seg * 2 + 2, deltas = starts + seg * 2, ranges = deltas + seg * 2;
                    for (int k = 0; k < seg; k++)
                        for (int c = U16(cmap, starts + k * 2), end = U16(cmap, ends + k * 2), r = U16(cmap, ranges + k * 2); c <= end && c != 0xFFFF; c++)
                        {
                            int g = r == 0 ? c : U16(cmap, ranges + k * 2 + r + (c - U16(cmap, starts + k * 2)) * 2);
                            if (g != 0 || r == 0) map[c] = g + U16(cmap, deltas + k * 2) & 0xFFFF;
                        }
                    break;
                case 6:
                    for (int c = 0, first = U16(cmap, o + 6), count = U16(cmap, o + 8); c < count; c++) map[first + c] = U16(cmap, o + 10 + c * 2);
                    break;
                case 12:
                    int groups = (int)BinaryPrimitives.ReadUInt32BigEndian(cmap.AsSpan(o + 12));
                    for (int k = 0; k < groups && o + 28 + k * 12 <= cmap.Length; k++)
                    {
                        ReadOnlySpan<byte> g = cmap.AsSpan(o + 16 + k * 12);
                        uint from = BinaryPrimitives.ReadUInt32BigEndian(g), to = BinaryPrimitives.ReadUInt32BigEndian(g[4..]), glyph = BinaryPrimitives.ReadUInt32BigEndian(g[8..]);
                        for (uint c = from; c <= to && c - from < 70_000; c++) map[(int)c] = (int)(glyph + c - from);
                    }
                    break;
                default: throw new CannotTellException("an unusual table of letters");
            }
            list.Add(map);
        }
        return list;
    }

    // ---- The font itself -----------------------------------------------------------------------------------------------------

    /// <summary>Keeps the numbers of all letters and empties those not wanted. Null when the font is not plain TrueType.</summary>
    internal static byte[]? Cut(byte[] font, IEnumerable<int> wanted, bool keepNames, byte[]? codeTable = null)
    {
        if (font.Length < 100 || BinaryPrimitives.ReadUInt32BigEndian(font) is not (0x00010000 or 0x74727565)) return null;
        var t = SingleByteFont.Read(font);
        foreach (string needed in new[] { "head", "hhea", "hmtx", "maxp", "loca", "glyf" }) if (!t.ContainsKey(needed)) return null;
        byte[] loca = t["loca"], glyf = t["glyf"], hmtx = t["hmtx"];
        int count = U16(t["maxp"], 4), metrics = U16(t["hhea"], 34);
        bool wide = U16(t["head"], 50) != 0;
        if (loca.Length < (count + 1) * (wide ? 4 : 2) || hmtx.Length < metrics * 4) return null;
        long At(int g) => wide ? BinaryPrimitives.ReadUInt32BigEndian(loca.AsSpan(g * 4)) : 2L * U16(loca, g * 2);

        // Letters built from others need those too
        var keep = new HashSet<int>();
        var open = new Stack<int>(wanted.Append(0).Where(g => g >= 0 && g < count));
        while (open.TryPop(out int g))
        {
            if (!keep.Add(g)) continue;
            long from = At(g), to = At(g + 1);
            if (to <= from || to > glyf.Length || to - from < 10 || (short)U16(glyf, (int)from) >= 0) continue;
            for (int p = (int)from + 10, flags = 0x20; (flags & 0x20) != 0 && p + 4 <= to;)
            {
                flags = U16(glyf, p);
                if (U16(glyf, p + 2) is var part && part < count) open.Push(part);
                p += 4 + ((flags & 1) != 0 ? 4 : 2) + ((flags & 8) != 0 ? 2 : (flags & 0x40) != 0 ? 4 : (flags & 0x80) != 0 ? 8 : 0);
            }
        }

        using var shapes = new MemoryStream();
        var places = new byte[(count + 1) * 4];
        for (int g = 0; g < count; g++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(places.AsSpan(g * 4), (uint)shapes.Position);
            long from = At(g), to = At(g + 1);
            if (keep.Contains(g) && to > from && to <= glyf.Length)
            {
                shapes.Write(glyf, (int)from, (int)(to - from));
                while (shapes.Length % 4 != 0) shapes.WriteByte(0);
            }
            else if (g < metrics && !keep.Contains(g) && g != metrics - 1) hmtx.AsSpan(g * 4, 4).Clear();
        }
        BinaryPrimitives.WriteUInt32BigEndian(places.AsSpan(count * 4), (uint)shapes.Position);
        BinaryPrimitives.WriteInt16BigEndian(t["head"].AsSpan(50), 1);
        t["loca"] = places;
        t["glyf"] = shapes.ToArray();
        if (codeTable is not null) t["cmap"] = codeTable;
        // A font that goes into a document keeps what it is called. Without that nobody can tell later what the text is written in
        if (codeTable is null || t.GetValueOrDefault("name") is not { } names || ShortNames(names) is not { } called) t.Remove("name");
        else t["name"] = called;
        string[] tables = keepNames ? ["OS/2", "cmap", "cvt ", "fpgm", "glyf", "head", "hhea", "hmtx", "loca", "maxp", "name", "post", "prep"] : ["cvt ", "fpgm", "glyf", "head", "hhea", "hmtx", "loca", "maxp", "prep"];
        return SingleByteFont.Join([.. tables.Where(t.ContainsKey).Select(n => (n, t[n]))]);
    }

    /// <summary>Family, style, full and technical name in English. The rest of that table is licence text and translations.</summary>
    private static byte[]? ShortNames(byte[] table)
    {
        if (table.Length < 6) return null;
        int count = U16(table, 2), texts = U16(table, 4);
        var kept = new List<(int Id, byte[] Text)>();
        for (int i = 0; i < count && 18 + i * 12 <= table.Length; i++)
        {
            int at = 6 + i * 12, id = U16(table, at + 6), length = U16(table, at + 8), from = texts + U16(table, at + 10);
            if (U16(table, at) == 3 && U16(table, at + 2) == 1 && U16(table, at + 4) == 0x409 && id is (1 or 2 or 4) && from + length <= table.Length) kept.Add((id, table[from..(from + length)]));
        }
        string Said(int id) => Encoding.BigEndianUnicode.GetString(kept.Find(k => k.Id == id).Text ?? []);
        if (Said(1).Length == 0) return null;
        // The technical name is made from the others. Some fonts have an odd one, such as GoudyOldStyleT-Bold, by which Windows does not know them
        string style = Said(2).Replace(" ", "");
        kept.Add((6, Encoding.BigEndianUnicode.GetBytes(Said(1).Replace(" ", "") + (style is "" or "Regular" ? "" : "-" + style))));
        var result = new byte[6 + kept.Count * 12 + kept.Sum(k => k.Text.Length)];
        void Put(int at, int value) => BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(at), (ushort)value);
        int start = 6 + kept.Count * 12, offset = 0;
        Put(2, kept.Count); Put(4, start);
        for (int i = 0; i < kept.Count; i++)
        {
            int[] record = [3, 1, 0x409, kept[i].Id, kept[i].Text.Length, offset];
            for (int r = 0; r < 6; r++) Put(6 + i * 12 + r * 2, record[r]);
            kept[i].Text.CopyTo(result, start + offset);
            offset += kept[i].Text.Length;
        }
        return result;
    }

    /// <summary>What two copies of a font must share before their letters can be put together.</summary>
    private static string Kind(byte[] font)
    {
        var t = SingleByteFont.Read(font);
        using var ms = new MemoryStream();
        foreach (string n in new[] { "cvt ", "fpgm", "prep" }) { ms.Write(t.GetValueOrDefault(n) ?? []); ms.WriteByte(1); }
        ms.Write(t["maxp"], 4, 2); // the number of letters
        ms.Write(t["head"], 16, 4); // flags and units
        ms.Write(t["hhea"], 4, 6);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ms.ToArray()));
    }

    /// <summary>One font with the letters of two cut copies. Null when a letter that both have differs.</summary>
    private static byte[]? Join(byte[] one, byte[] two)
    {
        var a = SingleByteFont.Read(one);
        var b = SingleByteFont.Read(two);
        int count = U16(a["maxp"], 4), ma = U16(a["hhea"], 34), mb = U16(b["hhea"], 34);
        static ReadOnlySpan<byte> Shape(Dictionary<string, byte[]> t, int g)
        {
            int from = (int)BinaryPrimitives.ReadUInt32BigEndian(t["loca"].AsSpan(g * 4)), to = (int)BinaryPrimitives.ReadUInt32BigEndian(t["loca"].AsSpan(g * 4 + 4));
            return t["glyf"].AsSpan(from, to - from);
        }
        static (int, int) Metric(byte[] hmtx, int metrics, int g) => g < metrics ? (U16(hmtx, g * 4), U16(hmtx, g * 4 + 2)) : (U16(hmtx, (metrics - 1) * 4), U16(hmtx, metrics * 4 + (g - metrics) * 2));

        using var shapes = new MemoryStream();
        byte[] places = new byte[(count + 1) * 4], metric = new byte[count * 4];
        for (int g = 0; g < count; g++)
        {
            ReadOnlySpan<byte> x = Shape(a, g), y = Shape(b, g);
            if (x.Length > 0 && y.Length > 0 && !x.SequenceEqual(y)) return null;
            (int width, int side) = Metric(a["hmtx"], ma, g);
            var other = Metric(b["hmtx"], mb, g);
            if (x.Length > 0 && y.Length > 0 && (width, side) != other) return null;
            if (x.Length == 0 && (y.Length > 0 || width == 0)) (width, side) = other;
            BinaryPrimitives.WriteUInt32BigEndian(places.AsSpan(g * 4), (uint)shapes.Position);
            shapes.Write(x.Length > 0 ? x : y);
            BinaryPrimitives.WriteUInt16BigEndian(metric.AsSpan(g * 4), (ushort)width);
            BinaryPrimitives.WriteUInt16BigEndian(metric.AsSpan(g * 4 + 2), (ushort)side);
        }
        BinaryPrimitives.WriteUInt32BigEndian(places.AsSpan(count * 4), (uint)shapes.Position);
        for (int i = 6; i + 1 < Math.Min(a["maxp"].Length, b["maxp"].Length); i += 2) BinaryPrimitives.WriteUInt16BigEndian(a["maxp"].AsSpan(i), (ushort)Math.Max(U16(a["maxp"], i), U16(b["maxp"], i)));
        BinaryPrimitives.WriteUInt16BigEndian(a["hhea"].AsSpan(34), (ushort)count);
        (a["loca"], a["glyf"], a["hmtx"]) = (places, shapes.ToArray(), metric);
        return SingleByteFont.Join([.. a.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => (k.Key, k.Value))]);
    }

    /// <summary>Without the empty places after the last letter in use. Only for fonts whose letters are called by number.</summary>
    private static byte[] Shortened(byte[] font)
    {
        var t = SingleByteFont.Read(font);
        int count = U16(t["maxp"], 4), metrics = U16(t["hhea"], 34), last = count - 1;
        long At(int g) => BinaryPrimitives.ReadUInt32BigEndian(t["loca"].AsSpan(g * 4));
        int Width(int g) => g < metrics ? U16(t["hmtx"], g * 4) : 0;
        while (last > 0 && At(last) == At(last + 1) && (Width(last) == 0 || last == metrics - 1)) last--;
        int now = last + 1;
        if (now >= count) return font;
        BinaryPrimitives.WriteUInt16BigEndian(t["maxp"].AsSpan(4), (ushort)now);
        t["loca"] = t["loca"][..((now + 1) * 4)];
        if (metrics >= now) { BinaryPrimitives.WriteUInt16BigEndian(t["hhea"].AsSpan(34), (ushort)now); t["hmtx"] = t["hmtx"][..(now * 4)]; }
        else t["hmtx"] = t["hmtx"][..(metrics * 4 + (now - metrics) * 2)];
        return SingleByteFont.Join([.. t.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => (k.Key, k.Value))]);
    }

    // ---- Proof ---------------------------------------------------------------------------------------------------------------

    /// <summary>Draws every page of both files. Null: no pixel and no letter differs.</summary>
    internal static string? Difference(byte[] before, byte[] after, CancellationToken ct)
    {
        using PdfEngine a = PdfEngine.OpenBytes(before, "a.pdf", "a.pdf"), b = PdfEngine.OpenBytes(after, "b.pdf", "b.pdf");
        if (a.PageCount != b.PageCount) return "the number of pages changed";
        for (int p = 0; p < a.PageCount; p++)
        {
            ct.ThrowIfCancellationRequested();
            PdfPageSize s = a.PageSizes[p];
            double scale = Math.Min(1.0, 1400 / Math.Max(s.WidthPt, s.HeightPt));
            int w = Math.Max(16, (int)(s.WidthPt * scale)), h = Math.Max(16, (int)(s.HeightPt * scale));
            if (!Pixels(a, p, w, h).AsSpan().SequenceEqual(Pixels(b, p, w, h))) return $"page {p + 1} would look different";
            if (a.GetPageText(p) != b.GetPageText(p)) return $"the text of page {p + 1} would change";
        }
        return null;
    }

    private static byte[] Pixels(PdfEngine e, int page, int w, int h)
    {
        var bmp = e.RenderPage(page, w, h, rotationSteps: 0, dpi: 72, forPrint: true, lcdText: false);
        int stride = (bmp.PixelWidth * bmp.Format.BitsPerPixel + 7) / 8;
        var px = new byte[stride * bmp.PixelHeight];
        bmp.CopyPixels(px, stride, 0);
        return px;
    }

    // ---- Small helpers -------------------------------------------------------------------------------------------------------

    private static T? Get<T>(PdfDictionary d, string key) where T : PdfItem => (d.Elements[key] is PdfReference r ? r.Value : d.Elements[key]) as T;

    private static PdfDictionary? Descendant(PdfDictionary font)
        => Get<PdfArray>(font, "/DescendantFonts") is { Elements.Count: > 0 } kids ? (kids.Elements[0] is PdfReference r ? r.Value : kids.Elements[0]) as PdfDictionary : null;

    private static byte[]? Data(PdfDictionary d) => PdfOperations.TryDecodeStream(d);

    private static byte[] Zip(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(data);
        return ms.ToArray();
    }
}
