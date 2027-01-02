using System.Collections.Generic;
using System.Linq;

namespace KoraKagaz;

public static partial class PdfRedaction
{
    /// <summary>What is typed into the fields and comments of a document. It is no part of the page text, but it is as private.</summary>
    private sealed class Besides
    {
        private readonly Dictionary<int, List<(PdfRect Rect, string Label, string Text)>> _pages = [];

        public Besides(PdfEngine engine)
        {
            void Add(int page, PdfRect rect, string label, string? text)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                if (!_pages.TryGetValue(page, out var list)) _pages[page] = list = [];
                list.Add((rect, label, text));
            }
            foreach (PdfFormFieldInfo f in engine.ReadFormFields())
                if (f.Kind is PdfFormFieldKind.Text or PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox)
                    Add(f.PageIndex, f.Rect, string.IsNullOrWhiteSpace(f.Tooltip) ? f.Name : f.Tooltip, f.Value);
            foreach (PdfAnnotInfo a in engine.ReadAllAnnotations())
            {
                // The comment on a highlight is not what is highlighted: the box is a dot beside it, and the comment itself is cleaned
                bool own = a.Kind is PdfAnnotKind.StickyNote or PdfAnnotKind.Typewriter or PdfAnnotKind.Stamp or PdfAnnotKind.Image;
                double left = Math.Min(a.Rect.Left, a.Rect.Right), top = Math.Max(a.Rect.Top, a.Rect.Bottom);
                PdfRect rect = own ? a.Rect : new PdfRect(left - 6, top + 4, left - 2, top);
                Add(a.PageIndex, rect, "Comment", a.Contents);
                Add(a.PageIndex, rect, "Comment by", a.Author);
            }
        }

        public bool On(int page) => _pages.ContainsKey(page);

        /// <summary>The page text, followed by a line for each filled field and comment, which stands where the field is.</summary>
        public PageTextLayout With(int page, PageTextLayout layout)
        {
            if (!_pages.TryGetValue(page, out var list)) return layout;
            string known = CollapseSpaces(string.Concat(layout.Chars.Select(c => c.Unicode is 0 or > char.MaxValue ? ' ' : (char)c.Unicode)));
            var chars = new List<TextCharBox>(layout.Chars);
            var lines = new List<TextLineSpan>(layout.Lines);
            foreach (var (rect, label, text) in list)
            {
                // A highlight often holds the words it marks
                if (label == "Comment" && known.Contains(CollapseSpaces(text), StringComparison.OrdinalIgnoreCase)) continue;
                double l = Math.Min(rect.Left, rect.Right), r = Math.Max(rect.Left, rect.Right), b = Math.Min(rect.Bottom, rect.Top), t = Math.Max(rect.Bottom, rect.Top);
                int first = chars.Count, line = lines.Count;
                var seen = new List<int>();
                // The sign in front keeps the end of one text from being joined with the start of the next. The label has no place, so it cannot be blacked out
                foreach (char c in $"\n\u2022 {label}: ") chars.Add(new TextCharBox(chars.Count, c, false, 0, 0, 0, 0, line));
                foreach (char c in text)
                {
                    bool visible = !char.IsWhiteSpace(c);
                    if (visible) seen.Add(chars.Count);
                    chars.Add(visible ? new TextCharBox(chars.Count, c, true, l, r, b, t, line) : new TextCharBox(chars.Count, ' ', false, 0, 0, 0, 0, line));
                }
                lines.Add(new TextLineSpan(line, first, chars.Count - 1, l, r, b, t, seen));
            }
            return new PageTextLayout(page, [.. chars], lines, layout.PageRotation);
        }
    }
}
