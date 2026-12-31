using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace KoraKagaz;

/// <summary>One line found on the page. Corners run clockwise from the top left, in pixels of the image that was given.</summary>
internal sealed record PpOcrLine((float X, float Y)[] Corners, string Text, float Score, List<OcrWordBox> Words);

/// <summary>
/// Reads text with the PP-OCR models: one model finds the lines, a second one reads each line. The steps and settings follow
/// the reference implementation (RapidOCR 3) that was measured in OCR_ENGINE_DECISION.md, so results can be compared.
/// Runs on this computer only. Models are loaded once and shared; a loaded model may be used by several threads.
/// </summary>
internal sealed class PpOcrEngine
{
    public const int MaxSide = 2400;
    private const int MinSide = 736, LineHeight = 48;

    // Lines are read side by side, one processor core each: a third faster than all cores on groups of six.
    private static readonly int s_readers = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

    /// <summary>Lines are found on a copy with this longest side, and read from the full picture. Settable for measurements.</summary>
    internal static int FindSide { get; set; } = 1280;

    /// <summary>When the typical line is lower than this on that copy, lines are looked for again on a larger copy. Settable for measurements.</summary>
    internal static int SmallLine { get; set; } = 19;

    /// <summary>Typical line height found on the last page, for measurements.</summary>
    internal static double LastLineHeight { get; private set; }

    /// <summary>White space after the line, or the model may drop its last letter. Settable for measurements.</summary>
    internal static int Margin { get; set; } = 16;

    /// <summary>Longest side of the page picture asked for. Settable for measurements.</summary>
    internal static int RenderSide { get; set; } = MaxSide;

    /// <summary>Shortest strip given to the reading model, in pixels. Settable for measurements.</summary>
    internal static int ShortestStrip { get; set; } = 160;

    private const float InkThreshold = 0.3f, BoxThreshold = 0.5f, Unclip = 1.6f;
    /// <summary>Lines the model is less sure of are left out. Settable for measurements.</summary>
    internal static float MinLineScore { get; set; } = 0.4f;

    public const string DetectModel = "PP-OCRv6_det_small.onnx";
    public const string LatinModel = "PP-OCRv6_rec_small.onnx";
    public const string DevanagariModel = "devanagari_PP-OCRv5_rec_mobile.onnx";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Model>> s_models = new();

    private sealed record Model(InferenceSession Session, string[] Characters);

    public static string ModelFolder => Path.Combine(AppContext.BaseDirectory, "ocrmodels");

    private static bool s_runtimeLoads;

    /// <summary>The models are there and the runtime starts on this PC (it needs the Visual C++ runtime). A failure is tried again next time.</summary>
    public static bool IsAvailable
    {
        get
        {
            if (!File.Exists(Path.Combine(ModelFolder, DetectModel)) || !File.Exists(Path.Combine(ModelFolder, LatinModel))) return false;
            return s_runtimeLoads || (s_runtimeLoads = System.Runtime.InteropServices.NativeLibrary.TryLoad("onnxruntime", typeof(InferenceSession).Assembly, null, out _));
        }
    }

    public static bool CanReadHindi => IsAvailable && File.Exists(Path.Combine(ModelFolder, DevanagariModel));

