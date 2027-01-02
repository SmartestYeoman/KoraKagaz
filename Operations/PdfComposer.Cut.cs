using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

/// <summary>What was taken out of a page: places (left, bottom, right, top) in page coordinates where the page may look different now, and where a note became part of the page.</summary>
internal sealed record CutReport(List<(double L, double B, double R, double T)> Changed, int Glyphs, int Pictures, int Lines)
{
    public List<(double L, double B, double R, double T)> Notes { get; init; } = [];
}

/// <summary>
/// Redaction that leaves the page as it is: only the letters, picture points and lines under the boxes are taken out of the file.
/// Whatever this code does not understand completely ends in <see cref="CannotCutException"/>; the page then becomes a picture as before.
/// The caller still compares the result with the original page, see <see cref="PdfRedaction"/>.
/// </summary>
internal sealed partial class PdfComposer
{
    private sealed class CannotCutException(string why) : Exception(why);

    private readonly record struct Mat(double A, double B, double C, double D, double E, double F)
    {
        public static readonly Mat One = new(1, 0, 0, 1, 0, 0);
        /// <summary>First this one, then <paramref name="n"/>.</summary>
        public Mat Then(Mat n) => new(A * n.A + B * n.C, A * n.B + B * n.D, C * n.A + D * n.C, C * n.B + D * n.D, E * n.A + F * n.C + n.E, E * n.B + F * n.D + n.F);
        public (double X, double Y) At(double x, double y) => (A * x + C * y + E, B * x + D * y + F);
        public Mat Inverse()
        {
            double det = A * D - B * C;
            if (Math.Abs(det) < 1e-12) throw new CannotCutException("flat matrix");
            return new(D / det, -B / det, -C / det, A / det, (C * F - D * E) / det, (B * E - A * F) / det);
        }
    }

    private readonly record struct Area(double L, double B, double R, double T)
    {
        public static Area Of(params (double X, double Y)[] p) => new(p.Min(q => q.X), p.Min(q => q.Y), p.Max(q => q.X), p.Max(q => q.Y));
        public static Area Of(Mat m, double l, double b, double r, double t) => Of(m.At(l, b), m.At(r, b), m.At(l, t), m.At(r, t));
        public bool Meets(Area o) => Math.Min(R, o.R) - Math.Max(L, o.L) > 0.01 && Math.Min(T, o.T) - Math.Max(B, o.B) > 0.01;
        public bool Holds(double x, double y) => x >= L && x <= R && y >= B && y <= T;
        public bool Holds(Area o, double slack) => o.L >= L - slack && o.R <= R + slack && o.B >= B - slack && o.T <= T + slack;
        public Area Join(Area o) => new(Math.Min(L, o.L), Math.Min(B, o.B), Math.Max(R, o.R), Math.Max(T, o.T));
    }

    private sealed class CutFont { public bool TwoBytes, Drawn; public required Func<int, double> Width; }

    private sealed record GState
    {
        public Mat Ctm = Mat.One;
        public double Tc, Tw, Th = 1, Tl, Size, Rise;
        public bool Unseen;
        public Area? Clip;
        public CutFont? Font;
    }

    /// <param name="gentle">For editing: only letters are taken out, everything else on the page stays as it is, also what this code does not understand.</param>
    /// <param name="angle">Only letters that run in this direction, in degrees: words under a slanted watermark are not part of it, and it is not part of them.</param>
    /// <param name="unseenOn">Only unseen text that stands on the line through one of these points. Boxes of recognised words overlap on a tilted scan, their lines do not.</param>
    /// <param name="drawings">With <paramref name="gentle"/>: lines and pictures that lie completely under the boxes go as well.</param>
    /// <param name="window">Only text of the cell with this frame, and all of it on that line, also what the cell cuts off.</param>
    private sealed class Cutter(PdfComposer owner, List<Area> boxes, bool gentle = false, bool drawings = false, double? angle = null, IReadOnlyList<System.Windows.Point>? unseenOn = null, Area? window = null, bool points = false, bool onlyPictures = false)
    {
        /// <summary>Some text could not be measured, so it is not known whether it lies under a box.</summary>
        public bool Unsure;
        /// <summary>A picture under a box could not be changed, so what it shows there is still in the file.</summary>
        public bool PictureKept;
        public readonly List<(double, double, double, double)> Changed = [];
        public int Glyphs, Pictures, Lines;
        private readonly Dictionary<Dict, CutFont> _fonts = new(ReferenceEqualityComparer.Instance);

        private bool Hit(Area a) => boxes.Exists(a.Meets);
        private bool OnLine(Mat glyph)
        {
            double long1 = Math.Sqrt(glyph.A * glyph.A + glyph.B * glyph.B);
            return long1 > 0 && unseenOn!.Any(p => Math.Abs((p.X - glyph.E) * glyph.B - (p.Y - glyph.F) * glyph.A) / long1 < 0.6);
        }
        private bool Under(Area a) => drawings && boxes.Exists(b => b.Holds(a, 0.4));
        private static readonly double[] s_heights = [-0.1, 0.04, 0.12, 0.23, 0.34, 0.45, 0.58, 0.7];
        private void Note(Area a) => Changed.Add((a.L, a.B, a.R, a.T));

