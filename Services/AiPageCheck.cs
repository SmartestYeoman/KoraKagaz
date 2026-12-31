using System.Text.RegularExpressions;

namespace KoraKagaz;

/// <summary>
/// Compares the numbers of a page with the text prepared from it. An AI answer built on a page that lost or gained a number is worthless,
/// so this is checked for every page before anything is sent.
/// </summary>
internal static partial class AiPageCheck
{
    [GeneratedRegex(@"^> \[Embedded Visual.*$", RegexOptions.Multiline)] private static partial Regex NoteRegex();
    [GeneratedRegex(@"[0-9]+(?:[.,:/\-][0-9]+)*")] private static partial Regex NumberRegex();

    /// <summary>Numbers of the page that the prepared text lacks, and numbers it has although the page does not. Repeats count.</summary>
    public static (List<string> Missing, List<string> Added) Compare(string page, string prepared)
    {
        prepared = NoteRegex().Replace(prepared, ""); // our own notes are not page content
        var count = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string n in Numbers(page)) count[n] = count.GetValueOrDefault(n) + 1;
        var added = new List<string>();
        foreach (string n in Numbers(prepared))
            if (count.GetValueOrDefault(n) > 0) count[n]--;
            else added.Add(n);
        var missing = count.SelectMany(c => Enumerable.Repeat(c.Key, c.Value)).ToList();
        Reconcile(missing, added);
        return (missing, added);
    }

    /// <summary>
    /// Adds the lines whose numbers did not make it into the prepared text. Whole lines, because a number without its label is useless to the reader
    /// and harder to recognise as something to mask.
    /// </summary>
    public static string AddMissing(string page, string prepared, out int addedLines)
    {
        List<string> missing = Compare(page, prepared).Missing;
        var lines = new List<string>();
        foreach (string line in page.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            List<string> here = [.. Numbers(line).Where(missing.Contains)];
            if (here.Count == 0) continue;
            foreach (string n in here) missing.Remove(n);
            lines.Add(line);
        }
        addedLines = lines.Count;
        return lines.Count == 0 ? prepared : $"{prepared}\nAlso on this page, exact place not known:\n{string.Join('\n', lines)}";
    }

    /// <summary>
    /// Marks numbers the OCR was not sure about, so that an AI does not pass them on as facts. Runs on masked text only:
    /// a private number is already a placeholder by then and stays one.
    /// </summary>
    public static string MarkUnsure(string text, IEnumerable<string> doubtful)
    {
        foreach (string word in doubtful.Select(w => w.Trim('(', ')', '[', ']', ':', ';', ',', '.', '|', '*')).Where(w => w.Length > 0).Distinct())
            text = Regex.Replace(text, $@"(?<![\w,./:\-]|\[unsure: ){Regex.Escape(word)}(?![\w]|[,./:\-]\w)", _ => $"[unsure: {word}]");
        return text;
    }

    [GeneratedRegex(@"\[unsure: ([^\[\]]*)\]")] private static partial Regex UnsureRegex();

    /// <summary>Takes the marks out again, for a table cell that must hold a plain number.</summary>
    public static string WithoutMarks(string text, out int marks)
    {
        marks = UnsureRegex().Count(text);
        return UnsureRegex().Replace(text, "$1");
    }

    public static int CountNumbers(string text) => NumberRegex().Count(text);

    private static IEnumerable<string> Numbers(string s) => NumberRegex().Matches(s).Select(m => m.Value);

    /// <summary>A number that a line break or a cell border cut in one text and not in the other is the same number: "2024-" / "25" and "2024-25".</summary>
    private static void Reconcile(List<string> a, List<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return;
        foreach (var (whole, parts) in new[] { (a, b), (b, a) })
            foreach (string n in whole.Where(x => x.Any(c => !char.IsAsciiDigit(c))).ToList())
            {
                List<string> pieces = [.. n.Split(['.', ',', ':', '/', '-'])];
                for (int cut = 1; cut < pieces.Count; cut++)
                {
                    int at = NthSeparator(n, cut);
                    string left = n[..at], right = n[(at + 1)..];
                    if (!parts.Contains(left) || !parts.Contains(right) || (left == right && parts.Count(p => p == left) < 2)) continue;
                    parts.Remove(left);
                    parts.Remove(right);
                    whole.Remove(n);
                    break;
                }
            }
    }

    private static int NthSeparator(string n, int nth)
    {
        for (int i = 0; i < n.Length; i++) if (!char.IsAsciiDigit(n[i]) && --nth == 0) return i;
        return n.Length - 1;
    }
}
