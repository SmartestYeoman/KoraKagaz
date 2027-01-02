using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DW = DocumentFormat.OpenXml.Drawing;
using Wp = DocumentFormat.OpenXml.Wordprocessing;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace KoraKagaz;

/// <summary>The Word (.docx) half of the converter.</summary>
public static partial class OfficeToPdfService
{
    public static byte[] ConvertWordToPdf(byte[] docxBytes, string title, OfficePdfOrientation orientation = OfficePdfOrientation.Auto)
    {
        var sw = Stopwatch.StartNew();
        using var inMs = new MemoryStream(docxBytes, writable: false);
        using WordprocessingDocument wordDoc = WordprocessingDocument.Open(inMs, false);
        MainDocumentPart? mainPart = wordDoc.MainDocumentPart;
        Wp.Body? body = mainPart?.Document?.Body;
        var word = new WordContext(mainPart);

        using var pdf = CreatePdfDoc(title);
        List<OpenXmlElement> blocks = body is null ? [] : [.. WordContent(body)];
        // A section's page setup sits in its last paragraph; the body itself holds that of the last section.
        List<Wp.SectionProperties?> sections = [.. blocks.OfType<Wp.Paragraph>().Select(p => p.ParagraphProperties?.SectionProperties).Where(s => s is not null),
                                                body?.Elements<Wp.SectionProperties>().LastOrDefault()];
        PageLayout layout = WordPageLayout(sections[0], orientation);
        using var writer = new VectorFlowWriter(pdf, layout);
        int section = 0;
        bool sectionEnded = false;
        var furniture = new WordHeadersFooters(mainPart, word.Styles, sections);
        writer.PageStarting = (page, at) => furniture.Reserve(page, at, section);

        foreach (OpenXmlElement child in blocks)
        {
            if (sectionEnded)
            {
                sectionEnded = false;
                Wp.SectionProperties? next = sections[++section];
                PageLayout nextLayout = WordPageLayout(next, orientation);
                // A continuous section stays on the page unless the paper itself changes, as in Word.
                bool newPage = next?.GetFirstChild<Wp.SectionType>()?.Val?.Value != Wp.SectionMarkValues.Continuous
                    || nextLayout.Width != layout.Width || nextLayout.Height != layout.Height;
                layout = nextLayout;
                if (newPage) furniture.SectionStarts();
                writer.SetLayout(layout, newPage);
            }
            if (child is Wp.Paragraph para) sectionEnded = para.ParagraphProperties?.SectionProperties is not null;
            DrawWordBlock(writer, word, child);
        }

        DrawWordNotes(writer, word);
        writer.EnsureAtLeastOnePage();
        furniture.Draw(pdf);
        int pageCount = pdf.PageCount;
        byte[] result = SavePdfBytes(pdf);
        AppLogger.Action("Convert", $"Word (.docx) -> PDF ({pageCount} pg, {result.Length / 1024} KB) in {sw.ElapsedMilliseconds}ms");
        return result;
    }

    /// <summary>A paragraph or table of the body, of a header or of a footer.</summary>
    private static void DrawWordBlock(VectorFlowWriter writer, WordContext word, OpenXmlElement block)
    {
        if (block is Wp.Paragraph para)
        {
            DrawWordParagraph(writer, word, para);
            // The text of a text box follows the paragraph the box is anchored to.
            foreach (Wp.TextBoxContent box in WordTextBoxes(word, para))
                foreach (OpenXmlElement inner in WordContent(box))
                    DrawWordBlock(writer, word, inner);
        }
        else if (block is Wp.Table tbl)
        {
            DrawWordTable(writer, word, tbl);
        }
    }

    private static void DrawWordParagraph(VectorFlowWriter writer, WordContext word, Wp.Paragraph para)
    {
        if (IsHiddenParagraph(word, para)) return;
        if (para.ParagraphProperties?.PageBreakBefore is { } breakBefore && (breakBefore.Val is null || breakBefore.Val.Value))
            writer.NewPage();

        if (word.Part is not null)
        {
            // A logo in a header keeps the size it is shown at; a picture in the body is drawn as before.
            foreach (Graphic what in ExtractWordParagraphImages(word, para))
                writer.DrawGraphic(what.Data is not null && word.Part is MainDocumentPart ? what with { Shown = null } : what);
        }

        string styleId = para.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? string.Empty;
        bool isHeading = styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase)
                      || styleId.Equals("Title", StringComparison.OrdinalIgnoreCase);
        int headingLevel = styleId.Contains('1') || styleId.Equals("Title", StringComparison.OrdinalIgnoreCase) ? 1
                         : styleId.Contains('2') ? 2 : 3;
        string? label = word.Numbering.Next(para);
        string align = GetWordParagraphAlignment(para);