        /// <summary>The content with everything under the boxes taken out, and the resources it needs. Resources that are no longer used are dropped.</summary>
        public (byte[] Content, Dict Resources) Run(byte[] content, Dict resources, Mat start, int depth, GState? outer = null)
        {
            if (depth > 12) throw new CannotCutException("forms nested too deeply");
            byte[] data = [.. content, .. "\n\n\n\n"u8];
            var r = new Reader(data, 0, 0);
            using var ms = new MemoryStream(content.Length + 256);
            var stack = new Stack<GState>();
            // A form goes on with the font and spacing of the page around it.
            GState g = (outer ?? new GState()) with { Ctm = start };
            Mat tm = Mat.One, tlm = Mat.One;
            var args = new List<object>();
            Dict fonts = owner.Get(resources, "/Font") as Dict ?? [], objects = owner.Get(resources, "/XObject") as Dict ?? [],
                 states = owner.Get(resources, "/ExtGState") as Dict ?? [], patterns = owner.Get(resources, "/Pattern") as Dict ?? [], props = owner.Get(resources, "/Properties") as Dict ?? [];
            var used = new Dict();
            var newPatterns = new Dict();
            var usedProps = new Dict();
            int made = 0;
            bool lost = false; // the place of the next letters is not known

            var marks = new Stack<(long At, int Length, string Plain, int Before)>();
            void CloseMark()
            {
                var (at, length, bare, before) = marks.Pop();
                if (at < 0 || Glyphs + Pictures + Lines == before) return;
                byte[] tail = ms.GetBuffer().AsSpan((int)at + length, (int)(ms.Length - at - length)).ToArray();
                ms.SetLength(at);
                Put(bare);
                ms.Write(tail);
            }

            // The path being built: its pieces, and where its text began
            var pieces = new List<(int From, int To, Area Box, bool Plain)>();
            int pathFrom = -1, clipOp = -1, clipLen = 0;
            (double X, double Y) pen = default, first = default;

            double N(int i) => i < args.Count && args[i] is Raw raw && double.TryParse(raw.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : throw new CannotCutException("a number is missing");
            string NameAt(int i) => i >= 0 && i < args.Count && args[i] is Name n ? n.Raw : throw new CannotCutException("a name is missing");
            void Put(string s) => ms.Write(Encoding.Latin1.GetBytes(s));
            void Grow((double X, double Y) p, int from, int to, bool plain)
            {
                if (pieces.Count == 0) throw new CannotCutException("a path without a start");
                var last = pieces[^1];
                pieces[^1] = (last.From, to, last.Box.Join(Area.Of(p)), last.Plain && plain);
            }
            // Straight and along an axis: a table line. Anything else could be a drawn letter.
            bool Straight((double X, double Y) a, (double X, double Y) b) => Math.Abs(a.X - b.X) < 0.05 || Math.Abs(a.Y - b.Y) < 0.05;

            while (true)
            {
                r.Skip();
                int from = r.At;
                if (from >= content.Length) break;
                args.Clear();
                string op;
                while (true)
                {
                    r.Skip();
                    byte b = data[r.At];
                    if (r.At >= content.Length) { op = ""; break; }
                    if (b is (byte)'/' or (byte)'[' or (byte)'(' or (byte)'<' or (byte)'+' or (byte)'-' or (byte)'.' || char.IsAsciiDigit((char)b)) { args.Add(r.Value()); continue; }
                    op = r.Token();
                    if (op is "true" or "false" or "null") { args.Add(new Raw(op)); continue; }
                    break;
                }
                if (op.Length == 0) break; // operands without an operator at the end do nothing
                int to = r.At;
                void Keep() { ms.Write(data, from, to - from); ms.WriteByte((byte)'\n'); }

                switch (op)
                {
                    case "q": stack.Push(g with { }); Keep(); break;
                    case "Q": if (stack.Count == 0) { if (gentle) { Keep(); break; } throw new CannotCutException("unbalanced graphics state"); } g = stack.Pop(); Keep(); break;
                    case "cm": g.Ctm = new Mat(N(0), N(1), N(2), N(3), N(4), N(5)).Then(g.Ctm); Keep(); break;
                    case "w": case "J": case "j": case "M": case "d": case "ri": case "i": Keep(); break;
                    case "g": case "rg": case "k": case "cs": case "G": case "RG": case "K": case "CS": Keep(); break;
                    case "sc": case "scn": case "SC": case "SCN":
                        if (gentle) { Keep(); break; }
                        if (args.Count > 0 && args[^1] is Name pn && patterns.TryGetValue(pn.Raw, out object? tile) && Tile(tile) is { } other)
                        {
                            string cutName;
                            do cutName = $"/KkCut{++made}"; while (patterns.ContainsKey(cutName) || newPatterns.ContainsKey(cutName));
                            newPatterns[cutName] = other;
                            foreach (object a in args.SkipLast(1)) Put(((Raw)a).Text + " ");
                            Put($"{cutName} {op}\n");
                        }
                        else
                        {
                            if (args.Count > 0 && args[^1] is Name keep && patterns.TryGetValue(keep.Raw, out object? same)) newPatterns[keep.Raw] = same;
                            Keep();
                        }
                        break;
                    case "sh": Keep(); break;
                    case "gs":
                        if (owner.Get(states, NameAt(0)) is Dict gs)
                        {
                            if (!gentle && owner.Get(gs, "/SMask") is Dict) throw new CannotCutException("a soft mask in the graphics state");
                            if (owner.Get(gs, "/Font") is List<object> gf) { g.Font = Known(owner.Resolve(gf[0]) as Dict); g.Size = double.Parse(((Raw)owner.Resolve(gf[1])).Text, CultureInfo.InvariantCulture); }
                        }
                        Keep(); break;

                    // ---- marked content: a replacement text (for ligatures, Hindi, screen readers) goes when something it stands for is cut ----
                    case "BMC": marks.Push((-1, 0, "", 0)); Keep(); break;
                    case "EMC": if (marks.Count > 0) CloseMark(); Keep(); break;
                    case "MP": Keep(); break;
                    case "DP": if (gentle) Keep(); break;
                    case "BDC":
                        if (args[1] is Dict)
                        {
                            marks.Push((ms.Length, to - from + 1, NameAt(0) + " BMC\n", Glyphs + Pictures + Lines));
                            Keep();
                        }
                        else
                        {
                            string key = NameAt(1);
                            if (gentle)
                            {
                                marks.Push(owner.Get(props, key) is Dict says && says.ContainsKey("/ActualText") ? (ms.Length, to - from + 1, NameAt(0) + " BMC\n", Glyphs + Pictures + Lines) : (-1, 0, "", 0));
                                Keep();
                                break;
                            }
                            marks.Push((-1, 0, "", 0));
                            if (owner.Get(props, key) is Dict layer && owner.Get(layer, "/Type") is Name { Raw: "/OCG" or "/OCMD" }) { usedProps[key] = props[key]; Keep(); }
                            else Put(NameAt(0) + " BMC\n");
                        }
                        break;

                    // ---- text ----
                    case "BT": tm = tlm = Mat.One; lost = false; Keep(); break;
                    case "ET": Keep(); break;
                    case "Tc": g.Tc = N(0); Keep(); break;
                    case "Tw": g.Tw = N(0); Keep(); break;
                    case "Tz": g.Th = N(0) / 100; Keep(); break;
                    case "TL": g.Tl = N(0); Keep(); break;
                    case "Ts": g.Rise = N(0); Keep(); break;
                    case "Tr": g.Unseen = N(0) == 3; Keep(); break;
                    case "Tf": g.Font = Known(owner.Get(fonts, NameAt(0)) as Dict); g.Size = N(1); Keep(); break;
                    case "Td": lost = false; tm = tlm = new Mat(1, 0, 0, 1, N(0), N(1)).Then(tlm); Keep(); break;
                    case "TD": lost = false; g.Tl = -N(1); tm = tlm = new Mat(1, 0, 0, 1, N(0), N(1)).Then(tlm); Keep(); break;
                    case "Tm": lost = false; tm = tlm = new Mat(N(0), N(1), N(2), N(3), N(4), N(5)); Keep(); break;
                    case "T*": NextLine(); Keep(); break;
                    case "Tj": if (Show([args[0]]) is { } tj) Put(tj); else Keep(); break;
                    case "TJ": if (Show(args[0] as List<object> ?? throw new CannotCutException("text without an array")) is { } array) Put(array); else Keep(); break;
                    case "'": NextLine(); if (Show([args[0]]) is { } quote) Put("T*\n" + quote); else Keep(); break;
                    case "\"":
                        g.Tw = N(0); g.Tc = N(1); NextLine();
                        if (Show([args[2]]) is { } both) Put($"{((Raw)args[0]).Text} Tw {((Raw)args[1]).Text} Tc T*\n{both}"); else Keep();
                        break;

                    // ---- pictures and forms ----
                    case "Do":
                        string name = NameAt(0);
                        if (!objects.TryGetValue(name, out object? held) || owner.Resolve(held) is not StreamObj x) break; // leads nowhere, draws nothing
                        object? now = owner.Get(x.Head, "/Subtype") is Name { Raw: "/Form" } ? Form(held, x) : Image(held, x);
                        if (now is null) break;
                        if (ReferenceEquals(now, held)) { used[name] = held; Keep(); break; }
                        string fresh;
                        do fresh = $"/KkCut{++made}"; while (objects.ContainsKey(fresh));
                        used[fresh] = now;
                        Put(fresh + " Do\n");
                        break;
                    case "BI":
                        int bodyAt = r.PastInlineImage(content.Length);
                        to = r.At;
                        if (gentle) { if (!Under(Area.Of(g.Ctm, 0, 0, 1, 1))) Keep(); else { Pictures++; Note(Area.Of(g.Ctm, 0, 0, 1, 1)); } break; }
                        if (!Hit(Area.Of(g.Ctm, 0, 0, 1, 1))) { Keep(); break; }
                        object? inline = Image(new Ref(-1), owner.Inline(data, from + 2, bodyAt, " \n\r\t\0".Contains((char)data[to - 3]) ? to - 3 : to - 2, owner.Get(resources, "/ColorSpace") as Dict));
                        if (inline is null) break;
                        string own;
                        do own = $"/KkCut{++made}"; while (objects.ContainsKey(own));
                        used[own] = inline;
                        Put(own + " Do\n");
                        break;

                    // ---- lines and areas ----
                    case "m": Begin(); pen = first = g.Ctm.At(N(0), N(1)); pieces.Add((from, to, Area.Of(pen), true)); break;
                    case "l": { var p = g.Ctm.At(N(0), N(1)); Grow(p, from, to, Straight(pen, p)); pen = p; break; }
                    case "c": Curve(0, 2, 4); break;
                    case "v": case "y": Curve(0, 2); break;
                    case "h": if (pieces.Count > 0) { Grow(first, from, to, Straight(pen, first)); pen = first; } break;
                    case "re":
                        {
                            Begin();
                            double x0 = N(0), y0 = N(1), x1 = x0 + N(2), y1 = y0 + N(3);
                            pieces.Add((from, to, Area.Of(g.Ctm, x0, y0, x1, y1), Straight(g.Ctm.At(x0, y0), g.Ctm.At(x1, y0)) && Straight(g.Ctm.At(x0, y0), g.Ctm.At(x0, y1))));
                            pen = first = g.Ctm.At(x0, y0);
                            break;
                        }
                    case "W": case "W*": clipOp = from; clipLen = to - from; break;
                    case "n": case "S": case "s": case "f": case "F": case "f*": case "B": case "B*": case "b": case "b*": Paint(); break;
                    default: if (gentle) { Keep(); break; } throw new CannotCutException("unknown operator");
                }

                void NextLine() { lost = false; tm = tlm = new Mat(1, 0, 0, 1, 0, -g.Tl).Then(tlm); }
                CutFont? Known(Dict? d)
                {
                    try { return FontOf(d); }
                    catch (CannotCutException) when (gentle) { return null; }
                }
                bool Gone(Area a) => gentle ? Under(a) : boxes.Exists(b => b.Holds(a, 0.5));
                void Begin() { if (pathFrom < 0) pathFrom = from; }
                void Curve(params int[] at)
                {
                    foreach (int i in at) { var p = g.Ctm.At(N(i), N(i + 1)); Grow(p, from, to, false); pen = p; }
                }

                void Paint()
                {
                    // A clipping path draws nothing itself, so it stays whole.
                    bool drop = false;
                    if (op != "n" && !(gentle && (!drawings || clipOp >= 0)))
                    {
                        foreach (var p in pieces)
                        {
                            if (!Hit(p.Box)) continue;
                            if (Gone(p.Box)) { drop = true; Lines++; Note(p.Box); continue; }
                            if (!gentle && !p.Plain) throw new CannotCutException("a drawing that is only partly covered");
                        }
                    }
                    if (drop && clipOp >= 0) throw new CannotCutException("a covered drawing that also clips");
                    foreach (var p in pieces)
                        if (!drop || !(Hit(p.Box) && Gone(p.Box))) { ms.Write(data, p.From, p.To - p.From); ms.WriteByte((byte)'\n'); }
                    if (clipOp >= 0) { ms.Write(data, clipOp, clipLen); ms.WriteByte((byte)'\n'); }
                    if (clipOp >= 0 && pieces.Count > 0)
                    {
                        Area c = pieces.Select(p => p.Box).Aggregate((a, b) => a.Join(b));
                        g.Clip = g.Clip is Area o ? new Area(Math.Max(o.L, c.L), Math.Max(o.B, c.B), Math.Min(o.R, c.R), Math.Min(o.T, c.T)) : c;
                    }
                    Put((pieces.Count > 0 && drop && pieces.TrueForAll(p => Gone(p.Box)) ? "n" : op) + "\n");
                    pieces.Clear();
                    pathFrom = clipOp = -1;
                }

                // What a cell cuts off lies unseen under the cells beside it: it belongs to its own cell and not to the one above it.
                bool Chosen(Mat at, double w)
                {
                    if (!gentle || drawings || unseenOn is not null) return Covered(at, w);
                    if (window is Area cell && !(g.Clip is Area own && own.Holds(cell, 0.6) && cell.Holds(own, 0.6))) return false;
                    Area letter = Area.Of(at, 0, 0, Math.Max(w, 0.05), 0.7);
                    if (g.Clip is not Area seen || g.Unseen || seen.Meets(letter)) return Covered(at, w);
                    return window is not null && boxes.Exists(b => (letter.B + letter.T) / 2 is var y && y >= b.B && y <= b.T);
                }

                // Null when nothing of this text is covered.
                string? Show(List<object> parts)
                {
                    if (gentle && (g.Font is null || lost)) { lost = Unsure = true; return null; }
                    CutFont font = g.Font ?? throw new CannotCutException("text without a font");
                    var sb = new StringBuilder("[");
                    bool cut = false;
                    double gap = 0; // what was taken out since the last letter that stays, in thousandths of the font size
                    void Gap() { if (gap != 0) sb.Append(' ').Append(gap.ToString("0.###", CultureInfo.InvariantCulture)).Append(' '); gap = 0; }
                    foreach (object part in parts)
                    {
                        if (part is not Raw raw) throw new CannotCutException("something that is no text");
                        if (raw.Text[0] is not ('(' or '<'))
                        {
                            double shift = double.Parse(raw.Text, CultureInfo.InvariantCulture);
                            gap += shift;
                            tm = new Mat(1, 0, 0, 1, -shift / 1000 * g.Size * g.Th, 0).Then(tm);
                            continue;
                        }
                        byte[] codes = BytesOf(raw);
                        int size = font.TwoBytes ? 2 : 1;
                        if (codes.Length % size != 0) throw new CannotCutException("half a letter");
                        bool open = false;
                        for (int i = 0; i < codes.Length; i += size)
                        {
                            int code = size == 1 ? codes[i] : codes[i] << 8 | codes[i + 1];
                            double w = font.Width(code), extra = g.Tc + (size == 1 && code == 32 ? g.Tw : 0);
                            Mat at = new Mat(g.Size * g.Th, 0, 0, g.Size, 0, g.Rise).Then(tm).Then(g.Ctm);
                            if ((unseenOn is null || (g.Unseen && OnLine(at))) && Chosen(at, w))
                            {
                                if (font.Drawn && !gentle) throw new CannotCutException("letters that are drawings");
                                if (g.Size == 0) throw new CannotCutException("text without a size");
                                if (open) { sb.Append('>'); open = false; }
                                gap -= w * 1000 + extra * 1000 / g.Size;
                                cut = true;
                                Glyphs++;
                                Note(Area.Of(at, -0.25, -0.35, w + 0.25, 1.1));
                            }
                            else
                            {
                                if (!open) { Gap(); sb.Append('<'); open = true; }
                                sb.Append(Convert.ToHexString(codes, i, size));
                            }
                            tm = new Mat(1, 0, 0, 1, (w * g.Size + extra) * g.Th, 0).Then(tm);
                        }
                        if (open) sb.Append('>');
                    }
                    Gap();
                    return cut ? sb.Append("] TJ\n").ToString() : null;
                }
            }
            if (pieces.Count > 0) pieces.Clear(); // a path that is never painted
            while (marks.Count > 0) CloseMark();
            for (; stack.Count > 0; stack.Pop()) Put("Q\n");

            var result = new Dict(resources);
            if (gentle)
            {
                if (used.Count > 0) { var all = new Dict(objects); foreach (var (k, v) in used) all[k] = v; result["/XObject"] = all; }
                return (ms.ToArray(), result);
            }
            result.Remove("/XObject"); result.Remove("/Properties"); result.Remove("/Pattern");
            if (newPatterns.Count > 0) result["/Pattern"] = newPatterns;
            if (used.Count > 0) result["/XObject"] = used;
            if (usedProps.Count > 0) result["/Properties"] = usedProps;
            return (ms.ToArray(), result);

            // Null when the pattern can stay. A pattern is drawn again and again, so what one box hides is taken out of the tile and with it
            // out of every repetition; if that shows elsewhere, the comparison with the original page turns the page into a picture.
            object? Tile(object held)
            {
                if (owner.Resolve(held) is not StreamObj x) return null; // a run of colours
                Mat m = MatrixOf2(x).Then(start);
                double[] v = owner.Get(x.Head, "/BBox") is List<object> { Count: 4 } bb ? [.. bb.Select(owner.Number)] : throw new CannotCutException("a pattern without a size");
                Area cell = Area.Of(m, Math.Min(v[0], v[2]), Math.Min(v[1], v[3]), Math.Max(v[0], v[2]), Math.Max(v[1], v[3]));
                bool lettersOrPictures = owner.Get(x.Head, "/Resources") is not Dict has || has.ContainsKey("/Font") || has.ContainsKey("/XObject") || has.ContainsKey("/Pattern");
                if (!lettersOrPictures && cell.R - cell.L <= 24 && cell.T - cell.B <= 24) return null; // hatching
                double sx = owner.Number(owner.Get(x.Head, "/XStep") ?? throw new CannotCutException("a pattern without steps")), sy = owner.Number(owner.Get(x.Head, "/YStep") ?? throw new CannotCutException("a pattern without steps"));
                Mat back = m.Inverse();
                var moved = new List<Area>();
                var shifts = new List<(double X, double Y)>();
                foreach (Area b in boxes)
                {
                    Area at = Area.Of(back, b.L, b.B, b.R, b.T);
                    double l = Math.Min(v[0], v[2]), r2 = Math.Max(v[0], v[2]), lo = Math.Min(v[1], v[3]), hi = Math.Max(v[1], v[3]), ax = Math.Abs(sx), ay = Math.Abs(sy);
                    if (ax < 0.001 || ay < 0.001) throw new CannotCutException("a pattern without steps");
                    int i0 = (int)Math.Floor((at.L - r2) / ax), i1 = (int)Math.Ceiling((at.R - l) / ax), j0 = (int)Math.Floor((at.B - hi) / ay), j1 = (int)Math.Ceiling((at.T - lo) / ay);
                    if ((long)(i1 - i0 + 1) * (j1 - j0 + 1) > 400) throw new CannotCutException("a small pattern under a box");
                    for (int i = i0; i <= i1; i++)
                        for (int j = j0; j <= j1; j++)
                        {
                            double dx = m.A * i * ax + m.C * j * ay, dy = m.B * i * ax + m.D * j * ay;
                            Area one = new(b.L - dx, b.B - dy, b.R - dx, b.T - dy);
                            if (one.Meets(cell)) { moved.Add(one); shifts.Add((dx, dy)); }
                        }
                }
                if (moved.Count == 0) return null;
                var inner = new Cutter(owner, moved);
                var (body, res) = inner.Run(owner.Decoded(x), owner.Get(x.Head, "/Resources") as Dict ?? resources, m, depth + 1);
                Glyphs += inner.Glyphs; Pictures += inner.Pictures; Lines += inner.Lines;
                foreach (var (l, b, r3, t) in inner.Changed)
                    foreach (var (dx, dy) in shifts.Distinct())
                        if (Hit(new Area(l + dx - 2, b + dy - 2, r3 + dx + 2, t + dy + 2))) Changed.Add((l + dx, b + dy, r3 + dx, t + dy));
                return owner.Packed(new Dict(x.Head) { ["/Resources"] = res }, body);
            }

            Mat MatrixOf2(StreamObj x) => owner.MatrixOf(owner.Get(x.Head, "/Matrix"));

            object? Form(object held, StreamObj x)
            {
                Mat m = owner.MatrixOf(owner.Get(x.Head, "/Matrix")).Then(g.Ctm);
                if (owner.Get(x.Head, "/BBox") is not List<object> { Count: 4 } bb) throw new CannotCutException("a form without a size");
                double[] v = [.. bb.Select(owner.Number)];
                if (!Hit(Area.Of(m, Math.Min(v[0], v[2]), Math.Min(v[1], v[3]), Math.Max(v[0], v[2]), Math.Max(v[1], v[3])))) return held;
                int before = Glyphs + Pictures + Lines;
                byte[] body;
                try { body = owner.Decoded(x); }
                catch (CannotCutException) when (gentle) { Unsure = true; return held; }
                var (inner, res) = Run(body, owner.Get(x.Head, "/Resources") as Dict ?? resources, m, depth + 1, g);
                if (gentle && Glyphs + Pictures + Lines == before) return held;
                var head = new Dict(x.Head) { ["/Resources"] = res };
                foreach (string k in new[] { "/PieceInfo", "/Metadata", "/StructParents", "/StructParent", "/LastModified", "/Ref" }) head.Remove(k);
                return owner.Packed(head, inner);
            }

            object? Image(object held, StreamObj x)
            {
                Area place = Area.Of(g.Ctm, 0, 0, 1, 1);
                if (!Hit(place) || (gentle && !points && !Under(place))) return held;
                if (gentle && points && !Under(place))
                {
                    try { return Holed(held, x, place, 0.7); }
                    catch (CannotCutException) { PictureKept = true; return held; } // it is covered all the same
                }
                Pictures++;
                if (boxes.Exists(b => b.Holds(place, 0.5))) { Note(place); return null; }
                return Holed(held, x, place, 0);
            }

            object? Holed(object held, StreamObj x, Area place, double inset)
            {
                Mat back = g.Ctm.Inverse();
                int w = owner.Int(owner.Get(x.Head, "/Width")), h = owner.Int(owner.Get(x.Head, "/Height"));
                // Somewhat smaller where a cover comes over it, or a dark rim would be seen around that
                List<Area> under = [.. boxes.Where(b => b.R - b.L > 2 * inset && b.T - b.B > 2 * inset).Select(b => new Area(b.L + inset, b.B + inset, b.R - inset, b.T - inset)).Where(place.Meets)];
                if (under.Count == 0) return held;
                List<Area> holes = [.. under.Select(b => Area.Of(back, b.L, b.B, b.R, b.T))];
                if (owner.Get(x.Head, "/Mask") is StreamObj) throw new CannotCutException("a picture with a stencil");
                var blank = owner.Blacked(x, w, h, holes, paper: inset > 0);
                if (owner.Get(x.Head, "/SMask") is StreamObj soft)
                    blank.Head["/SMask"] = new Ref(owner.Add(owner.Blacked(soft, owner.Int(owner.Get(soft.Head, "/Width")), owner.Int(owner.Get(soft.Head, "/Height")), holes, paper: inset > 0)));
                foreach (string k in new[] { "/Metadata", "/PieceInfo", "/Alternates", "/OPI", "/StructParent" }) blank.Head.Remove(k);
                if (inset > 0) Pictures++;
                foreach (Area b in boxes.Where(place.Meets)) Note(new(b.L - 1.5, b.B - 1.5, b.R + 1.5, b.T + 1.5));
                return new Ref(owner.Add(blank));
            }
        }

        /// <summary>Whether a good part of the letter lies in the boxes. Twenty points of the area where letters have ink are looked at.</summary>
        private bool Covered(Mat glyph, double width)
        {
            if (onlyPictures) return false;
            Area all = Area.Of(glyph, 0, -0.3, Math.Max(width, 0.05), 1);
            if (!Hit(all)) return false;
            if (gentle)
            {
                if (angle is double way && Math.Abs(Math.IEEERemainder(Math.Atan2(glyph.B, glyph.A) * 180 / Math.PI - way, 360)) > 4) return false;
                // Of a letter that is far larger than what is rubbed out, such as one of a watermark, most must lie under it
                double em = Math.Sqrt(glyph.C * glyph.C + glyph.D * glyph.D);
                if (drawings && boxes.TrueForAll(b => em > 2 * Math.Min(b.R - b.L, b.T - b.B)))
                {
                    int under = 0;
                    for (int i = 1; i < 6; i++)
                        for (int j = 0; j < 4; j++) { var (gx, gy) = glyph.At(width * i / 6, j * 0.22); if (boxes.Exists(b => b.Holds(gx, gy))) under++; }
                    return under >= 12;
                }
                // The middle of the letter decides; low and high ones for signs like the full stop or the quotation mark
                double middle = width < 0.05 ? -0.2 : width / 2;
                return Array.Exists(s_heights, y => { var (mx, my) = glyph.At(middle, y); return boxes.Exists(b => b.Holds(mx, my)); });
            }
            int inside = 0;
            // Marks that sit on the letter before them have no width of their own.
            if (width < 0.05) (glyph, width) = (new Mat(1, 0, 0, 1, -0.5, 0).Then(glyph), 0.6);
            foreach (double y in new[] { 0.12, 0.23, 0.34, 0.45 })
            {
                var (mx, my) = glyph.At(width / 2, y);
                if (boxes.Exists(b => b.Holds(mx, my))) return true;
            }
            for (int i = 0; i < 5; i++)
                foreach (double y in new[] { -0.12, 0.1, 0.35, 0.6 })
                {
                    var (px, py) = glyph.At(width * (0.1 + 0.2 * i), y);
                    if (boxes.Exists(b => b.Holds(px, py))) inside++;
                }
            return inside >= 5;
        }

        private CutFont FontOf(Dict? d)
        {
            if (d is null) throw new CannotCutException("a font is missing");
            if (_fonts.TryGetValue(d, out CutFont? known)) return known;
            return _fonts[d] = owner.ReadFont(d);
        }
    }

