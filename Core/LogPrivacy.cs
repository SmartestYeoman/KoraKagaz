using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace KoraKagaz;

/// <summary>
/// Takes document names, folders and ID numbers out of everything that is written to a log, a crash report or a copied
/// report, because those get sent to other people. The same document keeps the same label until the app is closed.
/// The log window inside the app still shows the real names.
/// </summary>
internal static partial class LogPrivacy
{
    private const int MostNames = 500;
    private static readonly byte[] s_key = RandomNumberGenerator.GetBytes(16);
    private static readonly ConcurrentDictionary<string, string> s_names = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string s_home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly HashSet<string> s_ownWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "action", "annexure", "attachment", "batch", "bookmark", "bookmarks", "certificate", "comment", "compare", "compress", "compressed", "convert", "converted", "copy", "crop", "delete", "deleted",
        "document", "documents", "download", "edit", "edited", "encrypted", "error", "export", "exported", "file", "files", "font", "form", "forms", "image", "images", "index", "info", "input", "invoice", "korakagaz",
        "layout", "merge", "merged", "notes", "open", "opened", "output", "page", "pages", "password", "pdfium", "picture", "preview", "print", "protect", "protected", "reconcile", "redact", "redacted", "redaction",
        "repair", "repaired", "report", "result", "rotate", "save", "saved", "scan", "scanned", "scans", "search", "sheet", "sign", "signature", "signatures", "signed", "split", "stamp", "start", "started",
        "statement", "summary", "table", "tables", "test", "text", "timestamp", "update", "updater", "verify", "viewer", "warn", "watermark", "window", "word"
    };
    private const string Kinds = @"(?:pdf|docx?|docm|rtf|xls[xmb]?|csv|tsv|txt|pptx?|html?|md|zip|png|jpe?g|tiff?|bmp|webp|pfx|p12)";

    /// <summary>Names of opened documents, so that they are recognised in any sentence, also with spaces and without quotes.</summary>
    public static void Hide(string? fileName)
    {
        string stem = System.IO.Path.GetFileNameWithoutExtension(fileName ?? "");
        // A very short name would also hit ordinary words. A word that the log itself uses tells nothing about a document; with its ending it is hidden all the same.
        if (stem.Length < 4 || s_names.Count >= MostNames || s_ownWords.Contains(stem)) return;
        s_names.TryAdd(stem, Label(stem));
    }

    public static string Clean(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        foreach ((string name, string label) in s_names.OrderByDescending(n => n.Key.Length))
            text = ReplaceWhole(text, name, label);
        text = Quoted().Replace(text, m => $"{m.Groups[1].Value}{Label(m.Groups[2].Value)}.{m.Groups[3].Value}{m.Groups[1].Value}");
        text = InFolder().Replace(text, m => $"{Label(m.Groups[1].Value)}.{m.Groups[2].Value}");
        text = Bare().Replace(text, m => $"{Label(m.Groups[1].Value)}.{m.Groups[2].Value}");
        if (s_home.Length > 3) text = text.Replace(s_home, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        return Ids().Replace(text, "[ID]");
    }

    /// <summary>A document called "test" must not change the word "SelfTest".</summary>
    private static string ReplaceWhole(string text, string name, string label)
    {
        for (int at = text.IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 0;)
        {
            int end = at + name.Length;
            bool whole = (at == 0 || !char.IsLetterOrDigit(text[at - 1]) || !char.IsLetterOrDigit(name[0]))
                && (end == text.Length || !char.IsLetterOrDigit(text[end]) || !char.IsLetterOrDigit(name[^1]));
            if (whole) text = string.Concat(text.AsSpan(0, at), label, text.AsSpan(end));
            int next = whole ? at + label.Length : at + 1;
            at = next < text.Length ? text.IndexOf(name, next, StringComparison.OrdinalIgnoreCase) : -1;
        }
        return text;
    }

    private static string Label(string name)
    {
        name = System.IO.Path.GetFileName(name.TrimEnd('\\', '/'));
        return name.StartsWith("file-", StringComparison.Ordinal) && name.Length == 11 ? name
            : "file-" + Convert.ToHexString(HMACSHA256.HashData(s_key, Encoding.UTF8.GetBytes(name.ToUpperInvariant())))[..6].ToLowerInvariant();
    }

    [GeneratedRegex(@"([""'“”])([^""'“”\r\n]{1,260})\.(" + Kinds + @")[""'“”]", RegexOptions.IgnoreCase)]
    private static partial Regex Quoted();
    [GeneratedRegex(@"((?:[A-Za-z]:|\\\\[^\\/\r\n]+)[\\/][^""'|<>*?\r\n:]*?)\.(" + Kinds + @")\b", RegexOptions.IgnoreCase)]
    private static partial Regex InFolder();
    [GeneratedRegex(@"([^\s""'“”()\[\]{},;:=|\\/]+)\.(" + Kinds + @")\b", RegexOptions.IgnoreCase)]
    private static partial Regex Bare();
    [GeneratedRegex(@"\b(?:\d{2}[A-Z]{5}\d{4}[A-Z][A-Z0-9]Z[A-Z0-9]|[A-Z]{5}\d{4}[A-Z]|[2-9]\d{3}[ -]?\d{4}[ -]?\d{4}|[\w.+-]+@[\w-]+\.[\w.-]+)\b")]
    private static partial Regex Ids();
}
