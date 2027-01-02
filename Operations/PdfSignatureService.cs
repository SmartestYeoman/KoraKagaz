using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

public sealed record SignerCertItem(
    string DisplayName,
    string IssuerName,
    DateTime NotAfter,
    string Thumbprint,
    X509Certificate2 Certificate)
{
    public override string ToString() => $"{DisplayName}  (Issuer: {IssuerName}  •  Valid thru {WindowsDateTime.FormatDate(NotAfter)})";
}

public sealed record SignatureOptions(
    X509Certificate2 Certificate,
    int PageIndex,
    PdfRect? VisibleRect, // null => invisible signature
    string Reason,
    string Location,
    bool SilentPin = false,
    bool ShowDate = true,
    bool ShowIssuer = true,
    bool LockAfterSigning = false,
    string? TargetEmptySigFieldName = null,
    bool IncludeTimestamp = false,
    bool EmbedLtvDss = false,
    string? TsaUrl = null);

public sealed record UnsignedSigFieldInfo(
    string FieldName,
    int PageIndex,
    PdfRect Rect,
    string Tooltip = "",
    string SignerRoleHint = "")
{
    public string DisplayLabel =>
        !string.IsNullOrWhiteSpace(SignerRoleHint) ? SignerRoleHint :
        !string.IsNullOrWhiteSpace(Tooltip) ? Tooltip :
        FieldName;
}

public enum SignatureVerdict { Valid, Unknown, Invalid }

public enum PostSignChangeKind { None, CoSignatureOnly, LtvDssOnly, DocMdpLockViolated, ContentModified }

public sealed record SignatureVerificationResult(
    int Index,
    string SignerName,
    string IssuerName,
    string SubFilter,
    string Reason,
    string SigningTime,
    bool IntegrityValid,
    bool CoversFullDocument,
    bool ChainTrusted,
    string StatusSummary,
    string Details,
    int PageIndex = -1,
    PdfRect? VisibleRect = null,
    string FieldName = "",
    SignatureVerdict Verdict = SignatureVerdict.Unknown,
    byte[]? CertificateBytes = null,
    PostSignChangeKind PostSignChange = PostSignChangeKind.None,
    long SignedRevisionEndOffset = 0,
    bool IsLtvEnabled = false);

public static partial class PdfSignatureService
{
    /// <summary>When true, signature verification uses Windows local CRL cache only (zero outbound CRL/OCSP network requests).</summary>
    public static bool StrictOfflineRevocation { get; set; } = false;

    /// <summary>
    /// Whether the issuers' servers may be asked as soon as a signed document is opened. Off: the bar above the document asks first,
    /// because such a question tells the issuer when and from where a document was opened.
    /// </summary>
    public static bool AlwaysCheckOnline { get; set; }

    internal static bool GoOnlineOnOpening => AlwaysCheckOnline && !StrictOfflineRevocation;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<SignatureVerificationResult>> VerificationCache = new();

    public static void InvalidateVerificationCache() => VerificationCache.Clear();

    internal static X509RevocationMode ResolveRevocationMode(bool hasRevUrls, bool allowOnlineRevocation = true)
        => !hasRevUrls ? X509RevocationMode.NoCheck
         : (StrictOfflineRevocation || !allowOnlineRevocation) ? X509RevocationMode.Offline
         : X509RevocationMode.Online;

    /// <summary>Whom Windows may call while it checks a certificate. The addresses stand in the certificate, so whoever made the file chose them.</summary>
    internal enum CertificateLookup
    {
        Nobody,
        /// <summary>Only when the chain already ends at a root this PC trusts. Used when a document is merely opened.</summary>
        TrustedIssuers,
        /// <summary>The user asked for the check.</summary>
        Anybody
    }

#if INCLUDE_QA_TOOLS
    /// <summary>For tests only, not in the app that is given out: the only roots that count as trusted.</summary>
    internal static X509Certificate2Collection? RootsForTests;
#endif

    [Conditional("INCLUDE_QA_TOOLS")]
    private static void UseTestRoots(X509ChainPolicy policy)
    {
#if INCLUDE_QA_TOOLS
        if (RootsForTests is not { } roots) return;
        policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        policy.CustomTrustStore.AddRange(roots);
#endif
    }

    private static bool BuildChain(X509Chain chain, X509Certificate2 cert, CertificateLookup lookup)
    {
        X509ChainPolicy policy = chain.ChainPolicy;
        UseTestRoots(policy);
        if (StrictOfflineRevocation) lookup = CertificateLookup.Nobody;
        if (lookup == CertificateLookup.TrustedIssuers)
        {
            policy.RevocationMode = X509RevocationMode.NoCheck;
            policy.DisableCertificateDownloads = true;
            chain.Build(cert);
            if (chain.ChainElements.Count == 0 || chain.ChainStatus.Any(s => s.Status is X509ChainStatusFlags.UntrustedRoot or X509ChainStatusFlags.PartialChain
                or X509ChainStatusFlags.NotSignatureValid or X509ChainStatusFlags.ExplicitDistrust))
                lookup = CertificateLookup.Nobody;
        }
        policy.DisableCertificateDownloads = lookup == CertificateLookup.Nobody;
        policy.RevocationMode = ResolveRevocationMode(CertificateHasRevocationUrls(cert), lookup != CertificateLookup.Nobody);
        return chain.Build(cert);
    }

    private const int SigHexCapacity = 65536; // 32 KB DER capacity (fits full USB DSC token chains + RFC 3161 TSA token)

    [GeneratedRegex(@"(\d+)\s+\d+\s+R", RegexOptions.Compiled)]
    private static partial Regex IndirectRefRegex();

    [DllImport("cryptui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUIDlgViewContext(
        uint dwContextType,
        IntPtr pvContext,
        IntPtr hwnd,
        string? pwszTitle,
        uint dwFlags,
        IntPtr pvReserved);

    /// <summary>Opens the native Windows Certificate Properties dialog (General, Details, Certification Path) for a signature certificate.</summary>
    public static void ShowWindowsCertificateProperties(byte[] certBytes, IntPtr ownerHwnd, string? title = null)
    {
        if (certBytes is null || certBytes.Length == 0)
            throw new InvalidOperationException("No X.509 certificate data is embedded in this signature.");
        using var cert = X509CertificateLoader.LoadCertificate(certBytes);
        const uint CERT_STORE_CERTIFICATE_CONTEXT = 1;
        CryptUIDlgViewContext(CERT_STORE_CERTIFICATE_CONTEXT, cert.Handle, ownerHwnd, title ?? "Digital Signature Certificate", 0, IntPtr.Zero);
    }

    /// <summary>
    /// Whether "Trust Certificate" is of use: the signature is in order, only the certificate is unknown, and it is its own issuer.
    /// Windows does not take a certificate that someone else issued as a starting point of trust, so for those the button would change nothing.
    /// </summary>
    internal static bool CanBeTrusted(SignatureVerificationResult r)
    {
        if (r.Verdict != SignatureVerdict.Unknown || r.ChainTrusted || r.CertificateBytes is not { Length: > 0 }) return false;
        using X509Certificate2 cert = X509CertificateLoader.LoadCertificate(r.CertificateBytes);
        return cert.SubjectName.RawData.AsSpan().SequenceEqual(cert.IssuerName.RawData);
    }

    /// <summary>Installs a certificate into the current user's Windows Trusted Root Certification Authorities store (Windows prompts the user for confirmation).</summary>
    public static void InstallCertificateToWindowsTrustStore(byte[] certBytes)
    {
        if (certBytes is null || certBytes.Length == 0)
            throw new InvalidOperationException("No certificate data available.");
        using var cert = X509CertificateLoader.LoadCertificate(certBytes);
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(cert);
        InvalidateVerificationCache();
    }

    /// <summary>Opens Windows Certificate Manager (certmgr.msc) so the user can inspect or manage trusted roots.</summary>
    public static void OpenWindowsCertificateManager()
    {
        Outside.Start(new ProcessStartInfo("certmgr.msc") { UseShellExecute = true });
    }

    /// <summary>Lists certificates with private keys from Windows CurrentUser\My (includes USB DSC tokens).</summary>
    public static List<SignerCertItem> ListWindowsSigningCertificates()
    {
        var list = new List<SignerCertItem>();
        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            DateTime now = DateTime.Now;
            foreach (X509Certificate2 cert in store.Certificates)
            {
                if (!cert.HasPrivateKey || cert.NotAfter < now.AddDays(-1))
                {
                    cert.Dispose();
                    continue;
                }
                string cn = cert.GetNameInfo(X509NameType.SimpleName, false);
                string issuer = cert.GetNameInfo(X509NameType.SimpleName, true);
                list.Add(new SignerCertItem(
                    string.IsNullOrWhiteSpace(cn) ? cert.Subject : cn,
                    string.IsNullOrWhiteSpace(issuer) ? cert.Issuer : issuer,
                    cert.NotAfter,
                    cert.Thumbprint,
                    cert));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("DSC", "Failed to enumerate Windows certificate store", ex);
        }
        return list;
    }

    public static X509Certificate2 LoadPfxCertificate(string pfxPath, string password)
        => X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);

    /// <summary>
    /// Signs a PDF with a standard ISO 32000-2 / PAdES PKCS#7 detached SHA-256 signature via incremental update.
    /// Preserves all earlier signatures when signing an already-signed PDF!
    /// </summary>
    public static byte[] SignPdf(byte[] pdfBytes, string? password, SignatureOptions opts)
    {
        LtvValidationBundle? proofs = GatherProofs(opts);
        byte[] signed = SignHere(pdfBytes, password, opts, proofs, out int place);
        return WithTimeStamp(signed, place, opts, out _);
    }

    /// <summary>What the user asked for but the internet did not give, in words. Null when nothing is missing.</summary>
    internal static string? MissingFrom(SignatureOptions opts, LtvValidationBundle? proofs, bool stamped)
    {
        var missing = new List<string>();
        if (opts.IncludeTimestamp && !stamped)
            missing.Add("The time stamp services gave no answer, so this signature has no time stamp.");
        if (opts.EmbedLtvDss && proofs is not { Crls.Count: > 0 } and not { Ocsps.Count: > 0 } && CertificateHasRevocationUrls(opts.Certificate))
            missing.Add("The issuer of the certificate gave no answer, so its proof is not in the file.");
        return missing.Count == 0 ? null : string.Join(" ", missing);
    }