    private static Model Load(string file) => s_models.GetOrAdd(file, f => new Lazy<Model>(() =>
    {
        // The runtime reports usage to Windows unless told otherwise. This app promises no telemetry.
        OrtEnv.Instance().DisableTelemetryEvents();
        using var options = new SessionOptions
        {
            IntraOpNumThreads = f == DetectModel ? s_readers : 1,
            EnableCpuMemArena = false, // the arena keeps the largest page's memory for good
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        var session = new InferenceSession(Path.Combine(ModelFolder, f), options);
        string[] characters = [];
        if (session.ModelMetadata.CustomMetadataMap.TryGetValue("character", out string? list))
            characters = ["", .. list.Split('\n').Select(c => c.TrimEnd('\r')), " "]; // 0 means "nothing here", the last one is a space
        return new Model(session, characters);
    })).Value;

    /// <param name="bgra">Pixels, 4 bytes each.</param>
    /// <param name="readModel"><see cref="LatinModel"/>, <see cref="DevanagariModel"/>, or null to choose for each line.</param>
    public static List<PpOcrLine> Read(byte[] bgra, int width, int height, string? readModel, CancellationToken ct) => Read(bgra, width, height, readModel, 0, out _, ct);

    /// <param name="sample">Above 0: read only this many lines, the longest, to judge which way up the page is.</param>
    /// <param name="sideways">Most lines run up or down the page. Unless a sample was asked for, nothing has been read then.</param>
    public static List<PpOcrLine> Read(byte[] bgra, int width, int height, string? readModel, int sample, out bool sideways, CancellationToken ct)
    {
        sideways = false;
        if (width < 8 || height < 8) return [];
        var page = Picture.FromBgra(bgra, width, height);
        Picture work = page;
        if (Math.Max(width, height) > MaxSide)
        {
            double r = MaxSide / (double)Math.Max(width, height);
            work = page.Resize(To32(width * r), To32(height * r));
        }
        List<(float X, float Y)[]> boxes = FindLines(work, FindSide, ct);
        if (boxes.Count > 0 && Math.Max(work.Width, work.Height) > FindSide)
        {
            double[] heights = [.. boxes.Select(b => Math.Min(Distance(b[0], b[3]), Distance(b[0], b[1]))).Order()];
            double typical = heights[heights.Length / 2] * FindSide / Math.Max(work.Width, work.Height);
            LastLineHeight = typical;
            if (typical < SmallLine)
                boxes = FindLines(work, (int)Math.Clamp(FindSide * SmallLine * 1.3 / Math.Max(1, typical), FindSide * 1.25, MaxSide), ct);
        }
        if (boxes.Count == 0) return [];
        sideways = boxes.Count(IsTall) * 2 > boxes.Count;
        if (sample > 0) boxes = [.. boxes.OrderByDescending(b => Math.Max(Distance(b[0], b[1]), Distance(b[0], b[3]))).Take(sample)];
        else if (sideways) return [];

        var lines = new PpOcrLine?[boxes.Count];
        Picture[] cuts = [.. boxes.Select(b => work.CutOut(b))];
        float sx = width / (float)work.Width, sy = height / (float)work.Height;
        var results = new (string Text, float Score, List<(float At, float Sure)> Places)[cuts.Length];
        void ReadAll(IEnumerable<int> which, string file, Func<string, bool> accept)
        {
            Model reader = Load(file);
            // Longest first, so that no core is left alone with a long line at the end.
            Parallel.ForEach([.. which.OrderByDescending(i => cuts[i].Width / (double)cuts[i].Height)], new ParallelOptions { MaxDegreeOfParallelism = s_readers, CancellationToken = ct }, i =>
            {
                var read = ReadLine(cuts[i], reader, ct);
                if (accept(read.Text)) results[i] = read;
            });
        }

        ReadAll(Enumerable.Range(0, cuts.Length), readModel ?? LatinModel, _ => true);
        if (readModel is null && File.Exists(Path.Combine(ModelFolder, DevanagariModel)))
            ReadAll(Enumerable.Range(0, cuts.Length).Where(i => MayBeHindi(results[i], cuts[i].Width / (double)cuts[i].Height)), DevanagariModel, t => t.Count(IsDevanagariLetter) >= 2);

        for (int i = 0; i < cuts.Length; i++)
        {
            var (text, score, places) = results[i];
            if (score < MinLineScore || string.IsNullOrWhiteSpace(text)) continue;
            text = PlainDigitsInMixedNumbers(text);
            (float X, float Y)[] box = [.. boxes[i].Select(p => (p.X * sx, p.Y * sy))];
            // A tall area was read lying on its side, starting from the top: its words follow the right edge.
            lines[i] = new PpOcrLine(box, text, score, Words(IsTall(box) ? [box[1], box[2], box[3], box[0]] : box, text, places));
        }
        return [.. lines.OfType<PpOcrLine>()];
    }

    private static bool IsDevanagariLetter(char c) => c is >= '\u0900' and <= '\u0965' or >= '\u0970' and <= '\u097F';

    /// <summary>
    /// The general model cannot read Hindi: it skips the words, or answers with Chinese signs or a low score. Any of these is a
    /// reason to read the line again with the Hindi model, whose answer is taken only when it really holds Hindi letters.
    /// </summary>
    private static bool MayBeHindi((string Text, float Score, List<(float At, float Sure)> Places) read, double lineShape)
    {
        if (string.IsNullOrWhiteSpace(read.Text) || read.Score < 0.90f) return true;
        if (read.Text.Any(c => c >= '\u0900' && char.IsLetter(c))) return true;
        // A stretch without any letter that is wider than 1.5 times the line height.
        double last = 0;
        for (int i = 0; i < read.Text.Length; i++)
        {
            if (char.IsWhiteSpace(read.Text[i])) continue;
            if ((read.Places[i].At - last) * lineShape > 1.5) return true;
            last = read.Places[i].At;
        }
        return (1 - last) * lineShape > 1.5;
    }

    /// <summary>"१5,73,616.60" mixes two kinds of digits, which no one writes: the model slipped. Numbers wholly in Hindi digits stay.</summary>
    internal static string PlainDigitsInMixedNumbers(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"[\d.,/\-]*\d[\d.,/\-]*", m =>
        m.Value.Any(char.IsAsciiDigit) ? string.Concat(m.Value.Select(c => char.IsDigit(c) ? (char)('0' + (int)char.GetNumericValue(c)) : c)) : m.Value);

    /// <summary>Groups lines into rows, top to bottom and left to right, on a page that may be tilted.</summary>
    public static List<List<PpOcrLine>> Rows(List<PpOcrLine> lines)
    {
        if (lines.Count == 0) return [];
        double[] tilts = [.. lines.Select(l => Math.Atan2(l.Corners[1].Y - l.Corners[0].Y, l.Corners[1].X - l.Corners[0].X)).Order()];
        double tilt = (tilts[(tilts.Length - 1) / 2] + tilts[tilts.Length / 2]) / 2, cos = Math.Cos(-tilt), sin = Math.Sin(-tilt);
        var items = lines.Select(l =>
        {
            double[] ys = [.. l.Corners.Select(p => p.X * sin + p.Y * cos)];
            return (Line: l, Mid: ys.Average(), Left: l.Corners.Min(p => p.X * cos - p.Y * sin), Height: ys.Max() - ys.Min());
        }).OrderBy(i => i.Mid).ThenBy(i => i.Left).ToList();
        var rows = new List<List<(PpOcrLine Line, double Mid, double Left, double Height)>>();
        foreach (var it in items)
        {
            if (rows.Count > 0 && it.Mid - rows[^1].Average(i => i.Mid) < 0.5 * Math.Min(it.Height, rows[^1].Select(i => i.Height).Order().ElementAt(rows[^1].Count / 2)))
                rows[^1].Add(it);
            else rows.Add([it]);
        }
        return [.. rows.Select(r => r.OrderBy(i => i.Left).Select(i => i.Line).ToList())];
    }

    /// <summary>Runs a model; a request to stop interrupts it at once instead of waiting for its answer.</summary>
    private static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> Run(InferenceSession session, DenseTensor<float> tensor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var options = new RunOptions();
        using (ct.Register(() => options.Terminate = true))
        {
            try { return session.Run([NamedOnnxValue.CreateFromTensor(session.InputMetadata.Keys.First(), tensor)], session.OutputNames, options); }
            catch (OnnxRuntimeException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        }
    }

    private static int To32(double v) => Math.Max(32, (int)Math.Round((int)v / 32.0) * 32);

    // ---- finding lines ----

    private static List<(float X, float Y)[]> FindLines(Picture img, int side, CancellationToken ct)
    {
        double ratio = Math.Min(img.Width, img.Height) < MinSide ? MinSide / (double)Math.Min(img.Width, img.Height) : 1;
        ratio = Math.Min(ratio, side / (double)Math.Max(img.Width, img.Height));
        int w = To32(img.Width * ratio), h = To32(img.Height * ratio);
        Picture input = img.Shrink(w, h);
        var tensor = new DenseTensor<float>([1, 3, h, w]);
        input.WriteTo(tensor.Buffer.Span, 0, w, h);
        ct.ThrowIfCancellationRequested();
        InferenceSession session = Load(DetectModel).Session;
        using var results = Run(session, tensor, ct);
        ReadOnlySpan<float> map = ((DenseTensor<float>)results[0].AsTensor<float>()).Buffer.Span;

        // Ink map, widened by one pixel to the right and down so that close strokes connect.
        var ink = new bool[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (map[y * w + x] > InkThreshold)
                {
                    ink[y * w + x] = true;
                    if (x + 1 < w) ink[y * w + x + 1] = true;
                    if (y + 1 < h) ink[(y + 1) * w + x] = true;
                    if (x + 1 < w && y + 1 < h) ink[(y + 1) * w + x + 1] = true;
                }

        var boxes = new List<(float X, float Y)[]>();
        var stack = new Stack<int>();
        for (int seed = 0; seed < ink.Length; seed++)
        {
            if (!ink[seed]) continue;
            // Collect one connected blob; the first and last pixel of each row are enough to outline it.
            var rows = new Dictionary<int, (int Min, int Max)>();
            ink[seed] = false;
            stack.Push(seed);
            while (stack.Count > 0)
            {
                int at = stack.Pop(), x = at % w, y = at / w;
                rows[y] = rows.TryGetValue(y, out var r) ? (Math.Min(r.Min, x), Math.Max(r.Max, x)) : (x, x);
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h || !ink[ny * w + nx]) continue;
                        ink[ny * w + nx] = false;
                        stack.Push(ny * w + nx);
                    }
            }
            TiltedRect rect = TiltedRect.Around(rows.SelectMany(r => new[] { ((double)r.Value.Min, (double)r.Key), (r.Value.Max, r.Key) }));
            if (Math.Min(rect.W, rect.H) < 3 || MeanInside(map, w, h, rect.Corners()) < BoxThreshold) continue;
            double grow = rect.W * rect.H * Unclip / (2 * (rect.W + rect.H));
            rect = rect with { W = rect.W + 2 * grow, H = rect.H + 2 * grow };
            if (Math.Min(rect.W, rect.H) < 5) continue;

            var c = rect.Corners().Select(p => (X: (float)Math.Clamp(Math.Round(p.X / w * img.Width), 0, img.Width - 1), Y: (float)Math.Clamp(Math.Round(p.Y / h * img.Height), 0, img.Height - 1)))
                .OrderBy(p => p.X).ToArray();
            var (tl, bl) = c[0].Y <= c[1].Y ? (c[0], c[1]) : (c[1], c[0]);
            var (tr, br) = c[2].Y <= c[3].Y ? (c[2], c[3]) : (c[3], c[2]);
            if (Distance(tl, tr) > 3 && Distance(tl, bl) > 3) boxes.Add([tl, tr, br, bl]);
        }
        return boxes;
    }

    internal static bool IsTall((float X, float Y)[] q) =>
        (int)Math.Max(Distance(q[0], q[3]), Distance(q[1], q[2])) >= 1.5 * (int)Math.Max(Distance(q[0], q[1]), Distance(q[2], q[3]));

    private static double Distance((float X, float Y) a, (float X, float Y) b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double MeanInside(ReadOnlySpan<float> map, int w, int h, (double X, double Y)[] quad)
    {
        int y0 = Math.Clamp((int)quad.Min(p => p.Y), 0, h - 1), y1 = Math.Clamp((int)quad.Max(p => p.Y), 0, h - 1);
        double sum = 0;
        int n = 0;
        for (int y = y0; y <= y1; y++)
        {
            double lo = double.MaxValue, hi = double.MinValue;
            for (int i = 0; i < 4; i++)
            {
                var (a, b) = (quad[i], quad[(i + 1) % 4]);
                double ay = Math.Floor(a.Y), by = Math.Floor(b.Y);
                if (y < Math.Min(ay, by) || y > Math.Max(ay, by)) continue;
                if (ay == by) { lo = Math.Min(lo, Math.Min(a.X, b.X)); hi = Math.Max(hi, Math.Max(a.X, b.X)); continue; }
                double x = a.X + (b.X - a.X) * (y - ay) / (by - ay);
                lo = Math.Min(lo, x); hi = Math.Max(hi, x);
            }
            for (int x = Math.Max(0, (int)lo); x <= Math.Min(w - 1, (int)hi); x++) { sum += map[y * w + x]; n++; }
        }
        return n == 0 ? 0 : sum / n;
    }

    /// <summary>Smallest rectangle, at any angle, around a set of points.</summary>
    private readonly record struct TiltedRect(double Cx, double Cy, double W, double H, double Cos, double Sin)
    {
        public static TiltedRect Around(IEnumerable<(double X, double Y)> points)
        {
            var p = points.Distinct().OrderBy(q => q.X).ThenBy(q => q.Y).ToArray();
            if (p.Length < 3)
            {
                double dx = p[^1].X - p[0].X, dy = p[^1].Y - p[0].Y, len = Math.Sqrt(dx * dx + dy * dy);
                return new TiltedRect((p[0].X + p[^1].X) / 2, (p[0].Y + p[^1].Y) / 2, len, 0, len > 0 ? dx / len : 1, len > 0 ? dy / len : 0);
            }
            var hull = new List<(double X, double Y)>();
            for (int pass = 0; pass < 2; pass++)
            {
                int start = hull.Count;
                foreach (var q in pass == 0 ? p : p.Reverse())
                {
                    while (hull.Count >= start + 2 && Cross(hull[^2], hull[^1], q) <= 0) hull.RemoveAt(hull.Count - 1);
                    hull.Add(q);
                }
                hull.RemoveAt(hull.Count - 1);
            }
            TiltedRect best = default;
            double bestArea = double.MaxValue;
            for (int i = 0; i < hull.Count; i++)
            {
                var (a, b) = (hull[i], hull[(i + 1) % hull.Count]);
                double len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                if (len == 0) continue;
                double cos = (b.X - a.X) / len, sin = (b.Y - a.Y) / len, u0 = double.MaxValue, u1 = double.MinValue, v0 = double.MaxValue, v1 = double.MinValue;
                foreach (var q in hull)
                {
                    double u = q.X * cos + q.Y * sin, v = -q.X * sin + q.Y * cos;
                    u0 = Math.Min(u0, u); u1 = Math.Max(u1, u); v0 = Math.Min(v0, v); v1 = Math.Max(v1, v);
                }
                if ((u1 - u0) * (v1 - v0) >= bestArea) continue;
                bestArea = (u1 - u0) * (v1 - v0);
                double cu = (u0 + u1) / 2, cv = (v0 + v1) / 2;
                best = new TiltedRect(cu * cos - cv * sin, cu * sin + cv * cos, u1 - u0, v1 - v0, cos, sin);
            }
            return best;
        }

        private static double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        public (double X, double Y)[] Corners()
        {
            double ux = Cos * W / 2, uy = Sin * W / 2, vx = -Sin * H / 2, vy = Cos * H / 2;
            return [(Cx - ux - vx, Cy - uy - vy), (Cx + ux - vx, Cy + uy - vy), (Cx + ux + vx, Cy + uy + vy), (Cx - ux + vx, Cy - uy + vy)];
        }
    }

    // ---- reading lines ----

    /// <summary>Reads one line. Places are where each letter sits, from 0 (left end) to 1 (right end), and how sure the model is of it.</summary>
    private static (string Text, float Score, List<(float At, float Sure)> Places) ReadLine(Picture cut, Model model, CancellationToken ct)
    {
        int own = (int)Math.Ceiling(LineHeight * (cut.Width / (double)cut.Height)), w = Math.Max(ShortestStrip, own + Margin);
        var tensor = new DenseTensor<float>([1, 3, LineHeight, w]);
        cut.Resize(own, LineHeight).WriteTo(tensor.Buffer.Span, 0, w, LineHeight);
        using var results = Run(model.Session, tensor, ct);
        var output = (DenseTensor<float>)results[0].AsTensor<float>();
        int steps = output.Dimensions[1], classes = output.Dimensions[2];
        double used = own / (double)w; // the rest of the strip is padding
        var text = new System.Text.StringBuilder();
        var places = new List<(float At, float Sure)>();
        double sum = 0;
        int n = 0, previous = 0, gapAt = 0;
        float gap = 0; // how far the model thought of a space since the last letter
        for (int t = 0; t < steps; t++)
        {
            ReadOnlySpan<float> row = output.Buffer.Span.Slice(t * classes, classes);
            int best = System.Numerics.Tensors.TensorPrimitives.IndexOfMax(row);
            if (best == 0 && row[classes - 1] > gap) { gap = row[classes - 1]; gapAt = t; }
            if (best != 0 && best != previous)
            {
                string c = model.Characters[best];
                if (IsMissedSpace(gap, text, c))
                {
                    text.Append(' ');
                    places.Add(((float)Math.Min(1, (gapAt + 0.5) / steps / used), gap));
                }
                gap = 0;
                text.Append(c);
                for (int k = 0; k < c.Length; k++) places.Add(((float)Math.Min(1, (t + 0.5) / steps / used), row[best]));
                sum += row[best];
                n++;
            }
            previous = best;
        }
        return (text.ToString(), n == 0 ? 0 : (float)(sum / n), places);
    }

    /// <summary>
    /// In tight print the model leaves out spaces: "nothing here" wins, but a space comes second by far. A second place is enough
    /// between letters. Between digits it is not, because a number cut in two is worse than a missing space.
    /// </summary>
    internal static bool IsMissedSpace(float gap, System.Text.StringBuilder before, string next)
    {
        if (gap < 0.05f || before.Length == 0 || char.IsWhiteSpace(before[^1]) || string.IsNullOrWhiteSpace(next)) return false;
        return !(PartOfNumber(before[^1]) && PartOfNumber(next[0]));

        static bool PartOfNumber(char c) => char.IsDigit(c) || c is '.' or ',' or '-' or '/' or '(' or ')' or '%';
    }

    /// <summary>Places each word along its line. A border between two words lies halfway between their nearest letters.</summary>
    private static List<OcrWordBox> Words((float X, float Y)[] box, string text, List<(float At, float Sure)> places)
    {
        var words = new List<OcrWordBox>();
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i])) continue;
            int end = i;
            while (end + 1 < text.Length && !char.IsWhiteSpace(text[end + 1])) end++;
            int before = i - 1, after = end + 1;
            while (before >= 0 && char.IsWhiteSpace(text[before])) before--;
            while (after < text.Length && char.IsWhiteSpace(text[after])) after++;
            float letter = end > i ? (places[end].At - places[i].At) / (end - i) : 0.01f;
            float from = before < 0 ? 0 : Math.Max((places[before].At + places[i].At) / 2, places[i].At - letter);
            float to = after >= text.Length ? 1 : Math.Min((places[end].At + places[after].At) / 2, places[end].At + letter);
            (float X, float Y)[] p = [Along(box[0], box[1], from), Along(box[0], box[1], to), Along(box[3], box[2], from), Along(box[3], box[2], to)];
            float x = p.Min(q => q.X), y = p.Min(q => q.Y);
            words.Add(new OcrWordBox(text[i..(end + 1)], x, y, Math.Max(1, p.Max(q => q.X) - x), Math.Max(1, p.Max(q => q.Y) - y), 0, places.GetRange(i, end - i + 1).Min(l => l.Sure)));
            i = end;
        }
        return words;

        static (float X, float Y) Along((float X, float Y) a, (float X, float Y) b, float t) => (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
    }

    /// <summary>Colour picture, three bytes per pixel in blue, green, red order, as the models expect.</summary>
    private sealed class Picture(byte[] data, int width, int height)
    {
        public int Width => width;
        public int Height => height;

        public static Picture FromBgra(byte[] bgra, int w, int h)
        {
            var d = new byte[w * h * 3];
            for (int i = 0, o = 0; o < d.Length; i += 4, o += 3) { d[o] = bgra[i]; d[o + 1] = bgra[i + 1]; d[o + 2] = bgra[i + 2]; }
            return new Picture(d, w, h);
        }

        /// <summary>Averages whole blocks first, so thin strokes do not vanish when the picture gets much smaller.</summary>
        public Picture Shrink(int w, int h)
        {
            if (width < w * 1.3 || height < h * 1.3) return Resize(w, h);
            var d = new byte[w * h * 3];
            Parallel.For(0, h, y =>
            {
                int y0 = (int)((long)y * height / h), y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * height / h));
                for (int x = 0; x < w; x++)
                {
                    int x0 = (int)((long)x * width / w), x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * width / w)), b = 0, g = 0, r = 0;
                    for (int yy = y0; yy < y1; yy++)
                        for (int o = (yy * width + x0) * 3, e = (yy * width + x1) * 3; o < e; o += 3) { b += data[o]; g += data[o + 1]; r += data[o + 2]; }
                    int n = (y1 - y0) * (x1 - x0), t = (y * w + x) * 3;
                    d[t] = (byte)((b + n / 2) / n); d[t + 1] = (byte)((g + n / 2) / n); d[t + 2] = (byte)((r + n / 2) / n);
                }
            });
            return new Picture(d, w, h);
        }

        public Picture Resize(int w, int h)
        {
            if (w == width && h == height) return this;
            var d = new byte[w * h * 3];
            double fx = width / (double)w, fy = height / (double)h;
            Parallel.For(0, h, y =>
            {
                double sy = Math.Clamp((y + 0.5) * fy - 0.5, 0, height - 1);
                int y0 = (int)sy, y1 = Math.Min(height - 1, y0 + 1);
                double ty = sy - y0;
                for (int x = 0; x < w; x++)
                {
                    double sx = Math.Clamp((x + 0.5) * fx - 0.5, 0, width - 1);
                    int x0 = (int)sx, x1 = Math.Min(width - 1, x0 + 1);
                    double tx = sx - x0;
                    for (int c = 0; c < 3; c++)
                    {
                        double top = data[(y0 * width + x0) * 3 + c] * (1 - tx) + data[(y0 * width + x1) * 3 + c] * tx;
                        double low = data[(y1 * width + x0) * 3 + c] * (1 - tx) + data[(y1 * width + x1) * 3 + c] * tx;
                        d[(y * w + x) * 3 + c] = (byte)(top * (1 - ty) + low * ty + 0.5);
                    }
                }
            });
            return new Picture(d, w, h);
        }

        /// <summary>Writes the picture into place <paramref name="slot"/> of a batch, scaled to -1..1. Unused width stays 0.</summary>
        public void WriteTo(Span<float> target, int slot, int stripWidth, int stripHeight)
        {
            int plane = stripWidth * stripHeight, start = slot * 3 * plane;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    for (int c = 0; c < 3; c++)
                        target[start + c * plane + y * stripWidth + x] = data[(y * width + x) * 3 + c] / 127.5f - 1f;
        }

        /// <summary>Straightens the four-cornered area into a picture of its own; tall areas are turned to lie flat.</summary>
        public Picture CutOut((float X, float Y)[] q)
        {
            int w = Math.Max(1, (int)Math.Max(Distance(q[0], q[1]), Distance(q[2], q[3])));
            int h = Math.Max(1, (int)Math.Max(Distance(q[0], q[3]), Distance(q[1], q[2])));
            var d = new byte[w * h * 3];
            // Projective map from the unit square to the four corners.
            double dx1 = q[1].X - q[2].X, dx2 = q[3].X - q[2].X, dx3 = q[0].X - q[1].X + q[2].X - q[3].X;
            double dy1 = q[1].Y - q[2].Y, dy2 = q[3].Y - q[2].Y, dy3 = q[0].Y - q[1].Y + q[2].Y - q[3].Y;
            double det = dx1 * dy2 - dx2 * dy1, g = det == 0 ? 0 : (dx3 * dy2 - dx2 * dy3) / det, k = det == 0 ? 0 : (dx1 * dy3 - dx3 * dy1) / det;
            double a = q[1].X - q[0].X + g * q[1].X, b = q[3].X - q[0].X + k * q[3].X, dd = q[1].Y - q[0].Y + g * q[1].Y, e = q[3].Y - q[0].Y + k * q[3].Y;
            Parallel.For(0, h, y =>
            {
                Span<double> wx = stackalloc double[4], wy = stackalloc double[4];
                double v = y / (double)h;
                for (int x = 0; x < w; x++)
                {
                    double u = x / (double)w, z = g * u + k * v + 1;
                    double sx = (a * u + b * v + q[0].X) / z, sy = (dd * u + e * v + q[0].Y) / z;
                    int ix = (int)Math.Floor(sx), iy = (int)Math.Floor(sy);
                    Cubic(sx - ix, wx);
                    Cubic(sy - iy, wy);
                    for (int c = 0; c < 3; c++)
                    {
                        double sum = 0;
                        for (int m = 0; m < 4; m++)
                        {
                            int row = Math.Clamp(iy - 1 + m, 0, height - 1) * width;
                            double line = 0;
                            for (int n = 0; n < 4; n++) line += wx[n] * data[(row + Math.Clamp(ix - 1 + n, 0, width - 1)) * 3 + c];
                            sum += wy[m] * line;
                        }
                        d[(y * w + x) * 3 + c] = (byte)Math.Clamp(sum + 0.5, 0, 255);
                    }
                }
            });
            if (h < w * 1.5) return new Picture(d, w, h);
            var t = new byte[d.Length];
            for (int y = 0; y < w; y++) // a quarter turn to the left
                for (int x = 0; x < h; x++)
                    for (int c = 0; c < 3; c++) t[(y * h + x) * 3 + c] = d[(x * w + (w - 1 - y)) * 3 + c];
            return new Picture(t, h, w);

            static void Cubic(double t, Span<double> o)
            {
                const double A = -0.75;
                o[0] = ((A * (t + 1) - 5 * A) * (t + 1) + 8 * A) * (t + 1) - 4 * A;
                o[1] = ((A + 2) * t - (A + 3)) * t * t + 1;
                o[2] = ((A + 2) * (1 - t) - (A + 3)) * (1 - t) * (1 - t) + 1;
                o[3] = 1 - o[0] - o[1] - o[2];
            }
        }
    }
}
