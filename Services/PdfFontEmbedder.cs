using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace KoraKagaz;

/// <summary>
/// Puts fonts that a PDF only names (Helvetica, Times, ...) into the file, taken from the fonts of this PC. An archive copy must not depend on
/// which fonts the reader's computer has. The letters keep the exact widths the document uses, so nothing on the page moves.
/// </summary>
internal static class PdfFontEmbedder
{
    /// <summary>Embeds what can be embedded and returns the names of fonts that could not.</summary>
    /// <param name="used">All characters that occur in the document.</param>
    public static List<string> EmbedMissingFonts(PdfDocument doc, IReadOnlySet<int> used)
    {
        foreach (PdfDictionary font in Fonts(doc).Where(IsMissing).ToList())
        {
            try { TryEmbed(doc, font, used); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException or InvalidOperationException or UnauthorizedAccessException)
            { AppLogger.Warn("Archive", $"Font not embedded: {NameOf(font)}", ex.Message); }
        }
        return MissingFonts(doc);
    }

    public static List<string> MissingFonts(PdfDocument doc) => [.. Fonts(doc).Where(IsMissing).Select(NameOf).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>All fonts in the file, including those written directly into a resource list.</summary>
    private static List<PdfDictionary> Fonts(PdfDocument doc)
    {
        var found = new List<PdfDictionary>();
        var seen = new HashSet<PdfItem>(ReferenceEqualityComparer.Instance);
        var work = new Stack<PdfItem>(doc.Internals.GetAllObjects());
        while (work.TryPop(out PdfItem? item))
        {
            if (item is PdfReference || !seen.Add(item)) continue; // everything referred to is in the list already
            if (item is PdfArray list) foreach (PdfItem v in list.Elements) work.Push(v);
            if (item is not PdfDictionary d) continue;
            if (d.Elements.GetName("/Subtype") is "/Type1" or "/MMType1" or "/TrueType" or "/Type0" && d.Elements.ContainsKey("/BaseFont")) found.Add(d);
            foreach (PdfItem? v in d.Elements.Values) if (v is not null) work.Push(v);
        }
        return found;
    }

    private static T? Get<T>(PdfDictionary d, string key) where T : PdfItem => (d.Elements[key] is PdfReference r ? r.Value : d.Elements[key]) as T;

    private static string NameOf(PdfDictionary font)
    {
        string n = font.Elements.GetName("/BaseFont").TrimStart('/');
        return n.Length > 7 && n[6] == '+' ? n[7..] : n;
    }

    private static bool IsMissing(PdfDictionary font)
    {
        PdfDictionary? holder = font;
        if (font.Elements.GetName("/Subtype") == "/Type0")
        {
            if (Get<PdfArray>(font, "/DescendantFonts") is not { Elements.Count: > 0 } kids) return true;
            holder = (kids.Elements[0] is PdfReference r ? r.Value : kids.Elements[0]) as PdfDictionary;
        }
        return holder is null || Get<PdfDictionary>(holder, "/FontDescriptor") is not { } d
            || !(d.Elements.ContainsKey("/FontFile") || d.Elements.ContainsKey("/FontFile2") || d.Elements.ContainsKey("/FontFile3"));
    }

    private static void TryEmbed(PdfDocument doc, PdfDictionary font, IReadOnlySet<int> used)
    {
        if (font.Elements.GetName("/Subtype") == "/Type0") { TryEmbedByNumber(doc, font, used); return; }
        string name = NameOf(font);
        PdfDictionary? old = Get<PdfDictionary>(font, "/FontDescriptor");
        GlyphTypeface? face = FindFace(name, old?.Elements.GetInteger("/Flags") ?? 0, out bool pictures);
        if (face is null) return;

        string?[] letters = Letters(font, name);
        var glyphs = new SortedDictionary<int, ushort>();
        for (int code = 0; code < 256; code++)
        {
            int c = letters[code] is { Length: > 0 } s ? char.ConvertToUtf32(s, 0) : pictures ? 0xF000 + code : -1;
            if (c >= 0 && face.CharacterToGlyphMap.TryGetValue(c, out ushort g)) glyphs[code] = g;
        }
        if (glyphs.Count == 0) return;

        PdfArray? oldWidths = Get<PdfArray>(font, "/Widths");
        int oldFirst = font.Elements.GetInteger("/FirstChar");
        var widths = new Dictionary<int, double>();
        foreach (var (code, g) in glyphs)
        {
            double w = oldWidths is not null && code >= oldFirst && code - oldFirst < oldWidths.Elements.Count ? oldWidths.Elements.GetReal(code - oldFirst) : 0;
            widths[code] = w > 0 ? w : Math.Round(face.AdvanceWidths[g] * 1000);
        }

        byte[] program = SingleByteFont.Build(face, glyphs, widths);
        var file = new PdfDictionary(doc);
        file.CreateStream(program);
        file.Elements.SetInteger("/Length1", program.Length);
        file.Stream.Zip();
        doc.Internals.AddObject(file);

        string fresh = $"/{Tag(program)}+{name}";
        var desc = new PdfDictionary(doc);
        desc.Elements.SetName("/Type", "/FontDescriptor");
        desc.Elements.SetName("/FontName", fresh);
        desc.Elements.SetInteger("/Flags", 4 | (face.Style != FontStyles.Normal ? 64 : 0)); // 4: the font brings its own code table
        desc.Elements["/FontBBox"] = new PdfArray(doc, new PdfInteger(-700), new PdfInteger(-350), new PdfInteger(2100), new PdfInteger(1100));
        desc.Elements.SetInteger("/ItalicAngle", face.Style != FontStyles.Normal ? -12 : 0);
        desc.Elements.SetInteger("/Ascent", (int)Math.Round(face.Baseline * 1000));
        desc.Elements.SetInteger("/Descent", -(int)Math.Round((face.Height - face.Baseline) * 1000));
        desc.Elements.SetInteger("/CapHeight", (int)Math.Round(face.CapsHeight * 1000));
        desc.Elements.SetInteger("/StemV", face.Weight.ToOpenTypeWeight() >= 600 ? 140 : 80);
        desc.Elements["/FontFile2"] = file.Reference!;
        doc.Internals.AddObject(desc);

        var toUnicode = new PdfDictionary(doc);
        toUnicode.CreateStream(Encoding.ASCII.GetBytes(UnicodeMap(glyphs.Keys.Where(k => letters[k] is not null).Select(k => (k, letters[k]!)))));
        doc.Internals.AddObject(toUnicode);

        int first = glyphs.Keys.First(), last = glyphs.Keys.Last();
        var row = new PdfArray(doc);
        for (int code = first; code <= last; code++) row.Elements.Add(new PdfReal(widths.GetValueOrDefault(code)));
        font.Elements.SetName("/Subtype", "/TrueType");
        font.Elements.SetName("/BaseFont", fresh);
        font.Elements.SetInteger("/FirstChar", first);
        font.Elements.SetInteger("/LastChar", last);
        font.Elements["/Widths"] = row;
        font.Elements["/FontDescriptor"] = desc.Reference!;
        font.Elements["/ToUnicode"] = toUnicode.Reference!;
        font.Elements.Remove("/Encoding"); // the code table inside the font replaces it
    }

    /// <summary>
    /// A Type0 font addresses letters by numbers that only the missing font explains. If the document lists which character each number stands for,
    /// the font of the same name on this PC can take over, with a table that leads from those numbers to its letters.
    /// </summary>
    private static void TryEmbedByNumber(PdfDocument doc, PdfDictionary font, IReadOnlySet<int> used)
    {
        if (font.Elements.GetName("/Encoding") != "/Identity-H" || Get<PdfArray>(font, "/DescendantFonts") is not { Elements.Count: > 0 } kids
            || (kids.Elements[0] is PdfReference kr ? kr.Value : kids.Elements[0]) is not PdfDictionary cid || cid.Elements.GetName("/Subtype") != "/CIDFontType2"
            || Get<PdfDictionary>(font, "/ToUnicode")?.Stream?.UnfilteredValue is not { } table) return;
        PdfDictionary? old = Get<PdfDictionary>(cid, "/FontDescriptor");
        if (old is null || FindFace(NameOf(font), old.Elements.GetInteger("/Flags"), out _, exactOnly: true) is not { } face) return;
        var wanted = ReadUnicodeMap(Encoding.Latin1.GetString(table)).Where(m => m.Key > 0 && used.Contains(m.Value)).ToList();
        var strange = wanted.Where(m => (m.Value is < 0x7F or > 0x9F) && !face.CharacterToGlyphMap.ContainsKey(m.Value)).Select(m => m.Value).ToList();
        wanted.RemoveAll(m => m.Value is >= 0x7F and <= 0x9F); // control codes, never drawn
        if (wanted.Count == 0 || strange.Count > 0)
        {
            AppLogger.Info("Archive", $"{NameOf(font)}: {strange.Count} character(s) of the document are not in the font of that name on this PC");
            return;
        }

        var toLetter = new byte[(wanted.Max(m => m.Key) + 1) * 2];
        var letters = new HashSet<ushort> { 0 };
        foreach (var (number, character) in wanted)
        {
            ushort g = face.CharacterToGlyphMap[character];
            letters.Add(g);
            BinaryPrimitives.WriteUInt16BigEndian(toLetter.AsSpan(number * 2), g);
        }
        byte[] program = face.ComputeSubset(letters);
        PdfDictionary Store(byte[] data)
        {
            var d = new PdfDictionary(doc);
            d.CreateStream(data);
            d.Stream.Zip();
            doc.Internals.AddObject(d);
            return d;
        }
        PdfDictionary file = Store(program);
        file.Elements.SetInteger("/Length1", program.Length);
        var desc = old.Clone();
        doc.Internals.AddObject(desc);
        string fresh = $"/{Tag(program)}+{NameOf(font)}";
        desc.Elements.SetName("/FontName", fresh);
        desc.Elements["/FontFile2"] = file.Reference!;
        cid.Elements["/FontDescriptor"] = desc.Reference!;
        cid.Elements["/CIDToGIDMap"] = Store(toLetter).Reference!;
        cid.Elements.SetName("/BaseFont", fresh);
        font.Elements.SetName("/BaseFont", fresh);
    }

    /// <summary>Letter number to character from a ToUnicode table. Entries of several characters are left out; they cannot be checked.</summary>
    private static Dictionary<int, int> ReadUnicodeMap(string cmap)
    {
        var map = new Dictionary<int, int>();
        static int Hex(string s) => int.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        foreach (Match block in Regex.Matches(cmap, @"beginbfchar(.*?)endbfchar", RegexOptions.Singleline))
            foreach (Match m in Regex.Matches(block.Groups[1].Value, @"<([0-9A-Fa-f]{4})>\s*<([0-9A-Fa-f]{4})>")) map[Hex(m.Groups[1].Value)] = Hex(m.Groups[2].Value);
        foreach (Match block in Regex.Matches(cmap, @"beginbfrange(.*?)endbfrange", RegexOptions.Singleline))
        {
            // Either <first> <last> <letter> or <first> <last> [<letter> <letter> ...].
            foreach (Match m in Regex.Matches(block.Groups[1].Value, @"<([0-9A-Fa-f]{4})>\s*<([0-9A-Fa-f]{4})>\s*(?:<([0-9A-Fa-f]+)>|\[([^\]]*)\])"))
            {
                int g = Hex(m.Groups[1].Value), last = Hex(m.Groups[2].Value);
                if (m.Groups[3].Length == 4) for (int c = Hex(m.Groups[3].Value); g <= last; g++, c++) map[g] = c;
                foreach (Match u in Regex.Matches(m.Groups[4].Value, @"<([0-9A-Fa-f]+)>")) { if (u.Groups[1].Length == 4) map[g] = Hex(u.Groups[1].Value); g++; }
            }
        }
        return map;
    }

    internal static string Tag(byte[] data) => string.Concat(System.Security.Cryptography.SHA256.HashData(data).Take(6).Select(b => (char)('A' + b % 26)));

    private static string UnicodeMap(IEnumerable<(int Code, string Text)> map)
    {
        var sb = new StringBuilder("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n/CMapName /KK-Unicode def\n/CMapType 2 def\n1 begincodespacerange\n<00> <FF>\nendcodespacerange\n");
        foreach (var part in map.Chunk(100))
        {
            sb.Append(CultureInfo.InvariantCulture, $"{part.Length} beginbfchar\n");
            foreach (var (code, text) in part) sb.Append(CultureInfo.InvariantCulture, $"<{code:X2}> <{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text))}>\n");
            sb.Append("endbfchar\n");
        }
        return sb.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n").ToString();
    }

    /// <summary>The font of that name on this PC, or the one every reader uses in its place: Arial, Times New Roman or Courier New.</summary>
    private static GlyphTypeface? FindFace(string name, int flags, out bool pictures, bool exactOnly = false)
    {
        string n = name.Replace(" ", "", StringComparison.Ordinal);
        bool Has(string part) => n.Contains(part, StringComparison.OrdinalIgnoreCase);
        pictures = n.StartsWith("Symbol", StringComparison.OrdinalIgnoreCase) || Has("Wingdings") || Has("Webdings");
        if (Has("Dingbats")) return Load("Segoe UI Symbol", false, false);
        bool bold = Has("Bold") || Has("Black") || Has("Heavy") || (flags & 0x40000) != 0, italic = Has("Italic") || Has("Oblique") || (flags & 64) != 0;
        string family = n.Split(',', '-')[0];
        if (family.EndsWith("MT", StringComparison.Ordinal)) family = family[..^2];
        if (family.EndsWith("PS", StringComparison.Ordinal)) family = family[..^2];
        if (!Has("Helvetica") && !family.Equals("Times", StringComparison.OrdinalIgnoreCase) && !family.Equals("Courier", StringComparison.OrdinalIgnoreCase)
            && System.Windows.Media.Fonts.SystemFontFamilies.FirstOrDefault(f => f.Source.Replace(" ", "", StringComparison.Ordinal).Equals(family, StringComparison.OrdinalIgnoreCase)) is { } own
            && Load(own.Source, bold, italic) is { } exact) return exact;
        if (pictures || exactOnly) return null;
        return Load(Has("Courier") || (flags & 1) != 0 ? "Courier New" : Has("Times") || Has("Serif") && !Has("Sans") || (flags & 2) != 0 ? "Times New Roman" : "Arial", bold, italic);
    }

    private static GlyphTypeface? Load(string family, bool bold, bool italic)
    {
        var face = new Typeface(new FontFamily(family), italic ? FontStyles.Italic : FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
        if (!face.TryGetGlyphTypeface(out GlyphTypeface g) || !g.FamilyNames.Values.Concat(g.Win32FamilyNames.Values).Contains(family, StringComparer.OrdinalIgnoreCase)) return null;
        return g.EmbeddingRights is FontEmbeddingRight.RestrictedLicense or FontEmbeddingRight.EditableButWithBitmapsOnly or FontEmbeddingRight.PreviewAndPrintButWithBitmapsOnly ? null : g;
    }

    // ---- which letter each code stands for ----

    private static string?[] Letters(PdfDictionary font, string name)
    {
        PdfItem? enc = font.Elements["/Encoding"] is PdfReference r ? r.Value : font.Elements["/Encoding"];
        string table = enc is PdfName plain ? plain.Value : enc is PdfDictionary d ? d.Elements.GetName("/BaseEncoding") : "";
        var map = new string?[256];
        if (name.Contains("Dingbats", StringComparison.OrdinalIgnoreCase)) for (int c = 0; c < 256; c++) map[c] = Dingbat(c);
        else if (!name.StartsWith("Symbol", StringComparison.OrdinalIgnoreCase))
        {
            Encoding page = CodePagesEncodingProvider.Instance.GetEncoding(table == "/MacRomanEncoding" ? 10000 : 1252)!;
            for (int c = 32; c < 256; c++) if (page.GetString([(byte)c]) is [>= ' ' and not '\u007F' and not '\uFFFD'] s && s[0] is < '\u0080' or > '\u009F') map[c] = s;
            if (table.Length == 0) foreach (var (code, text) in s_standard) map[code] = text;
        }
        if (enc is PdfDictionary e && Get<PdfArray>(e, "/Differences") is { } differences)
        {
            int code = 0;
            foreach (PdfItem item in differences.Elements)
            {
                if (item is PdfInteger i) code = i.Value;
                else if (item is PdfName glyph && code is >= 0 and < 256) map[code++] = OfGlyph(glyph.Value.TrimStart('/'));
            }
        }
        return map;
    }

    /// <summary>Where Adobe's own standard table, used when a font names none, differs from Windows text.</summary>
    private static readonly (int Code, string? Text)[] s_standard =
    [
        (0x27, "\u2019"), (0x60, "\u2018"), .. Enumerable.Range(0x80, 0x80).Select(c => (c, (string?)null)),
        (0xA1, "\u00A1"), (0xA2, "\u00A2"), (0xA3, "\u00A3"), (0xA4, "\u2044"), (0xA5, "\u00A5"), (0xA6, "\u0192"), (0xA7, "\u00A7"), (0xA8, "\u00A4"), (0xA9, "'"),
        (0xAA, "\u201C"), (0xAB, "\u00AB"), (0xAC, "\u2039"), (0xAD, "\u203A"), (0xAE, "\uFB01"), (0xAF, "\uFB02"), (0xB1, "\u2013"), (0xB2, "\u2020"), (0xB3, "\u2021"),
        (0xB4, "\u00B7"), (0xB6, "\u00B6"), (0xB7, "\u2022"), (0xB8, "\u201A"), (0xB9, "\u201E"), (0xBA, "\u201D"), (0xBB, "\u00BB"), (0xBC, "\u2026"), (0xBD, "\u2030"),
        (0xBF, "\u00BF"), (0xC1, "`"), (0xC2, "\u00B4"), (0xC3, "\u02C6"), (0xC4, "\u02DC"), (0xC5, "\u00AF"), (0xC6, "\u02D8"), (0xC7, "\u02D9"), (0xC8, "\u00A8"),
        (0xCA, "\u02DA"), (0xCB, "\u00B8"), (0xCD, "\u02DD"), (0xCE, "\u02DB"), (0xCF, "\u02C7"), (0xD0, "\u2014"), (0xE1, "\u00C6"), (0xE3, "\u00AA"), (0xE8, "\u0141"),
        (0xE9, "\u00D8"), (0xEA, "\u0152"), (0xEB, "\u00BA"), (0xF1, "\u00E6"), (0xF5, "\u0131"), (0xF8, "\u0142"), (0xF9, "\u00F8"), (0xFA, "\u0153"), (0xFB, "\u00DF"),
    ];

    private static string? Dingbat(int c) => c switch
    {
        0x20 => " ", 0x25 => "\u260E", 0x2A => "\u261B", 0x2B => "\u261E", 0x48 => "\u2605", 0x6C => "\u25CF", 0x6E => "\u25A0", 0x73 => "\u25B2", 0x74 => "\u25BC", 0x75 => "\u25C6", 0x77 => "\u25D7",
        0xA8 => "\u2663", 0xA9 => "\u2666", 0xAA => "\u2665", 0xAB => "\u2660", >= 0xAC and <= 0xB5 => ((char)(0x2460 + c - 0xAC)).ToString(), 0xD5 => "\u2192", 0xD6 => "\u2194", 0xD7 => "\u2195",
        >= 0x21 and <= 0x7E => ((char)(0x2700 + c - 0x20)).ToString(),
        >= 0xA1 and <= 0xFE and not 0xF0 => ((char)(0x2761 + c - 0xA1)).ToString(),
        _ => null,
    };

    private static readonly Dictionary<string, string> s_glyphNames = BuildGlyphNames();

    private static Dictionary<string, string> BuildGlyphNames()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] ascii = ("space exclam quotedbl numbersign dollar percent ampersand quotesingle parenleft parenright asterisk plus comma hyphen period slash zero one two three four five six seven eight nine " +
            "colon semicolon less equal greater question at").Split(' ');
        for (int i = 0; i < ascii.Length; i++) map[ascii[i]] = ((char)(32 + i)).ToString();
        for (char c = 'A'; c <= 'Z'; c++) { map[c.ToString()] = c.ToString(); map[((char)(c + 32)).ToString()] = ((char)(c + 32)).ToString(); }
        string[] marks = ("bracketleft [ backslash \\ bracketright ] asciicircum ^ underscore _ grave ` braceleft { bar | braceright } asciitilde ~ exclamdown \u00A1 cent \u00A2 sterling \u00A3 currency \u00A4 yen \u00A5 " +
            "brokenbar \u00A6 section \u00A7 dieresis \u00A8 copyright \u00A9 ordfeminine \u00AA guillemotleft \u00AB logicalnot \u00AC registered \u00AE macron \u00AF degree \u00B0 plusminus \u00B1 twosuperior \u00B2 " +
            "threesuperior \u00B3 acute \u00B4 mu \u00B5 paragraph \u00B6 periodcentered \u00B7 cedilla \u00B8 onesuperior \u00B9 ordmasculine \u00BA guillemotright \u00BB onequarter \u00BC onehalf \u00BD threequarters \u00BE " +
            "questiondown \u00BF AE \u00C6 Eth \u00D0 multiply \u00D7 Oslash \u00D8 Thorn \u00DE germandbls \u00DF ae \u00E6 eth \u00F0 divide \u00F7 oslash \u00F8 thorn \u00FE Euro \u20AC quotesinglbase \u201A florin \u0192 " +
            "quotedblbase \u201E ellipsis \u2026 dagger \u2020 daggerdbl \u2021 circumflex \u02C6 perthousand \u2030 guilsinglleft \u2039 OE \u0152 quoteleft \u2018 quoteright \u2019 quotedblleft \u201C quotedblright \u201D " +
            "bullet \u2022 endash \u2013 emdash \u2014 tilde \u02DC trademark \u2122 guilsinglright \u203A oe \u0153 fraction \u2044 fi \uFB01 fl \uFB02 dotlessi \u0131 lslash \u0142 Lslash \u0141 minus \u2212 " +
            "breve \u02D8 dotaccent \u02D9 ring \u02DA hungarumlaut \u02DD ogonek \u02DB caron \u02C7 nbspace \u00A0 rupee \u20B9 indianrupee \u20B9").Split(' ');
        for (int i = 0; i + 1 < marks.Length; i += 2) map[marks[i]] = marks[i + 1];
        foreach (var (accent, sign) in new[] { ("grave", "\u0300"), ("acute", "\u0301"), ("circumflex", "\u0302"), ("tilde", "\u0303"), ("dieresis", "\u0308"), ("ring", "\u030A"), ("cedilla", "\u0327"), ("caron", "\u030C") })
            foreach (char c in "AEIOUYNCSZaeiouyncsz")
                if ((c + sign).Normalize() is { Length: 1 } joined) map[c + accent] = joined;
        return map;
    }