    /// <summary>
    /// Signs without going online: the window of a USB token must open from the app's own thread, and that thread must not wait for servers.
    /// <paramref name="place"/> is where the signature stands in the file.
    /// </summary>
    internal static byte[] SignHere(byte[] pdfBytes, string? password, SignatureOptions opts, LtvValidationBundle? preSignLtv, out int place)
    {
        var sw = Stopwatch.StartNew();
        if (opts.Certificate is null || !opts.Certificate.HasPrivateKey)
            throw new InvalidOperationException("Selected certificate does not have a private signing key.");

        byte[] baseBytes = pdfBytes;
        int existingSigs = CountSignatures(baseBytes, password);

        if (!TryParseXrefChain(baseBytes, out XrefInfo xref))
        {
            if (existingSigs > 0)
                throw new NotSupportedException("Could not parse the PDF cross-reference table on this already-signed PDF without breaking existing signatures.");

            AppLogger.Info("DSC", "Losslessly normalizing PDF structure via PDFium before signing");
            baseBytes = PdfOperations.Unlock(baseBytes, password);
            if (!TryParseXrefChain(baseBytes, out xref))
                throw new InvalidDataException("Could not parse PDF cross-reference table for signing.");
        }
        else if (xref.IsEncrypted)
        {
            if (existingSigs > 0)
                throw new NotSupportedException("Cannot co-sign a password-encrypted PDF without altering its encryption wrapper.");
            baseBytes = PdfOperations.Unlock(baseBytes, password);
            if (!TryParseXrefChain(baseBytes, out xref))
                throw new InvalidDataException("Could not parse decrypted PDF cross-reference table for signing.");
        }

        // Locate target page object & catalog AcroForm cleanly from the xref map (classic OR compressed /ObjStm).
        string rootBody = ReadObjectBody(baseBytes, xref, xref.RootObjNum);
        int pagesRootObj = ParseIndirectRefAfter(rootBody, "/Pages");
        if (pagesRootObj <= 0)
            throw new InvalidDataException("Could not locate /Pages tree in PDF catalog.");

        var pageObjNums = new List<int>();
        CollectLeafPageObjNums(baseBytes, xref, pagesRootObj, pageObjNums, depth: 0);
        if (pageObjNums.Count == 0)
            throw new InvalidDataException("PDF has no pages to sign.");

        int clampedPageIdx = Math.Clamp(opts.PageIndex, 0, pageObjNums.Count - 1);
        int pageObjNum = pageObjNums[clampedPageIdx];
        string pageBody = ReadObjectBody(baseBytes, xref, pageObjNum);

        // Preserve existing /AcroForm dictionary keys (/DR, /DA, /NeedAppearances, etc.) and existing /Annots
        var existingFields = ExtractRefList(baseBytes, xref, rootBody, "/AcroForm", "/Fields");
        var existingAnnots = ExtractDirectOrIndirectRefArray(baseBytes, xref, pageBody, "/Annots");

        int maxExistingObj = Math.Max(
            xref.Offsets.Keys.DefaultIfEmpty(0).Max(),
            xref.CompressedObjects.Keys.DefaultIfEmpty(0).Max());
        int nextObj = Math.Max(xref.Size, maxExistingObj + 1);
        // Check if signing directly into an existing unsigned empty /FT /Sig placeholder field
        int targetExistingWidgetObj = -1;
        string? targetExistingWidgetBody = null;
        if (!string.IsNullOrWhiteSpace(opts.TargetEmptySigFieldName))
        {
            foreach (int fObj in existingFields)
            {
                try
                {
                    string fb = ReadObjectBody(baseBytes, xref, fObj);
                    if (Regex.IsMatch(fb, @"/FT\s*/Sig\b") && !Regex.IsMatch(fb, @"/V\s+\d+\s+\d+\s+R"))
                    {
                        string? tVal = ExtractDictValue(fb, "/T");
                        string decodedName = DecodePdfStringToken(tVal);
                        if (!string.IsNullOrEmpty(decodedName) && string.Equals(decodedName, opts.TargetEmptySigFieldName.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            targetExistingWidgetObj = fObj;
                            targetExistingWidgetBody = fb;
                            int widgetPageRef = ParseIndirectRefAfter(fb, "/P");
                            int matchPageIdx = widgetPageRef > 0 ? pageObjNums.IndexOf(widgetPageRef) : -1;
                            if (matchPageIdx >= 0 && matchPageIdx != clampedPageIdx)
                            {
                                clampedPageIdx = matchPageIdx;
                                pageObjNum = pageObjNums[clampedPageIdx];
                                pageBody = ReadObjectBody(baseBytes, xref, pageObjNum);
                                existingAnnots = ExtractDirectOrIndirectRefArray(baseBytes, xref, pageBody, "/Annots");
                            }
                            break;
                        }
                    }
                }
                catch (Exception ex) { AppLogger.Warn("DSC", "Widget field rect lookup fallback", ex.Message); }
            }
        }

        string signerCn = opts.Certificate.GetNameInfo(X509NameType.SimpleName, false);
        if (string.IsNullOrWhiteSpace(signerCn)) signerCn = opts.Certificate.Subject;
        string issuerCnForCheck = opts.Certificate.GetNameInfo(X509NameType.SimpleName, true);
        bool needsUnicodeApImage = opts.VisibleRect is not null && NeedsPicture(signerCn, issuerCnForCheck, opts);

        int sigObjNum = nextObj++;
        int widgetObjNum = targetExistingWidgetObj > 0 ? targetExistingWidgetObj : nextObj++;
        int apObjNum = opts.VisibleRect is not null ? nextObj++ : -1;
        int apImgObjNum = needsUnicodeApImage ? nextObj++ : -1;

        DateTimeOffset now = DateTimeOffset.Now;
        string pdfDate = FormatPdfDate(now);
        string fieldName = $"KoraKagazSig_{existingFields.Count + 1}_{Guid.NewGuid().ToString("N")[..6]}";

        // Build incremental update buffer (never touches bytes 0..baseBytes.Length so earlier signatures stay 100% intact)
        using var ms = new MemoryStream(baseBytes.Length + SigHexCapacity + 12288);
        ms.Write(baseBytes, 0, baseBytes.Length);
        if (baseBytes.Length > 0 && baseBytes[^1] != (byte)'\n')
            ms.WriteByte((byte)'\n');

        var newOffsets = new SortedDictionary<int, long>();

        void WriteAscii(string s)
        {
            // Latin-1 preserves raw bytes 0x00..0xFF 1:1 so existing non-ASCII literal strings in Catalog/Page/Widget/ID never corrupt into '?'
            byte[] b = Encoding.Latin1.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }

        // 1. Signature Value Dictionary (/Type /Sig) with fixed-width /ByteRange and /Contents placeholders
        newOffsets[sigObjNum] = ms.Position;
        WriteAscii($"{sigObjNum} 0 obj\n<<\n");
        WriteAscii("/Type /Sig\n");
        WriteAscii("/Filter /Adobe.PPKLite\n");
        WriteAscii("/SubFilter /adbe.pkcs7.detached\n");

        long byteRangeKeyPos = ms.Position;
        const string byteRangePlaceholder = "/ByteRange [0000000000 0000000000 0000000000 0000000000]";
        WriteAscii(byteRangePlaceholder + "\n");

        WriteAscii("/Contents ");
        long contentsLtPos = ms.Position;
        WriteAscii("<");
        WriteAscii(new string('0', SigHexCapacity));
        WriteAscii(">");
        long contentsAfterGtPos = ms.Position;
        WriteAscii("\n");

        WriteAscii($"/Name {FormatPdfTextString(signerCn)}\n");
        if (!string.IsNullOrWhiteSpace(opts.Reason))
            WriteAscii($"/Reason {FormatPdfTextString(opts.Reason.Trim())}\n");
        if (!string.IsNullOrWhiteSpace(opts.Location))
            WriteAscii($"/Location {FormatPdfTextString(opts.Location.Trim())}\n");
        WriteAscii($"/M ({pdfDate})\n");

        // ISO 32000-2 Lock Document After Signing: /DocMDP /P 1 for 1st certifying sig, /FieldMDP /Action /All for final co-sig
        bool lockAsCertifying = opts.LockAfterSigning && existingSigs == 0;
        bool lockAsFieldMdp = opts.LockAfterSigning && existingSigs > 0;
        if (lockAsCertifying)
        {
            WriteAscii("/Reference [<< /Type /SigRef /TransformMethod /DocMDP /TransformParams << /Type /TransformParams /P 1 /V /1.2 >> /DigestMethod /SHA256 >>]\n");
        }
        else if (lockAsFieldMdp)
        {
            WriteAscii($"/Reference [<< /Type /SigRef /TransformMethod /FieldMDP /TransformParams << /Type /TransformParams /Action /All /V /1.2 >> /Data {xref.RootObjNum} 0 R /DigestMethod /SHA256 >>]\n");
        }
        WriteAscii(">>\nendobj\n");

        // 2. Optional Visible Appearance Stream (/Subtype /Form)
        double rectL = 0, rectB = 0, rectR = 0, rectT = 0;
        int turn = 0;
        if (opts.VisibleRect is PdfRect vr && apObjNum > 0)
        {
            rectL = Math.Min(vr.Left, vr.Right);
            rectR = Math.Max(vr.Left, vr.Right);
            rectB = Math.Min(vr.Bottom, vr.Top);
            rectT = Math.Max(vr.Bottom, vr.Top);
            // The size as the reader sees it. A box that is too small grows to the right and upwards.
            turn = PdfOperations.PageTurn(pdfBytes, password, clampedPageIdx);
            bool onSide = turn % 2 == 1;
            Size size = SeenSignatureSize(onSide ? new Size(rectT - rectB, rectR - rectL) : new Size(rectR - rectL, rectT - rectB), targetExistingWidgetObj > 0);
            (double w, double h) = (size.Width, size.Height);
            (double onPageW, double onPageH) = onSide ? (h, w) : (w, h);
            if (turn is 1 or 2) rectL = rectR - onPageW; else rectR = rectL + onPageW;
            if (turn is 2 or 3) rectB = rectT - onPageH; else rectT = rectB + onPageH;

            string issuerCn = opts.Certificate.GetNameInfo(X509NameType.SimpleName, true);
            byte[]? unicodeFlateRgb = null;
            int uniPxW = 0, uniPxH = 0;
            if (apImgObjNum > 0)
            {
                (unicodeFlateRgb, uniPxW, uniPxH) = TryRenderUnicodeStampFlateRgb(w, h, signerCn, issuerCn, now, opts);
            }

            if (unicodeFlateRgb is { Length: > 0 } && uniPxW > 0 && uniPxH > 0)
            {
                newOffsets[apImgObjNum] = ms.Position;
                WriteAscii($"{apImgObjNum} 0 obj\n<< /Type /XObject /Subtype /Image /Width {uniPxW} /Height {uniPxH} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode /Length {unicodeFlateRgb.Length} >>\nstream\n");
                ms.Write(unicodeFlateRgb, 0, unicodeFlateRgb.Length);
                WriteAscii("\nendstream\nendobj\n");

                string imgApCmd = $"q\n{Fmt(w)} 0 0 {Fmt(h)} 0 0 cm\n/Im1 Do\nQ\n";
                byte[] apBytes = Encoding.ASCII.GetBytes(imgApCmd);
                newOffsets[apObjNum] = ms.Position;
                WriteAscii($"{apObjNum} 0 obj\n<< /Type /XObject /Subtype /Form /FormType 1 /BBox [0 0 {Fmt(w)} {Fmt(h)}] {UprightMatrix(turn)}");
                WriteAscii($"/Resources << /XObject << /Im1 {apImgObjNum} 0 R >> >> /Length {apBytes.Length} >>\nstream\n");
                ms.Write(apBytes, 0, apBytes.Length);
                WriteAscii("\nendstream\nendobj\n");
            }
            else
            {
                string apStream = BuildVisibleSigAppearanceStream(w, h, signerCn, issuerCn, now, opts);
                byte[] apBytes = Encoding.ASCII.GetBytes(apStream);

                newOffsets[apObjNum] = ms.Position;
                WriteAscii($"{apObjNum} 0 obj\n<< /Type /XObject /Subtype /Form /FormType 1 /BBox [0 0 {Fmt(w)} {Fmt(h)}] {UprightMatrix(turn)}");
                WriteAscii("/Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >> /F2 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> ");
                WriteAscii($"/Length {apBytes.Length} >>\nstream\n");
                ms.Write(apBytes, 0, apBytes.Length);
                WriteAscii("\nendstream\nendobj\n");
            }
        }

        // 3. Signature Widget Annotation (/Type /Annot /Subtype /Widget /FT /Sig)
        newOffsets[widgetObjNum] = ms.Position;
        if (targetExistingWidgetObj > 0 && targetExistingWidgetBody is not null)
        {
            string updWidget = UpsertDictEntry(targetExistingWidgetBody, "/V", $"{sigObjNum} 0 R");
            updWidget = UpsertDictEntry(updWidget, "/P", $"{pageObjNum} 0 R");
            if (opts.VisibleRect is not null)
                updWidget = UpsertDictEntry(updWidget, "/Rect", $"[{Fmt(rectL)} {Fmt(rectB)} {Fmt(rectR)} {Fmt(rectT)}]");
            updWidget = UpsertDictEntry(updWidget, "/F", "132");
            if (lockAsFieldMdp)
                updWidget = UpsertDictEntry(updWidget, "/Lock", "<< /Type /SigFieldLock /Action /All /P 1 >>");
            if (apObjNum > 0)
                updWidget = UpsertDictEntry(updWidget, "/AP", $"<< /N {apObjNum} 0 R >>");
            WriteAscii($"{widgetObjNum} 0 obj\n{updWidget}\nendobj\n");
        }
        else
        {
            WriteAscii($"{widgetObjNum} 0 obj\n<<\n");
            WriteAscii("/Type /Annot /Subtype /Widget /FT /Sig\n");
            WriteAscii($"/T ({EscapePdfLiteral(fieldName)})\n");
            WriteAscii($"/V {sigObjNum} 0 R\n");
            WriteAscii($"/P {pageObjNum} 0 R\n");
            WriteAscii($"/Rect [{Fmt(rectL)} {Fmt(rectB)} {Fmt(rectR)} {Fmt(rectT)}]\n");
            WriteAscii("/F 132\n"); // Print (4) + Locked (128)
            if (lockAsFieldMdp)
                WriteAscii("/Lock << /Type /SigFieldLock /Action /All /P 1 >>\n");
            if (apObjNum > 0)
                WriteAscii($"/AP << /N {apObjNum} 0 R >>\n");
            WriteAscii(">>\nendobj\n");
        }

        // 4. Updated Target Page object (append widget to /Annots if not already present)
        if (!existingAnnots.Contains(widgetObjNum))
        {
            existingAnnots.Add(widgetObjNum);
            string updatedPageBody = UpsertDictEntry(pageBody, "/Annots", "[" + string.Join(" ", existingAnnots.Select(id => $"{id} 0 R")) + "]");
            newOffsets[pageObjNum] = ms.Position;
            WriteAscii($"{pageObjNum} 0 obj\n{updatedPageBody}\nendobj\n");
        }

        // 4b. Optional ISO 32000-2 /DSS Document Security Store embedded INSIDE the signed revision
        //     so locked (/DocMDP /P 1) and unlocked signatures cover 100% of the file with zero trailing modifications.
        int embeddedDssObjNum = -1;
        if (preSignLtv is not null)
        {
            embeddedDssObjNum = WriteInlineDssObjects(ms, baseBytes, xref, rootBody, preSignLtv, newOffsets, ref nextObj);
        }

        // 5. Updated Catalog object (preserve existing /AcroForm entries, strip /NeedAppearances, add /Perms & /DSS)
        if (!existingFields.Contains(widgetObjNum))
            existingFields.Add(widgetObjNum);
        string newFieldsArr = "[" + string.Join(" ", existingFields.Select(id => $"{id} 0 R")) + "]";
        string updatedAcroForm = BuildUpdatedAcroFormDict(baseBytes, xref, rootBody, newFieldsArr);
        string updatedRootBody = UpsertDictEntry(rootBody, "/AcroForm", updatedAcroForm);
        if (lockAsCertifying)
            updatedRootBody = UpsertDictEntry(updatedRootBody, "/Perms", $"<< /DocMDP {sigObjNum} 0 R >>");
        if (embeddedDssObjNum > 0)
            updatedRootBody = UpsertDictEntry(updatedRootBody, "/DSS", $"{embeddedDssObjNum} 0 R");
        newOffsets[xref.RootObjNum] = ms.Position;
        WriteAscii($"{xref.RootObjNum} 0 obj\n{updatedRootBody}\nendobj\n");

        // 6. Incremental Cross-Reference Section (matching existing PDF's XRef format per ISO 32000-1 §7.5.8)
        int xrefStreamObjNum = xref.UsesXrefStream ? nextObj++ : -1;
        int newSize = nextObj;
        WriteIncrementalXref(ms, newOffsets, xref, newSize, xrefStreamObjNum);

        byte[] output = ms.ToArray();

        // 7. Patch exact /ByteRange in place
        long part1Len = contentsLtPos;
        long part2Start = contentsAfterGtPos;
        long part2Len = output.LongLength - part2Start;
        string realByteRange = $"/ByteRange [0 {part1Len} {part2Start} {part2Len}]";
        if (realByteRange.Length > byteRangePlaceholder.Length)
            throw new InvalidOperationException("ByteRange string exceeded placeholder capacity.");
        string paddedByteRange = realByteRange.PadRight(byteRangePlaceholder.Length, ' ');
        byte[] brBytes = Encoding.ASCII.GetBytes(paddedByteRange);
        Buffer.BlockCopy(brBytes, 0, output, checked((int)byteRangeKeyPos), brBytes.Length);

        // 8. Compute PKCS#7 / CMS detached signature over ByteRange spans via Windows CSP/KSP/CNG
        byte[] toSign = new byte[part1Len + part2Len];
        Buffer.BlockCopy(output, 0, toSign, 0, checked((int)part1Len));
        Buffer.BlockCopy(output, checked((int)part2Start), toSign, checked((int)part1Len), checked((int)part2Len));

        var cms = new SignedCms(new ContentInfo(toSign), detached: true);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, opts.Certificate)
        {
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), // SHA-256
            IncludeOption = X509IncludeOption.EndCertOnly
        };
        // The whole chain, built here because the signer would fetch missing certificates even in strict offline mode.
        using var own = new X509Chain();
        own.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        own.ChainPolicy.DisableCertificateDownloads = StrictOfflineRevocation;
        UseTestRoots(own.ChainPolicy);
        own.Build(opts.Certificate);
        foreach (X509ChainElement link in own.ChainElements.Skip(1)) signer.Certificates.Add(link.Certificate);
        signer.SignedAttributes.Add(new Pkcs9SigningTime(now.UtcDateTime));
        cms.ComputeSignature(signer, opts.SilentPin);

        byte[] derSig = cms.Encode();
        string hexSig = Convert.ToHexString(derSig);
        if (hexSig.Length > SigHexCapacity)
            throw new InvalidOperationException($"Signature size ({derSig.Length} bytes) exceeds placeholder capacity.");

        byte[] hexBytes = Encoding.ASCII.GetBytes(hexSig);
        place = checked((int)(contentsLtPos + 1));
        Buffer.BlockCopy(hexBytes, 0, output, place, hexBytes.Length);

        // /DSS (certs + OCSP/CRL proofs) was embedded inside the signed revision above so ByteRange covers 100% of the file
        // with zero trailing incremental modifications after /DocMDP /P 1 or /FieldMDP locks.

