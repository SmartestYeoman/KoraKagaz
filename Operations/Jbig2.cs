using System.Buffers.Binary;
using System.IO;

namespace KoraKagaz;

/// <summary>
/// Pictures in pure black and white, made smaller without changing a single point: JBIG2 (ITU-T T.88), which every PDF reader since
/// Acrobat 5 can show. Only its simplest part, one "generic region" for the whole picture. The parts that replace letters by similar
/// ones, and are known for having swapped digits in scans, are not here on purpose.
/// </summary>
internal static class Jbig2
{
    // The table of the arithmetic coder (Annex E): how likely the rarer value is, and which row comes next
    private static readonly uint[] Qe = [0x5601, 0x3401, 0x1801, 0x0AC1, 0x0521, 0x0221, 0x5601, 0x5401, 0x4801, 0x3801, 0x3001, 0x2401, 0x1C01, 0x1601, 0x5601, 0x5401, 0x5101, 0x4801, 0x3801, 0x3401, 0x3001, 0x2801, 0x2401, 0x2201, 0x1C01, 0x1801, 0x1601, 0x1401, 0x1201, 0x1101, 0x0AC1, 0x09C1, 0x08A1, 0x0521, 0x0441, 0x02A1, 0x0221, 0x0141, 0x0111, 0x0085, 0x0049, 0x0025, 0x0015, 0x0009, 0x0005, 0x0001, 0x5601];
    private static readonly byte[] AfterUsual = [1, 2, 3, 4, 5, 38, 7, 8, 9, 10, 11, 12, 13, 29, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 45, 46];
    private static readonly byte[] AfterRare = [1, 6, 9, 12, 29, 33, 6, 14, 14, 14, 17, 18, 20, 21, 14, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 46];
    private static readonly byte[] Switch = [1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <param name="samples">One bit for each point, rows filled up to whole bytes, 0 is black: what a /DeviceGray picture holds.</param>
    public static byte[] Encode(byte[] samples, int width, int height)
    {
        byte[] coded = Code(samples, width, height);
        var file = new MemoryStream(coded.Length + 90);
        Span<byte> four = stackalloc byte[4];
        void Number(uint n, Span<byte> buffer) { BinaryPrimitives.WriteUInt32BigEndian(buffer, n); file.Write(buffer); }
        void Segment(uint number, byte type, int length, Span<byte> buffer) { Number(number, buffer); file.WriteByte(type); file.WriteByte(0); file.WriteByte(1); Number((uint)length, buffer); }

        Segment(0, 48, 19, four); // the page: size, no resolution, exact copy, no stripes
        Number((uint)width, four); Number((uint)height, four); Number(0, four); Number(0, four);
        file.WriteByte(1); file.WriteByte(0); file.WriteByte(0);
        Segment(1, 38, 26 + coded.Length, four); // the picture, as large as the page
        Number((uint)width, four); Number((uint)height, four); Number(0, four); Number(0, four);
        file.WriteByte(0); file.WriteByte(0);
        file.Write([3, 0xFF, 0xFD, 0xFF, 2, 0xFE, 0xFE, 0xFE]); // the usual places of the four movable neighbours
        file.Write(coded);
        return file.ToArray();
    }

    // Every point is foretold from the 16 points above and before it; only surprises cost space
    private static byte[] Code(byte[] samples, int w, int h)
    {
        byte[] row = new byte[65536], usual = new byte[65536];
        var output = new byte[Math.Max(1024, samples.Length / 8)];
        int at = 0; // output[0] is the byte before the first
        uint a = 0x8000, c = 0;
        int ct = 12;

        void ByteOut()
        {
            if (at + 4 > output.Length) Array.Resize(ref output, output.Length * 2);
            if (output[at] != 0xFF && c >= 0x8000000) { output[at]++; c &= 0x7FFFFFF; }
            if (output[at] == 0xFF) { output[++at] = (byte)(c >> 20); c &= 0xFFFFF; ct = 7; }
            else { output[++at] = (byte)(c >> 19); c &= 0x7FFFF; ct = 8; }
        }

        int stride = (w + 7) / 8;
        // One value for each point, with a border so that no neighbour lies outside
        byte[] above2 = new byte[w + 8], above1 = new byte[w + 8], line = new byte[w + 8];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++) line[x + 4] = (byte)(~samples[y * stride + (x >> 3)] >> (7 - (x & 7)) & 1);
            int up2 = above2[4] << 1 | above2[5], up1 = above1[4] << 2 | above1[5] << 1 | above1[6], before = 0;
            for (int x = 0; x < w; x++)
            {
                up2 = (up2 << 1 | above2[x + 6]) & 0x1F;
                up1 = (up1 << 1 | above1[x + 7]) & 0x7F;
                int context = up2 << 11 | up1 << 4 | before, bit = line[x + 4];
                before = (before << 1 | bit) & 0xF;

                int i = row[context];
                uint q = Qe[i];
                a -= q;
                if (bit == usual[context])
                {
                    if ((a & 0x8000) != 0) { c += q; continue; }
                    if (a < q) a = q; else c += q;
                    row[context] = AfterUsual[i];
                }
                else
                {
                    if (a < q) c += q; else a = q;
                    if (Switch[i] != 0) usual[context] ^= 1;
                    row[context] = AfterRare[i];
                }
                do { a <<= 1; c <<= 1; if (--ct == 0) ByteOut(); } while ((a & 0x8000) == 0);
            }
            (above2, above1, line) = (above1, line, above2);
        }