    internal static string? OfGlyph(string glyph)
    {
        if (s_glyphNames.TryGetValue(glyph, out string? s)) return s;
        string hex = glyph.StartsWith("uni", StringComparison.Ordinal) ? glyph[3..] : glyph.StartsWith('u') ? glyph[1..] : "";
        return hex.Length is >= 4 and <= 6 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int c) && c is < 0xD800 or (> 0xDFFF and < 0x110000)
            ? char.ConvertFromUtf32(c) : null;
    }
}

/// <summary>Cuts a TrueType font down to the letters needed and gives it a table that leads from one-byte codes to them.</summary>
internal static class SingleByteFont
{
    public static byte[] Build(GlyphTypeface face, SortedDictionary<int, ushort> glyphs, Dictionary<int, double> widths)
    {
        var tables = Read(face.ComputeSubset([.. glyphs.Values.Append((ushort)0).Distinct()]));
        foreach (string needed in new[] { "head", "hhea", "hmtx", "maxp", "loca", "glyf" })
            if (!tables.ContainsKey(needed)) throw new NotSupportedException($"The font has no {needed} table.");
        // Two codes of different width may share a letter, so every code gets a glyph entry of its own at the end of the font.
        byte[] loca = tables["loca"], glyf = tables["glyf"], hhea = tables["hhea"], hmtx = tables["hmtx"], maxp = tables["maxp"];
        int count = BinaryPrimitives.ReadUInt16BigEndian(maxp.AsSpan(4)), metrics = BinaryPrimitives.ReadUInt16BigEndian(hhea.AsSpan(34)), total = count + glyphs.Count;
        if (total > 65535) throw new NotSupportedException("The font has too many letters.");
        bool wide = BinaryPrimitives.ReadInt16BigEndian(tables["head"].AsSpan(50)) != 0;
        int unitsPerEm = BinaryPrimitives.ReadUInt16BigEndian(tables["head"].AsSpan(18));
        uint At(int g) => wide ? BinaryPrimitives.ReadUInt32BigEndian(loca.AsSpan(g * 4)) : 2u * BinaryPrimitives.ReadUInt16BigEndian(loca.AsSpan(g * 2));
        short Bearing(int g) => BinaryPrimitives.ReadInt16BigEndian(hmtx.AsSpan(g < metrics ? g * 4 + 2 : metrics * 4 + (g - metrics) * 2));
        ushort Advance(int g) => BinaryPrimitives.ReadUInt16BigEndian(hmtx.AsSpan(Math.Min(g, metrics - 1) * 4));

        using var shapes = new MemoryStream();
        shapes.Write(glyf);
        while (shapes.Length % 4 != 0) shapes.WriteByte(0);
        var places = new byte[(total + 1) * 4];
        var sizes = new byte[total * 4];
        for (int g = 0; g < count; g++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(places.AsSpan(g * 4), At(g));
            BinaryPrimitives.WriteUInt16BigEndian(sizes.AsSpan(g * 4), Advance(g));
            BinaryPrimitives.WriteInt16BigEndian(sizes.AsSpan(g * 4 + 2), Bearing(g));
        }
        // The old last letter ends where the copies begin; the gap in between belongs to it and holds only padding.
        int next = count;
        var codes = new List<(int Code, int Glyph)>();
        foreach (var (code, g) in glyphs)
        {
            BinaryPrimitives.WriteUInt32BigEndian(places.AsSpan(next * 4), (uint)shapes.Position);
            shapes.Write(glyf, (int)At(g), (int)(At(g + 1) - At(g)));
            while (shapes.Length % 4 != 0) shapes.WriteByte(0);
            BinaryPrimitives.WriteUInt16BigEndian(sizes.AsSpan(next * 4), (ushort)Math.Clamp(Math.Round(widths[code] * unitsPerEm / 1000), 0, 65535));
            BinaryPrimitives.WriteInt16BigEndian(sizes.AsSpan(next * 4 + 2), Bearing(g));
            codes.Add((code, next++));
        }
        BinaryPrimitives.WriteUInt32BigEndian(places.AsSpan(total * 4), (uint)shapes.Position);

        BinaryPrimitives.WriteInt16BigEndian(tables["head"].AsSpan(50), 1);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34), (ushort)total);
        BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4), (ushort)total);
        tables["loca"] = places;
        tables["hmtx"] = sizes;
        tables["glyf"] = shapes.ToArray();
        tables["cmap"] = CodeTable(codes);
        tables["post"] = [0, 3, 0, 0, .. new byte[28]];
        string[] keep = ["cmap", "cvt ", "fpgm", "glyf", "head", "hhea", "hmtx", "loca", "maxp", "post", "prep"];
        return Join([.. keep.Where(tables.ContainsKey).Select(t => (t, tables[t]))]);
    }

    internal static Dictionary<string, byte[]> Read(byte[] font)
    {
        var tables = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (int i = 0, n = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4)); i < n; i++)
        {
            Span<byte> e = font.AsSpan(12 + i * 16);
            tables[Encoding.ASCII.GetString(e[..4])] = font.AsSpan((int)BinaryPrimitives.ReadUInt32BigEndian(e[8..]), (int)BinaryPrimitives.ReadUInt32BigEndian(e[12..])).ToArray();
        }
        return tables;
    }

    /// <summary>One "symbol" table (platform 3, encoding 0, format 4) with the codes at F000 and up, as PDF expects.</summary>
    internal static byte[] CodeTable(List<(int Code, int Glyph)> codes, int encoding = 0, int offset = 0xF000)
    {
        int segments = codes.Count + 1;
        var b = new List<byte>();
        void U16(int v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }
        U16(0); U16(1); U16(3); U16(encoding); U16(0); U16(12);
        int power = 1, log = 0;
        while (power * 2 <= segments) { power *= 2; log++; }
        U16(4); U16(16 + segments * 8); U16(0); U16(segments * 2); U16(power * 2); U16(log); U16((segments - power) * 2);
        foreach (var (c, _) in codes) U16(offset + c);
        U16(0xFFFF); U16(0);
        foreach (var (c, _) in codes) U16(offset + c);
        U16(0xFFFF);
        foreach (var (c, g) in codes) U16((g - (offset + c)) & 0xFFFF);
        U16(1);
        for (int i = 0; i < segments; i++) U16(0);
        return [.. b];
    }

    private static uint Sum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (int i = 0; i < data.Length; i++) sum += (uint)data[i] << (24 - i % 4 * 8);
        return sum;
    }

    internal static byte[] Join(List<(string Tag, byte[] Data)> tables)
    {
        var head = tables.First(t => t.Tag == "head").Data;
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(8), 0);
        int power = 1, log = 0;
        while (power * 2 <= tables.Count) { power *= 2; log++; }
        var font = new byte[12 + tables.Count * 16 + tables.Sum(t => (t.Data.Length + 3) / 4 * 4)];
        BinaryPrimitives.WriteUInt32BigEndian(font, 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4), (ushort)tables.Count);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(6), (ushort)(power * 16));
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(8), (ushort)log);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(10), (ushort)((tables.Count - power) * 16));
        int at = 12 + tables.Count * 16, headAt = 0;
        for (int i = 0; i < tables.Count; i++)
        {
            var (tag, data) = tables[i];
            Span<byte> e = font.AsSpan(12 + i * 16);
            Encoding.ASCII.GetBytes(tag, e);
            BinaryPrimitives.WriteUInt32BigEndian(e[4..], Sum(data));
            BinaryPrimitives.WriteUInt32BigEndian(e[8..], (uint)at);
            BinaryPrimitives.WriteUInt32BigEndian(e[12..], (uint)data.Length);
            data.CopyTo(font, at);
            if (tag == "head") headAt = at;
            at += (data.Length + 3) / 4 * 4;
        }
        BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(headAt + 8), 0xB1B0AFBA - Sum(font));
        return font;
    }
}
