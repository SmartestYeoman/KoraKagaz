using System.Formats.Asn1;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace KoraKagaz;

public static partial class PdfSignatureService
{
    private const string OidTimeStampToken = "1.2.840.113549.1.9.16.2.14";

    /// <summary>Matches ONLY a standalone PDF indirect reference ("12 0 R"), never a reference nested inside an inline &lt;&lt; ... &gt;&gt; dictionary.</summary>
    private static bool TryParseStandaloneIndirectRef(string? value, out int objId)
    {
        objId = -1;
        if (string.IsNullOrWhiteSpace(value)) return false;
        Match m = Regex.Match(value, @"^\s*(\d+)\s+\d+\s+R\s*$");
        return m.Success && int.TryParse(m.Groups[1].Value, out objId);
    }
    private const string OidSha1 = "1.3.14.3.2.26";
    private const int MaxTsaResponseBytes = 256 * 1024;
    private const int MaxOcspResponseBytes = 256 * 1024;
    private const int MaxCrlBytes = 6 * 1024 * 1024;

    private static readonly string[] DefaultTsaUrls =
    [
        "http://timestamp.digicert.com",
        "http://timestamp.sectigo.com"
    ];

    private static readonly HttpClient LtvHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(3)
    })
    {
        Timeout = TimeSpan.FromSeconds(4.5)
    };

    internal sealed record LtvValidationBundle(
        List<byte[]> Certs,
        List<byte[]> Crls,
        List<byte[]> Ocsps);

    /// <summary>
    /// Requests an RFC 3161 SHA-256 timestamp over the computed CMS signature (only a 32-byte hash is sent, never PDF data)
    /// and attaches it as an unsigned attribute (id-aa-timeStampToken). Falls back cleanly if offline or unreachable.
    /// </summary>
    private static bool TryAttachRfc3161Timestamp(
        SignedCms cms,
        string? customTsaUrl,
        out Rfc3161TimestampToken? token)
    {
        token = null;
        if (StrictOfflineRevocation || cms.SignerInfos.Count == 0)
            return false;

        SignerInfo si = cms.SignerInfos[0];
        byte[] nonce = RandomNumberGenerator.GetBytes(8);
        Rfc3161TimestampRequest req = Rfc3161TimestampRequest.CreateFromSignerInfo(
            si, HashAlgorithmName.SHA256, nonce: nonce, requestSignerCertificates: true);
        byte[] reqDer = req.Encode();

        var urls = new List<string>(DefaultTsaUrls.Length + 1);
        if (!string.IsNullOrWhiteSpace(customTsaUrl) && Uri.TryCreate(customTsaUrl.Trim(), UriKind.Absolute, out Uri? customUri)
            && (customUri.Scheme == Uri.UriSchemeHttp || customUri.Scheme == Uri.UriSchemeHttps))
            urls.Add(customUri.AbsoluteUri);
        foreach (string u in DefaultTsaUrls)
        {
            if (!urls.Contains(u, StringComparer.OrdinalIgnoreCase))
                urls.Add(u);
        }

        foreach (string url in urls)
        {
            try
            {
                if (!TryHttpPostCapped(url, reqDer, "application/timestamp-query", MaxTsaResponseBytes, out byte[] respBytes))
                    continue;
                Rfc3161TimestampToken parsed = req.ProcessResponse(respBytes, out _);
                byte[] tokenDer = parsed.AsSignedCms().Encode();
                si.AddUnsignedAttribute(new AsnEncodedData(OidTimeStampToken, tokenDer));
                token = parsed;
                AppLogger.Action("DSC", $"Attached RFC 3161 TSA timestamp ({WindowsDateTime.FormatDateTimeWithSeconds(parsed.TokenInfo.Timestamp.LocalDateTime)}) via {url}");
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("DSC", $"RFC 3161 TSA request failed for {url}", ex.Message);
            }
        }
        return false;
    }

    /// <summary>
    /// Collects the full X.509 certificate chains (signer + TSA) plus online OCSP/CRL revocation responses
    /// for embedding into an ISO 32000-2 §12.8.4.3 /DSS (Document Security Store).
    /// </summary>
    internal static LtvValidationBundle CollectLtvValidationData(
        X509Certificate2 signerCert,
        X509Certificate2Collection? cmsCerts,
        Rfc3161TimestampToken? tsaToken)
    {
        var certMap = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var certObjects = new List<(X509Certificate2 Cert, X509Certificate2? Issuer)>();
        var ownedCerts = new List<X509Certificate2>();

        void AddChainFrom(X509Certificate2 leaf, X509Certificate2Collection? extra)
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            if (extra is not null)
            {
                foreach (X509Certificate2 ec in extra)
                    chain.ChainPolicy.ExtraStore.Add(ec);
            }
            try { chain.Build(leaf); }
            catch (Exception ex) { AppLogger.Warn("DSC", "LTV chain build fallback", ex.Message); }

            if (chain.ChainElements.Count > 0)
            {
                for (int i = 0; i < chain.ChainElements.Count; i++)
                {
                    X509Certificate2 cur = X509CertificateLoader.LoadCertificate(chain.ChainElements[i].Certificate.RawData);
                    ownedCerts.Add(cur);
                    string fp = Convert.ToHexString(SHA256.HashData(cur.RawData));
                    certMap.TryAdd(fp, cur.RawData);

                    X509Certificate2? iss = (i + 1 < chain.ChainElements.Count)
                        ? X509CertificateLoader.LoadCertificate(chain.ChainElements[i + 1].Certificate.RawData)
                        : null;
                    if (iss is not null) ownedCerts.Add(iss);
                    if (iss is not null && !cur.SubjectName.RawData.AsSpan().SequenceEqual(cur.IssuerName.RawData))
                        certObjects.Add((cur, iss));
                }
            }
            else
            {
                byte[] raw = leaf.RawData;
                certMap.TryAdd(Convert.ToHexString(SHA256.HashData(raw)), raw);
            }
        }

        var crls = new List<byte[]>();
        var ocsps = new List<byte[]>();
        var fetchedCrlUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            AddChainFrom(signerCert, cmsCerts);
            if (tsaToken is not null)
            {
                SignedCms tsaCms = tsaToken.AsSignedCms();
                X509Certificate2? tsaLeaf = tsaCms.SignerInfos.Count > 0 ? tsaCms.SignerInfos[0].Certificate : null;
                if (tsaLeaf is not null)
                    AddChainFrom(tsaLeaf, tsaCms.Certificates);
            }

            if (!StrictOfflineRevocation)
            {
                foreach ((X509Certificate2 cert, X509Certificate2? issuer) in certObjects)
                {
                    if (issuer is null) continue;
                    bool gotOcsp = false;

                    // 1. Prefer OCSP (small ~1-3 KB signed status proof)
                    foreach (string ocspUrl in ExtractOcspUrls(cert))
                    {
                        try
                        {
                            byte[] ocspReq = BuildOcspRequestDer(cert, issuer);
                            if (TryHttpPostCapped(ocspUrl, ocspReq, "application/ocsp-request", MaxOcspResponseBytes, out byte[] ocspResp)
                                && IsSuccessfulOcspResponse(ocspResp))
                            {
                                ocsps.Add(ocspResp);
                                gotOcsp = true;
                                break;
                            }
                        }
                        catch (Exception ex) { AppLogger.Warn("DSC", $"LTV OCSP fetch skipped for {ocspUrl}", ex.Message); }
                    }

                    // 2. Fetch CRL when OCSP unavailable (or CA only publishes CRL distribution points)
                    if (!gotOcsp)
                    {
                        foreach (string crlUrl in ExtractCrlUrls(cert))
                        {
                            if (!fetchedCrlUrls.Add(crlUrl)) continue;
                            try
                            {
                                if (TryHttpGetCapped(crlUrl, MaxCrlBytes, out byte[] crlBytes)
                                    && TryNormalizeCrlToDer(crlBytes, out byte[] derCrl))
                                {
                                    crls.Add(derCrl);
                                    break;
                                }
                            }
                            catch (Exception ex) { AppLogger.Warn("DSC", $"LTV CRL fetch skipped for {crlUrl}", ex.Message); }
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (X509Certificate2 c in ownedCerts)
                c.Dispose();
        }

        return new LtvValidationBundle(certMap.Values.ToList(), crls, ocsps);
    }

    /// <summary>
    /// Writes Flate-compressed /Certs, /CRLs, /OCSPs streams and a merged ISO 32000-2 §12.8.4.3 /DSS dictionary
    /// directly inside the active signing revision (preserving any prior /DSS and /VRI entries) so locked
    /// (/DocMDP /P 1) and unlocked signatures cover 100% of the PDF with zero post-sign modifications.
    /// </summary>
    private static int WriteInlineDssObjects(
        MemoryStream ms,
        byte[] basePdf,
        XrefInfo xref,
        string rootBody,
        LtvValidationBundle bundle,
        SortedDictionary<int, long> newOffsets,
        ref int nextObj)
    {
        if (bundle.Certs.Count == 0 && bundle.Crls.Count == 0 && bundle.Ocsps.Count == 0)
            return -1;

        var allCertRefs = new List<int>();
        var allCrlRefs = new List<int>();
        var allOcspRefs = new List<int>();
        string priorVriInner = string.Empty;

        string? existingDssVal = ExtractDictValue(rootBody, "/DSS");
        if (!string.IsNullOrWhiteSpace(existingDssVal))
        {
            string dssBody = TryParseStandaloneIndirectRef(existingDssVal, out int dssRefId)
                ? ReadObjectBody(basePdf, xref, dssRefId)
                : existingDssVal;

            allCertRefs.AddRange(ExtractDirectOrIndirectRefArray(basePdf, xref, dssBody, "/Certs"));
            allCrlRefs.AddRange(ExtractDirectOrIndirectRefArray(basePdf, xref, dssBody, "/CRLs"));
            allOcspRefs.AddRange(ExtractDirectOrIndirectRefArray(basePdf, xref, dssBody, "/OCSPs"));

            string? vriVal = ExtractDictValue(dssBody, "/VRI");
            if (!string.IsNullOrWhiteSpace(vriVal))
            {
                string vriDict = TryParseStandaloneIndirectRef(vriVal, out int vriObj)
                    ? ReadObjectBody(basePdf, xref, vriObj)
                    : vriVal;
                int open = vriDict.IndexOf("<<", StringComparison.Ordinal);
                int close = vriDict.LastIndexOf(">>", StringComparison.Ordinal);
                if (open >= 0 && close > open + 2)
                    priorVriInner = vriDict[(open + 2)..close].Trim();
            }
        }

        void WriteAsciiLocal(string s)
        {
            byte[] b = Encoding.Latin1.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }

        int WriteFlateStream(byte[] rawDer, ref int nextId)
        {
            int objId = nextId++;
            byte[] compressed = CompressFlate(rawDer);
            newOffsets[objId] = ms.Position;
            WriteAsciiLocal($"{objId} 0 obj\n<< /Filter /FlateDecode /Length {compressed.Length} >>\nstream\n");
            ms.Write(compressed, 0, compressed.Length);
            WriteAsciiLocal("\nendstream\nendobj\n");
            return objId;
        }

        foreach (byte[] c in bundle.Certs) allCertRefs.Add(WriteFlateStream(c, ref nextObj));
        foreach (byte[] crl in bundle.Crls) allCrlRefs.Add(WriteFlateStream(crl, ref nextObj));
        foreach (byte[] ocsp in bundle.Ocsps) allOcspRefs.Add(WriteFlateStream(ocsp, ref nextObj));

        int dssObjNum = nextObj++;
        newOffsets[dssObjNum] = ms.Position;
        var dssDict = new StringBuilder();
        dssDict.Append($"{dssObjNum} 0 obj\n<<\n/Type /DSS\n");
        if (allCertRefs.Count > 0)
            dssDict.Append($"/Certs [{string.Join(" ", allCertRefs.Distinct().Select(id => $"{id} 0 R"))}]\n");
        if (allCrlRefs.Count > 0)
            dssDict.Append($"/CRLs [{string.Join(" ", allCrlRefs.Distinct().Select(id => $"{id} 0 R"))}]\n");
        if (allOcspRefs.Count > 0)
            dssDict.Append($"/OCSPs [{string.Join(" ", allOcspRefs.Distinct().Select(id => $"{id} 0 R"))}]\n");
        if (!string.IsNullOrEmpty(priorVriInner))
            dssDict.Append($"/VRI << {priorVriInner} >>\n");
        dssDict.Append(">>\nendobj\n");
        WriteAsciiLocal(dssDict.ToString());
        return dssObjNum;
    }

    internal static byte[] AppendLtvDssUpdate(byte[] signedPdf, byte[] derSig, LtvValidationBundle bundle, DateTimeOffset timestampUtc)
    {
        if (bundle.Certs.Count == 0 && bundle.Crls.Count == 0 && bundle.Ocsps.Count == 0)
            return signedPdf;
        if (!TryParseXrefChain(signedPdf, out XrefInfo xref))
            return signedPdf;

        string rootBody = ReadObjectBody(signedPdf, xref, xref.RootObjNum);
        if (string.IsNullOrWhiteSpace(rootBody)) return signedPdf;

        // Preserve any prior /DSS /Certs, /CRLs, /OCSPs, and /VRI entries when co-signing an LTV PDF
        var allCertRefs = new List<int>();
        var allCrlRefs = new List<int>();
        var allOcspRefs = new List<int>();
        string priorVriInner = string.Empty;

        string? existingDssVal = ExtractDictValue(rootBody, "/DSS");
        if (!string.IsNullOrWhiteSpace(existingDssVal))
        {
            string dssBody = TryParseStandaloneIndirectRef(existingDssVal, out int dssRefId)
                ? ReadObjectBody(signedPdf, xref, dssRefId)
                : existingDssVal;

            allCertRefs.AddRange(ExtractDirectOrIndirectRefArray(signedPdf, xref, dssBody, "/Certs"));
            allCrlRefs.AddRange(ExtractDirectOrIndirectRefArray(signedPdf, xref, dssBody, "/CRLs"));
            allOcspRefs.AddRange(ExtractDirectOrIndirectRefArray(signedPdf, xref, dssBody, "/OCSPs"));

            string? vriVal = ExtractDictValue(dssBody, "/VRI");
            if (!string.IsNullOrWhiteSpace(vriVal))
            {
                string vriDict = TryParseStandaloneIndirectRef(vriVal, out int vriObj)
                    ? ReadObjectBody(signedPdf, xref, vriObj)
                    : vriVal;
                int open = vriDict.IndexOf("<<", StringComparison.Ordinal);
                int close = vriDict.LastIndexOf(">>", StringComparison.Ordinal);
                if (open >= 0 && close > open + 2)
                    priorVriInner = vriDict[(open + 2)..close].Trim();
            }
        }

        int maxExistingObj = Math.Max(
            xref.Offsets.Keys.DefaultIfEmpty(0).Max(),
            xref.CompressedObjects.Keys.DefaultIfEmpty(0).Max());
        int nextObj = Math.Max(xref.Size, maxExistingObj + 1);

        using var ms = new MemoryStream(signedPdf.Length + 32768);
        ms.Write(signedPdf, 0, signedPdf.Length);
        if (signedPdf.Length > 0 && signedPdf[^1] != (byte)'\n')
            ms.WriteByte((byte)'\n');

        var newOffsets = new SortedDictionary<int, long>();

        void WriteAscii(string s)
        {
            // Latin-1 preserves raw bytes 0x00..0xFF 1:1 so existing non-ASCII literal strings in Catalog/Page/Widget/ID never corrupt into '?'
            byte[] b = Encoding.Latin1.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }

        int WriteFlateStreamObj(byte[] rawDer)
        {
            int objId = nextObj++;
            byte[] compressed = CompressFlate(rawDer);
            newOffsets[objId] = ms.Position;
            WriteAscii($"{objId} 0 obj\n<< /Filter /FlateDecode /Length {compressed.Length} >>\nstream\n");
            ms.Write(compressed, 0, compressed.Length);
            WriteAscii("\nendstream\nendobj\n");
            return objId;
        }

        var sigCertRefs = new List<int>(bundle.Certs.Count);
        foreach (byte[] c in bundle.Certs)
        {
            int id = WriteFlateStreamObj(c);
            sigCertRefs.Add(id);
            allCertRefs.Add(id);
        }
        var sigCrlRefs = new List<int>(bundle.Crls.Count);
        foreach (byte[] crl in bundle.Crls)
        {
            int id = WriteFlateStreamObj(crl);
            sigCrlRefs.Add(id);
            allCrlRefs.Add(id);
        }
        var sigOcspRefs = new List<int>(bundle.Ocsps.Count);
        foreach (byte[] ocsp in bundle.Ocsps)
        {
            int id = WriteFlateStreamObj(ocsp);
            sigOcspRefs.Add(id);
            allOcspRefs.Add(id);
        }

        // ISO 32000-2 §12.8.4.3: VRI key is uppercase SHA-1 hex of the DER /Contents bytes
        string vriKey = Convert.ToHexString(SHA1.HashData(derSig));
        var vriEntry = new StringBuilder();
        vriEntry.Append($"/{vriKey} << /Type /VRI");
        if (sigCertRefs.Count > 0)
            vriEntry.Append($" /Cert [{string.Join(" ", sigCertRefs.Select(id => $"{id} 0 R"))}]");
        if (sigCrlRefs.Count > 0)
            vriEntry.Append($" /CRL [{string.Join(" ", sigCrlRefs.Select(id => $"{id} 0 R"))}]");
        if (sigOcspRefs.Count > 0)
            vriEntry.Append($" /OCSP [{string.Join(" ", sigOcspRefs.Select(id => $"{id} 0 R"))}]");
        vriEntry.Append($" /TU ({FormatPdfDate(timestampUtc)}) >>");

        int dssObjNum = nextObj++;
        newOffsets[dssObjNum] = ms.Position;
        var dssDict = new StringBuilder();
        dssDict.Append($"{dssObjNum} 0 obj\n<<\n/Type /DSS\n");
        if (allCertRefs.Count > 0)
            dssDict.Append($"/Certs [{string.Join(" ", allCertRefs.Distinct().Select(id => $"{id} 0 R"))}]\n");
        if (allCrlRefs.Count > 0)
            dssDict.Append($"/CRLs [{string.Join(" ", allCrlRefs.Distinct().Select(id => $"{id} 0 R"))}]\n");
        if (allOcspRefs.Count > 0)
            dssDict.Append($"/OCSPs [{string.Join(" ", allOcspRefs.Distinct().Select(id => $"{id} 0 R"))}]\n");
        string mergedVri = string.IsNullOrEmpty(priorVriInner)
            ? vriEntry.ToString()
            : $"{priorVriInner}\n{vriEntry}";
        dssDict.Append($"/VRI << {mergedVri} >>\n>>\nendobj\n");
        WriteAscii(dssDict.ToString());

        // Update Catalog with /DSS reference (all other catalog entries remain untouched)
        string updatedRootBody = UpsertDictEntry(rootBody, "/DSS", $"{dssObjNum} 0 R");
        newOffsets[xref.RootObjNum] = ms.Position;
        WriteAscii($"{xref.RootObjNum} 0 obj\n{updatedRootBody}\nendobj\n");

        int xrefStreamObjNum = xref.UsesXrefStream ? nextObj++ : -1;
        WriteIncrementalXref(ms, newOffsets, xref, nextObj, xrefStreamObjNum);

        AppLogger.Action("DSC", $"Embedded ISO 32000-2 /DSS LTV store ({bundle.Certs.Count} cert(s), {bundle.Crls.Count} CRL(s), {bundle.Ocsps.Count} OCSP(s))");
        return ms.ToArray();
    }

    // --- /DSS Incremental Update Security Validator & Reader ---

    /// <summary>Collects every indirect stream object ID referenced inside /DSS (/Certs, /CRLs, /OCSPs, /Cert, /CRL, /OCSP) in a tail slice.</summary>
    private static HashSet<int> CollectDssAllowedStreamIds(string tail)
    {
        var ids = new HashSet<int>();
        if (!tail.Contains("/DSS", StringComparison.Ordinal)) return ids;

        foreach (Match arrM in Regex.Matches(tail, @"/(?:Certs|CRLs|OCSPs|Cert|CRL|OCSP)\s*\[([^\]]*)\]", RegexOptions.None, RegexTimeout))
        {
            foreach (Match rm in IndirectRefRegex().Matches(arrM.Groups[1].Value))
            {
                if (int.TryParse(rm.Groups[1].Value, out int id))
                    ids.Add(id);
            }
        }
        return ids;
    }

    /// <summary>
    /// Verifies that an appended tail after a signature is strictly a pure ISO 32000-2 §12.8.4.3 /DSS LTV update
    /// (zero content changes, zero annotations, zero page edits, zero unreferenced streams).
    /// Permitted even after the final signature and even when /DocMDP /P 1 lock is present.
    /// </summary>
    private static void AddDssStreamIdsFromText(string text, HashSet<int> target)
    {
        foreach (Match arrM in Regex.Matches(text, @"/(?:Certs|CRLs|OCSPs|Cert|CRL|OCSP)\s*\[([^\]]*)\]", RegexOptions.None, RegexTimeout))
        {
            foreach (Match rm in IndirectRefRegex().Matches(arrM.Groups[1].Value))
            {
                if (int.TryParse(rm.Groups[1].Value, out int id))
                    target.Add(id);
            }
        }
    }

    private static bool IsPureDssIncrementalUpdate(
        byte[] pdfBytes,
        int tailOffset,
        string tail,
        byte[] signedSlice,
        XrefInfo signedXref,
        bool hasSignedXref,
        HashSet<int> dssAllowedStreamIds)
    {
        if (!Regex.IsMatch(tail, @"/DSS\b|/Type\s*/ObjStm\b", RegexOptions.None, RegexTimeout))
            return false;
        if (Regex.IsMatch(tail, @"/Type\s*/Sig\b|/SubFilter\s*/(?:adbe\.pkcs7|ETSI\.CAdES)", RegexOptions.None, RegexTimeout))
            return false;

        static string NormVal(string? v) => Regex.Replace(v ?? string.Empty, @"\s+", " ").Trim();
        bool Existed(int objNum) => hasSignedXref && (signedXref.Offsets.ContainsKey(objNum) || signedXref.CompressedObjects.ContainsKey(objNum));

        bool sawDss = false;

        bool ValidateNonStreamDssObject(int objNum, string objDict)
        {
            if (ContainsDisallowedPostSignTokens(objDict)) return false;
            if (Regex.IsMatch(objDict, @"/Type\s*/Page\b(?!s)|/Subtype\s*/Widget\b|/Type\s*/Sig\b", RegexOptions.None, RegexTimeout))
                return false;

            if (Regex.IsMatch(objDict, @"/Type\s*/Catalog\b", RegexOptions.None, RegexTimeout))
            {
                if (!hasSignedXref || !Existed(objNum)) return false;
                {
                    string origBody;
                    try { origBody = ReadObjectBody(signedSlice, signedXref, objNum); }
                    catch (InvalidDataException) { return false; }
                    foreach (string protectedKey in new[] { "/Pages", "/AcroForm", "/Perms", "/OpenAction", "/AA", "/Names", "/JavaScript", "/OCProperties" })
                    {
                        if (!string.Equals(NormVal(ExtractDictValue(origBody, protectedKey)), NormVal(ExtractDictValue(objDict, protectedKey)), StringComparison.Ordinal))
                            return false;
                    }
                }
                if (objDict.Contains("/DSS", StringComparison.Ordinal)) sawDss = true;
                return true;
            }

            bool isDssOrVri = Regex.IsMatch(objDict, @"/Type\s*/(?:DSS|VRI)\b", RegexOptions.None, RegexTimeout)
                || objDict.Contains("/Certs", StringComparison.Ordinal)
                || objDict.Contains("/CRLs", StringComparison.Ordinal)
                || objDict.Contains("/OCSPs", StringComparison.Ordinal)
                || objDict.Contains("/VRI", StringComparison.Ordinal);
            if (!isDssOrVri) return false;
            sawDss = true;
            return true;
        }

        // First collect any /DSS stream references stored inside compressed /ObjStm objects
        var allowedStreams = new HashSet<int>(dssAllowedStreamIds);
        var decodedObjStms = new Dictionary<int, string>();
        MatchCollection objMatches = Regex.Matches(tail, @"\b(\d+)\s+\d+\s+obj\b([\s\S]*?)\bendobj\b", RegexOptions.None, RegexTimeout);
        foreach (Match objM in objMatches)
        {
            Group bodyGroup = objM.Groups[2];
            string body = bodyGroup.Value;
            int streamRel = body.IndexOf("stream", StringComparison.Ordinal);
            if (streamRel < 0) continue;
            string dictPart = body[..streamRel];
            if (Regex.IsMatch(dictPart, @"/Type\s*/ObjStm\b", RegexOptions.None, RegexTimeout))
            {
                if (!TryDecodeObjStmPayload(pdfBytes, tailOffset + bodyGroup.Index, body, streamRel, dictPart, out string inner))
                    return false;
                decodedObjStms[objM.Index] = inner;
                AddDssStreamIdsFromText(inner, allowedStreams);
            }
        }

        int objCount = 0;
        foreach (Match objM in objMatches)
        {
            objCount++;
            int objNum = int.TryParse(objM.Groups[1].Value, out int parsedNum) ? parsedNum : -1;
            string body = objM.Groups[2].Value;
            int streamRel = body.IndexOf("stream", StringComparison.Ordinal);
            string dictPart = streamRel >= 0 ? body[..streamRel] : body;

            if (streamRel >= 0)
            {
                if (ContainsDisallowedPostSignTokens(dictPart)) return false;
                if (Regex.IsMatch(dictPart, @"/Type\s*/XRef\b", RegexOptions.None, RegexTimeout))
                    continue;
                if (Regex.IsMatch(dictPart, @"/Type\s*/ObjStm\b", RegexOptions.None, RegexTimeout))
                {
                    if (!decodedObjStms.TryGetValue(objM.Index, out string? inner)) return false;
                    int nCount = ParseIntAfter(dictPart, "/N");
                    int firstOff = ParseIntAfter(dictPart, "/First");
                    if (nCount <= 0 || firstOff <= 0 || firstOff >= inner.Length) return false;
                    string[] hdrToks = inner[..firstOff].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    string payload = inner[firstOff..];
                    for (int oi = 0; oi < nCount && oi * 2 + 1 < hdrToks.Length; oi++)
                    {
                        if (!int.TryParse(hdrToks[oi * 2], out int subNum) || !int.TryParse(hdrToks[oi * 2 + 1], out int subOff)) continue;
                        int nextOff = (oi + 1 < nCount && (oi + 1) * 2 + 1 < hdrToks.Length && int.TryParse(hdrToks[(oi + 1) * 2 + 1], out int no)) ? no : payload.Length;
                        if (subOff < 0 || subOff >= payload.Length) continue;
                        string subBody = payload[subOff..Math.Min(payload.Length, Math.Max(subOff, nextOff))];
                        if (!ValidateNonStreamDssObject(subNum, subBody))
                            return false;
                    }
                    continue;
                }
                if (Existed(objNum) || !allowedStreams.Contains(objNum))
                    return false;
                continue;
            }

            if (!ValidateNonStreamDssObject(objNum, dictPart))
                return false;
        }

        return objCount > 0 && sawDss;
    }

    /// <summary>Inspects any ISO 32000-2 /DSS store in the PDF for embedded certificates and revocation proofs (CRL/OCSP).</summary>
    private static void InspectDssForSignature(
        byte[] pdfBytes,
        byte[] derSig,
        out List<byte[]> embeddedCerts,
        out int crlCount,
        out int ocspCount)
    {
        embeddedCerts = [];
        crlCount = 0;
        ocspCount = 0;
        if (pdfBytes.Length < 32 || derSig.Length < 16) return;

        try
        {
            string latin = Encoding.Latin1.GetString(pdfBytes);
            if (!latin.Contains("/DSS", StringComparison.Ordinal) && !latin.Contains("/ObjStm", StringComparison.Ordinal)) return;
            if (!TryParseXrefChain(pdfBytes, out XrefInfo xref)) return;

            string rootBody = ReadObjectBody(pdfBytes, xref, xref.RootObjNum);
            string? dssVal = ExtractDictValue(rootBody, "/DSS");
            if (string.IsNullOrWhiteSpace(dssVal)) return;

            string dssBody = TryParseStandaloneIndirectRef(dssVal, out int dssId)
                ? ReadObjectBody(pdfBytes, xref, dssId)
                : dssVal;

            List<int> certIds = ExtractDirectOrIndirectRefArray(pdfBytes, xref, dssBody, "/Certs");
            List<int> crlIds = ExtractDirectOrIndirectRefArray(pdfBytes, xref, dssBody, "/CRLs");
            List<int> ocspIds = ExtractDirectOrIndirectRefArray(pdfBytes, xref, dssBody, "/OCSPs");
            crlCount = crlIds.Count;
            ocspCount = ocspIds.Count;

            foreach (int cid in certIds.Take(16))
            {
                if (TryReadIndirectStreamBytes(pdfBytes, xref, cid, 65536, out byte[] certRaw) && certRaw.Length > 32)
                    embeddedCerts.Add(certRaw);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("DSC", "Malformed /DSS inspection skipped safely", ex.Message);
        }
    }

    private static bool TryReadIndirectStreamBytes(byte[] pdfBytes, XrefInfo xref, int objNum, int maxBytes, out byte[] data)
    {
        data = [];
        if (!xref.Offsets.TryGetValue(objNum, out long off) || off < 0 || off >= pdfBytes.Length) return false;
        int end = FindAsciiToken(pdfBytes, (int)off, "endobj");
        if (end < 0) return false;
        string body = Encoding.Latin1.GetString(pdfBytes, (int)off, end - (int)off);
        int streamRel = body.IndexOf("stream", StringComparison.Ordinal);
        if (streamRel < 0) return false;
        string dictPart = body[..streamRel];

        int dataStartRel = streamRel + 6;
        if (dataStartRel < body.Length && body[dataStartRel] == '\r') dataStartRel++;
        if (dataStartRel < body.Length && body[dataStartRel] == '\n') dataStartRel++;
        else return false;

        int absStart = (int)off + dataStartRel;
        int lengthHint = ParseIntAfter(dictPart, "/Length");
        int rawLen;
        if (lengthHint > 0 && absStart + lengthHint <= pdfBytes.Length)
        {
            rawLen = lengthHint;
        }
        else
        {
            if (!TryGetStreamDataBounds(body, streamRel, out _, out int dataEndRel))
                return false;
            rawLen = dataEndRel - dataStartRel;
        }
        if (rawLen <= 0 || absStart + rawLen > pdfBytes.Length) return false;

        if (!dictPart.Contains("/Filter", StringComparison.Ordinal))
        {
            if (rawLen > maxBytes) return false;
            data = new byte[rawLen];
            Buffer.BlockCopy(pdfBytes, absStart, data, 0, rawLen);
            return true;
        }
        return TryDecompressFlateStream(pdfBytes, absStart, rawLen, dictPart, maxBytes, out data);
    }

    // --- RFC 6960 OCSP & X.509 CRL ASN.1 Helpers ---

    internal static byte[] BuildOcspRequestDer(X509Certificate2 cert, X509Certificate2 issuer)
    {
        byte[] issuerNameHash = SHA1.HashData(issuer.SubjectName.RawData);
        byte[] issuerKeyHash = SHA1.HashData(issuer.PublicKey.EncodedKeyValue.RawData);
        byte[] serialLe = cert.GetSerialNumber();
        Array.Reverse(serialLe);
        var serial = new BigInteger(serialLe, isUnsigned: true, isBigEndian: true);

        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence()) // OCSPRequest
        {
            using (w.PushSequence()) // TBSRequest
            {
                using (w.PushSequence()) // requestList
                {
                    using (w.PushSequence()) // Request
                    {
                        using (w.PushSequence()) // CertID
                        {
                            using (w.PushSequence()) // hashAlgorithm (SHA-1)
                            {
                                w.WriteObjectIdentifier(OidSha1);
                                w.WriteNull();
                            }
                            w.WriteOctetString(issuerNameHash);
                            w.WriteOctetString(issuerKeyHash);
                            w.WriteInteger(serial);
                        }
                    }
                }
            }
        }
        return w.Encode();
    }

    internal static bool IsSuccessfulOcspResponse(byte[] der)
    {
        if (der is null || der.Length < 16) return false;
        try
        {
            var r = new AsnReader(der, AsnEncodingRules.DER);
            AsnReader seq = r.ReadSequence();
            int status = (int)seq.ReadEnumeratedValue<OcspResponseStatus>();
            return status == 0 && seq.HasData;
        }
        catch { return false; }
    }

    private enum OcspResponseStatus { Successful = 0, MalformedRequest = 1, InternalError = 2, TryLater = 3, SigRequired = 5, Unauthorized = 6 }

    private static List<string> ExtractOcspUrls(X509Certificate2 cert)
    {
        var urls = new List<string>();
        foreach (X509Extension ext in cert.Extensions)
        {
            if (ext is X509AuthorityInformationAccessExtension aia)
            {
                foreach (string u in aia.EnumerateOcspUris())
                {
                    if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        urls.Add(u);
                }
            }
        }
        return urls;
    }

    internal static List<string> ExtractCrlUrls(X509Certificate2 cert)
    {
        var urls = new List<string>();
        foreach (X509Extension ext in cert.Extensions)
        {
            if (ext.Oid?.Value != "2.5.29.31") continue;
            try
            {
                var r = new AsnReader(ext.RawData, AsnEncodingRules.DER);
                AsnReader distPoints = r.ReadSequence();
                while (distPoints.HasData)
                {
                    AsnReader dp = distPoints.ReadSequence();
                    while (dp.HasData)
                    {
                        Asn1Tag tag = dp.PeekTag();
                        if (tag.TagClass == TagClass.ContextSpecific && tag.TagValue == 0)
                        {
                            AsnReader dpn = dp.ReadSequence(tag);
                            while (dpn.HasData)
                            {
                                Asn1Tag gTag = dpn.PeekTag();
                                if (gTag.TagClass == TagClass.ContextSpecific && gTag.TagValue == 0)
                                {
                                    AsnReader names = dpn.ReadSequence(gTag);
                                    while (names.HasData)
                                    {
                                        Asn1Tag nTag = names.PeekTag();
                                        if (nTag.TagClass == TagClass.ContextSpecific && nTag.TagValue == 6)
                                        {
                                            string uri = names.ReadCharacterString(UniversalTagNumber.IA5String, nTag);
                                            if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                                                urls.Add(uri);
                                        }
                                        else names.ReadEncodedValue();
                                    }
                                }
                                else dpn.ReadEncodedValue();
                            }
                        }
                        else dp.ReadEncodedValue();
                    }
                }
            }
            catch (Exception ex) { AppLogger.Warn("DSC", "CRL distribution point ASN.1 parse skipped", ex.Message); }
        }
        return urls;
    }

    private static bool TryNormalizeCrlToDer(byte[] raw, out byte[] der)
    {
        der = [];
        if (raw is null || raw.Length < 32) return false;
        if (raw[0] == 0x30) { der = raw; return true; }
        string txt = Encoding.ASCII.GetString(raw);
        if (txt.Contains("BEGIN X509 CRL", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string b64 = Regex.Replace(txt, @"-----[^-]+-----|\s+", "");
                byte[] decoded = Convert.FromBase64String(b64);
                if (decoded.Length >= 32 && decoded[0] == 0x30) { der = decoded; return true; }
            }
            catch { return false; }
        }
        return false;
    }

    private static byte[] CompressFlate(byte[] raw)
    {
        using var ms = new MemoryStream(raw.Length / 2 + 64);
        using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zs.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    private static bool TryHttpGetCapped(string url, int maxBytes, out byte[] bytes)
    {
        bytes = [];
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage resp = LtvHttp.Send(req, HttpCompletionOption.ResponseHeadersRead);
        if (!resp.IsSuccessStatusCode) return false;
        if (resp.Content.Headers.ContentLength is long cl && cl > maxBytes) return false;
        return TryReadStreamCapped(resp.Content.ReadAsStream(), maxBytes, out bytes);
    }

    private static bool TryHttpPostCapped(string url, byte[] body, string contentType, int maxBytes, out byte[] bytes)
    {
        bytes = [];
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(body)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using HttpResponseMessage resp = LtvHttp.Send(req, HttpCompletionOption.ResponseHeadersRead);
        if (!resp.IsSuccessStatusCode) return false;
        if (resp.Content.Headers.ContentLength is long cl && cl > maxBytes) return false;
        return TryReadStreamCapped(resp.Content.ReadAsStream(), maxBytes, out bytes);
    }

    private static bool TryReadStreamCapped(Stream s, int maxBytes, out byte[] bytes)
    {
        bytes = [];
        using (s)
        using (var ms = new MemoryStream())
        {
            byte[] buf = new byte[8192];
            int total = 0, n;
            while ((n = s.Read(buf, 0, buf.Length)) > 0)
            {
                total += n;
                if (total > maxBytes) return false;
                ms.Write(buf, 0, n);
            }
            bytes = ms.ToArray();
            return bytes.Length > 0;
        }
    }

    // =======================================================================
    // Exact ISO-Compliant In-Memory /n1 & /n4 Legacy Validation Layer Swap
    // (For legacy ITBA / TRACES / MCA PDFs with /AP /N -> /FRM -> /n1 yellow "?")
    // Never modifies saved bytes; leaves /n2 (original portal stamp) 100% intact.
    // =======================================================================

    /// <summary>
    /// If any verified Valid/Invalid signature in <paramref name="pdfBytes"/> uses a legacy /n1 validation layer,
    /// returns an in-memory render-only PDF buffer overriding ONLY /n1 (green checkmark for Valid, red cross for Invalid)
    /// and clearing /n4 ("Validity Unknown"), leaving /n2 (the original portal stamp) and RawBytes untouched.
    /// Returns null when no legacy /n1 replacement is needed (zero overhead on modern PDFs or Unknown verdicts).
    /// </summary>
    internal static byte[]? BuildLegacyN1PatchedRenderBytes(
        byte[] pdfBytes,
        string? password,
        IReadOnlyList<SignatureVerificationResult> verified)
    {
        if (pdfBytes is null || pdfBytes.Length < 32 || verified.Count == 0)
            return null;
        if (!verified.Any(v => v.Verdict is SignatureVerdict.Valid or SignatureVerdict.Invalid))
            return null;

        // Fast pre-check: /n1 may be plaintext OR inside a Flate-compressed /ObjStm on modern ITBA/TRACES PDFs
        string initialLatin = Encoding.Latin1.GetString(pdfBytes);
        if (!initialLatin.Contains("/n1", StringComparison.Ordinal) && !initialLatin.Contains("/ObjStm", StringComparison.Ordinal))
            return null;

        byte[] workBytes = pdfBytes;
        if (!TryParseXrefChain(workBytes, out XrefInfo xref))
            return null;

        if (xref.IsEncrypted)
        {
            // Owner-locked Indian portal PDFs (e.g. TRACES / Form 16): decrypt a render-only copy before appending plaintext /n1
            try
            {
                workBytes = PdfOperations.Unlock(pdfBytes, password);
                if (!TryParseXrefChain(workBytes, out xref) || xref.IsEncrypted)
                    return null;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("DSC", "Legacy /n1 render-only decrypt skipped", ex.Message);
                return null;
            }
        }

        var objBodies = new Dictionary<int, string>();
        foreach (var (id, off) in xref.Offsets)
        {
            if (off < 0 || off >= workBytes.Length) continue;
            int start = checked((int)off);
            int objKw = FindAsciiTokenBounded(workBytes, start, Math.Min(workBytes.Length, start + 48), "obj");
            if (objKw < 0) continue;
            int endKw = FindAsciiTokenBounded(workBytes, objKw + 3, Math.Min(workBytes.Length, objKw + 3 + 65536), "endobj");
            if (endKw < 0) continue;
            string body = Encoding.Latin1.GetString(workBytes, objKw + 3, endKw - (objKw + 3));
            int stmRel = body.IndexOf("stream", StringComparison.Ordinal);
            objBodies[id] = stmRel >= 0 ? body[..stmRel] : body;
        }
        if (xref.CompressedObjects.Count > 0)
        {
            foreach (int stmId in xref.CompressedObjects.Values.Select(v => v.ObjStmNum).Distinct())
            {
                foreach (var kv in LoadObjStmObjects(workBytes, xref, stmId))
                    objBodies[kv.Key] = kv.Value;
            }
        }

        string ResolveDictText(string? val)
        {
            if (string.IsNullOrWhiteSpace(val)) return string.Empty;
            if (TryParseStandaloneIndirectRef(val, out int id) && objBodies.TryGetValue(id, out string? body))
                return body;
            return val;
        }

        int ResolveNamedXObjectRef(string formBody, string xobjKey)
        {
            string resText = ResolveDictText(ExtractDictValue(formBody, "/Resources"));
            if (string.IsNullOrWhiteSpace(resText)) return -1;
            string xobjText = ResolveDictText(ExtractDictValue(resText, "/XObject"));
            if (string.IsNullOrWhiteSpace(xobjText)) return -1;
            return ParseIndirectRefAfter(xobjText, xobjKey);
        }

        (int N1Id, int N4Id) FindLegacyLayersInWidget(string widgetBody)
        {
            string apText = ResolveDictText(ExtractDictValue(widgetBody, "/AP"));
            if (string.IsNullOrWhiteSpace(apText)) return (-1, -1);
            int nObj = ParseIndirectRefAfter(apText, "/N");
            if (nObj <= 0 || !objBodies.TryGetValue(nObj, out string? nBody)) return (-1, -1);

            int frmObj = ResolveNamedXObjectRef(nBody, "/FRM");
            string containerBody = (frmObj > 0 && objBodies.TryGetValue(frmObj, out string? fBody)) ? fBody : nBody;
            int n1 = ResolveNamedXObjectRef(containerBody, "/n1");
            int n4 = ResolveNamedXObjectRef(containerBody, "/n4");
            return (n1, n4);
        }

        var fieldToLayers = new Dictionary<string, (int N1Id, int N4Id)>(StringComparer.Ordinal);
        var allLegacyLayers = new List<(int N1Id, int N4Id)>();

        foreach (string body in objBodies.Values)
        {
            if (!body.Contains("/V", StringComparison.Ordinal) || !body.Contains("/T", StringComparison.Ordinal)) continue;
            string? tVal = ExtractDictValue(body, "/T");
            if (string.IsNullOrWhiteSpace(tVal)) continue;
            string fieldName = DecodePdfStringToken(tVal);

            (int n1, int n4) found = (-1, -1);
            string? kidsVal = ExtractDictValue(body, "/Kids");
            if (!string.IsNullOrWhiteSpace(kidsVal))
            {
                foreach (Match km in IndirectRefRegex().Matches(kidsVal))
                {
                    if (int.TryParse(km.Groups[1].Value, out int kidId) && objBodies.TryGetValue(kidId, out string? kidBody))
                    {
                        found = FindLegacyLayersInWidget(kidBody);
                        if (found.n1 > 0) break;
                    }
                }
            }
            else
            {
                found = FindLegacyLayersInWidget(body);
            }

            if (found.n1 > 0)
            {
                allLegacyLayers.Add(found);
                if (!string.IsNullOrEmpty(fieldName))
                    fieldToLayers[fieldName] = found;
            }
        }

        if (allLegacyLayers.Count == 0)
            return null;

        var overrides = new Dictionary<int, (string BBox, string? Matrix, SignatureVerdict? Verdict)>();
        foreach (SignatureVerificationResult sig in verified)
        {
            if (sig.Verdict is not (SignatureVerdict.Valid or SignatureVerdict.Invalid)) continue;
            (int N1Id, int N4Id) layers = (-1, -1);
            if (!string.IsNullOrEmpty(sig.FieldName) && fieldToLayers.TryGetValue(sig.FieldName, out var exact))
                layers = exact;
            else if (verified.Count == 1 && allLegacyLayers.Count == 1)
                layers = allLegacyLayers[0];

            if (layers.N1Id <= 0) continue;
            string origN1Body = objBodies.TryGetValue(layers.N1Id, out string? b) ? b : string.Empty;
            string bbox = ExtractDictValue(origN1Body, "/BBox") ?? "[0 0 100 100]";
            string? matrix = ExtractDictValue(origN1Body, "/Matrix");
            overrides[layers.N1Id] = (bbox, matrix, sig.Verdict);
            if (layers.N4Id > 0)
                overrides[layers.N4Id] = ("[0 0 0 0]", null, null);
        }

        if (overrides.Count == 0)
            return null;

        using var ms = new MemoryStream(workBytes.Length + 2048);
        ms.Write(workBytes, 0, workBytes.Length);
        if (workBytes.Length > 0 && workBytes[^1] != (byte)'\n')
            ms.WriteByte((byte)'\n');

        var newOffsets = new SortedDictionary<int, long>();
        void WriteAscii(string s)
        {
            // Latin-1 preserves raw bytes 0x00..0xFF 1:1 so existing non-ASCII literal strings in Catalog/Page/Widget/ID never corrupt into '?'
            byte[] b = Encoding.Latin1.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }

        foreach (var (objId, (bboxStr, matrixStr, verdict)) in overrides)
        {
            string streamCmd = verdict is SignatureVerdict v
                ? BuildLegacyN1GlyphStream(bboxStr, v == SignatureVerdict.Valid)
                : string.Empty;
            byte[] streamBytes = Encoding.ASCII.GetBytes(streamCmd);
            newOffsets[objId] = ms.Position;
            string matEntry = string.IsNullOrWhiteSpace(matrixStr) ? "" : $"/Matrix {matrixStr} ";
            WriteAscii($"{objId} 0 obj\n<< /Type /XObject /Subtype /Form /FormType 1 /BBox {bboxStr} {matEntry}/Length {streamBytes.Length} >>\nstream\n");
            if (streamBytes.Length > 0) ms.Write(streamBytes, 0, streamBytes.Length);
            WriteAscii("\nendstream\nendobj\n");
        }

        int maxExistingObj = Math.Max(
            xref.Offsets.Keys.DefaultIfEmpty(0).Max(),
            xref.CompressedObjects.Keys.DefaultIfEmpty(0).Max());
        int nextObj = Math.Max(xref.Size, maxExistingObj + 1);
        int xrefStreamObjNum = xref.UsesXrefStream ? nextObj++ : -1;
        WriteIncrementalXref(ms, newOffsets, xref, nextObj, xrefStreamObjNum);

        AppLogger.Action("DSC", $"Applied in-memory legacy /n1 validation glyph swap on {overrides.Count(kv => kv.Value.Verdict is not null)} signature(s)");
        return ms.ToArray();
    }

    private static string BuildLegacyN1GlyphStream(string bboxStr, bool isValid)
    {
        double x0 = 0, y0 = 0, x1 = 100, y1 = 100;
        MatchCollection nums = Regex.Matches(bboxStr, @"-?\d+(?:\.\d+)?");
        if (nums.Count >= 4 &&
            double.TryParse(nums[0].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double a) &&
            double.TryParse(nums[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double b) &&
            double.TryParse(nums[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double c) &&
            double.TryParse(nums[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            x0 = Math.Min(a, c); x1 = Math.Max(a, c);
            y0 = Math.Min(b, d); y1 = Math.Max(b, d);
        }

        double bw = Math.Max(8.0, x1 - x0);
        double bh = Math.Max(8.0, y1 - y0);
        double cx = (x0 + x1) * 0.5;
        double cy = (y0 + y1) * 0.5;
        double s = Math.Min(bw, bh);
        double lw = Math.Max(1.6, s * 0.12);

        if (isValid)
        {
            // Clean standard vector green checkmark (transparent background; preserves original /n2 text)
            return $"q\n0.08 0.56 0.28 RG {Fmt(lw)} w 1 J 1 j\n" +
                   $"{Fmt(cx - s * 0.30)} {Fmt(cy - s * 0.02)} m " +
                   $"{Fmt(cx - s * 0.08)} {Fmt(cy - s * 0.26)} l " +
                   $"{Fmt(cx + s * 0.34)} {Fmt(cy + s * 0.28)} l S\nQ\n";
        }
        return $"q\n0.82 0.14 0.16 RG {Fmt(lw)} w 1 J 1 j\n" +
               $"{Fmt(cx - s * 0.26)} {Fmt(cy - s * 0.26)} m {Fmt(cx + s * 0.26)} {Fmt(cy + s * 0.26)} l S\n" +
               $"{Fmt(cx - s * 0.26)} {Fmt(cy + s * 0.26)} m {Fmt(cx + s * 0.26)} {Fmt(cy - s * 0.26)} l S\nQ\n";
    }
}
