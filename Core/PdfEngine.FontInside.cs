using System.Text.RegularExpressions;
using System.Buffers.Binary;
using System.Text;

namespace KoraKagaz;

public sealed partial class PdfEngine
{
    /// <summary>What a font file inside a PDF says about itself. Null for what it does not say.</summary>
    internal readonly record struct FontInside(string? Family, int? Weight);

    /// <summary>Names some programs give instead of the real one: "CIDFont+F2", "F1", "TT3".</summary>
    [GeneratedRegex(@"^(CIDFont\+|[A-Z]{6}\+)?([A-Z]{1,3}\d{1,4}|CIDFont)$")]
    private static partial Regex MadeUpName();

    internal static bool IsMadeUpName(string name) => MadeUpName().IsMatch(name);

    /// <summary>
    /// Real name and weight. The PDF's own entry is a guess from the thickness of the stems when the name says nothing, and some programs
    /// write nonsense there: then a whole document turned bold.
    /// </summary>
    internal static (string Name, int Weight) NameAndWeight(IntPtr font, string name, int guess, Dictionary<IntPtr, FontInside> known)
    {
        bool says = SaysBold().IsMatch(name) || SaysNotBold().IsMatch(name), madeUp = IsMadeUpName(name);
        if (font == IntPtr.Zero || (says && !madeUp)) return (name, guess);
        if (!known.TryGetValue(font, out FontInside inside)) known[font] = inside = LookInside(font);
        return (madeUp && inside.Family is { } real ? real : name, inside.Weight ?? guess);
    }

    /// <summary>The font of a letter, or zero.</summary>
    internal static IntPtr FontOf(IntPtr textPage, int letter)
        => PdfiumNative.FPDFText_GetTextObject(textPage, letter) is var of && of == IntPtr.Zero ? IntPtr.Zero : PdfiumNative.FPDFTextObj_GetFont(of);

    private static FontInside LookInside(IntPtr font)
    {
        try
        {
            if (PdfiumNative.FPDFFont_GetIsEmbedded(font) != 1) return default;
            if (!PdfiumNative.FPDFFont_GetFontData(font, null, UIntPtr.Zero, out UIntPtr size) || (ulong)size is < 12 or > 64_000_000) return default;
            byte[] data = new byte[(int)size];
            return PdfiumNative.FPDFFont_GetFontData(font, data, size, out _) ? ReadFont(data) : default;
        }
        catch (EntryPointNotFoundException) { return default; }
    }

    /// <summary>Reads name and weight of a TrueType or OpenType file. Damaged and other files say nothing.</summary>
    internal static FontInside ReadFont(byte[] d)
    {
        int U16(int at) => at >= 0 && at + 2 <= d.Length ? BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(at)) : 0;
        int At(string tag)
        {
            for (int i = 0, n = Math.Min(U16(4), 64); i < n && 28 + 16 * i <= d.Length; i++)
                if (Encoding.ASCII.GetString(d, 12 + 16 * i, 4) == tag)
                    return BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(20 + 16 * i)) is var at && at < d.Length ? (int)at : 0;
            return 0;
        }
        if (d.Length < 12 || BinaryPrimitives.ReadUInt32BigEndian(d) is not (0x00010000 or 0x4F54544F or 0x74727565)) return default;
        int os2 = At("OS/2"), names = At("name");
        int weight = os2 > 0 ? U16(os2 + 4) : 0;
        string? family = null;
        for (int i = 0, n = names > 0 ? Math.Min(U16(names + 2), 400) : 0; i < n && family is null; i++)
        {
            int entry = names + 6 + 12 * i, length = U16(entry + 8), at = names + U16(names + 4) + U16(entry + 10);
            if (U16(entry + 6) != 1 || length is 0 or > 200 || at + length > d.Length) continue;
            string text = (U16(entry) == 1 ? Encoding.Latin1 : Encoding.BigEndianUnicode).GetString(d, at, length).Trim('\0', ' ');
            if (text.Length > 1 && !text.Any(char.IsControl) && !IsMadeUpName(text)) family = text;
        }
        return new(family, weight is >= 100 and <= 1000 ? weight : null);
    }
}