        uint top = c + a;
        c |= 0xFFFF;
        if (c >= top) c -= 0x8000;
        c <<= ct; ByteOut();
        c <<= ct; ByteOut();
        if (output[at] != 0xFF) output[++at] = 0xFF;
        output[++at] = 0xAC;
        return output[1..(at + 1)];
    }

    /// <summary>Lets PDFium, which had no part in the coding, read the picture again and compares every point.</summary>
    public static bool IsExact(byte[] coded, byte[] samples, int width, int height)
    {
        if (Decode(coded, width, height) is not { } seen) return false;
        int row = (width + 7) / 8, spare = row * 8 - width;
        for (int y = 0; y < height; y++)
        {
            int last = y * row + row - 1;
            if (!seen.AsSpan(y * row, row - 1).SequenceEqual(samples.AsSpan(y * row, row - 1)) || (seen[last] ^ samples[last]) >> spare != 0) return false;
        }
        return true;
    }

    /// <summary>The points of a JBIG2 picture, one bit each, 0 is black. Null when it cannot be read.</summary>
    public static byte[]? Decode(byte[] coded, int width, int height)
    {
        var pdf = new MemoryStream();
        void Text(string s) => pdf.Write(System.Text.Encoding.ASCII.GetBytes(s));
        const string Show = "q 72 0 0 72 0 0 cm /I Do Q\n";
        Text("%PDF-1.4\n1 0 obj <</Type/Catalog/Pages 2 0 R>> endobj\n2 0 obj <</Type/Pages/Kids[3 0 R]/Count 1>> endobj\n"
            + "3 0 obj <</Type/Page/Parent 2 0 R/MediaBox[0 0 72 72]/Contents 4 0 R/Resources<</XObject<</I 5 0 R>>>>>> endobj\n"
            + $"4 0 obj <</Length {Show.Length}>> stream\n{Show}endstream endobj\n"
            + $"5 0 obj <</Type/XObject/Subtype/Image/Width {width}/Height {height}/BitsPerComponent 1/ColorSpace/DeviceGray/Filter/JBIG2Decode/Length {coded.Length}>> stream\n");
        pdf.Write(coded);
        Text("\nendstream endobj\ntrailer <</Root 1 0 R/Size 6>>\n");
        if (PdfiumImageOptimizer.FirstImageSamples(pdf.ToArray()) is not { } seen || seen.Width != width || seen.Height != height) return null;
        int row = (width + 7) / 8;
        byte[] points = new byte[row * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                if (seen.Pixels[y * seen.Stride + x * seen.Bytes] > 127) points[y * row + (x >> 3)] |= (byte)(0x80 >> (x & 7));
        return points;
    }
}