    private CutFont ReadFont(Dict d)
    {
        string kind = (Get(d, "/Subtype") as Name)?.Raw ?? "";
        if (kind == "/Type0")
        {
            if (Get(d, "/Encoding") is not Name { Raw: "/Identity-H" }) throw new CannotCutException("a font with its own code table");
            if (Get(d, "/DescendantFonts") is not List<object> { Count: > 0 } kids || Resolve(kids[0]) is not Dict cid) throw new CannotCutException("a font without glyphs");
            var widths = new Dictionary<int, double>();
            if (Get(cid, "/W") is List<object> w)
                for (int i = 0; i + 1 < w.Count;)
                {
                    int start = Int(w[i]);
                    if (Resolve(w[i + 1]) is List<object> each) { for (int k = 0; k < each.Count; k++) widths[start + k] = Number(each[k]) / 1000; i += 2; }
                    else
                    {
                        if (i + 2 >= w.Count) break;
                        int end = Int(w[i + 1]);
                        if (end - start > 70000) throw new CannotCutException("a font with odd widths");
                        double same = Number(w[i + 2]) / 1000;
                        for (int k = start; k <= end; k++) widths[k] = same;
                        i += 3;
                    }
                }
            double usual = Get(cid, "/DW") is { } dw ? Number(dw) / 1000 : 1;
            return new() { TwoBytes = true, Width = c => widths.GetValueOrDefault(c, usual) };
        }
        double unit = kind == "/Type3" ? MatrixOf(Get(d, "/FontMatrix")).A : 0.001;
        if (Get(d, "/Widths") is List<object> list)
        {
            int start = Int(Get(d, "/FirstChar"));
            double missing = Get(d, "/FontDescriptor") is Dict fd && Get(fd, "/MissingWidth") is { } mw ? Number(mw) : 0;
            double[] each = [.. list.Select(Number)];
            return new() { Drawn = kind == "/Type3", Width = c => (c >= start && c - start < each.Length ? each[c - start] : missing) * unit };
        }
        if (kind == "/Type3" || (Get(d, "/FontDescriptor") is Dict f && (f.ContainsKey("/FontFile") || f.ContainsKey("/FontFile2") || f.ContainsKey("/FontFile3")))) throw new CannotCutException("a font without widths");
        return new() { Width = StandardWidths((Get(d, "/BaseFont") as Name)?.Raw.TrimStart('/') ?? "") };
    }