        AppLogger.Action("DSC", $"Signed PDF on page {clampedPageIdx + 1} with '{signerCn}' ({derSig.Length}B CMS, LTV={opts.EmbedLtvDss}) in {sw.ElapsedMilliseconds}ms");
        return output;
    }

    internal static int ReadRawSignaturesFromDocLocked(
        IntPtr doc,
        List<(byte[] Contents, int[] ByteRange, string SubFilter, string Reason, string Time)> rawSigs)
    {
        foreach (IntPtr sig in SignedLocked(doc))
        {
            uint cLen = PdfiumNative.FPDFSignatureObj_GetContents(sig, null, 0);
            byte[] contents = cLen > 0 ? new byte[cLen] : [];
            if (cLen > 0) PdfiumNative.FPDFSignatureObj_GetContents(sig, contents, cLen);

            uint brLen = PdfiumNative.FPDFSignatureObj_GetByteRange(sig, null, 0);
            int[] br = brLen > 0 ? new int[brLen] : [];
            if (brLen > 0) PdfiumNative.FPDFSignatureObj_GetByteRange(sig, br, brLen);

            string subFilter = ReadAsciiSigProp(sig, PdfiumNative.FPDFSignatureObj_GetSubFilter);
            string time = ReadAsciiSigProp(sig, PdfiumNative.FPDFSignatureObj_GetTime);
            string reason = ReadUtf16SigProp(sig, PdfiumNative.FPDFSignatureObj_GetReason);

            rawSigs.Add((contents, br, subFilter, reason, time));
        }
        return rawSigs.Count;
    }

    /// <summary>The boxes that hold a signature. PDFium counts every box for one, also those that nobody has signed yet.</summary>
    internal static List<IntPtr> SignedLocked(IntPtr doc)
        => [.. Enumerable.Range(0, Math.Max(0, PdfiumNative.FPDF_GetSignatureCount(doc))).Select(i => PdfiumNative.FPDF_GetSignatureObject(doc, i))
            .Where(s => s != IntPtr.Zero && (PdfiumNative.FPDFSignatureObj_GetContents(s, null, 0) > 0 || PdfiumNative.FPDFSignatureObj_GetByteRange(s, null, 0) > 0 || PdfiumNative.FPDFSignatureObj_GetSubFilter(s, null, 0) > 1))];

    internal static void ScanSignedWidgetsOnPageLocked(
        IntPtr doc,
        IntPtr hForm,
        int pageIndex,
        List<(int PageIndex, PdfRect? Rect, string FieldName)> sigWidgets)
    {
        IntPtr page = PdfiumNative.FPDF_LoadPage(doc, pageIndex);
        if (page == IntPtr.Zero) return;
        PdfiumNative.FORM_OnAfterLoadPage(page, hForm);
        try
        {
            int annotCount = PdfiumNative.FPDFPage_GetAnnotCount(page);
            for (int aIdx = 0; aIdx < annotCount; aIdx++)
            {
                IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, aIdx);
                if (annot == IntPtr.Zero) continue;
                try
                {
                    if (PdfiumNative.FPDFAnnot_GetSubtype(annot) != PdfiumNative.FPDF_ANNOT_WIDGET) continue;
                    if (PdfiumNative.FPDFAnnot_GetFormFieldType(hForm, annot) != PdfiumNative.FPDF_FORMFIELD_SIGNATURE) continue;
                    if (!PdfiumNative.FPDFAnnot_HasKey(annot, "V")) continue;

                    PdfRect? vRect = null;
                    if (PdfiumNative.FPDFAnnot_GetRect(annot, out PdfiumNative.FS_RECTF r))
                    {
                        double l = Math.Min(r.Left, r.Right), ri = Math.Max(r.Left, r.Right);
                        double b = Math.Min(r.Bottom, r.Top), t = Math.Max(r.Bottom, r.Top);
                        if (ri - l >= 8.0 && t - b >= 8.0)
                            vRect = new PdfRect(l, t, ri, b);
                    }

                    string fieldName = string.Empty;
                    uint fnLen = PdfiumNative.FPDFAnnot_GetFormFieldName(hForm, annot, null, 0);
                    if (fnLen > 2)
                    {
                        var fnBuf = new ushort[fnLen / 2];
                        uint got = PdfiumNative.FPDFAnnot_GetFormFieldName(hForm, annot, fnBuf, fnLen);
                        int chars = (int)(got / 2);
                        while (chars > 0 && fnBuf[chars - 1] == 0) chars--;
                        if (chars > 0)
                        {
                            var ca = new char[chars];
                            for (int k = 0; k < chars; k++) ca[k] = (char)fnBuf[k];
                            fieldName = new string(ca);
                        }
                    }

                    sigWidgets.Add((pageIndex, vRect, fieldName));
                }
                finally
                {
                    PdfiumNative.FPDFPage_CloseAnnot(annot);
                }
            }
        }
        finally
        {
            PdfiumNative.FORM_OnBeforeClosePage(page, hForm);
            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    /// <summary>
    /// Streaming-aware signature verification using an already-open PdfEngine without forcing
    /// RawBytes LOH retention or allocating a duplicate native PDFium document buffer.
    /// Runs when a document is opened, so only issuers this PC trusts are ever asked.
    /// </summary>
    public static List<SignatureVerificationResult> VerifySignatures(PdfEngine engine, bool allowOnlineRevocation = true)
    {
        if (engine is null || engine.SignatureCount <= 0) return [];

        bool effectiveOnline = allowOnlineRevocation && !StrictOfflineRevocation;
        string docHash = engine.ContentHash;
        string cacheKey = !string.IsNullOrEmpty(docHash)
            ? $"{docHash}:{(effectiveOnline ? "open" : "0")}"
            : string.Empty;
        if (!string.IsNullOrEmpty(cacheKey) && VerificationCache.TryGetValue(cacheKey, out var cached))
            return [.. cached];

        var (rawSigs, sigWidgets) = engine.ReadRawSignaturesAndWidgets();
        if (rawSigs.Count == 0) return [];

        byte[] pdfBytes = engine.ReadFileBytesWithoutCaching();
        if (pdfBytes.Length == 0) return [];
        CertificateLookup lookup = effectiveOnline ? CertificateLookup.TrustedIssuers : CertificateLookup.Nobody;

        if (string.IsNullOrEmpty(cacheKey))
            cacheKey = $"{Convert.ToHexString(SHA256.HashData(pdfBytes))}:{(effectiveOnline ? "open" : "0")}";

        return VerifyExtractedSignatures(pdfBytes, rawSigs, sigWidgets, lookup, cacheKey, engine.OpenedPassword);
    }

    /// <summary>Inspects and cryptographically verifies every digital signature in the PDF via PDFium + SignedCms + X509Chain.</summary>
    public static List<SignatureVerificationResult> VerifySignatures(byte[] pdfBytes, string? password, bool allowOnlineRevocation = true)
    {
        if (pdfBytes is null || pdfBytes.Length == 0) return [];

        bool effectiveOnline = allowOnlineRevocation && !StrictOfflineRevocation;
        string cacheKey = $"{Convert.ToHexString(SHA256.HashData(pdfBytes))}:{(effectiveOnline ? "1" : "0")}";
        if (VerificationCache.TryGetValue(cacheKey, out var cached))
            return [.. cached];

        var rawSigs = new List<(byte[] Contents, int[] ByteRange, string SubFilter, string Reason, string Time)>();
        var sigWidgets = new List<(int PageIndex, PdfRect? Rect, string FieldName)>();

        SafeHGlobalBuffer? mem = null;
        IntPtr doc = IntPtr.Zero;
        IntPtr hForm = IntPtr.Zero;
        GCHandle ffiPin = default;
        try
        {
            mem = SafeHGlobalBuffer.FromBytes(pdfBytes);
            int count = 0, pageCount = 0;
            lock (PdfiumNative.SyncRoot)
            {
                doc = PdfiumNative.FPDF_LoadMemDocument(mem.Pointer, pdfBytes.Length, password);
                if (doc == IntPtr.Zero) return [];

                count = ReadRawSignaturesFromDocLocked(doc, rawSigs);

                if (count > 0)
                {
                    var ffi = new PdfiumNative.FPDF_FORMFILLINFO { version = 1 };
                    ffiPin = GCHandle.Alloc(ffi, GCHandleType.Pinned);
                    hForm = PdfiumNative.FPDFDOC_InitFormFillEnvironment(doc, ffiPin.AddrOfPinnedObject());
                    pageCount = PdfiumNative.FPDF_GetPageCount(doc);
                }
            }

            // Scan signature widget bounds page-by-page, releasing SyncRoot between pages so viewport rendering never stalls
            if (count > 0 && hForm != IntPtr.Zero)
            {
                for (int p = 0; p < pageCount; p++)
                {
                    lock (PdfiumNative.SyncRoot)
                    {
                        ScanSignedWidgetsOnPageLocked(doc, hForm, p, sigWidgets);
                    }
                }
            }
        }
        finally
        {
            lock (PdfiumNative.SyncRoot)
            {
                if (hForm != IntPtr.Zero) PdfiumNative.FPDFDOC_ExitFormFillEnvironment(hForm);
                if (ffiPin.IsAllocated) ffiPin.Free();
                if (doc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(doc);
            }
            mem?.Dispose();
        }

        return VerifyExtractedSignatures(pdfBytes, rawSigs, sigWidgets, effectiveOnline ? CertificateLookup.Anybody : CertificateLookup.Nobody, cacheKey, password);
    }

    private static List<SignatureVerificationResult> VerifyExtractedSignatures(
        byte[] pdfBytes,
        List<(byte[] Contents, int[] ByteRange, string SubFilter, string Reason, string Time)> rawSigs,
        List<(int PageIndex, PdfRect? Rect, string FieldName)> sigWidgets,
        CertificateLookup lookup,
        string cacheKey,
        string? password)
    {
        var results = new List<SignatureVerificationResult>();

        byte[]? now = null;
        // Null: only further signatures came after that place in the file
        string? ChangedSince(long end)
        {
            try { return PdfComposer.ChangedBesidesSigning(PdfComposer.Prepare(pdfBytes[..(int)end], password), now ??= PdfComposer.Prepare(pdfBytes, password)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return "it could not be compared: " + ex.Message; }
        }

        // Map sigObjNum -> FieldName (/T) so multi-page co-signatures bind to their exact widget bounds
        Dictionary<int, string> sigObjToField = BuildSigObjToFieldNameMap(pdfBytes);
        var remainingWidgets = new List<(int PageIndex, PdfRect? Rect, string FieldName)>(sigWidgets);

        for (int i = 0; i < rawSigs.Count; i++)
        {
            var s = rawSigs[i];
            SignatureVerificationResult ver = VerifySingleSignature(i + 1, rawSigs.Count, pdfBytes, s.Contents, s.ByteRange, s.SubFilter, s.Reason, s.Time, lookup, ChangedSince);

            int matchedIdx = -1;
            int sigObjId = TryFindSigObjNumByByteRange(pdfBytes, s.ByteRange);
            if (sigObjId > 0 && sigObjToField.TryGetValue(sigObjId, out string? mappedFieldName) && !string.IsNullOrEmpty(mappedFieldName))
            {
                matchedIdx = remainingWidgets.FindIndex(w => string.Equals(w.FieldName, mappedFieldName, StringComparison.Ordinal));
            }
            if (matchedIdx < 0 && remainingWidgets.Count > 0)
                matchedIdx = 0;

            if (matchedIdx >= 0)
            {
                var w = remainingWidgets[matchedIdx];
                remainingWidgets.RemoveAt(matchedIdx);
                ver = ver with { PageIndex = w.PageIndex, VisibleRect = w.Rect, FieldName = w.FieldName };
            }
            results.Add(ver);
        }

        AppLogger.Action("DSC", $"Verified {results.Count} digital signature(s)");
        for (int i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.IntegrityValid && !r.CoversFullDocument && r.PostSignChange == PostSignChangeKind.CoSignatureOnly)
            {
                bool hasVerifiedLaterSig = results.Skip(i + 1).Any(later => later.IntegrityValid && later.SignedRevisionEndOffset > r.SignedRevisionEndOffset);
                if (!hasVerifiedLaterSig)
                {
                    results[i] = r with
                    {
                        IntegrityValid = false,
                        ChainTrusted = false,
                        Verdict = SignatureVerdict.Invalid,
                        PostSignChange = PostSignChangeKind.ContentModified,
                        StatusSummary = "INVALID — Appended update is not a valid co-signature",
                        Details = r.Details + Environment.NewLine + "Integrity: INVALID — Bytes appended after this signature do not correspond to any cryptographically verified co-signature."
                    };
                }
            }
        }

        if (VerificationCache.Count >= 32) VerificationCache.Clear();
        VerificationCache[cacheKey] = [.. results];
        return results;
    }

    /// <summary>Maps signature dictionary object numbers (/V N 0 R) to their AcroForm field names (/T) across uncompressed and /ObjStm objects.</summary>
    private static Dictionary<int, string> BuildSigObjToFieldNameMap(byte[] pdfBytes)
    {
        var sigObjToField = new Dictionary<int, string>();
        if (pdfBytes.Length < 32) return sigObjToField;

        void TryRecordWidget(string body)
        {
            if (!body.Contains("/V", StringComparison.Ordinal) || !body.Contains("/T", StringComparison.Ordinal)) return;
            string? tVal = ExtractDictValue(body, "/T");
            string? vVal = ExtractDictValue(body, "/V");
            if (string.IsNullOrWhiteSpace(tVal) || string.IsNullOrWhiteSpace(vVal)) return;
            string fieldName = DecodePdfStringToken(tVal);
            Match vm = IndirectRefRegex().Match(vVal);
            if (!string.IsNullOrEmpty(fieldName) && vm.Success && int.TryParse(vm.Groups[1].Value, out int sigObjId))
                sigObjToField[sigObjId] = fieldName;
        }

        if (TryParseXrefChain(pdfBytes, out XrefInfo xref))
        {
            foreach (int objId in xref.Offsets.Keys)
            {
                if (!TryReadSmallDictObjectBody(pdfBytes, xref, objId, 32768, out string body)) continue;
                TryRecordWidget(body);
            }
            if (xref.CompressedObjects.Count > 0)
            {
                foreach (int stmId in xref.CompressedObjects.Values.Select(v => v.ObjStmNum).Distinct())
                {
                    foreach (string body in LoadObjStmObjects(pdfBytes, xref, stmId).Values)
                        TryRecordWidget(body);
                }
            }
        }
        else
        {
            try
            {
                string latin = Encoding.Latin1.GetString(pdfBytes);
                foreach (Match m in Regex.Matches(latin, @"\b\d+\s+\d+\s+obj\b([\s\S]{0,16384}?)\bendobj\b", RegexOptions.None, RegexTimeout))
                {
                    string body = m.Groups[1].Value;
                    if (!body.Contains("stream", StringComparison.Ordinal))
                        TryRecordWidget(body);
                }
            }
            catch (RegexMatchTimeoutException ex) { AppLogger.Warn("Signatures", "Signature field scan timed out; some field names may be missing", ex.Message); }
        }
        return sigObjToField;
    }

    private static SignatureVerificationResult VerifySingleSignature(
        int oneBasedIndex,
        int totalSignatures,
        byte[] pdfBytes,
        byte[] contents,
        int[] byteRange,
        string subFilter,
        string reason,
        string rawTime,
        CertificateLookup lookup,
        Func<long, string?> changedSince)
    {
        string signerName = "Signer";
        string issuerName = "Certificate Authority";
        string signingTime = FormatDisplayPdfDate(rawTime);
        DateTimeOffset? parsedPdfDate = TryParsePdfDateOffset(rawTime);
        byte[] derBytes = contents.Length > 0 ? TrimDerPadding(contents) : [];
        var detailLines = new List<string>();

        if (contents.Length == 0 || byteRange.Length < 4 || byteRange.Length % 2 != 0)
        {
            TryDecodeCmsCertMetadata(derBytes, ref signerName, ref issuerName, ref signingTime, detailLines);
            detailLines.Add("Integrity: Signature dictionary is incomplete (missing Contents or ByteRange).");
            return new SignatureVerificationResult(
                oneBasedIndex, signerName, issuerName, subFilter, reason, signingTime,
                false, false, false, "INVALID — Missing signature data or ByteRange",
                string.Join(Environment.NewLine, detailLines), Verdict: SignatureVerdict.Invalid);
        }

        // Anti-Shadow-Attack & ByteRange Bounds Verification (ISO 32000-2):
        // ByteRange must start at 0, stay monotonically ordered inside file bounds, and only skip the <hex> /Contents block.
        if (byteRange.Length != 4 || byteRange[0] != 0)
        {
            TryDecodeCmsCertMetadata(derBytes, ref signerName, ref issuerName, ref signingTime, detailLines);
            detailLines.Add(byteRange.Length != 4
                ? $"Integrity: ByteRange must contain exactly 4 integers (found {byteRange.Length})."
                : $"Integrity: ByteRange starts at offset {byteRange[0]} instead of 0 (unsigned prefix bytes).");
            return new SignatureVerificationResult(
                oneBasedIndex, signerName, issuerName, subFilter, reason, signingTime,
                false, false, false, "INVALID — Invalid ByteRange structure",
                string.Join(Environment.NewLine, detailLines), Verdict: SignatureVerdict.Invalid);
        }

        using var signedMs = new MemoryStream();
        long maxCoveredOffset = 0;
        for (int p = 0; p < byteRange.Length; p += 2)
        {
            int off = byteRange[p];
            int len = byteRange[p + 1];
            if (off < 0 || len < 0 || (long)off + len > pdfBytes.LongLength || (p > 0 && off < maxCoveredOffset))
            {
                TryDecodeCmsCertMetadata(derBytes, ref signerName, ref issuerName, ref signingTime, detailLines);
                detailLines.Add($"Integrity: ByteRange segment [{off}, {len}] invalid or exceeds file size {pdfBytes.Length}.");
                return new SignatureVerificationResult(
                    oneBasedIndex, signerName, issuerName, subFilter, reason, signingTime,
                    false, false, false, "INVALID — Document modified (ByteRange mismatch)",
                    string.Join(Environment.NewLine, detailLines), Verdict: SignatureVerdict.Invalid);
            }
            if (p == 2)
            {
                int gapStart = (int)maxCoveredOffset;
                int gapEnd = off - 1;
                bool gapOk = gapStart < gapEnd && pdfBytes[gapStart] == (byte)'<' && pdfBytes[gapEnd] == (byte)'>';
                if (gapOk)
                {
                    var hexDigits = new StringBuilder(gapEnd - gapStart);
                    for (int gi = gapStart + 1; gi < gapEnd; gi++)
                    {
                        byte gb = pdfBytes[gi];
                        if ((gb is >= (byte)'0' and <= (byte)'9') || (gb is >= (byte)'A' and <= (byte)'F') || (gb is >= (byte)'a' and <= (byte)'f'))
                            hexDigits.Append((char)gb);
                        else if (gb is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')
                            continue;
                        else { gapOk = false; break; }
                    }
                    if (gapOk && (hexDigits.Length < derBytes.Length * 2 || (hexDigits.Length & 1) != 0))
                        gapOk = false;
                    if (gapOk)
                    {
                        try
                        {
                            byte[] gapDecoded = Convert.FromHexString(hexDigits.ToString());
                            if (gapDecoded.Length < derBytes.Length || !gapDecoded.AsSpan(0, derBytes.Length).SequenceEqual(derBytes))
                                gapOk = false;
                            else
                            {
                                for (int zi = derBytes.Length; zi < gapDecoded.Length; zi++)
                                    if (gapDecoded[zi] != 0) { gapOk = false; break; }
                            }
                        }
                        catch { /* Fail closed: an unparseable gap counts as a failed integrity check. */ gapOk = false; }
                    }
                }
                if (!gapOk)
                {
                    TryDecodeCmsCertMetadata(derBytes, ref signerName, ref issuerName, ref signingTime, detailLines);
                    detailLines.Add("Integrity: ByteRange gap is not a pure hex /Contents match (possible unsigned shadow injection).");
                    return new SignatureVerificationResult(
                        oneBasedIndex, signerName, issuerName, subFilter, reason, signingTime,
                        false, false, false, "INVALID — Suspicious ByteRange gap outside signature contents",
                        string.Join(Environment.NewLine, detailLines), Verdict: SignatureVerdict.Invalid);
                }
            }
            signedMs.Write(pdfBytes, off, len);
            maxCoveredOffset = Math.Max(maxCoveredOffset, (long)off + len);
        }

        // Check if non-whitespace bytes exist after maxCoveredOffset
        bool hasTrailingNonWhitespace = false;
        for (long pos = maxCoveredOffset; pos < pdfBytes.LongLength; pos++)
        {
            byte b = pdfBytes[pos];
            if (b != (byte)' ' && b != (byte)'\r' && b != (byte)'\n' && b != (byte)'\t' && b != 0)
            {
                hasTrailingNonWhitespace = true;
                break;
            }
        }
        bool coversFull = !hasTrailingNonWhitespace;
        bool isLastSignature = oneBasedIndex >= totalSignatures;
        byte[] signedData = signedMs.ToArray();

        bool integrityOk = false;
        bool chainTrusted = false;
        bool certHardInvalid = false;
        string? hardInvalidReason = null;
        string? trustNote = null;
        byte[]? certBytes = null;
        InspectDssForSignature(pdfBytes, derBytes, out List<byte[]> dssEmbeddedCerts, out int dssCrlCount, out int dssOcspCount);
        bool isLtvEnabled = dssCrlCount > 0 || dssOcspCount > 0;

        try
        {
            var cms = new SignedCms(new ContentInfo(signedData), detached: true);
            cms.Decode(derBytes);

            DateTimeOffset? claimedSignTime = parsedPdfDate;
            DateTimeOffset? verifiedTsaTime = null;
            bool hasVerifiedTsa = false;
            bool unverifiedExpiredClaimedTime = false;

            if (cms.SignerInfos.Count > 0)
            {
                SignerInfo si = cms.SignerInfos[0];

                foreach (CryptographicAttributeObject attr in si.SignedAttributes)
                {
                    if (attr.Oid.Value == "1.2.840.113549.1.9.5" && attr.Values.Count > 0 && attr.Values[0] is Pkcs9SigningTime st)
                    {
                        claimedSignTime = new DateTimeOffset(st.SigningTime.ToUniversalTime(), TimeSpan.Zero);
                        signingTime = WindowsDateTime.FormatDateTimeWithSeconds(st.SigningTime.ToLocalTime()) + " (claimed)";
                    }
                }
                foreach (CryptographicAttributeObject uattr in si.UnsignedAttributes)
                {
                    if (uattr.Oid.Value == "1.2.840.113549.1.9.16.2.14")
                    {
                        if (TryVerifyTsaToken(uattr, si, cms.Certificates, out DateTimeOffset tsaDt, out bool tsaTrusted, lookup, dssEmbeddedCerts))
                        {
                            if (tsaTrusted)
                            {
                                hasVerifiedTsa = true;
                                verifiedTsaTime = tsaDt;
                                signingTime = WindowsDateTime.FormatDateTimeWithSeconds(tsaDt.ToLocalTime().DateTime) + " (Verified TSA)";
                            }
                            else
                            {
                                detailLines.Add($"Timestamp: RFC 3161 token signature valid ({WindowsDateTime.FormatDateTimeWithSeconds(tsaDt.ToLocalTime().DateTime)}), but TSA CA is not in Windows Trusted Roots — treated as unverified.");
                            }
                        }
                        else
                        {
                            detailLines.Add("Timestamp: WARNING — Embedded RFC 3161 timestamp token failed cryptographic verification and was ignored.");
                        }
                    }
                }

                X509Certificate2? cert = si.Certificate;
                if (cert is not null)
                {
                    certBytes = cert.RawData;
                    signerName = cert.GetNameInfo(X509NameType.SimpleName, false);
                    issuerName = cert.GetNameInfo(X509NameType.SimpleName, true);
                    detailLines.Add($"Subject: {Regex.Replace(cert.Subject, @"\s{2,}", " ")}");
                    detailLines.Add($"Issuer: {Regex.Replace(cert.Issuer, @"\s{2,}", " ")}");
                    detailLines.Add($"Valid: {WindowsDateTime.FormatDate(cert.NotBefore)} — {WindowsDateTime.FormatDate(cert.NotAfter)}");
                    detailLines.Add($"Serial: {cert.SerialNumber}");

                    if (!CertificatePermitsDocumentSigning(cert, out string kuReason))
                    {
                        certHardInvalid = true;
                        hardInvalidReason = kuReason;
                        detailLines.Add($"Key Usage: INVALID — {kuReason}.");
                    }

                    DateTime verifyUtc = hasVerifiedTsa ? verifiedTsaTime!.Value.UtcDateTime : (claimedSignTime?.UtcDateTime ?? DateTime.UtcNow);
                    if (verifyUtc < cert.NotBefore.ToUniversalTime().AddMinutes(-5) || verifyUtc > cert.NotAfter.ToUniversalTime().AddMinutes(5))
                    {
                        certHardInvalid = true;
                        hardInvalidReason = verifyUtc > cert.NotAfter.ToUniversalTime()
                            ? $"Certificate was already expired at signing time ({WindowsDateTime.FormatDate(verifyUtc.ToLocalTime())} > {WindowsDateTime.FormatDate(cert.NotAfter)})"
                            : $"Certificate was not yet valid at signing time ({WindowsDateTime.FormatDate(verifyUtc.ToLocalTime())} < {WindowsDateTime.FormatDate(cert.NotBefore)})";
                        detailLines.Add($"Validity: INVALID — {hardInvalidReason}.");
                    }
                    else if (DateTime.UtcNow > cert.NotAfter.ToUniversalTime())
                    {
                        if (hasVerifiedTsa)
                        {
                            detailLines.Add("Validity: Verified within certificate validity window by trusted RFC 3161 TSA timestamp.");
                        }
                        else
                        {
                            unverifiedExpiredClaimedTime = true;
                            detailLines.Add("Validity: UNKNOWN — Certificate is currently expired and signing time is unverified (no trusted RFC 3161 TSA; claimed time could be backdated).");
                        }
                    }

                    using var chain = new X509Chain();
                    chain.ChainPolicy.VerificationTime = (hasVerifiedTsa ? verifyUtc : DateTime.UtcNow).ToLocalTime();
                    chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
                    chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(2);
                    foreach (X509Certificate2 extra in cms.Certificates)
                        chain.ChainPolicy.ExtraStore.Add(extra);
                    var dssLoadedCerts = new List<X509Certificate2>();
                    foreach (byte[] dc in dssEmbeddedCerts)
                    {
                        try
                        {
                            var x = X509CertificateLoader.LoadCertificate(dc);
                            dssLoadedCerts.Add(x);
                            chain.ChainPolicy.ExtraStore.Add(x);
                        }
                        catch (Exception ex) { AppLogger.Warn("DSC", "Skipped unreadable /DSS certificate stream", ex.Message); }
                    }

                    bool built;
                    try { built = BuildChain(chain, cert, lookup); }
                    finally { foreach (X509Certificate2 dc in dssLoadedCerts) dc.Dispose(); }
                    if (built)
                    {
                        if (unverifiedExpiredClaimedTime)
                        {
                            chainTrusted = false;
                            trustNote = "Expired certificate with unverified claimed signing time";
                        }
                        else
                        {
                            chainTrusted = true;
                            detailLines.Add("Trust: Certificate chain rooted in Windows Trusted Root CAs.");
                        }
                    }
                    else
                    {
                        var statuses = chain.ChainStatus.Select(s => s.Status).ToList();
                        var hardFlags = statuses.Where(f => f is
                            X509ChainStatusFlags.Revoked or
                            X509ChainStatusFlags.NotSignatureValid or
                            X509ChainStatusFlags.CtlNotSignatureValid or
                            X509ChainStatusFlags.InvalidBasicConstraints or
                            X509ChainStatusFlags.NotValidForUsage or
                            X509ChainStatusFlags.ExplicitDistrust or
                            X509ChainStatusFlags.Cyclic or
                            X509ChainStatusFlags.HasExcludedNameConstraint or
                            X509ChainStatusFlags.HasNotSupportedCriticalExtension).ToList();

                        var trustUnknownFlags = statuses.Where(f => f is
                            X509ChainStatusFlags.UntrustedRoot or
                            X509ChainStatusFlags.PartialChain or
                            X509ChainStatusFlags.CtlNotValidForUsage or
                            X509ChainStatusFlags.NoIssuanceChainPolicy).ToList();

                        bool onlyRevocationOffline = statuses.Count > 0 && statuses.All(f => f is
                            X509ChainStatusFlags.RevocationStatusUnknown or
                            X509ChainStatusFlags.OfflineRevocation);

                        if (hardFlags.Count > 0)
                        {
                            certHardInvalid = true;
                            hardInvalidReason = hardFlags.Contains(X509ChainStatusFlags.Revoked)
                                ? "Signer certificate has been REVOKED by its Certifying Authority"
                                : $"Certificate chain failed cryptographic/policy validation ({string.Join(", ", hardFlags)})";
                            detailLines.Add($"Trust: INVALID — {hardInvalidReason}.");
                        }
                        else if (onlyRevocationOffline)
                        {
                            chainTrusted = false;
                            trustNote = "Revocation status unchecked (server unreachable or offline mode)";
                            detailLines.Add("Trust: UNKNOWN — Root CA is trusted, but certificate revocation (CRL/OCSP) could not be verified.");
                        }
                        else if (trustUnknownFlags.Count > 0)
                        {
                            chainTrusted = false;
                            trustNote = "Certificate chain not rooted in Windows Trusted Root CAs";
                            detailLines.Add("Trust: UNKNOWN — Certificate chain not rooted in Windows Trusted Root CAs (install CCA India / CA root certificate in Windows Trust Store to verify).");
                            if (lookup == CertificateLookup.TrustedIssuers && statuses.Contains(X509ChainStatusFlags.PartialChain))
                                detailLines.Add("Some certificates between the signer and the root are missing in this file. Verify Signatures looks for them online.");
                        }
                        else if (unverifiedExpiredClaimedTime && statuses.All(f => f is
                            X509ChainStatusFlags.NotTimeValid or
                            X509ChainStatusFlags.RevocationStatusUnknown or
                            X509ChainStatusFlags.OfflineRevocation))
                        {
                            chainTrusted = false;
                            trustNote = "Certificate expired (unverified claimed signing time)";
                            detailLines.Add("Trust: UNKNOWN — Root CA is trusted, but certificate has since expired and has no verified RFC 3161 timestamp.");
                        }
                        else
                        {
                            chainTrusted = false;
                            string flagSummary = string.Join(", ", statuses.Distinct());
                            trustNote = string.IsNullOrEmpty(flagSummary) ? "Unverified certificate chain" : flagSummary;
                            detailLines.Add($"Trust: UNKNOWN — {trustNote}.");
                        }
                    }
                }
            }

            cms.CheckSignature(verifySignatureOnly: true);
            integrityOk = true;
        }
        catch (Exception ex)
        {
            integrityOk = false;
            detailLines.Add($"Cryptographic check failed: {ex.Message}");
        }

        PostSignChangeKind postChange = PostSignChangeKind.None;
        if (integrityOk && !coversFull)
        {
            postChange = AnalyzePostSignatureChanges(pdfBytes, byteRange, maxCoveredOffset, isLastSignature);
            if (postChange is PostSignChangeKind.CoSignatureOnly or PostSignChangeKind.LtvDssOnly && changedSince(maxCoveredOffset) is { } what)
            {
                AppLogger.Warn("DSC", "Something besides signatures was added after a signature", what);
                postChange = PostSignChangeKind.ContentModified;
            }
            if (postChange == PostSignChangeKind.DocMdpLockViolated)
            {
                integrityOk = false;
                detailLines.Add("Integrity: INVALID — Author certified this PDF as 'No Changes Permitted' (/DocMDP /P 1); later modification/co-signature violates the certification lock (ISO 32000-2 §12.8.2.2).");
            }
            else if (postChange == PostSignChangeKind.ContentModified)
            {
                integrityOk = false;
                detailLines.Add(isLastSignature
                    ? "Integrity: INVALID — Unauthorized data was appended after the final digital signature."
                    : "Integrity: INVALID — Document content/annotations were modified after this signature was applied (not a pure co-signature).");
            }
            else if (postChange == PostSignChangeKind.LtvDssOnly)
            {
                detailLines.Add("Integrity: Document hash verified (100% intact; only an ISO 32000-2 LTV /DSS validation store was appended).");
            }
            else
            {
                detailLines.Add("Integrity: Signed revision hash verified intact; only a subsequent co-signature incremental update was appended (permitted under ISO 32000-2 & IT Act 2000 / CCA rules). Click 'View Signed Revision' to inspect the exact original revision.");
            }
        }
        else if (integrityOk)
        {
            detailLines.Add("Integrity: Document hash verified (covers 100% of document; zero modifications after signing).");
        }

        if (isLtvEnabled)
            detailLines.Add($"LTV: Enabled — Embedded ISO 32000-2 /DSS store ({Words.N(dssEmbeddedCerts.Count, "cert")}, {Words.N(dssCrlCount, "CRL")}, {Words.N(dssOcspCount, "OCSP")}).");
        else if (dssEmbeddedCerts.Count > 0)
            detailLines.Add($"LTV: Embedded /DSS certificate store ({Words.N(dssEmbeddedCerts.Count, "cert")}; no online CRL/OCSP response embedded).");

        // Strict ISO 32000-2 / CCA 3-State Verdict:
        // INVALID: hash/ByteRange failed, /DocMDP /P 1 lock violated, content altered after signing, revoked, or expired at signing time.
        // VALID:   integrity intact (+ at most permitted co-signature or LTV /DSS) + valid at signing time + trusted Windows root CA + not revoked.
        // UNKNOWN: integrity intact + valid at signing time + not revoked, but issuer CA root is not in Windows Trusted Roots.
        SignatureVerdict verdict = (!integrityOk || certHardInvalid) ? SignatureVerdict.Invalid
                                 : chainTrusted ? SignatureVerdict.Valid
                                 : SignatureVerdict.Unknown;

        bool coversDocOrLtv = coversFull || postChange == PostSignChangeKind.LtvDssOnly;
        string ltvTag = isLtvEnabled ? " • LTV Enabled" : "";
        string status = verdict switch
        {
            SignatureVerdict.Invalid when postChange == PostSignChangeKind.DocMdpLockViolated
                => "INVALID — Certification lock violated (No Changes Permitted)",
            SignatureVerdict.Invalid when postChange == PostSignChangeKind.ContentModified
                => isLastSignature ? "INVALID — Modified after final signature" : "INVALID — Document modified after this signature",
            SignatureVerdict.Invalid when certHardInvalid && hardInvalidReason is not null
                => $"INVALID — {hardInvalidReason}",
            SignatureVerdict.Invalid
                => "INVALID — Document tampered or signature corrupted",
            SignatureVerdict.Valid when coversDocOrLtv
                => trustNote is null ? $"VALID — Signature & certificate trusted{ltvTag}" : $"VALID — Trusted ({trustNote}{ltvTag})",
            SignatureVerdict.Valid
                => $"VALID (Prior Revision) — Intact for signed revision; co-signed later{ltvTag}",
            _ when coversDocOrLtv
                => trustNote is not null ? $"UNKNOWN — Intact ({trustNote}{ltvTag})" : $"INTACT — Document unmodified{ltvTag} (certificate not in Windows Trusted Roots)",
            _ => trustNote is not null ? $"UNKNOWN (Prior Revision) — Intact ({trustNote}{ltvTag})" : $"INTACT (Prior Revision) — Original revision unmodified; co-signed later{ltvTag} (untrusted root)"
        };

        return new SignatureVerificationResult(
            oneBasedIndex, signerName, issuerName, subFilter, reason, signingTime,
            integrityOk, coversDocOrLtv, chainTrusted, status, string.Join(Environment.NewLine, detailLines),
            Verdict: verdict,
            CertificateBytes: certBytes,
            PostSignChange: postChange,
            SignedRevisionEndOffset: maxCoveredOffset,
            IsLtvEnabled: isLtvEnabled);
    }

    /// <summary>Returns true if the PDF contains an ISO 32000-2 /DocMDP /P 1 ("No changes permitted") certifying lock or /Lock /Action /All.</summary>
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    private static bool ContainsStrictNoChangesLock(string slice)
        => Regex.IsMatch(slice, @"/TransformMethod\s*/DocMDP[\s\S]{0,260}?/P\s+1\b", RegexOptions.None, RegexTimeout)
        || Regex.IsMatch(slice, @"/P\s+1\b[\s\S]{0,180}?/TransformMethod\s*/DocMDP", RegexOptions.None, RegexTimeout)
        || Regex.IsMatch(slice, @"/Type\s*/SigFieldLock[\s\S]{0,180}?/Action\s*/All\b", RegexOptions.None, RegexTimeout)
        || Regex.IsMatch(slice, @"/TransformMethod\s*/FieldMDP[\s\S]{0,260}?/Action\s*/All\b", RegexOptions.None, RegexTimeout);

    public static bool HasStrictNoChangesLock(byte[] pdfBytes)
        => pdfBytes.Length >= 32 && ContainsStrictNoChangesLock(Encoding.Latin1.GetString(pdfBytes));

    internal static PostSignChangeKind AnalyzePostSignatureChanges(byte[] pdfBytes, int[] byteRange, long maxCoveredOffset, bool isLastSignature)
    {
        if (maxCoveredOffset < 0 || maxCoveredOffset >= pdfBytes.LongLength)
            return PostSignChangeKind.ContentModified;

        int tailOffset = (int)maxCoveredOffset;
        string tail = Encoding.Latin1.GetString(pdfBytes, tailOffset, pdfBytes.Length - tailOffset);
        byte[] signedSlice = new byte[tailOffset];
        Buffer.BlockCopy(pdfBytes, 0, signedSlice, 0, tailOffset);
        bool hasSignedXref = TryParseXrefChain(signedSlice, out XrefInfo signedXref);
        HashSet<int> dssAllowedStreamIds = CollectDssAllowedStreamIds(tail);

        // 0. ISO 32000-2 §12.8.4.3: A pure /DSS LTV validation store incremental update is permitted even on the final signature or a /DocMDP /P 1 locked PDF.
        if (IsPureDssIncrementalUpdate(pdfBytes, tailOffset, tail, signedSlice, signedXref, hasSignedXref, dssAllowedStreamIds))
            return PostSignChangeKind.LtvDssOnly;

        if (isLastSignature)
            return PostSignChangeKind.ContentModified;

        // 1. Check whether THIS signature's dictionary OR its associated widget (/Lock /Action /All) carries a strict lock
        int sigDictStart = Math.Max(0, byteRange[1] - 1200);
        int sigDictEnd = (int)Math.Min(pdfBytes.LongLength, (long)byteRange[2] + 1600);
        if (sigDictEnd > sigDictStart && ContainsStrictNoChangesLock(Encoding.Latin1.GetString(pdfBytes, sigDictStart, sigDictEnd - sigDictStart)))
            return PostSignChangeKind.DocMdpLockViolated;
        if (hasSignedXref)
        {
            int thisSigObjId = TryFindSigObjNumByByteRange(signedSlice, byteRange);
            if (thisSigObjId > 0 && WidgetForSigHasStrictLock(signedSlice, signedXref, thisSigObjId))
                return PostSignChangeKind.DocMdpLockViolated;
        }

        // 2. Inspect incremental update bytes appended AFTER maxCoveredOffset:
        //    Only pure co-signature + LTV /DSS objects are permitted; any non-signature annotation, page-tree edit, or altered stream is ContentModified.
        if (!Regex.IsMatch(tail, @"/Type\s*/Sig\b|/SubFilter\s*/(?:adbe\.pkcs7|ETSI\.CAdES)"))
            return PostSignChangeKind.ContentModified;

        bool ExistedInSignedRevision(int objNum)
            => hasSignedXref && (signedXref.Offsets.ContainsKey(objNum) || signedXref.CompressedObjects.ContainsKey(objNum));

        static string NormVal(string? v) => Regex.Replace(v ?? string.Empty, @"\s+", " ").Trim();

        bool ObjectMutationViolatesIntegrity(int objNum, string objDict, bool hasStream)
        {
            if (ContainsDisallowedPostSignTokens(objDict))
                return true;

            if (Regex.IsMatch(objDict, @"/Subtype\s*/Widget\b") && !Regex.IsMatch(objDict, @"/FT\s*/Sig\b"))
                return true;

            bool existed = objNum > 0 && ExistedInSignedRevision(objNum);

            // Dates and the name of the program, which other programs note when they add a signature
            if (existed && IsDocumentDetails(signedXref, objNum, objDict, hasStream)) return false;

            if (hasStream && existed && !Regex.IsMatch(objDict, @"/Type\s*/XRef\b|/Type\s*/ObjStm\b"))
                return true;

            if (Regex.IsMatch(objDict, @"/Type\s*/Page\b(?!s)"))
            {
                if (!hasSignedXref || !existed) return true;
                string origBody;
                try { origBody = ReadObjectBody(signedSlice, signedXref, objNum); }
                catch (InvalidDataException) { return true; }
                if (string.IsNullOrWhiteSpace(origBody)) return true;

                foreach (string protectedKey in new[] { "/Contents", "/Resources", "/MediaBox", "/CropBox", "/Rotate", "/Parent" })
                {
                    if (!string.Equals(NormVal(ExtractDictValue(origBody, protectedKey)), NormVal(ExtractDictValue(objDict, protectedKey)), StringComparison.Ordinal))
                        return true;
                }
                return false;
            }

            if (Regex.IsMatch(objDict, @"/Type\s*/Catalog\b"))
            {
                if (!hasSignedXref || !existed) return true; // Fail closed when signed revision xref is missing or catalog is newly injected
                string origBody;
                try { origBody = ReadObjectBody(signedSlice, signedXref, objNum); }
                catch (InvalidDataException) { return true; }
                foreach (string protectedKey in new[] { "/Pages", "/Perms", "/OpenAction", "/AA", "/Names", "/JavaScript", "/OCProperties" })
                {
                    if (!string.Equals(NormVal(ExtractDictValue(origBody, protectedKey)), NormVal(ExtractDictValue(objDict, protectedKey)), StringComparison.Ordinal))
                        return true;
                }
                return false;
            }

            if (existed)
            {
                bool isAcroForm = objDict.Contains("/Fields", StringComparison.Ordinal) && !hasStream;
                bool isSigWidget = Regex.IsMatch(objDict, @"/FT\s*/Sig\b") && !hasStream;
                bool isDssDict = !hasStream && (Regex.IsMatch(objDict, @"/Type\s*/(?:DSS|VRI)\b") || objDict.Contains("/Certs", StringComparison.Ordinal) || objDict.Contains("/VRI", StringComparison.Ordinal));
                bool isXrefOrObjStm = Regex.IsMatch(objDict, @"/Type\s*/(?:XRef|ObjStm)\b");
                if (!isAcroForm && !isSigWidget && !isDssDict && !isXrefOrObjStm)
                    return true;
            }

            return false;
        }

        // Inspects raw and /FlateDecode /ObjStm only; exotic stream filters fail closed as ContentModified.
        MatchCollection tailObjs;
        try { tailObjs = Regex.Matches(tail, @"\b(\d+)\s+\d+\s+obj\b([\s\S]*?)\bendobj\b", RegexOptions.None, RegexTimeout); }
        catch (RegexMatchTimeoutException) { return PostSignChangeKind.ContentModified; }
        foreach (Match objM in tailObjs)
        {
            int objNum = int.TryParse(objM.Groups[1].Value, out int parsedNum) ? parsedNum : -1;
            Group bodyGroup = objM.Groups[2];
            string body = bodyGroup.Value;
            int streamRel = body.IndexOf("stream", StringComparison.Ordinal);
            string dictPart = streamRel >= 0 ? body[..streamRel] : body;

            if (ObjectMutationViolatesIntegrity(objNum, dictPart, hasStream: streamRel >= 0))
                return PostSignChangeKind.ContentModified;

            if (streamRel >= 0)
            {
                if (Regex.IsMatch(dictPart, @"/Type\s*/ObjStm\b"))
                {
                    if (!TryDecodeObjStmPayload(pdfBytes, tailOffset + bodyGroup.Index, body, streamRel, dictPart, out string innerObjects))
                        return PostSignChangeKind.ContentModified;
                    if (ContainsDisallowedPostSignTokens(innerObjects))
                        return PostSignChangeKind.ContentModified;
                    int nCount = ParseIntAfter(dictPart, "/N");
                    int firstOff = ParseIntAfter(dictPart, "/First");
                    if (nCount > 0 && firstOff > 0 && firstOff < innerObjects.Length)
                    {
                        string[] hdrToks = innerObjects[..firstOff].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        string payload = innerObjects[firstOff..];
                        for (int oi = 0; oi < nCount && oi * 2 + 1 < hdrToks.Length; oi++)
                        {
                            if (!int.TryParse(hdrToks[oi * 2], out int subNum) || !int.TryParse(hdrToks[oi * 2 + 1], out int subOff)) continue;
                            int nextOff = (oi + 1 < nCount && (oi + 1) * 2 + 1 < hdrToks.Length && int.TryParse(hdrToks[(oi + 1) * 2 + 1], out int no)) ? no : payload.Length;
                            if (subOff < 0 || subOff >= payload.Length) continue;
                            string subBody = payload[subOff..Math.Min(payload.Length, Math.Max(subOff, nextOff))];
                            if (ObjectMutationViolatesIntegrity(subNum, subBody, hasStream: false))
                                return PostSignChangeKind.ContentModified;
                        }
                    }
                }
                else
                {
                    bool allowedNewStream = dssAllowedStreamIds.Contains(objNum) || IsDocumentDetails(signedXref, objNum, dictPart, hasStream: true)
                        || Regex.IsMatch(dictPart, @"/Subtype\s*/Form\b|/Type\s*/XRef\b|/Subtype\s*/Image\b|/Type\s*/Font");
                    if (!allowedNewStream)
                        return PostSignChangeKind.ContentModified;
                }
            }
        }

        return PostSignChangeKind.CoSignatureOnly;
    }

    /// <summary>The date, title and program name of a document, in one of the two forms. Nothing of it is seen on a page.</summary>
    private static bool IsDocumentDetails(XrefInfo signed, int objNum, string objDict, bool hasStream) =>
        hasStream ? Regex.IsMatch(objDict, @"/Type\s*/Metadata\b", RegexOptions.None, RegexTimeout) && Regex.IsMatch(objDict, @"/Subtype\s*/XML\b", RegexOptions.None, RegexTimeout)
        : signed.InfoObjRef is { } info && Regex.Match(info, @"\d+") is { Success: true } m && m.Value == objNum.ToString(CultureInfo.InvariantCulture) && !Regex.IsMatch(objDict, @"/(?:Type|Subtype|Kids|FT|S|Contents)\b", RegexOptions.None, RegexTimeout);

    private static bool ContainsDisallowedPostSignTokens(string pdfObjectText)
        => Regex.IsMatch(pdfObjectText, @"/Subtype\s*/(?:Text|FreeText|Highlight|Underline|StrikeOut|Squiggly|Stamp|Square|Circle|Line|Ink|Polygon|PolyLine|Redact|FileAttachment|Link|Popup|Sound|Movie|Screen|RichMedia)\b")
        || Regex.IsMatch(pdfObjectText, @"/Type\s*/Pages\b")
        || Regex.IsMatch(pdfObjectText, @"/S\s*/JavaScript\b|/JS\b|/Launch\b");

    private static bool TryDecodeObjStmPayload(byte[] pdfBytes, int bodyStartInPdf, string body, int streamRel, string dictPart, out string decodedText)
    {
        decodedText = string.Empty;
        const int MaxDecodedBytes = 8 * 1024 * 1024; // 8 MB decompression-bomb cap

        if (!TryGetStreamDataBounds(body, streamRel, out int dataStartRel, out int dataEndRel))
            return false;

        int absStart = bodyStartInPdf + dataStartRel;
        int rawLen = dataEndRel - dataStartRel;
        if (absStart < 0 || rawLen <= 0 || absStart + rawLen > pdfBytes.Length) return false;

        bool hasFilter = dictPart.Contains("/Filter", StringComparison.Ordinal);
        if (!hasFilter)
        {
            if (rawLen > MaxDecodedBytes) return false;
            decodedText = Encoding.Latin1.GetString(pdfBytes, absStart, rawLen);
            return true;
        }

        bool isFlateOnly = Regex.IsMatch(dictPart, @"/Filter\s*(?:/FlateDecode\b|\[\s*/FlateDecode\s*\])");
        if (!isFlateOnly) return false;

        if (!TryDecompressFlateStream(pdfBytes, absStart, rawLen, dictPart, MaxDecodedBytes, out byte[] decoded))
            return false;
        decodedText = Encoding.Latin1.GetString(decoded);
        return true;
    }

    private static bool CertificateHasRevocationUrls(X509Certificate2 cert)
    {
        foreach (X509Extension ext in cert.Extensions)
        {
            if (ext.Oid?.Value is "2.5.29.31" or "1.3.6.1.5.5.7.1.1") // CRL Distribution Points or Authority Info Access (OCSP)
                return true;
        }
        return false;
    }

    private static DateTimeOffset? TryParsePdfDateOffset(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.StartsWith("D:", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        Match m = Regex.Match(s, @"^(\d{4})(\d{2})(\d{2})(\d{2})?(\d{2})?(\d{2})?(?:([+\-Z])(\d{2})?'?(\d{2})?)?");
        if (!m.Success) return null;
        try
        {
            int yr = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int mo = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            int dy = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            int hr = m.Groups[4].Success ? int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) : 0;
            int mn = m.Groups[5].Success ? int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture) : 0;
            int sc = m.Groups[6].Success ? int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture) : 0;
            TimeSpan offset = TimeSpan.Zero;
            if (m.Groups[7].Success && m.Groups[7].Value is "+" or "-")
            {
                int oh = m.Groups[8].Success ? int.Parse(m.Groups[8].Value, CultureInfo.InvariantCulture) : 0;
                int om = m.Groups[9].Success ? int.Parse(m.Groups[9].Value, CultureInfo.InvariantCulture) : 0;
                offset = new TimeSpan(oh, om, 0);
                if (m.Groups[7].Value == "-") offset = -offset;
            }
            return new DateTimeOffset(yr, mo, dy, hr, mn, sc, offset);
        }
        catch { /* Malformed PDF date: shown as unknown rather than guessed. */ return null; }
    }

    internal static bool CertificatePermitsDocumentSigning(X509Certificate2 cert, out string reason)
    {
        reason = string.Empty;
        foreach (X509Extension ext in cert.Extensions)
        {
            if (ext is X509KeyUsageExtension ku)
            {
                bool ok = (ku.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation)) != 0;
                if (!ok)
                {
                    reason = $"Certificate Key Usage ({ku.KeyUsages}) does not permit digital document signing";
                    return false;
                }
            }
            else if (ext is X509EnhancedKeyUsageExtension eku && eku.EnhancedKeyUsages.Count > 0)
            {
                bool anySigningEku = false;
                foreach (Oid oid in eku.EnhancedKeyUsages)
                {
                    if (oid.Value is
                        "1.3.6.1.5.5.7.3.4" or
                        "1.3.6.1.5.5.7.3.36" or
                        "1.2.840.113583.1.1.5" or
                        "1.3.6.1.4.1.311.10.3.12" or
                        "1.3.6.1.5.5.7.3.3" or
                        "1.3.6.1.5.5.7.3.2" or
                        "2.5.29.37.0")
                    {
                        anySigningEku = true;
                        break;
                    }
                }
                if (!anySigningEku)
                {
                    reason = "Certificate Extended Key Usage (EKU) does not permit document signing";
                    return false;
                }
            }
        }
        return true;
    }

    internal static bool TryVerifyTsaToken(
        CryptographicAttributeObject tsaAttr,
        SignerInfo signerInfo,
        X509Certificate2Collection extraCerts,
        out DateTimeOffset timestamp,
        out bool tsaChainTrusted,
        CertificateLookup lookup,
        IReadOnlyList<byte[]>? dssEmbeddedCerts = null)
    {
        timestamp = default;
        tsaChainTrusted = false;
        try
        {
            if (tsaAttr.Values.Count == 0) return false;
            byte[] raw = tsaAttr.Values[0].RawData;
            if (!Rfc3161TimestampToken.TryDecode(raw, out Rfc3161TimestampToken? token, out int consumed) || token is null || consumed != raw.Length)
                return false;
            if (!token.VerifySignatureForSignerInfo(signerInfo, out X509Certificate2? tsaCert, extraCerts) || tsaCert is null)
                return false;

            using (tsaCert)
            {
                timestamp = token.TokenInfo.Timestamp;
                using var tsaChain = new X509Chain();
                tsaChain.ChainPolicy.VerificationTime = timestamp.LocalDateTime;
                tsaChain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
                tsaChain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(2);
                tsaChain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.8"));
                foreach (X509Certificate2 ec in token.AsSignedCms().Certificates)
                    tsaChain.ChainPolicy.ExtraStore.Add(ec);
                var dssTsaCerts = new List<X509Certificate2>();
                if (dssEmbeddedCerts is not null)
                {
                    foreach (byte[] dc in dssEmbeddedCerts)
                    {
                        try { var x = X509CertificateLoader.LoadCertificate(dc); dssTsaCerts.Add(x); tsaChain.ChainPolicy.ExtraStore.Add(x); }
                        catch { /* Skip malformed /DSS cert */ }
                    }
                }
                try { tsaChainTrusted = BuildChain(tsaChain, tsaCert, lookup); }
                finally { foreach (X509Certificate2 x in dssTsaCerts) x.Dispose(); }
                return true;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("DSC", "RFC 3161 timestamp token verification failed", ex.Message);
            return false;
        }
    }

    private static void TryDecodeCmsCertMetadata(
        byte[] derBytes,
        ref string signerName,
        ref string issuerName,
        ref string signingTime,
        List<string> detailLines)
    {
        if (derBytes.Length < 16) return;
        try
        {
            var cms = new SignedCms();
            cms.Decode(derBytes);
            X509Certificate2? cert = cms.SignerInfos.Count > 0 ? cms.SignerInfos[0].Certificate : null;
            if (cert is null && cms.Certificates.Count > 0) cert = cms.Certificates[0];
            if (cert is not null)
            {
                string cn = cert.GetNameInfo(X509NameType.SimpleName, false);
                string iss = cert.GetNameInfo(X509NameType.SimpleName, true);
                if (!string.IsNullOrWhiteSpace(cn)) signerName = cn;
                if (!string.IsNullOrWhiteSpace(iss)) issuerName = iss;
                detailLines.Add($"Subject: {Regex.Replace(cert.Subject, @"\s{2,}", " ")}");
                detailLines.Add($"Issuer: {Regex.Replace(cert.Issuer, @"\s{2,}", " ")}");
                detailLines.Add($"Valid: {WindowsDateTime.FormatDate(cert.NotBefore)} — {WindowsDateTime.FormatDate(cert.NotAfter)}");
                detailLines.Add($"Serial: {cert.SerialNumber}");
            }
            if (cms.SignerInfos.Count > 0)
            {
                foreach (CryptographicAttributeObject attr in cms.SignerInfos[0].SignedAttributes)
                {
                    if (attr.Oid.Value == "1.2.840.113549.1.9.5" && attr.Values.Count > 0 && attr.Values[0] is Pkcs9SigningTime st)
                        signingTime = WindowsDateTime.FormatDateTimeWithSeconds(st.SigningTime.ToLocalTime());
                }
            }
        }
        catch (Exception ex) { AppLogger.Warn("DSC", "CMS certificate metadata parse fallback", ex.Message); }
    }

    private static int CountSignatures(byte[] pdfBytes, string? password)
    {
        if (pdfBytes is null || pdfBytes.Length == 0) return 0;
        lock (PdfiumNative.SyncRoot)
        {
            SafeHGlobalBuffer? mem = null;
            IntPtr doc = IntPtr.Zero;
            try
            {
                mem = SafeHGlobalBuffer.FromBytes(pdfBytes);
                doc = PdfiumNative.FPDF_LoadMemDocument(mem.Pointer, pdfBytes.Length, password);
                return doc == IntPtr.Zero ? 0 : SignedLocked(doc).Count;
            }
            finally { if (doc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(doc); mem?.Dispose(); }
        }
    }

    // -----------------------------------------------------------------------
    // Unified PDF XRef Parser (Classic Tables, Hybrid /XRefStm & PDF 1.5+ XRef Streams)
    // -----------------------------------------------------------------------

    private sealed class XrefInfo
    {
        public long LastXrefOffset { get; set; }
        public int Size { get; set; }
        public int RootObjNum { get; set; }
        public bool UsesXrefStream { get; set; }
        public bool IsEncrypted { get; set; }
        public string? InfoObjRef { get; set; }
        public string? IdFirstToken { get; set; }
        public Dictionary<int, long> Offsets { get; } = [];
        public Dictionary<int, (int ObjStmNum, int IndexInStm)> CompressedObjects { get; } = [];
        public HashSet<int> FreeObjects { get; } = [];
        public Dictionary<int, Dictionary<int, string>> ObjStmCache { get; } = [];
    }

    private static bool TryParseXrefChain(byte[] pdf, out XrefInfo info)
    {
        info = new XrefInfo();
        string tail = Encoding.Latin1.GetString(pdf, Math.Max(0, pdf.Length - 2048), Math.Min(2048, pdf.Length));
        int sx = tail.LastIndexOf("startxref", StringComparison.Ordinal);
        if (sx < 0) return false;

        Match numMatch = Regex.Match(tail[(sx + 9)..], @"\d+");
        if (!numMatch.Success || !long.TryParse(numMatch.Value, out long curXref)) return false;

        info.LastXrefOffset = curXref;
        var visited = new HashSet<long>();
        bool firstTrailer = true;

        while (curXref >= 0 && curXref < pdf.Length && visited.Add(curXref))
        {
            int pos = checked((int)curXref);
            while (pos < pdf.Length && (pdf[pos] == ' ' || pdf[pos] == '\r' || pdf[pos] == '\n')) pos++;

            if (pos + 4 <= pdf.Length && Encoding.ASCII.GetString(pdf, pos, 4) == "xref")
            {
                int trailerIdx = FindAsciiToken(pdf, pos, "trailer");
                if (trailerIdx < 0) return false;

                string xrefText = Encoding.ASCII.GetString(pdf, pos + 4, trailerIdx - (pos + 4));
                ParseXrefTableEntries(xrefText, info.Offsets, info.FreeObjects);

                int startxrefIdx = FindAsciiToken(pdf, trailerIdx, "startxref");
                if (startxrefIdx < 0) startxrefIdx = Math.Min(pdf.Length, trailerIdx + 2048);
                string trailerText = Encoding.Latin1.GetString(pdf, trailerIdx, startxrefIdx - trailerIdx);

                if (firstTrailer)
                {
                    firstTrailer = false;
                    info.Size = ParseIntAfter(trailerText, "/Size");
                    info.RootObjNum = ParseIndirectRefAfter(trailerText, "/Root");
                    info.IsEncrypted = trailerText.Contains("/Encrypt", StringComparison.Ordinal);
                    info.InfoObjRef = ParseIndirectRefTokenAfter(trailerText, "/Info");
                    info.IdFirstToken = ParseFirstTrailerIdToken(trailerText);
                }

                // Support hybrid-reference PDFs with /XRefStm alongside classic xref table
                int xrefStmOff = ParseIntAfter(trailerText, "/XRefStm");
                if (xrefStmOff > 0 && xrefStmOff < pdf.Length && visited.Add(xrefStmOff))
                    TryParseSingleXrefStream(pdf, xrefStmOff, info, isPrimaryTrailer: false, out _);

                int prev = ParseIntAfter(trailerText, "/Prev");
                curXref = prev > 0 ? prev : -1;
            }
            else
            {
                if (firstTrailer) info.UsesXrefStream = true;
                if (!TryParseSingleXrefStream(pdf, pos, info, isPrimaryTrailer: firstTrailer, out long prevOffset))
                    return false;
                firstTrailer = false;
                curXref = prevOffset;
            }
        }

        return info.RootObjNum > 0 && info.Size > 0 &&
               (info.Offsets.ContainsKey(info.RootObjNum) || info.CompressedObjects.ContainsKey(info.RootObjNum));
    }

    private static bool TryParseSingleXrefStream(byte[] pdf, int pos, XrefInfo info, bool isPrimaryTrailer, out long prevOffset)
    {
        prevOffset = -1;
        int objKw = FindAsciiToken(pdf, pos, "obj");
        if (objKw < 0 || objKw - pos > 64) return false;
        int streamKw = FindAsciiToken(pdf, objKw + 3, "stream");
        if (streamKw < 0) return false;

        string dictPart = Encoding.Latin1.GetString(pdf, objKw + 3, streamKw - (objKw + 3));
        if (!Regex.IsMatch(dictPart, @"/Type\s*/XRef\b")) return false;

        int size = ParseIntAfter(dictPart, "/Size");
        if (isPrimaryTrailer)
        {
            info.Size = size;
            info.RootObjNum = ParseIndirectRefAfter(dictPart, "/Root");
            info.IsEncrypted = dictPart.Contains("/Encrypt", StringComparison.Ordinal);
            info.InfoObjRef = ParseIndirectRefTokenAfter(dictPart, "/Info");
            info.IdFirstToken = ParseFirstTrailerIdToken(dictPart);
        }
        int prev = ParseIntAfter(dictPart, "/Prev");
        prevOffset = prev > 0 ? prev : -1;

        int dataStart = streamKw + 6;
        if (dataStart < pdf.Length && pdf[dataStart] == '\r') dataStart++;
        if (dataStart < pdf.Length && pdf[dataStart] == '\n') dataStart++;
        else return false;

        int lengthHint = ParseIntAfter(dictPart, "/Length");
        int rawLen;
        if (lengthHint > 0 && dataStart + lengthHint <= pdf.Length)
        {
            rawLen = lengthHint;
        }
        else
        {
            int endStream = FindAsciiToken(pdf, dataStart, "endstream");
            if (endStream <= dataStart) return false;
            int dataEnd = endStream;
            if (dataEnd > dataStart && pdf[dataEnd - 1] == '\n') dataEnd--;
            if (dataEnd > dataStart && pdf[dataEnd - 1] == '\r') dataEnd--;
            rawLen = dataEnd - dataStart;
        }
        if (rawLen <= 0) return false;

        byte[] decoded;
        if (dictPart.Contains("/Filter", StringComparison.Ordinal))
        {
            if (!Regex.IsMatch(dictPart, @"/Filter\s*(?:/FlateDecode\b|\[\s*/FlateDecode\s*\])")) return false;
            if (!TryDecompressFlateStream(pdf, dataStart, rawLen, dictPart, 16 * 1024 * 1024, out decoded))
                return false;
        }
        else
        {
            decoded = new byte[rawLen];
            Buffer.BlockCopy(pdf, dataStart, decoded, 0, rawLen);
        }

        // Parse /W [w1 w2 w3]
        Match wm = Regex.Match(dictPart, @"/W\s*\[\s*(\d+)\s+(\d+)\s+(\d+)\s*\]");
        if (!wm.Success) return false;
        int w1 = int.Parse(wm.Groups[1].Value, CultureInfo.InvariantCulture);
        int w2 = int.Parse(wm.Groups[2].Value, CultureInfo.InvariantCulture);
        int w3 = int.Parse(wm.Groups[3].Value, CultureInfo.InvariantCulture);
        int rowBytes = w1 + w2 + w3;
        if (rowBytes <= 0 || w1 > 8 || w2 > 8 || w3 > 8) return false;

        // Parse optional /Index [start1 count1 start2 count2 ...]; defaults to [0 Size]
        var ranges = new List<(int Start, int Count)>();
        Match im = Regex.Match(dictPart, @"/Index\s*\[([^\]]+)\]");
        if (im.Success)
        {
            var nums = Regex.Matches(im.Groups[1].Value, @"\d+").Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture)).ToList();
            for (int i = 0; i + 1 < nums.Count; i += 2)
                ranges.Add((nums[i], nums[i + 1]));
        }
        else if (size > 0)
        {
            ranges.Add((0, size));
        }

        static long ReadBigEndian(byte[] buf, int off, int len)
        {
            long v = 0;
            for (int k = 0; k < len; k++) v = (v << 8) | buf[off + k];
            return v;
        }

        int cursor = 0;
        foreach (var (startObj, cnt) in ranges)
        {
            for (int k = 0; k < cnt && cursor + rowBytes <= decoded.Length; k++)
            {
                int objNum = startObj + k;
                long type = w1 == 0 ? 1 : ReadBigEndian(decoded, cursor, w1);
                long f2 = w2 == 0 ? 0 : ReadBigEndian(decoded, cursor + w1, w2);
                long f3 = w3 == 0 ? 0 : ReadBigEndian(decoded, cursor + w1 + w2, w3);
                cursor += rowBytes;

                if (info.Offsets.ContainsKey(objNum) || info.CompressedObjects.ContainsKey(objNum) || info.FreeObjects.Contains(objNum))
                    continue; // Newer incremental revision wins!

                if (type == 0)
                    info.FreeObjects.Add(objNum);
                else if (type == 1 && f2 > 0)
                    info.Offsets[objNum] = f2;
                else if (type == 2 && f2 > 0)
                    info.CompressedObjects[objNum] = ((int)f2, (int)f3);
            }
        }
        return true;
    }

    private static bool TryDecompressFlateStream(byte[] pdfBytes, int absStart, int rawLen, string dictPart, int maxDecodedBytes, out byte[] decoded)
    {
        decoded = [];
        try
        {
            using var inMs = new MemoryStream(pdfBytes, absStart, rawLen, writable: false);
            using var z = new ZLibStream(inMs, CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            byte[] buf = new byte[8192];
            int total = 0;
            int read;
            while ((read = z.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > maxDecodedBytes) return false;
                outMs.Write(buf, 0, read);
            }
            byte[] raw = outMs.ToArray();

            int predictor = ParseIntAfter(dictPart, "/Predictor");
            if (predictor >= 10)
            {
                int cols = Math.Max(1, ParseIntAfter(dictPart, "/Columns"));
                int colors = Math.Max(1, ParseIntAfter(dictPart, "/Colors"));
                int bpc = ParseIntAfter(dictPart, "/BitsPerComponent");
                if (bpc <= 0) bpc = 8;
                int bpp = Math.Max(1, (colors * bpc + 7) / 8);
                int rowLen = (cols * colors * bpc + 7) / 8;
                if (!TryUndoPngPredictor(raw, rowLen, bpp, out decoded))
                    return false;
                return true;
            }
            if (predictor == 2)
            {
                int cols = Math.Max(1, ParseIntAfter(dictPart, "/Columns"));
                int colors = Math.Max(1, ParseIntAfter(dictPart, "/Colors"));
                int bpc = ParseIntAfter(dictPart, "/BitsPerComponent");
                if (bpc <= 0) bpc = 8;
                if (bpc != 8) return false;
                if (!TryUndoTiffPredictor2(raw, cols, colors, out decoded))
                    return false;
                return true;
            }
            if (predictor > 1) return false;
            decoded = raw;
            return true;
        }
        catch
        {
            // Undecodable stream: callers treat false as unreadable.
            return false;
        }
    }

    private static bool TryUndoTiffPredictor2(byte[] raw, int columns, int colors, out byte[] output)
    {
        output = [];
        int rowLen = columns * colors;
        if (rowLen <= 0 || raw.Length == 0 || raw.Length % rowLen != 0) return false;
        output = new byte[raw.Length];
        int rows = raw.Length / rowLen;
        for (int r = 0; r < rows; r++)
        {
            int rowOff = r * rowLen;
            for (int c = 0; c < rowLen; c++)
            {
                byte prev = c >= colors ? output[rowOff + c - colors] : (byte)0;
                output[rowOff + c] = (byte)((raw[rowOff + c] + prev) & 0xFF);
            }
        }
        return true;
    }

    internal static void ScanUnsignedSignatureFieldsOnPageLocked(
        IntPtr doc,
        IntPtr hForm,
        int pageIndex,
        List<UnsignedSigFieldInfo> results)
    {
        IntPtr page = PdfiumNative.FPDF_LoadPage(doc, pageIndex);
        if (page == IntPtr.Zero) return;
        PdfiumNative.FORM_OnAfterLoadPage(page, hForm);
        IntPtr textPage = IntPtr.Zero;
        try
        {
            int annotCount = PdfiumNative.FPDFPage_GetAnnotCount(page);
            for (int a = 0; a < annotCount; a++)
            {
                IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, a);
                if (annot == IntPtr.Zero) continue;
                try
                {
                    if (PdfiumNative.FPDFAnnot_GetSubtype(annot) != PdfiumNative.FPDF_ANNOT_WIDGET) continue;
                    if (PdfiumNative.FPDFAnnot_GetFormFieldType(hForm, annot) != PdfiumNative.FPDF_FORMFIELD_SIGNATURE) continue;
                    if (PdfiumNative.FPDFAnnot_HasKey(annot, "V")) continue; // already signed
                    if (!PdfiumNative.FPDFAnnot_GetRect(annot, out PdfiumNative.FS_RECTF r)) continue;

                    string fName = ReadPdfiumUtf16(
                        (buf, len) => PdfiumNative.FPDFAnnot_GetFormFieldName(hForm, annot, buf, len));
                    string tooltip = ReadPdfiumUtf16(
                        (buf, len) => PdfiumNative.FPDFAnnot_GetFormFieldAlternateName(hForm, annot, buf, len));

                    var rect = new PdfRect(Math.Min(r.Left, r.Right), Math.Max(r.Bottom, r.Top), Math.Max(r.Left, r.Right), Math.Min(r.Bottom, r.Top));
                    if (rect.Right - rect.Left < 4.0 || rect.Top - rect.Bottom < 4.0) continue;

                    string nearby = string.Empty;
                    if (textPage == IntPtr.Zero)
                        textPage = PdfiumNative.FPDFText_LoadPage(page);
                    if (textPage != IntPtr.Zero)
                    {
                        double qL = Math.Max(0.0, rect.Left - 56.0);
                        double qR = rect.Right + 56.0;
                        double qB = Math.Max(0.0, rect.Bottom - 26.0);
                        double qT = rect.Top + 44.0;
                        int needed = PdfiumNative.FPDFText_GetBoundedText(textPage, qL, qT, qR, qB, null, 0);
                        if (needed > 1 && needed <= 512)
                        {
                            var tbuf = new ushort[needed];
                            int got = PdfiumNative.FPDFText_GetBoundedText(textPage, qL, qT, qR, qB, tbuf, needed);
                            int len = Math.Min(got, tbuf.Length);
                            while (len > 0 && tbuf[len - 1] == 0) len--;
                            if (len > 0)
                            {
                                var ca = new char[len];
                                for (int k = 0; k < len; k++) ca[k] = (char)tbuf[k];
                                nearby = new string(ca);
                            }
                        }
                    }

                    string finalName = string.IsNullOrWhiteSpace(fName) ? $"Signature_{results.Count + 1}" : fName.Trim();
                    string cleanTip = tooltip.Trim();
                    string roleHint = InferSignerRoleHint(finalName, cleanTip, nearby);
                    results.Add(new UnsignedSigFieldInfo(finalName, pageIndex, rect, cleanTip, roleHint));
                }
                finally { PdfiumNative.FPDFPage_CloseAnnot(annot); }
            }
        }
        finally
        {
            if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
            PdfiumNative.FORM_OnBeforeClosePage(page, hForm);
            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    /// <summary>Lists all unsigned (empty) /FT /Sig signature placeholder fields across the PDF so users can sign directly into them.</summary>
    public static List<UnsignedSigFieldInfo> ListUnsignedSignatureFields(byte[] pdfBytes, string? password)
    {
        var results = new List<UnsignedSigFieldInfo>();
        if (pdfBytes is null || pdfBytes.Length == 0) return results;

        SafeHGlobalBuffer? mem = null;
        IntPtr doc = IntPtr.Zero;
        IntPtr hForm = IntPtr.Zero;
        GCHandle ffiPin = default;
        try
        {
            mem = SafeHGlobalBuffer.FromBytes(pdfBytes);
            int pageCount;
            lock (PdfiumNative.SyncRoot)
            {
                doc = PdfiumNative.FPDF_LoadMemDocument(mem.Pointer, pdfBytes.Length, password);
                if (doc == IntPtr.Zero) return results;

                var ffi = new PdfiumNative.FPDF_FORMFILLINFO { version = 1 };
                ffiPin = GCHandle.Alloc(ffi, GCHandleType.Pinned);
                hForm = PdfiumNative.FPDFDOC_InitFormFillEnvironment(doc, ffiPin.AddrOfPinnedObject());
                if (hForm == IntPtr.Zero) return results;
                pageCount = PdfiumNative.FPDF_GetPageCount(doc);
            }

            // Release SyncRoot between pages so viewport rendering never stalls while scanning large documents
            for (int p = 0; p < pageCount; p++)
            {
                lock (PdfiumNative.SyncRoot)
                {
                    ScanUnsignedSignatureFieldsOnPageLocked(doc, hForm, p, results);
                }
            }
        }
        finally
        {
            lock (PdfiumNative.SyncRoot)
            {
                if (hForm != IntPtr.Zero) PdfiumNative.FPDFDOC_ExitFormFillEnvironment(hForm);
                if (ffiPin.IsAllocated) ffiPin.Free();
                if (doc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(doc);
            }
            mem?.Dispose();
        }
        return results;
    }

    private static string ReadPdfiumUtf16(Func<ushort[]?, uint, uint> getter)
    {
        uint len = getter(null, 0);
        if (len <= 2 || len > 4096) return string.Empty;
        var buf = new ushort[len / 2];
        uint got = getter(buf, len);
        int chars = Math.Min(buf.Length, (int)(got / 2));
        while (chars > 0 && buf[chars - 1] == 0) chars--;
        if (chars <= 0) return string.Empty;
        var ca = new char[chars];
        for (int k = 0; k < chars; k++) ca[k] = (char)buf[k];
        return new string(ca);
    }

    /// <summary>
    /// Infers a concise human-readable signer role (e.g. "Director", "Practising Professional (CA/CS/CMA)", "Company Secretary")
    /// from an unsigned /FT /Sig field's /TU tooltip, /T name, and adjacent MCA / statutory form page text.
    /// </summary>
    internal static string InferSignerRoleHint(string fieldName, string tooltip, string nearbyPageText)
    {
        static string? MatchRole(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string s = Regex.Replace(text, @"\s+", " ").Trim();
            if (Regex.IsMatch(s, @"(?i)\b(practi[cs]ing\s+(?:chartered\s+accountant|ca|cs|cma|company\s+secretary)|certifying\s+professional)\b", RegexOptions.CultureInvariant)) return "Practising Professional (CA/CS/CMA)";
            if (Regex.IsMatch(s, @"(?i)\b(statutory\s+auditor|auditor|chartered\s+accountant|ca\s+sign)\b", RegexOptions.CultureInvariant)) return "Auditor / CA";
            if (Regex.IsMatch(s, @"(?i)\b(company\s+secretary|cs)\b", RegexOptions.CultureInvariant)) return "Company Secretary";
            if (Regex.IsMatch(s, @"(?i)\b(cost\s+accountant|cma)\b", RegexOptions.CultureInvariant)) return "Cost Accountant";
            if (Regex.IsMatch(s, @"(?i)\b(managing\s+director|md)\b", RegexOptions.CultureInvariant)) return "Managing Director";
            if (Regex.IsMatch(s, @"(?i)\b(whole[-\s]?time\s+director|designated\s+partner)\b", RegexOptions.CultureInvariant)) return "Director / Designated Partner";
            if (Regex.IsMatch(s, @"(?i)\b(director|din\s*[:#\-])\b", RegexOptions.CultureInvariant)) return "Director";
            if (Regex.IsMatch(s, @"(?i)\b(authori[sz]ed\s+signatory)\b", RegexOptions.CultureInvariant)) return "Authorized Signatory";
            if (Regex.IsMatch(s, @"(?i)\b(partner)\b", RegexOptions.CultureInvariant)) return "Partner";
            if (Regex.IsMatch(s, @"(?i)\b(assessee|declarant|taxpayer|applicant|client)\b", RegexOptions.CultureInvariant)) return "Assessee / Client";
            if (Regex.IsMatch(s, @"(?i)\b(witness)\b", RegexOptions.CultureInvariant)) return "Witness";
            return null;
        }

        string? roleFromTip = MatchRole(tooltip);
        if (roleFromTip is not null) return roleFromTip;
        if (!string.IsNullOrWhiteSpace(tooltip) && tooltip.Length <= 42)
            return tooltip.Trim();

        string? roleFromName = MatchRole(fieldName.Replace('_', ' ').Replace('.', ' '));
        if (roleFromName is not null) return roleFromName;

        string? roleFromNearby = MatchRole(nearbyPageText);
        if (roleFromNearby is not null) return roleFromNearby;

        string tail = fieldName.Split('.', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? fieldName;
        tail = Regex.Replace(tail, @"\[\d+\]", "").Replace('_', ' ').Trim();
        return string.IsNullOrWhiteSpace(tail) ? fieldName : tail;
    }

    /// <summary>Formats timestamp in standard ISO signature stamp format (e.g. "2026.12.19 20:05:12 +05'30'").</summary>
    internal static string FormatIsoStampDate(DateTimeOffset dt) => WindowsDateTime.FormatStampDateTime(dt);

    /// <summary>Turns an appearance the other way, so that it stands upright on a page that is stored sideways.</summary>
    internal static string UprightMatrix(int turn) => turn switch { 1 => "/Matrix [0 1 -1 0 0 0] ", 2 => "/Matrix [-1 0 0 -1 0 0] ", 3 => "/Matrix [0 -1 1 0 0 0] ", _ => "" };

    /// <summary>A visible signature is never smaller than this, so that it can be read.</summary>
    internal static Size SeenSignatureSize(Size box, bool ownBox) => new(Math.Max(ownBox ? 64.0 : 140.0, box.Width), Math.Max(ownBox ? 24.0 : 48.0, box.Height));

    /// <summary>Letters outside the standard fonts are drawn as a picture.</summary>
    private static bool NeedsPicture(string signerCn, string issuerCn, SignatureOptions opts) =>
        PdfOperations.ContainsNonAscii(signerCn) || PdfOperations.ContainsNonAscii(opts.Reason) || PdfOperations.ContainsNonAscii(opts.Location) || (opts.ShowIssuer && PdfOperations.ContainsNonAscii(issuerCn));

    /// <summary>The visible signature as signing draws it, for previews. The box size is in points.</summary>
    internal static BitmapSource DrawVisibleSignature(double w, double h, string signerCn, string issuerCn, DateTimeOffset time, SignatureOptions opts, double pixelsPerPoint)
    {
        (w, h) = (Math.Max(1, w), Math.Max(1, h));
        (byte[]? picture, int pw, int ph) = NeedsPicture(signerCn, issuerCn, opts) ? TryRenderUnicodeStampFlateRgb(w, h, signerCn, issuerCn, time, opts) : (null, 0, 0);
        string draw = picture is null ? BuildVisibleSigAppearanceStream(w, h, signerCn, issuerCn, time, opts) : $"q\n{Fmt(w)} 0 0 {Fmt(h)} 0 0 cm\n/Im1 Do\nQ\n";
        List<byte[]> parts =
        [
            Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Encoding.ASCII.GetBytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {Fmt(w)} {Fmt(h)}] /Contents 4 0 R /Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >> /F2 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >>{(picture is null ? "" : " /XObject << /Im1 5 0 R >>")} >> >>"),
            Encoding.ASCII.GetBytes($"<< /Length {draw.Length} >>\nstream\n{draw}\nendstream"),
        ];
        if (picture is not null)
            parts.Add([.. Encoding.ASCII.GetBytes($"<< /Type /XObject /Subtype /Image /Width {pw} /Height {ph} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode /Length {picture.Length} >>\nstream\n"), .. picture, .. "\nendstream"u8]);

        using var file = new MemoryStream();
        void Write(string s) => file.Write(Encoding.ASCII.GetBytes(s));
        Write("%PDF-1.7\n");
        var at = new List<long>();
        for (int i = 0; i < parts.Count; i++)
        {
            at.Add(file.Position);
            Write($"{i + 1} 0 obj\n"); file.Write(parts[i]); Write("\nendobj\n");
        }
        long table = file.Position;
        Write($"xref\n0 {parts.Count + 1}\n0000000000 65535 f \n{string.Concat(at.Select(o => $"{o:D10} 00000 n \n"))}trailer << /Size {parts.Count + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF");
        using var engine = PdfEngine.OpenBytes(file.ToArray(), "signature.pdf", "signature.pdf");
        return engine.RenderPage(0, Math.Max(1, (int)Math.Round(w * pixelsPerPoint)), Math.Max(1, (int)Math.Round(h * pixelsPerPoint)), lcdText: false);
    }

    /// <summary>Renders Hindi / Unicode DSC stamp at 300 DPI using the exact same sober two-column ISO-standard layout.</summary>
    private static (byte[]? FlateRgb, int PxW, int PxH) TryRenderUnicodeStampFlateRgb(
        double wPt, double hPt, string signerCn, string issuerCn, DateTimeOffset time, SignatureOptions opts)
    {
        try
        {
            const double dpi = 300.0;
            int pxW = Math.Clamp((int)Math.Round(wPt / 72.0 * dpi), 180, 1400);
            int pxH = Math.Clamp((int)Math.Round(hPt / 72.0 * dpi), 72, 600);
            double scaleX = pxW / Math.Max(1.0, wPt);
            double scaleY = pxH / Math.Max(1.0, hPt);

            string safeCn = string.IsNullOrWhiteSpace(signerCn) ? "Digital Signer" : signerCn.Trim();
            string dateText = FormatIsoStampDate(time);
            var rightLines = new List<string> { $"Digitally signed by {safeCn}" };
            rightLines.AddRange(BuildMetadataLines(dateText, issuerCn, opts));

            var dv = new DrawingVisual();
            using (DrawingContext dc = dv.RenderOpen())
            {
                dc.PushTransform(new ScaleTransform(scaleX, scaleY));
                try
                {
                    var box = new Rect(0.5, 0.5, Math.Max(10.0, wPt - 1.0), Math.Max(10.0, hPt - 1.0));
                    dc.DrawRectangle(Brushes.White, new Pen(new SolidColorBrush(Color.FromRgb(186, 194, 204)), 0.65), box);

                    var boldTf = new Typeface(new FontFamily("Segoe UI, Nirmala UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
                    var regTf = new Typeface(new FontFamily("Segoe UI, Nirmala UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                    var inkPri = new SolidColorBrush(Color.FromRgb(18, 22, 28));
                    var inkSec = new SolidColorBrush(Color.FromRgb(45, 52, 64));

                    double padX = Math.Clamp(wPt * 0.032, 3.5, 7.0);
                    double padY = Math.Clamp(hPt * 0.055, 3.0, 6.5);
                    double availW = Math.Max(12.0, wPt - padX * 2.0);
                    double availH = Math.Max(10.0, hPt - padY * 2.0);
                    const double colGap = 7.5;
                    const double stackGap = 7.5;

                    bool bestStacked = false;
                    double bestScore = -1.0, bestSc = 1.0, bestLeftW = 50.0, bestRightH = 20.0, bestNatW = 140.0, bestNatH = 40.0;
                    FormattedText? bestFtLeft = null;
                    List<FormattedText>? bestRightFts = null;

                    double MinUniWordW(string text, Typeface tf, double size)
                    {
                        double mw = 0.0;
                        foreach (string w in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        {
                            var ft = new FormattedText(w, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, size, inkPri, 1.0);
                            if (ft.WidthIncludingTrailingWhitespace > mw) mw = ft.WidthIncludingTrailingWhitespace;
                        }
                        return mw;
                    }
                    double minUniLeftW = MinUniWordW(safeCn, boldTf, 13.0) + 3.0;
                    double minUniRightW = rightLines.Max(l => MinUniWordW(l, regTf, 8.2)) + 3.0;

                    void EvalUni(bool stacked, double lwCap, double rwCap)
                    {
                        lwCap = Math.Max(lwCap, minUniLeftW);
                        rwCap = Math.Max(rwCap, minUniRightW);
                        var fl = new FormattedText(safeCn, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, boldTf, 13.0, inkPri, 1.0)
                        {
                            MaxTextWidth = lwCap,
                            Trimming = TextTrimming.None
                        };
                        var rfs = rightLines.Select(l => new FormattedText(l, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, regTf, 8.2, inkSec, 1.0)
                        {
                            MaxTextWidth = rwCap,
                            Trimming = TextTrimming.None
                        }).ToList();
                        double lw = Math.Max(42.0, fl.WidthIncludingTrailingWhitespace);
                        double rw = Math.Max(72.0, rfs.Max(f => f.WidthIncludingTrailingWhitespace));
                        double rh = rfs.Sum(f => f.Height + 1.6) - 1.6;
                        double nw = stacked ? Math.Max(lw, rw) : (lw + colGap * 2.0 + rw);
                        double nh = stacked ? (fl.Height + stackGap + rh) : Math.Max(fl.Height, rh);
                        double sc = Math.Min(availW / Math.Max(1.0, nw), availH / Math.Max(1.0, nh));
                        double score = stacked ? sc : sc * 1.06;
                        if (score > bestScore)
                        {
                            bestScore = score; bestStacked = stacked; bestSc = sc;
                            bestLeftW = lw; bestRightH = rh; bestNatW = nw; bestNatH = nh;
                            bestFtLeft = fl; bestRightFts = rfs;
                        }
                    }

                    foreach (var (lc, rc) in new[] { (112.0, 180.0), (86.0, 142.0), (68.0, 112.0) })
                        EvalUni(false, lc, rc);
                    foreach (double scCap in new[] { 185.0, 145.0, 115.0, 92.0 })
                        EvalUni(true, scCap, scCap);

                    double ox = padX + (availW - bestNatW * bestSc) * 0.5;
                    double oy = padY + (availH - bestNatH * bestSc) * 0.5;

                    dc.PushTransform(new TranslateTransform(ox, oy));
                    dc.PushTransform(new ScaleTransform(bestSc, bestSc));
                    try
                    {
                        if (bestStacked)
                        {
                            dc.DrawText(bestFtLeft!, new Point(0, 0));
                            double divY = bestFtLeft!.Height + stackGap * 0.5;
                            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(203, 210, 218)), 0.7), new Point(0, divY), new Point(bestNatW, divY));
                            double ry = bestFtLeft.Height + stackGap;
                            foreach (FormattedText rf in bestRightFts!)
                            {
                                dc.DrawText(rf, new Point(0, ry));
                                ry += rf.Height + 1.6;
                            }
                        }
                        else
                        {
                            dc.DrawText(bestFtLeft!, new Point(0, (bestNatH - bestFtLeft!.Height) * 0.5));
                            double divX = bestLeftW + colGap;
                            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(203, 210, 218)), 0.7), new Point(divX, 1.0), new Point(divX, bestNatH - 1.0));
                            double ry = (bestNatH - bestRightH) * 0.5;
                            foreach (FormattedText rf in bestRightFts!)
                            {
                                dc.DrawText(rf, new Point(divX + colGap, ry));
                                ry += rf.Height + 1.6;
                            }
                        }
                    }
                    finally { dc.Pop(); dc.Pop(); }
                }
                finally { dc.Pop(); }
            }

            var rtb = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();

            int stride = pxW * 4;
            byte[] bgra = new byte[stride * pxH];
            rtb.CopyPixels(bgra, stride, 0);

            byte[] rgb = new byte[pxW * pxH * 3];
            int di = 0;
            for (int i = 0; i < bgra.Length; i += 4)
            {
                rgb[di++] = bgra[i + 2];
                rgb[di++] = bgra[i + 1];
                rgb[di++] = bgra[i];
            }

            return (CompressFlate(rgb), pxW, pxH);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("DSC", "Unicode stamp rasterization fallback", ex.Message);
            return (null, 0, 0);
        }
    }

    private static bool TryUndoPngPredictor(byte[] raw, int rowLen, int bpp, out byte[] output)
    {
        output = [];
        int stride = rowLen + 1;
        if (rowLen <= 0 || raw.Length == 0 || raw.Length % stride != 0) return false;
        int rows = raw.Length / stride;
        output = new byte[rows * rowLen];

        for (int r = 0; r < rows; r++)
        {
            int srcOff = r * stride;
            int dstOff = r * rowLen;
            byte filter = raw[srcOff];
            for (int c = 0; c < rowLen; c++)
            {
                byte x = raw[srcOff + 1 + c];
                byte left = c >= bpp ? output[dstOff + c - bpp] : (byte)0;
                byte up = r > 0 ? output[dstOff - rowLen + c] : (byte)0;
                byte upLeft = (r > 0 && c >= bpp) ? output[dstOff - rowLen + c - bpp] : (byte)0;

                output[dstOff + c] = filter switch
                {
                    0 => x,
                    1 => (byte)((x + left) & 0xFF),
                    2 => (byte)((x + up) & 0xFF),
                    3 => (byte)((x + ((left + up) >> 1)) & 0xFF),
                    4 => (byte)((x + Paeth(left, up, upLeft)) & 0xFF),
                    _ => x
                };
            }
        }
        return true;

        static byte Paeth(byte a, byte b, byte c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c);
        }
    }

    private static void ParseXrefTableEntries(string xrefText, Dictionary<int, long> offsets, HashSet<int> freeObjects)
    {
        string[] lines = xrefText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        int objNum = 0;
        int remaining = 0;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (remaining == 0)
            {
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && int.TryParse(parts[0], out int start) && int.TryParse(parts[1], out int cnt))
                {
                    objNum = start;
                    remaining = cnt;
                }
            }
            else
            {
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && !offsets.ContainsKey(objNum) && !freeObjects.Contains(objNum))
                {
                    if (parts[2] == "n" && long.TryParse(parts[0], out long off))
                        offsets[objNum] = off;
                    else if (parts[2] == "f")
                        freeObjects.Add(objNum);
                }
                objNum++;
                remaining--;
            }
        }
    }

    private static string ReadObjectBody(byte[] pdf, XrefInfo xref, int objNum)
    {
        if (xref.Offsets.TryGetValue(objNum, out long offset) && offset >= 0 && offset < pdf.Length)
        {
            int start = checked((int)offset);
            int objKw = FindAsciiToken(pdf, start, "obj");
            if (objKw < 0) throw new InvalidDataException($"Malformed object {objNum}.");
            int endKw = FindAsciiToken(pdf, objKw + 3, "endobj");
            if (endKw < 0) throw new InvalidDataException($"Unterminated object {objNum}.");
            return Encoding.Latin1.GetString(pdf, objKw + 3, endKw - (objKw + 3)).Trim();
        }

        if (xref.CompressedObjects.TryGetValue(objNum, out var comp))
        {
            Dictionary<int, string> map = LoadObjStmObjects(pdf, xref, comp.ObjStmNum);
            if (map.TryGetValue(objNum, out string? body))
                return body;
        }

        throw new InvalidDataException($"PDF object {objNum} not found in xref.");
    }

    private static Dictionary<int, string> LoadObjStmObjects(byte[] pdf, XrefInfo xref, int objStmNum)
    {
        if (xref.ObjStmCache.TryGetValue(objStmNum, out var cached)) return cached;
        var map = new Dictionary<int, string>();
        xref.ObjStmCache[objStmNum] = map;

        if (!xref.Offsets.TryGetValue(objStmNum, out long offset) || offset < 0 || offset >= pdf.Length)
            return map;

        int start = checked((int)offset);
        int objKw = FindAsciiToken(pdf, start, "obj");
        if (objKw < 0) return map;
        int streamKw = FindAsciiToken(pdf, objKw + 3, "stream");
        if (streamKw < 0) return map;

        string dictPart = Encoding.Latin1.GetString(pdf, objKw + 3, streamKw - (objKw + 3));
        int n = ParseIntAfter(dictPart, "/N");
        int first = ParseIntAfter(dictPart, "/First");
        if (n <= 0 || first <= 0) return map;

        int dataStart = streamKw + 6;
        if (dataStart < pdf.Length && pdf[dataStart] == '\r') dataStart++;
        if (dataStart < pdf.Length && pdf[dataStart] == '\n') dataStart++;
        else return map;

        int lengthHint = ParseIntAfter(dictPart, "/Length");
        int rawLen;
        if (lengthHint > 0 && dataStart + lengthHint <= pdf.Length)
        {
            rawLen = lengthHint;
        }
        else
        {
            int endStream = FindAsciiToken(pdf, dataStart, "endstream");
            if (endStream <= dataStart) return map;
            int dataEnd = endStream;
            if (dataEnd > dataStart && pdf[dataEnd - 1] == '\n') dataEnd--;
            if (dataEnd > dataStart && pdf[dataEnd - 1] == '\r') dataEnd--;
            rawLen = dataEnd - dataStart;
        }
        if (rawLen <= 0) return map;

        byte[] decoded;
        if (dictPart.Contains("/Filter", StringComparison.Ordinal))
        {
            if (!TryDecompressFlateStream(pdf, dataStart, rawLen, dictPart, 16 * 1024 * 1024, out decoded))
                return map;
        }
        else
        {
            decoded = new byte[rawLen];
            Buffer.BlockCopy(pdf, dataStart, decoded, 0, rawLen);
        }

        if (first > decoded.Length) return map;
        string headerStr = Encoding.ASCII.GetString(decoded, 0, first);
        var nums = Regex.Matches(headerStr, @"\d+").Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture)).ToList();
        var pairs = new List<(int ObjId, int RelOff)>();
        for (int i = 0; i + 1 < nums.Count && pairs.Count < n; i += 2)
            pairs.Add((nums[i], nums[i + 1]));

        for (int i = 0; i < pairs.Count; i++)
        {
            int absStart = first + pairs[i].RelOff;
            int absEnd = (i + 1 < pairs.Count) ? first + pairs[i + 1].RelOff : decoded.Length;
            if (absStart >= first && absEnd > absStart && absEnd <= decoded.Length)
                map[pairs[i].ObjId] = Encoding.Latin1.GetString(decoded, absStart, absEnd - absStart).Trim();
        }
        return map;
    }

    private static string BuildUpdatedAcroFormDict(byte[] pdf, XrefInfo xref, string rootBody, string newFieldsArr)
    {
        string baseDict = "<< >>";
        string? raw = ExtractDictValue(rootBody, "/AcroForm");
        if (!string.IsNullOrWhiteSpace(raw))
        {
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("<<", StringComparison.Ordinal))
            {
                baseDict = trimmed;
            }
            else
            {
                Match m = IndirectRefRegex().Match(trimmed);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int objId))
                {
                    try
                    {
                        string resolved = ReadObjectBody(pdf, xref, objId);
                        if (resolved.StartsWith("<<", StringComparison.Ordinal)) baseDict = resolved;
                    }
                    catch (Exception ex) { AppLogger.Warn("DSC", "AcroForm indirect dict resolve fallback", ex.Message); }
                }
            }
        }
        // ISO 32000-2 §12.7.2: strip deprecated /NeedAppearances so Adobe Acrobat never regenerates
        // widget appearances on open and flags a signed document as modified/invalid.
        string cleaned = RemoveDictEntry(baseDict, "/NeedAppearances");
        string withFields = UpsertDictEntry(cleaned, "/Fields", newFieldsArr);
        return UpsertDictEntry(withFields, "/SigFlags", "3");
    }

    private static int TryFindSigObjNumByByteRange(byte[] pdfBytes, int[] byteRange)
    {
        if (byteRange.Length < 2 || byteRange[1] <= 0 || byteRange[1] > pdfBytes.Length) return -1;
        int start = Math.Max(0, byteRange[1] - 600);
        string slice = Encoding.Latin1.GetString(pdfBytes, start, byteRange[1] - start);
        MatchCollection ms = Regex.Matches(slice, @"\b(\d+)\s+\d+\s+obj\b");
        return ms.Count > 0 && int.TryParse(ms[^1].Groups[1].Value, out int id) ? id : -1;
    }

    internal static string FormatPdfTextString(string s)
    {
        if (string.IsNullOrEmpty(s)) return "()";
        if (!PdfOperations.ContainsNonAscii(s))
            return $"({EscapePdfLiteral(s)})";
        byte[] utf16be = Encoding.BigEndianUnicode.GetBytes(s);
        return $"<FEFF{Convert.ToHexString(utf16be)}>";
    }

    internal static string UnescapePdfLiteral(string s)
    {
        if (string.IsNullOrEmpty(s) || !s.Contains('\\')) return s;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char next = s[++i];
                switch (next)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case '(': case ')': case '\\': sb.Append(next); break;
                    case '\r': if (i + 1 < s.Length && s[i + 1] == '\n') i++; break;
                    case '\n': break;
                    case >= '0' and <= '7':
                    {
                        int val = next - '0';
                        for (int k = 0; k < 2 && i + 1 < s.Length && s[i + 1] is >= '0' and <= '7'; k++)
                            val = (val << 3) | (s[++i] - '0');
                        sb.Append((char)(val & 0xFF));
                        break;
                    }
                    default: sb.Append(next); break;
                }
            }
            else
            {
                sb.Append(s[i]);
            }
        }
        return sb.ToString();
    }

    internal static string DecodePdfStringToken(string? rawVal)
    {
        if (string.IsNullOrWhiteSpace(rawVal)) return string.Empty;
        string t = rawVal.Trim();
        if (t.StartsWith('('))
        {
            int end = SkipPdfString(t, 0);
            if (end >= 2 && t[end - 1] == ')')
                return UnescapePdfLiteral(t[1..(end - 1)]);
        }
        if (t.StartsWith('<') && !t.StartsWith("<<", StringComparison.Ordinal))
        {
            int close = t.IndexOf('>');
            if (close > 1)
            {
                string hex = Regex.Replace(t[1..close], @"\s+", "");
                if ((hex.Length & 1) == 1) hex += "0";
                try
                {
                    byte[] bytes = Convert.FromHexString(hex);
                    if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                        return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2).TrimEnd('\0');
                    if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                        return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2).TrimEnd('\0');
                    return Encoding.Latin1.GetString(bytes).TrimEnd('\0');
                }
                catch { /* Malformed string bytes in a signature dictionary: shown as blank. */ return string.Empty; }
            }
        }
        return string.Empty;
    }

    private static bool TryReadSmallDictObjectBody(byte[] pdf, XrefInfo xref, int objNum, int maxLen, out string body)
    {
        body = string.Empty;
        if (!xref.Offsets.TryGetValue(objNum, out long offset) || offset < 0 || offset >= pdf.Length) return false;
        int start = checked((int)offset);
        int objKw = FindAsciiToken(pdf, start, "obj");
        if (objKw < 0 || objKw - start > 48) return false;
        int searchEnd = Math.Min(pdf.Length, objKw + 3 + maxLen);
        int endKw = FindAsciiTokenBounded(pdf, objKw + 3, searchEnd, "endobj");
        if (endKw < 0) return false;
        string raw = Encoding.Latin1.GetString(pdf, objKw + 3, endKw - (objKw + 3)).Trim();
        if (raw.Contains("stream", StringComparison.Ordinal)) return false;
        body = raw;
        return true;
    }

    private static int FindAsciiTokenBounded(byte[] data, int start, int endExclusive, string token)
    {
        byte[] pat = Encoding.ASCII.GetBytes(token);
        int limit = Math.Min(endExclusive, data.Length) - pat.Length;
        for (int i = start; i <= limit; i++)
        {
            bool match = true;
            for (int j = 0; j < pat.Length; j++)
                if (data[i + j] != pat[j]) { match = false; break; }
            if (match) return i;
        }
        return -1;
    }

    private static bool WidgetForSigHasStrictLock(byte[] signedSlice, XrefInfo signedXref, int sigObjId)
    {
        bool CheckBody(string body)
        {
            if (!body.Contains("/Lock", StringComparison.Ordinal) || !body.Contains("/V", StringComparison.Ordinal))
                return false;
            string? vVal = ExtractDictValue(body, "/V");
            return vVal is not null && Regex.IsMatch(vVal, $@"^\s*{sigObjId}\s+0\s+R\b") && ContainsStrictNoChangesLock(body);
        }

        foreach (int objId in signedXref.Offsets.Keys)
        {
            if (TryReadSmallDictObjectBody(signedSlice, signedXref, objId, 16384, out string body) && CheckBody(body))
                return true;
        }
        foreach (int stmId in signedXref.CompressedObjects.Values.Select(v => v.ObjStmNum).Distinct())
        {
            foreach (string body in LoadObjStmObjects(signedSlice, signedXref, stmId).Values)
                if (CheckBody(body)) return true;
        }
        return false;
    }

    private static void CollectLeafPageObjNums(byte[] pdf, XrefInfo xref, int nodeObjNum, List<int> leaves, int depth)
    {
        if (depth > 32) return;
        string body = ReadObjectBody(pdf, xref, nodeObjNum);
        if (Regex.IsMatch(body, @"/Type\s*/Pages\b"))
        {
            var kids = ExtractDirectOrIndirectRefArray(pdf, xref, body, "/Kids");
            foreach (int kid in kids)
                CollectLeafPageObjNums(pdf, xref, kid, leaves, depth + 1);
        }
        else
        {
            leaves.Add(nodeObjNum);
        }
    }

    private static List<int> ExtractDirectOrIndirectRefArray(byte[] pdf, XrefInfo xref, string dictBody, string key)
    {
        var refs = new List<int>();
        string? raw = ExtractDictValue(dictBody, key);
        if (raw is null) return refs;

        string arrText = raw.Trim();
        if (!arrText.StartsWith('['))
        {
            Match m = IndirectRefRegex().Match(arrText);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int arrObj))
                arrText = ReadObjectBody(pdf, xref, arrObj);
        }

        foreach (Match m in IndirectRefRegex().Matches(arrText))
        {
            if (int.TryParse(m.Groups[1].Value, out int id))
                refs.Add(id);
        }
        return refs;
    }

    private static List<int> ExtractRefList(byte[] pdf, XrefInfo xref, string rootBody, string subDictKey, string arrayKey)
    {
        string? raw = ExtractDictValue(rootBody, subDictKey);
        if (raw is null) return [];
        string dictText = raw.Trim();
        if (!dictText.StartsWith("<<", StringComparison.Ordinal))
        {
            Match m = IndirectRefRegex().Match(dictText);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int objId))
                dictText = ReadObjectBody(pdf, xref, objId);
        }
        return ExtractDirectOrIndirectRefArray(pdf, xref, dictText, arrayKey);
    }

    private static string? ExtractDictValue(string dictBody, string key)
    {
        if (!TryLocateTopLevelKeyValue(dictBody, key, out _, out int valStart, out int valEnd))
            return null;
        return dictBody[valStart..valEnd].Trim();
    }

    private static string RemoveDictEntry(string dictBody, string key)
    {
        if (TryLocateTopLevelKeyValue(dictBody, key, out int keyStart, out _, out int valEnd))
            return dictBody[..keyStart] + " " + dictBody[valEnd..];
        return dictBody;
    }

    private static string UpsertDictEntry(string dictBody, string key, string newValue)
    {
        if (TryLocateTopLevelKeyValue(dictBody, key, out int keyStart, out _, out int valEnd))
            return dictBody[..keyStart] + key + " " + newValue + dictBody[valEnd..];

        int closePos = dictBody.LastIndexOf(">>", StringComparison.Ordinal);
        if (closePos < 0) return dictBody;
        return dictBody[..closePos] + $"\n{key} {newValue}\n>>";
    }

    /// <summary>Finds a key at depth 1 (inside the outer << ... >> dictionary) and returns exact value span.</summary>
    private static bool TryLocateTopLevelKeyValue(string body, string key, out int keyStart, out int valStart, out int valEnd)
    {
        keyStart = valStart = valEnd = -1;
        int i = body.IndexOf("<<", StringComparison.Ordinal);
        if (i < 0) return false;

        int dictDepth = 0;
        int arrDepth = 0;
        while (i < body.Length)
        {
            if (body[i] == '(')
            {
                i = SkipPdfString(body, i);
                continue;
            }
            if (body[i] == '<' && (i + 1 >= body.Length || body[i + 1] != '<'))
            {
                int hexEnd = body.IndexOf('>', i + 1);
                i = hexEnd >= 0 ? hexEnd + 1 : body.Length;
                continue;
            }
            if (i + 1 < body.Length && body[i] == '<' && body[i + 1] == '<')
            {
                dictDepth++;
                i += 2;
                continue;
            }
            if (i + 1 < body.Length && body[i] == '>' && body[i + 1] == '>')
            {
                dictDepth--;
                i += 2;
                if (dictDepth <= 0) break;
                continue;
            }
            if (body[i] == '[') { arrDepth++; i++; continue; }
            if (body[i] == ']') { arrDepth = Math.Max(0, arrDepth - 1); i++; continue; }

            if (dictDepth == 1 && arrDepth == 0 && body[i] == '/' &&
                body.AsSpan(i).StartsWith(key, StringComparison.Ordinal) &&
                (i + key.Length == body.Length || IsPdfDelimiterOrWs(body[i + key.Length])))
            {
                keyStart = i;
                int p = i + key.Length;
                while (p < body.Length && char.IsWhiteSpace(body[p])) p++;
                valStart = p;

                int vd = 0, va = 0;
                while (p < body.Length)
                {
                    if (body[p] == '(') { p = SkipPdfString(body, p); continue; }
                    if (body[p] == '<' && (p + 1 >= body.Length || body[p + 1] != '<'))
                    {
                        int hexEnd = body.IndexOf('>', p + 1);
                        p = hexEnd >= 0 ? hexEnd + 1 : body.Length;
                        continue;
                    }
                    if (p + 1 < body.Length && body[p] == '<' && body[p + 1] == '<') { vd++; p += 2; continue; }
                    if (p + 1 < body.Length && body[p] == '>' && body[p + 1] == '>')
                    {
                        if (vd == 0 && va == 0) break;
                        vd--; p += 2; continue;
                    }
                    if (body[p] == '[') { va++; p++; continue; }
                    if (body[p] == ']') { va = Math.Max(0, va - 1); p++; continue; }
                    if (vd == 0 && va == 0 && body[p] == '/' && p > valStart) break;
                    p++;
                }
                valEnd = p;
                return true;
            }
            i++;
        }
        return false;
    }

    private static int SkipPdfString(string s, int start)
    {
        int depth = 0;
        int i = start;
        while (i < s.Length)
        {
            if (s[i] == '\\') { i += 2; continue; }
            if (s[i] == '(') depth++;
            else if (s[i] == ')') { depth--; if (depth == 0) return i + 1; }
            i++;
        }
        return s.Length;
    }

    private static bool IsPdfDelimiterOrWs(char c)
        => char.IsWhiteSpace(c) || c is '/' or '[' or ']' or '(' or ')' or '<' or '>' or '{' or '}' or '%';

    private static int FindAsciiToken(byte[] data, int start, string token)
    {
        byte[] pat = Encoding.ASCII.GetBytes(token);
        for (int i = start; i <= data.Length - pat.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < pat.Length; j++)
            {
                if (data[i + j] != pat[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    private static int ParseIntAfter(string text, string key)
    {
        Match m = Regex.Match(text, Regex.Escape(key) + @"\s+(\d+)(?!\s+\d+\s+R\b)", RegexOptions.None, RegexTimeout);
        return m.Success && int.TryParse(m.Groups[1].Value, out int v) ? v : -1;
    }

    private static int ParseIndirectRefAfter(string text, string key)
    {
        Match m = Regex.Match(text, Regex.Escape(key) + @"\s+(\d+)\s+\d+\s+R");
        return m.Success && int.TryParse(m.Groups[1].Value, out int v) ? v : -1;
    }

    private static string? ParseIndirectRefTokenAfter(string text, string key)
    {
        Match m = Regex.Match(text, Regex.Escape(key) + @"\s+(\d+\s+\d+\s+R)\b");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string? ParseFirstTrailerIdToken(string text)
    {
        Match m = Regex.Match(text, @"/ID\s*\[\s*(<[0-9A-Fa-f\s]+>|\([^)\\]*(?:\\.[^)\\]*)*\))", RegexOptions.None, RegexTimeout);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    /// <summary>
    /// Builds a single, sober, ISO 32000-2 two-column vector appearance stream (/AP /N):
    /// Left: Signer Name (bold) | Hairline divider | Right: Digitally signed by, Date (+timezone), Reason, Location, optional Issuer.
    /// Zero decorative graphics or fake status badges (ISO 32000-2 compliant; uniformly auto-fits any box size with zero clipping).
    /// </summary>
    internal static string BuildVisibleSigAppearanceStream(
        double w,
        double h,
        string cn,
        string issuerCn,
        DateTimeOffset time,
        SignatureOptions opts)
    {
        w = Math.Max(48.0, w);
        h = Math.Max(24.0, h);
        string safeCn = string.IsNullOrWhiteSpace(cn) ? "Digital Signer" : cn.Trim();
        string safeIssuer = string.IsNullOrWhiteSpace(issuerCn) ? "" : issuerCn.Trim();
        string dateText = FormatIsoStampDate(time);

        var sb = new StringBuilder(1100);
        sb.AppendLine("q");
        // Crisp white surface + subtle hairline border
        sb.AppendLine("1 1 1 rg");
        sb.AppendLine($"0.5 0.5 {Fmt(w - 1.0)} {Fmt(h - 1.0)} re f");
        sb.AppendLine("0.73 0.76 0.80 RG 0.65 w");
        sb.AppendLine($"0.5 0.5 {Fmt(w - 1.0)} {Fmt(h - 1.0)} re S");

        const double nameFont = 12.4;
        const double metaFont = 8.0;
        const double nameLead = 14.2;
        const double metaLead = 10.2;
        const double colGap = 7.5;
        const double stackGap = 7.5;

        var rawRight = new List<string> { $"Digitally signed by {safeCn}" };
        rawRight.AddRange(BuildMetadataLines(dateText, safeIssuer, opts));

        double padX = Math.Clamp(w * 0.032, 3.5, 7.0);
        double padY = Math.Clamp(h * 0.055, 3.0, 6.5);
        double availW = Math.Max(12.0, w - padX * 2.0);
        double availH = Math.Max(10.0, h - padY * 2.0);

        // Evaluate Side-by-Side and Stacked wrap candidates and pick the one that maximizes text scale (fills box with 0 clip).
        bool bestStacked = false;
        double bestScore = -1.0;
        List<string> bestLeft = [];
        List<string> bestRight = [];
        double bestLeftW = 50.0, bestLeftH = nameFont, bestRightH = metaFont, bestNatW = 140.0, bestNatH = 40.0;

        void TryCandidate(bool stacked, double leftWrapW, double rightWrapW)
        {
            List<string> ll = WrapPdfLinesNoClip(safeCn, nameFont, leftWrapW, bold: true);
            List<string> rl = ExpandMetadataLinesNoClip(rawRight, metaFont, rightWrapW);
            double lw = Math.Max(42.0, ll.Count > 0 ? ll.Max(l => MeasureHelveticaWidthPt(l, nameFont, bold: true)) : 42.0);
            double rw = Math.Max(72.0, rl.Count > 0 ? rl.Max(l => MeasureHelveticaWidthPt(l, metaFont, bold: false)) : 72.0);
            double lh = ll.Count > 0 ? (ll.Count - 1) * nameLead + nameFont : nameFont;
            double rh = rl.Count > 0 ? (rl.Count - 1) * metaLead + metaFont : metaFont;
            double nw = stacked ? Math.Max(lw, rw) : (lw + colGap * 2.0 + rw);
            double nh = stacked ? (lh + stackGap + rh) : Math.Max(lh, rh);
            double sc = Math.Min(availW / Math.Max(1.0, nw), availH / Math.Max(1.0, nh));
            // Gentle 1.06x tie-break keeps wide standard boxes two-column unless stacked/wrapped yields meaningfully larger text.
            double score = stacked ? sc : sc * 1.06;
            if (score > bestScore)
            {
                bestScore = score;
                bestStacked = stacked;
                bestLeft = ll;
                bestRight = rl;
                bestLeftW = lw;
                bestLeftH = lh;
                bestRightH = rh;
                bestNatW = nw;
                bestNatH = nh;
            }
        }

        foreach (var (lwCap, rwCap) in new[] { (112.0, 180.0), (86.0, 142.0), (68.0, 112.0) })
            TryCandidate(stacked: false, lwCap, rwCap);
        foreach (double sCap in new[] { 185.0, 145.0, 115.0, 92.0 })
            TryCandidate(stacked: true, sCap, sCap);

        var (fitSc, tx, ty) = ComputeUniformInnerFit(w, h, padX, padX, padY, bestNatW, bestNatH);
        sb.AppendLine($"q {Fmt(fitSc)} 0 0 {Fmt(fitSc)} {Fmt(tx)} {Fmt(ty)} cm");

        if (bestStacked)
        {
            // Top block: Signer CN (bold charcoal)
            double nameTopY = bestNatH - nameFont * 0.82;
            sb.AppendLine("BT");
            sb.AppendLine("0.07 0.09 0.11 rg");
            double ly = nameTopY;
            foreach (string nl in bestLeft)
            {
                sb.AppendLine($"/F1 {Fmt(nameFont)} Tf 1 0 0 1 0 {Fmt(ly)} Tm ({EscapePdfLiteral(nl)}) Tj");
                ly -= nameLead;
            }
            sb.AppendLine("ET");

            // Subtle horizontal hairline divider
            double divY = bestRightH + stackGap * 0.5;
            sb.AppendLine("0.80 0.82 0.86 RG 0.65 w");
            sb.AppendLine($"0 {Fmt(divY)} m {Fmt(bestNatW)} {Fmt(divY)} l S");

            // Bottom block: standard signing details
            double metaTopY = bestRightH - metaFont * 0.82;
            sb.AppendLine("BT");
            sb.AppendLine("0.16 0.20 0.25 rg");
            double ry = metaTopY;
            foreach (string ml in bestRight)
            {
                sb.AppendLine($"/F2 {Fmt(metaFont)} Tf 1 0 0 1 0 {Fmt(ry)} Tm ({EscapePdfLiteral(ml)}) Tj");
                ry -= metaLead;
            }
            sb.AppendLine("ET");
        }
        else
        {
            // Left column: Signer CN (bold charcoal)
            double leftTopY = (bestNatH + bestLeftH) * 0.5 - nameFont * 0.82;
            sb.AppendLine("BT");
            sb.AppendLine("0.07 0.09 0.11 rg");
            double ly = leftTopY;
            foreach (string nl in bestLeft)
            {
                sb.AppendLine($"/F1 {Fmt(nameFont)} Tf 1 0 0 1 0 {Fmt(ly)} Tm ({EscapePdfLiteral(nl)}) Tj");
                ly -= nameLead;
            }
            sb.AppendLine("ET");

            // Subtle vertical hairline divider
            double divX = bestLeftW + colGap;
            sb.AppendLine("0.80 0.82 0.86 RG 0.65 w");
            sb.AppendLine($"{Fmt(divX)} 1 m {Fmt(divX)} {Fmt(bestNatH - 1.0)} l S");

            // Right column: standard signing details
            double rightX = divX + colGap;
            double rightTopY = (bestNatH + bestRightH) * 0.5 - metaFont * 0.82;
            sb.AppendLine("BT");
            sb.AppendLine("0.16 0.20 0.25 rg");
            double ry = rightTopY;
            foreach (string ml in bestRight)
            {
                sb.AppendLine($"/F2 {Fmt(metaFont)} Tf 1 0 0 1 {Fmt(rightX)} {Fmt(ry)} Tm ({EscapePdfLiteral(ml)}) Tj");
                ry -= metaLead;
            }
            sb.AppendLine("ET");
        }

        sb.AppendLine("Q");
        sb.AppendLine("Q");
        return sb.ToString();
    }

    internal static List<string> WrapPdfLinesNoClip(string text, double fontSizePt, double maxWidthPt, bool bold)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        if (MeasureHelveticaWidthPt(text, fontSizePt, bold) <= maxWidthPt)
        {
            result.Add(text);
            return result;
        }

        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cur = new StringBuilder();
        foreach (string word in words)
        {
            string cand = cur.Length == 0 ? word : $"{cur} {word}";
            if (cur.Length == 0 || MeasureHelveticaWidthPt(cand, fontSizePt, bold) <= maxWidthPt)
            {
                cur.Clear();
                cur.Append(cand);
            }
            else
            {
                result.Add(cur.ToString());
                cur.Clear();
                cur.Append(word);
            }
        }
        if (cur.Length > 0) result.Add(cur.ToString());
        return result;
    }

    private static List<string> ExpandMetadataLinesNoClip(List<string> rawLines, double fontSizePt, double wrapWidthPt)
    {
        var expanded = new List<string>();
        foreach (string line in rawLines)
            expanded.AddRange(WrapPdfLinesNoClip(line, fontSizePt, wrapWidthPt, bold: false));
        return expanded;
    }

    private static (double Scale, double Tx, double Ty) ComputeUniformInnerFit(double boxW, double boxH, double leftInset, double rightInset, double padY, double natW, double natH)
    {
        double availW = Math.Max(12.0, boxW - leftInset - rightInset);
        double availH = Math.Max(10.0, boxH - padY * 2.0);
        double scale = Math.Min(availW / Math.Max(1.0, natW), availH / Math.Max(1.0, natH));
        double drawW = natW * scale;
        double drawH = natH * scale;
        double tx = leftInset + (availW - drawW) * 0.5;
        double ty = padY + (availH - drawH) * 0.5;
        return (scale, tx, ty);
    }

    private static List<string> BuildMetadataLines(string dateText, string issuerCn, SignatureOptions opts)
    {
        var lines = new List<string>();
        if (opts.ShowDate)
            lines.Add($"Date: {dateText}");
        if (!string.IsNullOrWhiteSpace(opts.Reason))
            lines.Add($"Reason: {opts.Reason.Trim()}");
        if (!string.IsNullOrWhiteSpace(opts.Location))
            lines.Add($"Location: {opts.Location.Trim()}");
        if (opts.ShowIssuer && !string.IsNullOrWhiteSpace(issuerCn))
            lines.Add($"Issuer: {issuerCn}");
        return lines;
    }

    internal static double MeasureHelveticaWidthPt(string text, double fontSizePt, bool bold)
    {
        if (string.IsNullOrEmpty(text)) return 0.0;
        double units = 0.0;
        foreach (char ch in text)
        {
            units += ch switch
            {
                ' ' or '.' or ',' or ':' or ';' or '\'' or '!' or '|' or 'i' or 'l' or 'I' => 0.28,
                'f' or 'j' or 'r' or 't' or '(' or ')' or '-' or '/' => 0.35,
                'W' or 'M' or 'm' or 'w' or '@' => 0.84,
                >= 'A' and <= 'Z' => 0.67,
                >= '0' and <= '9' => 0.56,
                _ => 0.52
            };
        }
        return units * fontSizePt * (bold ? 1.06 : 1.0);
    }

    private static byte[] TrimDerPadding(byte[] raw)
    {
        // ASN.1 SEQUENCE (0x30) definite length parsing so trailing zero-padding never trips SignedCms.Decode.
        if (raw.Length < 4 || raw[0] != 0x30) return raw;
        int lenByte = raw[1];
        int totalDerLen;
        if ((lenByte & 0x80) == 0)
        {
            totalDerLen = 2 + lenByte;
        }
        else
        {
            int numOctets = lenByte & 0x7F;
            if (numOctets <= 0 || numOctets > 4 || 2 + numOctets > raw.Length) return raw;
            int bodyLen = 0;
            for (int i = 0; i < numOctets; i++)
                bodyLen = (bodyLen << 8) | raw[2 + i];
            totalDerLen = 2 + numOctets + bodyLen;
        }
        if (totalDerLen > 0 && totalDerLen <= raw.Length)
            return raw[..totalDerLen];
        return raw;
    }

    private static string ReadAsciiSigProp(IntPtr sig, Func<IntPtr, byte[]?, uint, uint> fn)
    {
        uint len = fn(sig, null, 0);
        if (len <= 1) return string.Empty;
        var buf = new byte[len];
        fn(sig, buf, len);
        return Encoding.ASCII.GetString(buf).TrimEnd('\0');
    }

    private static string ReadUtf16SigProp(IntPtr sig, Func<IntPtr, byte[]?, uint, uint> fn)
    {
        uint len = fn(sig, null, 0);
        if (len <= 2) return string.Empty;
        var buf = new byte[len];
        fn(sig, buf, len);
        return Encoding.Unicode.GetString(buf).TrimEnd('\0');
    }

    private static string FormatPdfDate(DateTimeOffset dt)
    {
        TimeSpan off = dt.Offset;
        char sign = off < TimeSpan.Zero ? '-' : '+';
        off = off.Duration();
        return $"D:{dt:yyyyMMddHHmmss}{sign}{off.Hours:D2}'{off.Minutes:D2}'";
    }

    private static string FormatDisplayPdfDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "(Not recorded)";
        if (raw.StartsWith("D:", StringComparison.Ordinal) && raw.Length >= 16)
        {
            string core = raw[2..16];
            if (DateTime.TryParseExact(core, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
                return WindowsDateTime.FormatDateTimeWithSeconds(dt);
        }
        return raw;
    }

    private static string EscapePdfLiteral(string s)
        => s.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)").Replace("\r", " ").Replace("\n", " ");

    private static bool TryGetStreamDataBounds(string body, int streamRel, out int dataStartRel, out int dataEndRel)
    {
        dataStartRel = streamRel + 6; // right after "stream"
        dataEndRel = 0;
        if (dataStartRel < body.Length && body[dataStartRel] == '\r') dataStartRel++;
        if (dataStartRel < body.Length && body[dataStartRel] == '\n') dataStartRel++;
        else return false;

        int endStreamRel = body.LastIndexOf("endstream", StringComparison.Ordinal);
        if (endStreamRel <= dataStartRel) return false;

        dataEndRel = endStreamRel;
        if (dataEndRel > dataStartRel && body[dataEndRel - 1] == '\n') dataEndRel--;
        if (dataEndRel > dataStartRel && body[dataEndRel - 1] == '\r') dataEndRel--;
        return dataEndRel >= dataStartRel;
    }

    private static void WriteIncrementalXref(
        MemoryStream ms,
        SortedDictionary<int, long> newOffsets,
        XrefInfo xref,
        int newSize,
        int xrefStreamObjNum)
    {
        void WriteAscii(string s)
        {
            // Latin-1 preserves raw bytes 0x00..0xFF 1:1 so existing non-ASCII literal strings in Catalog/Page/Widget/ID never corrupt into '?'
            byte[] b = Encoding.Latin1.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }

        long newXrefPos = ms.Position;
        if (xref.UsesXrefStream && xrefStreamObjNum > 0)
        {
            newOffsets[xrefStreamObjNum] = newXrefPos;
            var indexParts = new List<string>(newOffsets.Count * 2);
            using var xrefData = new MemoryStream(newOffsets.Count * 6);
            foreach ((int objId, long offset) in newOffsets)
            {
                indexParts.Add(objId.ToString(CultureInfo.InvariantCulture));
                indexParts.Add("1");
                xrefData.WriteByte(1); // type 1 = uncompressed in-use object
                ulong offU = checked((ulong)offset);
                xrefData.WriteByte((byte)((offU >> 24) & 0xFF));
                xrefData.WriteByte((byte)((offU >> 16) & 0xFF));
                xrefData.WriteByte((byte)((offU >> 8) & 0xFF));
                xrefData.WriteByte((byte)(offU & 0xFF));
                xrefData.WriteByte(0); // generation 0
            }
            byte[] xrefBytes = xrefData.ToArray();
            string secondIdHex = $"<{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}>";
            string firstIdTok = !string.IsNullOrWhiteSpace(xref.IdFirstToken) ? xref.IdFirstToken : secondIdHex;
            WriteAscii($"{xrefStreamObjNum} 0 obj\n<<\n");
            WriteAscii("/Type /XRef\n");
            WriteAscii($"/Size {newSize}\n");
            WriteAscii($"/Root {xref.RootObjNum} 0 R\n");
            if (!string.IsNullOrWhiteSpace(xref.InfoObjRef))
                WriteAscii($"/Info {xref.InfoObjRef}\n");
            WriteAscii($"/ID [{firstIdTok} {secondIdHex}]\n");
            WriteAscii($"/Prev {xref.LastXrefOffset}\n");
            WriteAscii("/W [1 4 1]\n");
            WriteAscii($"/Index [{string.Join(" ", indexParts)}]\n");
            WriteAscii($"/Length {xrefBytes.Length}\n");
            WriteAscii(">>\nstream\n");
            ms.Write(xrefBytes, 0, xrefBytes.Length);
            WriteAscii("\nendstream\nendobj\nstartxref\n");
            WriteAscii($"{newXrefPos}\n%%EOF\n");
        }
        else
        {
            string secondIdHex = $"<{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}>";
            string firstIdTok = !string.IsNullOrWhiteSpace(xref.IdFirstToken) ? xref.IdFirstToken : secondIdHex;
            WriteAscii("xref\n");
            foreach ((int objId, long offset) in newOffsets)
            {
                WriteAscii($"{objId} 1\n");
                WriteAscii($"{offset:D10} 00000 n \n");
            }
            WriteAscii("trailer\n<<\n");
            WriteAscii($"/Size {newSize}\n");
            WriteAscii($"/Root {xref.RootObjNum} 0 R\n");
            if (!string.IsNullOrWhiteSpace(xref.InfoObjRef))
                WriteAscii($"/Info {xref.InfoObjRef}\n");
            WriteAscii($"/ID [{firstIdTok} {secondIdHex}]\n");
            WriteAscii($"/Prev {xref.LastXrefOffset}\n");
            WriteAscii(">>\nstartxref\n");
            WriteAscii($"{newXrefPos}\n%%EOF\n");
        }
    }

    private static string Fmt(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