        List<InlineStyledRun> styledRuns = ExtractWordParagraphRuns(word, para, forceBold: isHeading);
        string fullText = string.Concat(styledRuns.Select(r => r.Text));
        // Word numbers an empty list paragraph too.
        if (string.IsNullOrWhiteSpace(fullText) && (string.IsNullOrEmpty(label) || fullText.Contains('\f')))
        {
            if (fullText.Contains('\f')) writer.NewPage();
            else if (!para.Descendants<DW.Blip>().Any() && !WordTextBoxes(word, para).Any()) writer.AddVerticalGap(6);
            return;
        }
        if (!string.IsNullOrEmpty(label) && !(label.StartsWith('•') && fullText.TrimStart().StartsWith('•')))
            styledRuns.Insert(0, new InlineStyledRun(label, isHeading, false));

        double fontSize = isHeading ? (headingLevel == 1 ? 15.5 : headingLevel == 2 ? 13.0 : 11.5) : 10.5;
        writer.DrawStyledRunsParagraph(styledRuns, fontSize, isHeading: isHeading, alignment: align);
    }

    private static void DrawWordTable(VectorFlowWriter writer, WordContext word, Wp.Table tbl)
    {
        var mergedRows = new List<List<MergedTableCell>>();
        foreach (Wp.TableRow tr in WordContent(tbl).OfType<Wp.TableRow>())
        {
            if (tr.TableRowProperties?.GetFirstChild<Wp.Hidden>() is { } unseen && unseen.Val?.InnerText is not ("off" or "0" or "false")) continue;
            var cells = new List<MergedTableCell>();
            foreach (Wp.TableCell tc in WordContent(tr).OfType<Wp.TableCell>())
            {
                var tcPr = tc.TableCellProperties;
                int span = Math.Max(1, tcPr?.GridSpan?.Val?.Value ?? 1);
                var vm = tcPr?.VerticalMerge;
                bool isVCont = vm is not null && (vm.Val is null || vm.Val.Value == Wp.MergedCellValues.Continue);
                List<InlineStyledRun> runs = isVCont ? [] : ReadWordCellRuns(word, tc);
                cells.Add(new MergedTableCell(string.Concat(runs.Select(r => r.Text)), span, isVCont, runs,
                    TryParseHexColor(tcPr?.Shading?.Fill?.Value, out XColor fill) ? fill : null));
            }
            if (cells.Count > 0) mergedRows.Add(cells);
        }
        if (mergedRows.Count > 0)
            writer.DrawMergedTable(mergedRows, firstRowHeader: word.Part is MainDocumentPart);
    }

    private static PageLayout WordPageLayout(Wp.SectionProperties? section, OfficePdfOrientation orientation)
    {
        Wp.PageMargin? m = section?.GetFirstChild<Wp.PageMargin>();
        double headerAt = (m?.Header?.Value ?? 720) / 20.0, footerAt = (m?.Footer?.Value ?? 720) / 20.0;
        if (orientation != OfficePdfOrientation.Auto)
            return PageLayout.A4(orientation == OfficePdfOrientation.LandscapeA4) with { HeaderAt = Math.Min(headerAt, 18), FooterAt = Math.Min(footerAt, 18) };
        PageLayout layout = PageLayout.A4(landscape: false);
        Wp.PageSize? size = section?.GetFirstChild<Wp.PageSize>();
        if (size?.Width?.Value is uint w && size.Height?.Value is uint h)
        {
            if (size.Orient?.Value == Wp.PageOrientationValues.Landscape && w < h) (w, h) = (h, w);
            layout = layout with { Width = Math.Clamp(w / 20.0, 144, 14400), Height = Math.Clamp(h / 20.0, 144, 14400) };
        }
        if (m is not null)
        {
            layout = layout with { HeaderAt = headerAt, FooterAt = footerAt, FixedTop = m.Top?.Value < 0, FixedBottom = m.Bottom?.Value < 0 };
            // Twentieths of a point; a negative top or bottom margin only means the text may overlap the header.
            double left = ((m.Left?.Value ?? 840) + (m.Gutter?.Value ?? 0)) / 20.0, right = (m.Right?.Value ?? 840) / 20.0;
            double top = Math.Abs(m.Top?.Value ?? 840) / 20.0, bottom = Math.Abs(m.Bottom?.Value ?? 840) / 20.0;
            if (left + right <= layout.Width - 72) layout = layout with { Left = left, Right = right };
            if (top + bottom <= layout.Height - 72) layout = layout with { Top = top, Bottom = bottom };
        }
        return layout;
    }

    /// <summary>The children of a Word element, looking through content controls, custom XML, links, fields and tracked insertions.</summary>
    private static IEnumerable<OpenXmlElement> WordContent(OpenXmlElement parent)
    {
        foreach (OpenXmlElement child in parent.ChildElements)
        {
            if (IsWordWrapper(child))
                foreach (OpenXmlElement inner in WordContent(child)) yield return inner;
            else yield return child;
        }
    }

    /// <summary>The paragraphs of a cell, a line break between each two.</summary>
    private static List<InlineStyledRun> ReadWordCellRuns(WordContext word, Wp.TableCell cell)
    {
        var all = new List<InlineStyledRun>();
        bool first = true;
        void Add(Wp.Paragraph p)
        {
            if (!IsHiddenParagraph(word, p))
            {
                if (!first) all.Add(new InlineStyledRun("\n", false, false));
                first = false;
                if (word.Numbering.Next(p) is { Length: > 0 } label) all.Add(new InlineStyledRun(label, false, false));
                all.AddRange(ExtractWordParagraphRuns(word, p, forceBold: false).Select(r => r with { Text = Regex.Replace(r.Text, @"[^\S\n]+", " ") }));
            }
            foreach (Wp.TextBoxContent box in WordTextBoxes(word, p))
                foreach (Wp.Paragraph inner in box.Descendants<Wp.Paragraph>().Where(x => !InTextBox(x, box)))
                    Add(inner);
        }
        foreach (Wp.Paragraph p in cell.Descendants<Wp.Paragraph>().Where(p => !InTextBox(p, cell))) Add(p);
        // Blank lines at either end of the cell are not wanted.
        while (all.Count > 0 && string.IsNullOrWhiteSpace(all[0].Text)) all.RemoveAt(0);
        while (all.Count > 0 && string.IsNullOrWhiteSpace(all[^1].Text)) all.RemoveAt(all.Count - 1);
        return all;
    }

    private static List<InlineStyledRun> ExtractWordParagraphRuns(WordContext word, Wp.Paragraph para, bool forceBold)
    {
        var runs = new List<InlineStyledRun>();
        string? paragraphStyle = para.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        InlineStyledRun Styled(string text, Wp.RunProperties? rPr)
        {
            T? Property<T>() where T : OpenXmlElement => word.Styles.RunProperty<T>(rPr, paragraphStyle);
            Wp.Underline? u = Property<Wp.Underline>();
            XColor? color = Property<Wp.Color>()?.Val?.Value is string hex && TryParseHexColor(hex, out XColor parsed) ? parsed : null;
            return new InlineStyledRun(text, forceBold || On(Property<Wp.Bold>()), On(Property<Wp.Italic>()),
                u?.Val is not null && u.Val.Value != Wp.UnderlineValues.None, color);
        }
        // Fields open at this point: their instruction, and whether a value of our own stands in for the stored result.
        var fields = new List<(StringBuilder Instruction, bool Replaced)>();
        void CollectRun(Wp.Run r)
        {
            var sb = new StringBuilder();
            bool hidden = IsHiddenRun(word, r, paragraphStyle);
            void Flush()
            {
                if (sb.Length > 0) runs.Add(Styled(sb.ToString(), r.RunProperties));
                sb.Clear();
            }
            void Text(string text) { if (!fields.Any(f => f.Replaced)) sb.Append(text); }
            foreach (var ch in r.ChildElements)
            {
                // Hidden text is not printed; its field marks still count.
                if (hidden && ch is not (Wp.FieldChar or Wp.FieldCode)) continue;
                if (ch is Wp.Text t) Text(t.Text);
                else if (ch is Wp.TabChar) Text("    ");
                else if (ch is Wp.Break br) Text(br.Type?.Value == Wp.BreakValues.Page ? "\f" : "\n");
                else if (ch is Wp.FootnoteReference note) Text(word.NoteMark(note.Id?.Value, endnote: false));
                else if (ch is Wp.EndnoteReference end) Text(word.NoteMark(end.Id?.Value, endnote: true));
                else if (ch is Wp.PageNumber && word.Field?.Invoke("PAGE") is string number) Text(number);
                else if (ch is Wp.FieldCode code && fields.Count > 0) fields[^1].Instruction.Append(code.Text);
                else if (ch is Wp.FieldChar mark && mark.FieldCharType?.Value is { } kind)
                {
                    if (kind == Wp.FieldCharValues.Begin) fields.Add((new StringBuilder(), false));
                    else if (fields.Count == 0) continue;
                    else if (kind == Wp.FieldCharValues.Separate)
                    {
                        if (word.Field?.Invoke(fields[^1].Instruction.ToString()) is string value)
                        {
                            Text(value);
                            fields[^1] = (fields[^1].Instruction, true);
                        }
                    }
                    else
                    {
                        var (instruction, replaced) = fields[^1];
                        fields.RemoveAt(fields.Count - 1);
                        // A field saved without a result has no "separate" mark.
                        if (!replaced && r.Parent is not null && !HasResult(mark) && word.Field?.Invoke(instruction.ToString()) is string value) Text(value);
                    }
                }
            }
            Flush();
        }
        static bool HasResult(Wp.FieldChar end)
        {
            var marks = end.Ancestors<Wp.Paragraph>().FirstOrDefault()?.Descendants<Wp.FieldChar>().TakeWhile(f => f != end).ToList() ?? [];
            int begin = marks.FindLastIndex(f => f.FieldCharType?.Value == Wp.FieldCharValues.Begin);
            return marks.Skip(begin + 1).Any(f => f.FieldCharType?.Value == Wp.FieldCharValues.Separate);
        }
        void Walk(OpenXmlElement parent)
        {
            foreach (OpenXmlElement child in parent.ChildElements)
            {
                if (child is Wp.SimpleField simple && simple.Instruction?.Value is string instruction && word.Field?.Invoke(instruction) is string value
                    && !simple.Descendants<Wp.Run>().Any(x => IsHiddenRun(word, x, paragraphStyle)))
                    runs.Add(Styled(value, simple.Descendants<Wp.Run>().FirstOrDefault()?.RunProperties));
                else if (child is Wp.Run r) CollectRun(r);
                else if (IsWordWrapper(child)) Walk(child);
            }
        }

        Walk(para);
        // Text held only in a drawing or other wrapper; text boxes are drawn on their own, deleted text and field codes are not w:t.
        if (runs.Count == 0 && string.Concat(para.Descendants<Wp.Text>().Where(t => !InTextBox(t, para)
                && !t.Ancestors().Any(a => a.LocalName == "moveFrom" || (a is Wp.Run x && IsHiddenRun(word, x, paragraphStyle)))).Select(t => t.Text)) is var rest
            && !string.IsNullOrWhiteSpace(rest))
            runs.Add(Styled(rest, null));
        return runs;
    }

    private static bool On(Wp.OnOffType? e) => e is not null && (e.Val is null || e.Val.Value);

    private static bool IsHiddenRun(WordContext word, Wp.Run run, string? paragraphStyle) =>
        On(word.Styles.RunProperty<Wp.Vanish>(run.RunProperties, paragraphStyle));

    /// <summary>A paragraph whose mark is hidden and which has nothing else to show: it takes no room and no list number.</summary>
    private static bool IsHiddenParagraph(WordContext word, Wp.Paragraph para)
    {
        string? style = para.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        Wp.Vanish? mark = para.ParagraphProperties?.ParagraphMarkRunProperties?.GetFirstChild<Wp.Vanish>()
            ?? word.Styles.ParagraphChain(style).Select(s => s.StyleRunProperties?.GetFirstChild<Wp.Vanish>()).FirstOrDefault(v => v is not null);
        return On(mark) && !WordContent(para).OfType<Wp.Run>().Any(r => !IsHiddenRun(word, r, style)
            && r.ChildElements.Any(c => c is not (Wp.RunProperties or Wp.LastRenderedPageBreak)));
    }

    private static bool InTextBox(OpenXmlElement element, OpenXmlElement below) =>
        element.Ancestors().TakeWhile(a => a != below).Any(a => a is Wp.TextBoxContent);

    /// <summary>Whether this is the copy of a drawing that is kept for old programs.</summary>
    private static bool IsOldCopy(OpenXmlElement element) =>
        element.Ancestors().Any(a => a.LocalName == "Fallback" && a.Parent?.ChildElements.Any(c => c.LocalName == "Choice" && c.Descendants().Any(d => d.LocalName == element.LocalName)) == true);

    /// <summary>The text boxes anchored in a paragraph, each once.</summary>
    private static IEnumerable<Wp.TextBoxContent> WordTextBoxes(WordContext word, Wp.Paragraph para) =>
        para.Descendants<Wp.TextBoxContent>().Where(box => !InTextBox(box, para) && !IsOldCopy(box)
            && !box.Ancestors<Wp.Run>().Any(r => IsHiddenRun(word, r, para.ParagraphProperties?.ParagraphStyleId?.Val?.Value)));

    private static bool IsWordWrapper(OpenXmlElement element) =>
        element.LocalName is "sdt" or "sdtContent" or "customXml" or "smartTag" or "dir" or "bdo" or "hyperlink" or "fldSimple" or "ins" or "moveTo";

    private static string GetWordParagraphAlignment(Wp.Paragraph para)
    {
        var jc = para.ParagraphProperties?.Justification?.Val;
        if (jc is null) return "Left";
        if (jc.Value == Wp.JustificationValues.Center) return "Center";
        if (jc.Value == Wp.JustificationValues.Right || jc.Value == Wp.JustificationValues.End) return "Right";
        return "Left";
    }

    private static List<Graphic> ExtractWordParagraphImages(WordContext word, Wp.Paragraph para)
    {
        OpenXmlPart owner = word.Part!;
        var imgs = new List<Graphic>();
        try
        {
            string? style = para.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
            foreach (OpenXmlElement blip in para.Descendants().Where(d => d is DW.Blip || d is DW.GraphicData { Uri.Value: { } kind } && (kind.Contains("chart") || kind.Contains("diagram"))))
            {
                // A picture inside a text box is drawn with the box, a hidden one not at all.
                if (InTextBox(blip, para) || blip.Ancestors<Wp.Run>().Any(r => IsHiddenRun(word, r, style))) continue;
                var extent = blip.Ancestors<Wp.Drawing>().FirstOrDefault()?.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.Extent>().FirstOrDefault();
                XSize? shown = extent?.Cx?.Value is long cx && extent.Cy?.Value is long cy && cx > 0 && cy > 0 ? new XSize(cx / 12700.0, cy / 12700.0) : null;
                if (blip is not DW.Blip picture)
                {
                    word.Art ??= new OfficeArt((owner as MainDocumentPart)?.ThemePart);
                    if (Framed(owner, blip, word.Art) is { } framed) imgs.Add(framed with { Shown = shown });
                    continue;
                }
                string? relId = picture.Embed?.Value;
                if (string.IsNullOrWhiteSpace(relId)) continue;
                if (owner.TryGetPartById(relId, out OpenXmlPart? part) && part is ImagePart imgPart)
                {
                    using Stream s = imgPart.GetStream(FileMode.Open, FileAccess.Read);
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    if (ms.Length > 16) imgs.Add(new Graphic(ms.ToArray(), shown));
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OfficeToPdf", "Word embedded image extraction skipped", ex.Message);
            LeftOut.Say(NoPicture);
        }
        return imgs;
    }

    /// <summary>What the paragraphs of one document share.</summary>
    private sealed class WordContext(MainDocumentPart? main, WordStyles? styles = null)
    {
        /// <summary>The part being drawn: pictures are looked up in it.</summary>
        public OpenXmlPart? Part { get; set; } = main;
        /// <summary>Draws charts and diagrams. Made when the first one comes.</summary>
        public OfficeArt? Art { get; set; }
        public WordStyles Styles => _styles ??= new(main?.StyleDefinitionsPart?.Styles);
        public WordNumbering Numbering => _numbering ??= new(main?.NumberingDefinitionsPart?.Numbering, Styles);
        /// <summary>The value of a field by its instruction, or null to keep what the file holds.</summary>
        public Func<string, string?>? Field { get; set; }
        /// <summary>Footnotes and endnotes referred to so far, in that order.</summary>
        public List<(string Mark, OpenXmlElement Note)> Notes { get; } = [];
        private WordStyles? _styles = styles;
        private WordNumbering? _numbering;

        public string NoteMark(long? id, bool endnote)
        {
            OpenXmlElement? note = endnote
                ? main?.EndnotesPart?.Endnotes?.Elements<Wp.Endnote>().FirstOrDefault(n => n.Id?.Value == id)
                : main?.FootnotesPart?.Footnotes?.Elements<Wp.Footnote>().FirstOrDefault(n => n.Id?.Value == id);
            if (note is null) return "";
            string? mark = Notes.FirstOrDefault(n => n.Note == note).Mark;
            if (mark is null)
            {
                // Word counts footnotes in digits and endnotes in roman numbers.
                int number = 1 + Notes.Count(n => n.Note is Wp.Endnote == endnote);
                mark = $"[{FormatListNumber(number, endnote ? Wp.NumberFormatValues.LowerRoman : Wp.NumberFormatValues.Decimal)}]";
                Notes.Add((mark, note));
            }
            return mark;
        }
    }

    /// <summary>Footnotes and endnotes, listed after the text under the marks that stand in it.</summary>
    private static void DrawWordNotes(VectorFlowWriter writer, WordContext word)
    {
        if (word.Notes.Count == 0) return;
        writer.DrawRule();
        foreach (var (mark, note) in word.Notes.OrderBy(n => n.Note is Wp.Endnote).ToList())
        {
            bool first = true;
            foreach (Wp.Paragraph para in note.Descendants<Wp.Paragraph>())
            {
                List<InlineStyledRun> runs = ExtractWordParagraphRuns(word, para, forceBold: false);
                if (first) runs.Insert(0, new InlineStyledRun(mark + " ", false, false));
                first = false;
                if (runs.Any(r => !string.IsNullOrWhiteSpace(r.Text))) writer.DrawStyledRunsParagraph(runs, 8.5);
            }
        }
    }

    /// <summary>Headers and footers. Room is kept for them while the text is laid out; they are drawn afterwards, when the number of pages is known.</summary>
    private sealed class WordHeadersFooters
    {
        private sealed record Section(Dictionary<string, OpenXmlPart> Headers, Dictionary<string, OpenXmlPart> Footers, bool TitlePage, int? Start, Wp.NumberFormatValues? Format);
        private sealed record Page(PdfPage Sheet, PageLayout Layout, int Section, int Number, OpenXmlPart? Header, OpenXmlPart? Footer);

        private readonly MainDocumentPart? _main;
        private readonly WordStyles _styles;
        private readonly bool _evenAndOdd;
        private readonly List<Section> _sections = [];
        private readonly List<Page> _pages = [];
        private readonly Dictionary<(OpenXmlPart, double), double> _heights = [];
        private readonly PdfDocument _scratch = new();
        private bool _firstOfSection = true;

        public WordHeadersFooters(MainDocumentPart? main, WordStyles styles, IReadOnlyList<Wp.SectionProperties?> sections)
        {
            _main = main;
            _styles = styles;
            var even = main?.DocumentSettingsPart?.Settings?.GetFirstChild<Wp.EvenAndOddHeaders>();
            _evenAndOdd = even is not null && (even.Val is null || even.Val.Value);
            // A section without a header or footer of some kind takes that of the section before.
            var headers = new Dictionary<string, OpenXmlPart>();
            var footers = new Dictionary<string, OpenXmlPart>();
            foreach (Wp.SectionProperties? properties in sections)
            {
                headers = new(headers);
                footers = new(footers);
                foreach (var reference in properties?.ChildElements.OfType<Wp.HeaderFooterReferenceType>() ?? [])
                {
                    if (main is null || reference.Id?.Value is not string id || !main.TryGetPartById(id, out OpenXmlPart? part)) continue;
                    Wp.HeaderFooterValues? type = reference is Wp.HeaderReference h ? h.Type?.Value : ((Wp.FooterReference)reference).Type?.Value;
                    string kind = type == Wp.HeaderFooterValues.First ? "first" : type == Wp.HeaderFooterValues.Even ? "even" : "default";
                    (reference is Wp.HeaderReference ? headers : footers)[kind] = part;
                }
                var title = properties?.GetFirstChild<Wp.TitlePage>();
                var numbers = properties?.GetFirstChild<Wp.PageNumberType>();
                _sections.Add(new Section(headers, footers, title is not null && (title.Val is null || title.Val.Value), numbers?.Start?.Value, numbers?.Format?.Value));
            }
        }

        public void SectionStarts() => _firstOfSection = true;

        /// <summary>Notes which header and footer a new page gets and returns where its text may start and end.</summary>
        public (double Top, double Bottom) Reserve(PdfPage sheet, PageLayout layout, int section)
        {
            Section current = _sections[section];
            int number = _firstOfSection && current.Start is int start ? start : _pages.Count == 0 ? 1 : _pages[^1].Number + 1;
            string kind = _firstOfSection && current.TitlePage ? "first" : _evenAndOdd && number % 2 == 0 ? "even" : "default";
            _firstOfSection = false;
            var page = new Page(sheet, layout, section, number, current.Headers.GetValueOrDefault(kind), current.Footers.GetValueOrDefault(kind));
            _pages.Add(page);

            double top = layout.Top, bottom = layout.Bottom, most = layout.Height * 0.4;
            if (page.Header is not null && !layout.FixedTop && Height(page.Header, layout) is > 0 and var above)
                top = Math.Max(top, Math.Min(most, layout.HeaderAt + above));
            if (page.Footer is not null && !layout.FixedBottom && Height(page.Footer, layout) is > 0 and var below)
                bottom = Math.Max(bottom, Math.Min(most, layout.FooterAt + below));
            return (top, bottom);
        }

        private double Height(OpenXmlPart part, PageLayout layout)
        {
            if (!_heights.TryGetValue((part, layout.Width), out double height))
            {
                PdfPage sheet = _scratch.AddPage();
                sheet.Width = XUnit.FromPoint(layout.Width);
                sheet.Height = XUnit.FromPoint(layout.Height);
                _heights[(part, layout.Width)] = height = Render(_scratch, sheet, part, layout, 0, _ => "88");
            }
            return height;
        }

        /// <summary>Draws one header or footer from <paramref name="y"/> down and returns its height.</summary>
        private double Render(PdfDocument doc, PdfPage sheet, OpenXmlPart part, PageLayout layout, double y, Func<string, string?> field)
        {
            var word = new WordContext(_main, _styles) { Part = part, Field = field };
            OpenXmlElement? root = part switch { HeaderPart h => h.Header, FooterPart f => f.Footer, _ => null };
            using var writer = new VectorFlowWriter(doc, sheet, layout, y);
            foreach (OpenXmlElement block in root is null ? [] : WordContent(root))
                DrawWordBlock(writer, word, block);
            return writer.Y - y;
        }

        public void Draw(PdfDocument doc)
        {
            foreach (Page page in _pages)
            {
                string? Value(string instruction)
                {
                    string[] words = instruction.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    int? number = words.FirstOrDefault()?.ToUpperInvariant() switch
                    {
                        "PAGE" => page.Number,
                        "NUMPAGES" => _pages.Count,
                        "SECTIONPAGES" => _pages.Count(p => p.Section == page.Section),
                        _ => null
                    };
                    if (number is not int n) return null;
                    // \* roman, \* ALPHABETIC and the like; a page number also follows its section's format.
                    string? asked = words.SkipWhile(w => w != "\\*").Skip(1).FirstOrDefault(w => !w.Equals("MERGEFORMAT", StringComparison.OrdinalIgnoreCase));
                    Wp.NumberFormatValues? format = asked switch
                    {
                        "roman" => Wp.NumberFormatValues.LowerRoman,
                        "ROMAN" or "Roman" => Wp.NumberFormatValues.UpperRoman,
                        "alphabetic" => Wp.NumberFormatValues.LowerLetter,
                        "ALPHABETIC" => Wp.NumberFormatValues.UpperLetter,
                        _ => words[0].Equals("PAGE", StringComparison.OrdinalIgnoreCase) ? _sections[page.Section].Format : null
                    };
                    return FormatListNumber(n, format);
                }

                if (page.Header is not null)
                    Render(doc, page.Sheet, page.Header, page.Layout, page.Layout.HeaderAt, Value);
                if (page.Footer is not null)
                    Render(doc, page.Sheet, page.Footer, page.Layout, page.Layout.Height - page.Layout.FooterAt - Height(page.Footer, page.Layout), Value);
            }
        }
    }

    /// <summary>List numbers as Word counts them: one set of counters for each list definition, run through in document order.</summary>
    private sealed class WordNumbering
    {
        private readonly Dictionary<int, Wp.NumberingInstance> _instances = [];
        private readonly Dictionary<int, Wp.AbstractNum> _lists = [];
        private readonly WordStyles _styles;
        private readonly Dictionary<int, int?[]> _counters = [];
        private readonly HashSet<(int Instance, int Level)> _restarted = [];

        public WordNumbering(Wp.Numbering? numbering, WordStyles styles)
        {
            _styles = styles;
            foreach (Wp.AbstractNum list in numbering?.Elements<Wp.AbstractNum>() ?? [])
                if (list.AbstractNumberId?.Value is int id) _lists.TryAdd(id, list);
            foreach (Wp.NumberingInstance instance in numbering?.Elements<Wp.NumberingInstance>() ?? [])
                if (instance.NumberID?.Value is int id) _instances.TryAdd(id, instance);
        }

        /// <summary>The list definition behind a number id, following a link to a numbering style.</summary>
        private Wp.AbstractNum? ListOf(int numId, int depth = 0)
        {
            if (!_instances.TryGetValue(numId, out Wp.NumberingInstance? instance) || instance.AbstractNumId?.Val?.Value is not int id
                || !_lists.TryGetValue(id, out Wp.AbstractNum? list)) return null;
            if (list.GetFirstChild<Wp.NumberingStyleLink>()?.Val?.Value is string style && depth < 4
                && _styles.Chain(style).Select(s => s.StyleParagraphProperties?.NumberingProperties?.NumberingId?.Val?.Value).FirstOrDefault(n => n is not null) is int linked)
                return ListOf(linked, depth + 1) ?? list;
            return list;
        }

        private Wp.Level? LevelOf(int numId, Wp.AbstractNum list, int level) =>
            _instances[numId].Elements<Wp.LevelOverride>().FirstOrDefault(o => o.LevelIndex?.Value == level)?.Level
            ?? list.Elements<Wp.Level>().FirstOrDefault(l => l.LevelIndex?.Value == level);

        /// <summary>Counts the paragraph and returns what stands before its text, or null when it is in no list.</summary>
        public string? Next(Wp.Paragraph para)
        {
            Wp.NumberingProperties? direct = para.ParagraphProperties?.NumberingProperties;
            string? styleId = para.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
            List<Wp.Style> styles = [.. _styles.ParagraphChain(styleId)];
            var fromStyles = styles.Select(s => s.StyleParagraphProperties?.NumberingProperties);
            int? numId = direct?.NumberingId?.Val?.Value ?? fromStyles.Select(n => n?.NumberingId?.Val?.Value).FirstOrDefault(n => n is not null);
            if (numId == 0) return null; // numbering switched off
            // A list without a definition keeps a plain bullet.
            if (numId is not int id || ListOf(id) is not { } list) return direct is null ? null : "• ";
            int ilvl = direct?.NumberingLevelReference?.Val?.Value
                ?? fromStyles.Select(n => n?.NumberingLevelReference?.Val?.Value).FirstOrDefault(n => n is not null)
                ?? styles.Select(s => list.Elements<Wp.Level>().FirstOrDefault(l => l.GetFirstChild<Wp.ParagraphStyleIdInLevel>()?.Val?.Value == s.StyleId?.Value)?.LevelIndex?.Value)
                         .FirstOrDefault(n => n is not null)
                ?? 0;
            ilvl = Math.Clamp(ilvl, 0, 8);
            Wp.Level? level = LevelOf(id, list, ilvl);
            if (level is null) return "• ";

            int key = list.AbstractNumberId!.Value;
            if (!_counters.TryGetValue(key, out int?[]? counters)) _counters[key] = counters = new int?[9];
            int Start(int i) => LevelOf(id, list, i)?.StartNumberingValue?.Val?.Value ?? 1;
            int? restart = _instances[id].Elements<Wp.LevelOverride>().FirstOrDefault(o => o.LevelIndex?.Value == ilvl)?.StartOverrideNumberingValue?.Val?.Value;
            counters[ilvl] = restart is not null && _restarted.Add((id, ilvl)) ? restart : counters[ilvl] is int last ? last + 1 : Start(ilvl);
            // A level starts again after any level above it, unless it says otherwise.
            for (int deeper = ilvl + 1; deeper < 9; deeper++)
                if (LevelOf(id, list, deeper)?.LevelRestart?.Val?.Value is not int after || ilvl < after)
                    counters[deeper] = null;

            Wp.NumberFormatValues? format = level.NumberingFormat?.Val?.Value;
            string suffix = level.LevelSuffix?.Val?.Value == Wp.LevelSuffixValues.Nothing ? "" : " ";
            if (format == Wp.NumberFormatValues.Bullet) return "• ";
            bool legal = level.GetFirstChild<Wp.IsLegalNumberingStyle>() is { } lgl && (lgl.Val is null || lgl.Val.Value);
            string text = Regex.Replace(level.LevelText?.Val?.Value ?? "", "%([1-9])", m =>
            {
                int i = m.Groups[1].Value[0] - '1';
                return FormatListNumber(counters[i] ?? Start(i), legal ? Wp.NumberFormatValues.Decimal : LevelOf(id, list, i)?.NumberingFormat?.Val?.Value);
            });
            return text.Length == 0 ? "" : text + suffix;
        }
    }

    /// <summary>A number in the style of a list or page number; kinds not covered here are written in digits.</summary>
    private static string FormatListNumber(int number, Wp.NumberFormatValues? format)
    {
        string digits = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (format == Wp.NumberFormatValues.DecimalZero) return number is >= 0 and < 10 ? "0" + digits : digits;
        if ((format == Wp.NumberFormatValues.LowerLetter || format == Wp.NumberFormatValues.UpperLetter) && number is > 0 and <= 780)
        {
            // Word goes on after z with aa, bb, cc.
            string letters = new((char)((format == Wp.NumberFormatValues.UpperLetter ? 'A' : 'a') + (number - 1) % 26), (number - 1) / 26 + 1);
            return letters;
        }
        if ((format == Wp.NumberFormatValues.LowerRoman || format == Wp.NumberFormatValues.UpperRoman) && number is > 0 and < 4000)
        {
            var roman = new StringBuilder();
            foreach (var (value, mark) in new[] { (1000, "m"), (900, "cm"), (500, "d"), (400, "cd"), (100, "c"), (90, "xc"), (50, "l"), (40, "xl"), (10, "x"), (9, "ix"), (5, "v"), (4, "iv"), (1, "i") })
                for (; number >= value; number -= value) roman.Append(mark);
            return format == Wp.NumberFormatValues.UpperRoman ? roman.ToString().ToUpperInvariant() : roman.ToString();
        }
        return digits;
    }

    private sealed class WordStyles
    {
        private readonly Dictionary<string, Wp.Style> _byId = new(StringComparer.Ordinal);
        private readonly string? _defaultParagraph;
        private readonly OpenXmlElement? _defaultRun;

        public WordStyles(Wp.Styles? styles)
        {
            foreach (Wp.Style style in styles?.Elements<Wp.Style>() ?? [])
            {
                if (style.StyleId?.Value is not string id) continue;
                _byId.TryAdd(id, style);
                if (style.Type?.Value == Wp.StyleValues.Paragraph && style.Default?.Value == true) _defaultParagraph ??= id;
            }
            _defaultRun = styles?.DocDefaults?.RunPropertiesDefault?.RunPropertiesBaseStyle;
        }

        /// <summary>A style and those it is based on, nearest first.</summary>
        public IEnumerable<Wp.Style> Chain(string? id)
        {
            for (int depth = 0; depth < 12 && id is not null && _byId.TryGetValue(id, out Wp.Style? style); depth++)
            {
                yield return style;
                id = style.BasedOn?.Val?.Value;
            }
        }

        public IEnumerable<Wp.Style> ParagraphChain(string? id) => Chain(id ?? _defaultParagraph);

        /// <summary>A run property as it applies: set on the run, else by its character style, the paragraph's style or the document.</summary>
        public T? RunProperty<T>(Wp.RunProperties? direct, string? paragraphStyle) where T : OpenXmlElement =>
            direct?.GetFirstChild<T>()
            ?? Chain(direct?.RunStyle?.Val?.Value).Select(s => s.StyleRunProperties?.GetFirstChild<T>()).FirstOrDefault(p => p is not null)
            ?? ParagraphChain(paragraphStyle).Select(s => s.StyleRunProperties?.GetFirstChild<T>()).FirstOrDefault(p => p is not null)
            ?? _defaultRun?.GetFirstChild<T>();
    }
}