    private static Func<int, double> StandardWidths(string font)
    {
        string f = font.ToLowerInvariant();
        bool bold = f.Contains("bold"), slant = f.Contains("italic") || f.Contains("oblique");
        if (f.Contains("symbol") || f.Contains("dingbat")) throw new CannotCutException("a symbol font without widths");
        string name = f.Contains("courier") ? "Courier" : f.Contains("times") ? "Times" : f.Contains("helvetica") || f.Contains("arial") ? "Helvetica" : throw new CannotCutException("a font without widths");
        string style = (bold, slant, name == "Times") switch { (false, false, true) => "-Roman", (true, true, true) => "-BoldItalic", (false, true, true) => "-Italic", (true, true, _) => "-BoldOblique", (true, _, _) => "-Bold", (_, true, _) => "-Oblique", _ => "" };
        double[] widths = new double[256];
        char[] letters = CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetChars([.. Enumerable.Range(0, 256).Select(i => (byte)i)]);
        lock (PdfiumNative.SyncRoot)
        {
            IntPtr doc = PdfiumNative.FPDF_CreateNewDocument(), h = IntPtr.Zero;
            try
            {
                h = PdfiumNative.FPDFText_LoadStandardFont(doc, name + style);
                if (h == IntPtr.Zero) throw new CannotCutException("a font without widths");
                for (int c = 32; c < 256; c++) if (PdfiumNative.FPDFFont_GetGlyphWidth(h, letters[c], 1000f, out float w)) widths[c] = w / 1000;
            }
            finally { PdfiumNative.FPDFFont_Close(h); if (doc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(doc); }
        }
        return c => widths[c];
    }

    private double Number(object o) => Resolve(o) is Raw r && double.TryParse(r.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : throw new CannotCutException("a number is missing");

    private Mat MatrixOf(object? o) => o is List<object> { Count: 6 } m ? new(Number(m[0]), Number(m[1]), Number(m[2]), Number(m[3]), Number(m[4]), Number(m[5])) : Mat.One;

    private static byte[] BytesOf(Raw s)
    {
        if (s.Text[0] == '<')
        {
            string hex = string.Concat(s.Text[1..^1].Where(char.IsAsciiHexDigit));
            return Convert.FromHexString(hex.Length % 2 == 1 ? hex + "0" : hex);
        }
        return StringBytes(s.Text);
    }

    // ---- streams ----

    private List<(string Filter, Dict Options)> Filters(Dict head)
    {
        object? f = Get(head, "/Filter"), p = Get(head, "/DecodeParms");
        if (f is null or Raw) return [];
        if (f is Name one) return [(one.Raw, p as Dict ?? (p is List<object> { Count: > 0 } pl ? Resolve(pl[0]) as Dict : null) ?? [])];
        var options = p as List<object> ?? [];
        return [.. ((List<object>)f).Select((x, i) => (((Name)Resolve(x)).Raw, (i < options.Count ? Resolve(options[i]) as Dict : null) ?? new Dict()))];
    }

    /// <param name="all">False to stop before a photo or fax format, which is a picture and not packed text.</param>
    private byte[] Decoded(StreamObj s, bool all = true)
    {
        byte[] data = s.Data.AsSpan(s.Start, s.Length).ToArray();
        foreach (var (filter, o) in Filters(s.Head))
        {
            if (!all && filter is ("/DCTDecode" or "/CCITTFaxDecode" or "/JBIG2Decode")) return data;
            switch (filter)
            {
                case "/ASCIIHexDecode": data = FromHex(data); continue;
                case "/ASCII85Decode": data = From85(data); continue;
                case "/RunLengthDecode": data = FromRuns(data); continue;
                case "/LZWDecode": data = FromLzw(data, Get(o, "/EarlyChange") is { } early ? Int(early) : 1); break;
                case "/FlateDecode":
                    using (var ms = new MemoryStream())
                    {
                        using (var z = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress)) z.CopyTo(ms);
                        data = ms.ToArray();
                    }
                    break;
                default: throw new CannotCutException($"packed with {filter}");
            }
            data = Unpredicted(data, Get(o, "/Predictor") is { } p ? Int(p) : 1, Get(o, "/Colors") is { } c ? Int(c) : 1, Get(o, "/BitsPerComponent") is { } b ? Int(b) : 8, Get(o, "/Columns") is { } w ? Int(w) : 1);
        }
        return data;
    }

    // The ways of packing of old programs and scanners. What is cut off or wrong ends the data; nothing is made up.

    internal static byte[] FromHex(byte[] d)
    {
        var o = new List<byte>(d.Length / 2);
        int half = -1;
        foreach (byte b in d)
        {
            if (b == '>') break;
            if (b is <= 32) continue;
            if (!char.IsAsciiHexDigit((char)b)) throw new CannotCutException("broken hex data");
            int v = Convert.ToInt32(((char)b).ToString(), 16);
            if (half < 0) half = v; else { o.Add((byte)(half << 4 | v)); half = -1; }
        }
        if (half >= 0) o.Add((byte)(half << 4));
        return [.. o];
    }

    internal static byte[] From85(byte[] d)
    {
        var o = new List<byte>(d.Length);
        uint v = 0;
        int n = 0;
        foreach (byte b in d)
        {
            if (b == '~') break;
            if (b is <= 32) continue;
            if (b == 'z' && n == 0) { o.AddRange([0, 0, 0, 0]); continue; }
            if (b is < (byte)'!' or > (byte)'u') throw new CannotCutException("broken base 85 data");
            v = unchecked(v * 85 + (uint)(b - '!'));
            if (++n < 5) continue;
            o.AddRange([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
            (v, n) = (0, 0);
        }
        if (n > 1)
        {
            for (int i = n; i < 5; i++) v = unchecked(v * 85 + 84);
            for (int i = 0; i < n - 1; i++) o.Add((byte)(v >> 24 - 8 * i));
        }
        return [.. o];
    }

    internal static byte[] FromRuns(byte[] d)
    {
        using var o = new MemoryStream();
        for (int i = 0; i < d.Length && d[i] != 128;)
        {
            int n = d[i++];
            if (n < 128) { int many = Math.Min(n + 1, d.Length - i); o.Write(d, i, many); i += many; }
            else if (i < d.Length) { for (int k = 0; k < 257 - n; k++) o.WriteByte(d[i]); i++; }
        }
        return o.ToArray();
    }

    internal static byte[] FromLzw(byte[] d, int early)
    {
        using var o = new MemoryStream();
        var words = new List<byte[]>(4096);
        void Fresh() { words.Clear(); for (int i = 0; i < 258; i++) words.Add(i < 256 ? [(byte)i] : []); }
        Fresh();
        byte[]? last = null;
        int bits = 0, held = 0, wide = 9;
        foreach (byte b in d)
        {
            held = held << 8 | b;
            bits += 8;
            if (bits < wide) continue;
            bits -= wide;
            int code = held >> bits & (1 << wide) - 1;
            held &= (1 << bits) - 1;
            if (code == 257) break;
            if (code == 256) { Fresh(); last = null; wide = 9; continue; }
            byte[] word = code < words.Count ? words[code] : last is not null && code == words.Count ? [.. last, last[0]] : throw new CannotCutException("broken LZW data");
            o.Write(word);
            if (last is not null && words.Count < 4096) words.Add([.. last, word[0]]);
            last = word;
            wide = words.Count + early >= 2048 ? 12 : words.Count + early >= 1024 ? 11 : words.Count + early >= 512 ? 10 : 9;
        }
        return o.ToArray();
    }

    /// <summary>Windows reads the fax format when it comes as a TIFF file, so the data gets the head of one.</summary>
    private byte[] Unfaxed(byte[] data, Dict options, int w, int h)
    {
        int k = Get(options, "/K") is { } kind ? Int(kind) : 0, columns = Get(options, "/Columns") is { } c ? Int(c) : 1728;
        if (columns != w || Get(options, "/EncodedByteAlign") is Raw { Text: "true" }) throw new CannotCutException("an unusual fax picture");
        return Unfaxed(data, k, Get(options, "/BlackIs1") is Raw { Text: "true" }, w, h) ?? throw new CannotCutException("an unusual fax picture");
    }

    /// <returns>One bit for each point as the PDF means it, or null when Windows reads another size.</returns>
    internal static byte[]? Unfaxed(byte[] data, int k, bool blackIsOne, int w, int h)
    {
        var tags = new SortedDictionary<ushort, uint> { [256] = (uint)w, [257] = (uint)h, [258] = 1, [259] = k < 0 ? 4u : 3u, [262] = 0, [273] = 0, [277] = 1, [278] = (uint)h, [279] = (uint)data.Length };
        if (k >= 0) tags[292] = k > 0 ? 1u : 0u;
        using var tiff = new MemoryStream();
        using (var o = new BinaryWriter(tiff, Encoding.ASCII, leaveOpen: true))
        {
            int start = 8 + 2 + tags.Count * 12 + 4;
            tags[273] = (uint)start;
            o.Write((ushort)0x4949); o.Write((ushort)42); o.Write(8u); o.Write((ushort)tags.Count);
            foreach (var (tag, value) in tags) { o.Write(tag); o.Write((ushort)4); o.Write(1u); o.Write(value); }
            o.Write(0u);
            o.Write(data);
        }
        tiff.Position = 0;
        var shot = new FormatConvertedBitmap(new TiffBitmapDecoder(tiff, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0], PixelFormats.BlackWhite, null, 0);
        if (shot.PixelWidth != w || shot.PixelHeight != h) return null;
        int row = (w + 7) / 8;
        byte[] raw = new byte[row * h];
        shot.CopyPixels(raw, row, 0); // 1 is white here, as in a PDF
        if (blackIsOne) for (int i = 0; i < raw.Length; i++) raw[i] ^= 0xFF;
        return raw;
    }

    /// <summary>A picture that stands in the page text, as a picture of its own.</summary>
    private StreamObj Inline(byte[] data, int headAt, int bodyAt, int bodyEnd, Dict? spaces)
    {
        var r = new Reader(data, headAt, 0);
        var head = new Dict { ["/Type"] = new Name("/XObject"), ["/Subtype"] = new Name("/Image") };
        static string Long(string s) => s switch
        {
            "/BPC" => "/BitsPerComponent", "/CS" => "/ColorSpace", "/D" => "/Decode", "/DP" => "/DecodeParms", "/F" => "/Filter", "/H" => "/Height", "/IM" => "/ImageMask", "/I" => "/Interpolate", "/W" => "/Width", _ => s
        };
        static string Value(string s) => s switch
        {
            "/G" => "/DeviceGray", "/RGB" => "/DeviceRGB", "/CMYK" => "/DeviceCMYK", "/I" => "/Indexed", "/AHx" => "/ASCIIHexDecode", "/A85" => "/ASCII85Decode", "/LZW" => "/LZWDecode", "/Fl" => "/FlateDecode", "/RL" => "/RunLengthDecode", "/CCF" => "/CCITTFaxDecode", "/DCT" => "/DCTDecode", _ => s
        };
        for (r.Skip(); data[r.At] == '/'; r.Skip())
        {
            string key = Long(((Name)r.Value()).Raw);
            r.Skip();
            object v = char.IsAsciiLetter((char)data[r.At]) ? new Raw(r.Token()) : r.Value();
            if (v is Name n) v = key == "/ColorSpace" && spaces?.GetValueOrDefault(n.Raw) is { } named ? named : new Name(Value(n.Raw));
            else if (v is List<object> list) for (int i = 0; i < list.Count; i++) if (list[i] is Name m) list[i] = new Name(Value(m.Raw));
            head[key] = v;
        }
        return new StreamObj(head, data, bodyAt, Math.Max(0, bodyEnd - bodyAt));
    }

    private static byte[] Unpredicted(byte[] d, int predictor, int colors, int bits, int columns)
    {
        if (predictor <= 1) return d;
        int bpp = Math.Max(1, colors * bits / 8), line = (colors * bits * columns + 7) / 8;
        if (predictor == 2)
        {
            if (bits != 8) throw new CannotCutException("an unusual way of packing");
            for (int r = 0; r < d.Length; r += line) for (int i = r + bpp; i < Math.Min(d.Length, r + line); i++) d[i] += d[i - bpp];
            return d;
        }
        int rows = (d.Length + line) / (line + 1);
        byte[] o = new byte[rows * line];
        for (int r = 0; r < rows; r++)
        {
            int kind = d[r * (line + 1)], at = r * line;
            for (int i = 0; i < line; i++)
            {
                int src = r * (line + 1) + 1 + i;
                if (src >= d.Length) break;
                int a = i >= bpp ? o[at + i - bpp] : 0, b = r > 0 ? o[at + i - line] : 0, c = i >= bpp && r > 0 ? o[at + i - line - bpp] : 0;
                int add = kind switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, 4 => Paeth(a, b, c), _ => throw new CannotCutException("an unusual way of packing") };
                o[at + i] = (byte)(d[src] + add);
            }
        }
        return o;
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private Ref Packed(Dict head, byte[] data) => new(Add(Pack(head, data)));

    private static StreamObj Pack(Dict head, byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        byte[] small = ms.ToArray();
        head.Remove("/DecodeParms");
        head["/Filter"] = new Name("/FlateDecode");
        head["/Length"] = Num(small.Length);
        return new StreamObj(head, small, 0, small.Length);
    }

    /// <summary>The quality a photo was saved with, from 1 to 100, read from the table that says how much was rounded away. 92 when unclear.</summary>
    private static int QualityOf(byte[] jpg)
    {
        for (int i = 2; i + 69 < jpg.Length && jpg[i] == 0xFF && jpg[i + 1] != 0xDA; i += 2 + (jpg[i + 2] << 8 | jpg[i + 3]))
        {
            if (jpg[i + 1] != 0xDB || jpg[i + 4] != 0) continue; // the table for brightness, eight bits
            double sum = 0;
            for (int k = 0; k < 64; k++) sum += jpg[i + 5 + k];
            double scale = sum / 3688 * 100; // 3688 is the sum of the standard table at quality 50
            return (int)Math.Round(scale <= 100 ? 100 - scale / 2 : 5000 / scale);
        }
        return 92;
    }

    /// <summary>The picture with its points under the holes set to nothing. Holes are given in the picture's own square from 0 to 1, bottom up.</summary>
    /// <param name="paper">Filled with the colour around it instead of black, for a part that gets a cover.</param>
    private StreamObj Blacked(StreamObj x, int w, int h, List<Area> holes, bool paper = false)
    {
        if (w <= 0 || h <= 0) throw new CannotCutException("a picture without a size");
        var filters = Filters(x.Head);
        var head = new Dict(x.Head);
        IEnumerable<(int X0, int Y0, int X1, int Y1)> Places() => holes.Select(a => (
            Math.Clamp((int)Math.Floor(a.L * w) - 1, 0, w), Math.Clamp((int)Math.Floor((1 - a.T) * h) - 1, 0, h),
            Math.Clamp((int)Math.Ceiling(a.R * w) + 1, 0, w), Math.Clamp((int)Math.Ceiling((1 - a.B) * h) + 1, 0, h)));
        // The points around a hole
        IEnumerable<(int X, int Y)> Rim(int x0, int y0, int x1, int y1)
        {
            for (int i = x0; i < x1; i++) { if (y0 > 0) yield return (i, y0 - 1); if (y1 < h) yield return (i, y1); }
            for (int i = y0; i < y1; i++) { if (x0 > 0) yield return (x0 - 1, i); if (x1 < w) yield return (x1, i); }
        }
        byte[] packed = Decoded(x, all: false);
        if (filters is [.., ("/DCTDecode", _)])
        {
            using var source = new MemoryStream(packed);
            BitmapFrame shot = new JpegBitmapDecoder(source, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
            if (shot.Format != PixelFormats.Gray8 && shot.Format != PixelFormats.Bgr24 || shot.PixelWidth != w || shot.PixelHeight != h) throw new CannotCutException("a photo with unusual colours");
            int n = shot.Format == PixelFormats.Gray8 ? 1 : 3, stride = w * n;
            byte[] px = new byte[stride * h];
            shot.CopyPixels(px, stride, 0);
            foreach (var (x0, y0, x1, y1) in Places()) for (int y = y0; y < y1; y++) if (x1 > x0) Array.Clear(px, y * stride + x0 * n, (x1 - x0) * n);
            if (paper)
                foreach (var (x0, y0, x1, y1) in Places())
                {
                    byte[][] rim = [.. Rim(x0, y0, x1, y1).Select(p => px.AsSpan(p.Y * stride + p.X * n, n).ToArray())];
                    if (rim.Length == 0) continue;
                    byte[] usual = [.. Enumerable.Range(0, n).Select(k => rim.Select(v => v[k]).Order().ElementAt(rim.Length / 2))];
                    for (int y = y0; y < y1; y++) for (int i = x0; i < x1; i++) usual.CopyTo(px, y * stride + i * n);
                }
            var enc = new JpegBitmapEncoder { QualityLevel = Math.Clamp(QualityOf(packed) + 3, 50, 95) };
            enc.Frames.Add(BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, shot.Format, null, px, stride)));
            using var ms = new MemoryStream();
            enc.Save(ms);
            byte[] jpg = ms.ToArray();
            head["/Filter"] = new Name("/DCTDecode");
            head.Remove("/DecodeParms");
            head["/Length"] = Num(jpg.Length);
            return new StreamObj(head, jpg, 0, jpg.Length);
        }
        byte[] raw = filters is [.., ("/CCITTFaxDecode", var fax)] ? Unfaxed(packed, fax, w, h)
            : filters is [.., ("/JBIG2Decode", var shared)] ? !shared.ContainsKey("/JBIG2Globals") && Jbig2.Decode(packed, w, h) is { } points ? points : throw new CannotCutException("an unusual black and white picture")
            : Decoded(x);
        int bits = Get(x.Head, "/ImageMask") is Raw { Text: "true" } ? 1 : Get(x.Head, "/BitsPerComponent") is { } b ? Int(b) : 8;
        // How many values a point has follows from the amount of data.
        int parts = Enumerable.Range(1, 4).FirstOrDefault(k => { long need = (long)((w * k * bits + 7) / 8) * h; return raw.Length >= need && raw.Length < need + Math.Max(h, 64) && (k == 1 || raw.Length > (long)((w * (k - 1) * bits + 7) / 8) * h + 64); });
        if (parts == 0) throw new CannotCutException("a picture with too little or too much data");
        int row = (w * parts * bits + 7) / 8;
        List<(int X0, int Y0, int X1, int Y1, ulong Usual)> fills = [];
        if (paper)
            foreach (var (x0, y0, x1, y1) in Places())
                if (Rim(x0, y0, x1, y1).GroupBy(p => Point(p.X, p.Y)).MaxBy(g => g.Count()) is { } most) fills.Add((x0, y0, x1, y1, most.Key));
        ulong Point(int px, int py)
        {
            ulong v = 0;
            for (int bit = px * parts * bits; bit < (px + 1) * parts * bits; bit++) v = v << 1 | (uint)(raw[py * row + bit / 8] >> 7 - bit % 8 & 1);
            return v;
        }
        foreach (var (x0, y0, x1, y1) in Places())
            for (int y = y0; y < y1; y++)
                for (int bit = x0 * parts * bits; bit < x1 * parts * bits;)
                    if (bit % 8 == 0 && bit + 8 <= x1 * parts * bits) { raw[y * row + bit / 8] = 0; bit += 8; }
                    else { raw[y * row + bit / 8] &= (byte)~(0x80 >> bit % 8); bit++; }
        foreach (var (x0, y0, x1, y1, usual) in fills)
            for (int y = y0; y < y1; y++)
                for (int px = x0, size = parts * bits; px < x1; px++)
                    for (int k = 0; k < size; k++)
                        if ((usual >> size - 1 - k & 1) != 0) raw[y * row + (px * size + k) / 8] |= (byte)(0x80 >> (px * size + k) % 8);
        if (bits * parts == 1 && Jbig2.Encode(raw, w, h) is { } tight && Jbig2.IsExact(tight, raw, w, h))
        {
            head.Remove("/DecodeParms");
            head["/Filter"] = new Name("/JBIG2Decode");
            head["/Length"] = Num(tight.Length);
            return new StreamObj(head, tight, 0, tight.Length);
        }
        return Pack(head, raw);
    }

    // ---- the page ----

    /// <summary>Takes what lies under the boxes out of a page. Notes, stamps and form fields become part of the page first, as they are seen on the screen.</summary>
    private CutReport CutPage(Source doc, Dict page, IReadOnlyList<PdfRect> rects)
    {
        List<Area> boxes = [.. rects.Select(r => new Area(Math.Min(r.Left, r.Right), Math.Min(r.Bottom, r.Top), Math.Max(r.Left, r.Right), Math.Max(r.Bottom, r.Top)))];
        var resources = new Dict(Get(page, "/Resources") as Dict ?? []);
        var xobjects = new Dict(Get(resources, "/XObject") as Dict ?? []);
        resources["/XObject"] = xobjects;
        using var ms = new MemoryStream();
        ms.Write("q\n"u8);
        object? contents = Get(page, "/Contents");
        foreach (object part in contents is List<object> all ? all : contents is null ? [] : [contents])
        {
            if (Resolve(part) is not StreamObj s) continue;
            ms.Write(Decoded(s));
            ms.WriteByte((byte)'\n');
        }
        ms.Write("Q\n"u8);
        int made = 0;
        var notes = new List<(double, double, double, double)>();
        foreach (object a in Get(page, "/Annots") as List<object> ?? [])
            if (Resolve(a) is Dict d && Look(d) is { } look && Get(d, "/Rect") is List<object> { Count: 4 } rect)
            {
                var form = (StreamObj)Resolve(look);
                double[] b = Get(form.Head, "/BBox") is List<object> { Count: 4 } bb ? [.. bb.Select(Number)] : throw new CannotCutException("a note without a size"), at = [.. rect.Select(Number)];
                Area inner = Area.Of(MatrixOf(Get(form.Head, "/Matrix")), Math.Min(b[0], b[2]), Math.Min(b[1], b[3]), Math.Max(b[0], b[2]), Math.Max(b[1], b[3]));
                double l = Math.Min(at[0], at[2]), bottom = Math.Min(at[1], at[3]), w = Math.Abs(at[2] - at[0]), h = Math.Abs(at[3] - at[1]);
                if (w <= 0 || h <= 0 || inner.R - inner.L <= 0 || inner.T - inner.B <= 0) continue;
                double sx = w / (inner.R - inner.L), sy = h / (inner.T - inner.B);
                string name;
                do name = $"/KkNote{++made}"; while (xobjects.ContainsKey(name));
                xobjects[name] = look;
                notes.Add((l, bottom, l + w, bottom + h));
                ms.Write(Encoding.ASCII.GetBytes($"q {R(sx)} 0 0 {R(sy)} {R(l - inner.L * sx)} {R(bottom - inner.B * sy)} cm {name} Do Q\n"));
            }
        var cutter = new Cutter(this, boxes);
        (byte[] content, Dict used) = cutter.Run(ms.ToArray(), resources, Mat.One, 0);
        var sb = new StringBuilder("q\n0 g\n");
        foreach (Area b in boxes) sb.Append(CultureInfo.InvariantCulture, $"{R(b.L - 0.6)} {R(b.B - 0.6)} {R(b.R - b.L + 1.2)} {R(b.T - b.B + 1.2)} re\n");
        sb.Append("f\nQ\n");

        List<object> links = KeptLinks(doc, page);
        foreach (string k in page.Keys.ToList()) if (k is not ("/Type" or "/MediaBox" or "/CropBox" or "/Rotate" or "/UserUnit" or "/Group")) page.Remove(k);
        page["/Resources"] = used;
        page["/Contents"] = Packed([], [.. content, .. Encoding.ASCII.GetBytes(sb.ToString())]);
        if (links.Count > 0) page["/Annots"] = links;
        return new CutReport(cutter.Changed, cutter.Glyphs, cutter.Pictures, cutter.Lines) { Notes = notes };

        static string R(double v) => v.ToString("0.#####", CultureInfo.InvariantCulture);
        object? Look(Dict d)
        {
            int flags = Int(Get(d, "/F"));
            if (Get(d, "/Subtype") is Name { Raw: "/Popup" or "/Link" } || (flags & 2) != 0) return null;
            if ((flags & (32 | 4)) == (32 | 4)) throw new CannotCutException("a note that is only seen in a print");
            if ((flags & 32) != 0) return null;
            if (Get(d, "/AP") is not Dict ap || !ap.TryGetValue("/N", out object? n)) return null;
            if (Resolve(n) is StreamObj) return n;
            return Resolve(n) is Dict looks && Get(d, "/AS") is Name state && looks.TryGetValue(state.Raw, out object? on) && Resolve(on) is StreamObj ? on : null;
        }
    }
}
