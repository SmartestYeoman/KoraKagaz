using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace KoraKagaz;

public sealed record RedactionRegion(int PageIndex, PdfRect Rect, string Label = "Manual");

public sealed class PiiCandidate
{
    public bool Selected { get; set; } = true;
    public required int PageIndex { get; init; }
    public required string Category { get; init; }
    public required string MatchedText { get; init; }
    public required List<PdfRect> Rects { get; init; }
    public string Source { get; init; } = "Auto-ID";
    public string PageBadge => $"p.{PageIndex + 1}";
    public string DisplayLine => $"Page {PageIndex + 1}  •  [{Category}]  {MatchedText}";
    public override string ToString() => DisplayLine;
}

public sealed record PiiScanOptions(
    bool Pan,
    bool Aadhaar,
    bool Gstin,
    bool Mobile,
    bool Email,
    bool Ifsc,
    bool DinCin,
    IReadOnlyList<string> CustomKeywords,
    bool Tan = true,
    bool BankPassport = true,
    bool AutoOcrScannedPages = true,
    bool ClientNamesAddresses = true,
    bool RedactQrCodes = true);

public sealed record TextPiiMatch(string Category, string MatchedText, int Index, int Length);

public sealed record RedactionAuditFlag(int PageIndex, string Value, string Reason, List<PdfRect> Rects);

/// <summary>A second look at a search: what may be harmless although it was found, and what may be private although it was not.</summary>
public sealed record RedactionAuditReport(List<RedactionAuditFlag> PossiblyHarmless, List<RedactionAuditFlag> PossiblyMissed);

public static partial class PdfRedaction
{
    private const string ValidPanEntityCodes = "ABCFGHLJPT";
    private const string GstAlphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";

    private static readonly HashSet<string> ValidGstStates =
    [
        "01","02","03","04","05","06","07","08","09","10","11","12","13","14","15","16","17","18","19",
        "20","21","22","23","24","25","26","27","28","29","30","31","32","33","34","35","36","37","38",
        "97","99"
    ];

    private static readonly HashSet<string> TanPrefixes =
    [
        "MUM","DEL","BLR","CAL","CHE","HYD","AHM","PNE","JPR","LKN","NGP","BPL","KNP","CHD","KOL",
        "SRT","VDR","IND","PAT","RNC","BBN","GHY","TVM","KOC","CBE","MDU","VIZ","AGR","MRD","DDN",
        "JDH","UDP","KOT","BKN","AJM","GWL","JBL","RPR","NSK","THN","KLP","SLM","TRV","MYS","MNG",
        "HUB","BGL","RTK","FBD","GGN","NOI","GZB","AMR","LDH","JLD","SML","JMU","SRN","SHL","GOA",
        "PDY","PTL","RJK","BRD","BHV","JMN","VLS","GNT","VJA","TPT","WGL","CTK","SMB","RKL","JSR",
        "DNB","GYA","BGP","MZF","KZH","TSR","EKM","KLM","ALP"
    ];

    private static readonly HashSet<string> NameStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "na", "n/a", "none", "nil", "self", "same", "not applicable", "applicable", "yes", "no",
        "assessee", "applicant", "appellant", "taxpayer", "director", "partner", "individual",
        "company", "firm", "huf", "aop", "boi", "trust", "local authority", "india", "state", "central",
        "government of india", "income tax department", "central board of direct taxes",
        "assessment unit", "national faceless assessment centre", "national faceless appeal centre",
        "income tax officer", "assessing officer", "assistant commissioner", "deputy commissioner",
        "joint commissioner", "principal commissioner", "commissioner of income tax",
        "cit", "pcit", "ito", "ao", "gst council", "superintendent", "order", "notice", "annexure",
        "pan", "tan", "din", "gstin", "cin", "urn", "status", "address", "name", "date", "amount",
        "particulars", "description", "remarks", "total", "pin code", "pincode", "state code"
    };

    private static readonly HashSet<string> EntityGenericStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "the", "a", "an", "private", "public", "limited", "charitable", "welfare", "educational",
        "registered", "indian", "foreign", "domestic", "government", "state", "central", "national",
        "assessee", "applicant", "appellant", "company", "firm", "business", "entity", "section",
        "total", "net", "gross", "other", "trading", "manufacturing", "service", "services",
        "financial", "capital", "income", "tax", "gst", "tds", "tcs", "unit", "mutual", "investment"
    };

    // --- Structured Indian Tax, MCA, Banking & Identity Regexes ---

    [GeneratedRegex(@"\b[A-Z]{3}[ABCFGHLJPT][A-Z]\s?[0-9]{4}\s?[A-Z]\b", RegexOptions.Compiled)]
    private static partial Regex PanRegex();

    [GeneratedRegex(@"(?i)(?:\bPAN|पैन)\s*(?:No\.?|Number|संख्या|#)?\s*[:\-]\s*(?<val>[A-Z]{3}\s?[ABCFGHLJPT][A-Z]\s?[0-9]{4}\s?[A-Z])\b", RegexOptions.Compiled)]
    private static partial Regex LabeledPanRegex();

    // OCR-glued PAN like "PAN/TANDUMPM8888Z"
    [GeneratedRegex(@"(?:PAN|TAN)[af]?(?<val>[A-Z]{3}[ABCFGHLJPT][A-Z][0-9]{4}[A-Z])(?![A-Za-z0-9])", RegexOptions.Compiled)]
    private static partial Regex GluedPanRegex();

    [GeneratedRegex(@"\b[2-9][0-9]{3}[\s\-]?[0-9]{4}[\s\-]?[0-9]{4}\b", RegexOptions.Compiled)]
    private static partial Regex AadhaarRegex();

    [GeneratedRegex(@"\b(?:[2-9][Xx*]{3}|[Xx*]{4})[\s\-]?[Xx*]{4}[\s\-]?[0-9]{4}\b", RegexOptions.Compiled)]
    private static partial Regex MaskedAadhaarRegex();

    [GeneratedRegex(@"\b[0-9]{2}\s?[A-Z]{5}\s?[0-9]{4}\s?[A-Z]\s?[1-9A-Z]\s?Z\s?[0-9A-Z]\b", RegexOptions.Compiled)]
    private static partial Regex GstinRegex();

    [GeneratedRegex(@"(?i)\bGSTIN\s*(?:No\.?|Number)?\s*[:#\-]\s*(?<val>[A-Z0-9]{15})\b", RegexOptions.Compiled)]
    private static partial Regex LabeledGstinRegex();

    [GeneratedRegex(@"\b[A-Z]{4}\s?[0-9]{5}\s?[A-Z]\b", RegexOptions.Compiled)]
    private static partial Regex TanRegex();

    [GeneratedRegex(@"(?i)\bTAN\s*(?:No\.?|Number)?\s*[:#\-]\s*(?<val>[A-Z0-9]{10})\b", RegexOptions.Compiled)]
    private static partial Regex LabeledTanRegex();

    [GeneratedRegex(@"(?<!\d)(?:\+91[\s.\-]?[6-9][0-9]{4}[\s.\-]?[0-9]{5}|\b0[6-9][0-9]{9}\b|\b91[\s.\-]?[6-9][0-9]{9}\b|\b0[0-9]{2,4}[\s\-][0-9]{6,8}\b|\b[6-9][0-9]{4}[\s.\-]?[0-9]{5}\b)(?!\d)", RegexOptions.Compiled)]
    private static partial Regex MobileRegex();

    [GeneratedRegex(@"(?i)\b(?:Tel|Phone|Ph|Mob(?:ile)?|Contact|Fax)\.?\s*(?:No\.?|Number)?\s*[:\-]\s*(?<val>\+?[0-9][0-9\s\-()]{8,15}[0-9])\b", RegexOptions.Compiled)]
    private static partial Regex LabeledPhoneRegex();

    // Tolerates OCR spaces around @ and . (govt emails filtered out via IsGovtEmail)
    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+\s*@\s*[A-Za-z0-9.\-]+\s*\.\s*[A-Za-z]{2,}\b", RegexOptions.Compiled)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?i)(?:@|\.)(?:gov|nic)\.in$", RegexOptions.Compiled)]
    private static partial Regex GovtEmailRegex();

    [GeneratedRegex(@"\b[A-Z]{4}0[A-Z0-9]{6}\b", RegexOptions.Compiled)]
    private static partial Regex IfscRegex();

    // ITBA DIN (including OCR 11BA/lTBA slips), truncated ITBA tails (24/1060012624(1)), CPC DIN, CBIC DIN
    [GeneratedRegex(@"\b(?:[I1l][T1]BA\s*/\s*[A-Z0-9_]+\s*/\s*[A-Z0-9_]+\s*/\s*[A-Z0-9_()\-._]+\s*/\s*[0-9]{4}\s*-\s*[0-9]{2}\s*/\s*[0-9]+(?:\([0-9]+\))?|[I1l][T1]BA/[A-Z0-9_]+/[A-Z0-9_()/\-.]{5,48}(?:\([0-9]+\))?)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex ItbaDinRegex();

    [GeneratedRegex(@"(?<!\d)(?:20[0-9]{2}\s*-\s*)?(?:1[0-9]|2[0-9])\s*/\s*[0-9]{10,11}\([0-9]\)", RegexOptions.Compiled)]
    private static partial Regex TruncatedItbaDinRegex();

    [GeneratedRegex(@"(?i)(?:\.{3}\s*|\bDIN\b[^\n]{0,28}?\.{2,3}\s*)(?<val>[0-9]{10}\([0-9]\))", RegexOptions.Compiled)]
    private static partial Regex EllipsisDinRegex();

    [GeneratedRegex(@"\bCPC\s*/\s*[0-9]{4}\s*/\s*[A-Z0-9]{1,4}\s*/\s*[0-9]{6,12}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex CpcDinRegex();

    [GeneratedRegex(@"\bCBIC[\-\s]?(?:DIN[\-\s:]?)?20[1-3][0-9][\-\s]?(?:0[1-9]|1[0-2])[\-\s]?[A-Z0-9/\-]{4,24}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex CbicDinRegex();

    // Standalone 20-digit Income Tax / CPC DIN (YYYYMM + 14 digits) & 20-char CBIC alphanumeric DIN
    [GeneratedRegex(@"\b20(?:1[89]|2[0-9]|3[0-5])(?:0[1-9]|1[0-2])[0-9]{2}[A-Z0-9]{4}[0-9]{8}\b", RegexOptions.Compiled)]
    private static partial Regex NumericDin20Regex();

    // Standalone 18-char ICAI UDIN (YY + 6-digit MRN + 6 uppercase letters + 4 digits)
    [GeneratedRegex(@"\b[1-3][0-9][0-9]{6}[A-Z]{6}[0-9]{4}\b", RegexOptions.Compiled)]
    private static partial Regex UdinRegex();

    // MCA 21-char CIN, 16-char Form 10AC URN, Challan CIN (14 digits + 3-4 letter bank code), Speed Post, UDYAM
    [GeneratedRegex(@"\b[LU][0-9]{5}[A-Z]{2}[0-9]{4}[A-Z]{3}[0-9]{6}\b", RegexOptions.Compiled)]
    private static partial Regex CinRegex();

    [GeneratedRegex(@"\b[A-Z]{5}[0-9]{4}[A-Z][A-Z][0-9]{4}[A-Z0-9]\b", RegexOptions.Compiled)]
    private static partial Regex Form10AcUrnRegex();

    [GeneratedRegex(@"\b[0-9]{14}[A-Z]{3,4}\b", RegexOptions.Compiled)]
    private static partial Regex ChallanCinRegex();

    [GeneratedRegex(@"\b[A-Z]{2}[0-9]{9}IN\b", RegexOptions.Compiled)]
    private static partial Regex SpeedPostRegex();

    [GeneratedRegex(@"\bUDYAM-[A-Z]{2}-[0-9]{2}-[0-9]{7}\b", RegexOptions.Compiled)]
    private static partial Regex UdyamRegex();

    // Unlabeled 15-digit e-Filing Acknowledgement No. ending in valid DDMMYY (2015-2029)
    [GeneratedRegex(@"(?<!\d)(?<val>[0-9]{9}(?:0[1-9]|[12][0-9]|3[01])(?:0[1-9]|1[0-2])(?:1[5-9]|2[0-9]))(?!\d)", RegexOptions.Compiled)]
    private static partial Regex UnlabeledAck15Regex();

    [GeneratedRegex(@"(?i)\b(?:LLPIN|LLP\s+Identification\s+(?:No\.?|Number))\s*[:\-#]?\s*(?<val>[A-Z]{3}[\-\s]?[0-9]{4})\b", RegexOptions.Compiled)]
    private static partial Regex LlpinRegex();

    // Labeled DIN / DPIN / UDIN / URN / ARN / Ack No. (works on same line OR next line!)
    [GeneratedRegex(
        @"(?i)\b(?:Document\s+Identification\s+(?:Number|No\.?)(?:\s*\(\s*DIN\s*\))?|Director\s+Identification\s+(?:Number|No\.?)(?:\s*\(\s*DIN\s*\))?|DIN(?:\s*(?:&|and|\/)\s*(?:Notice|Order|Document|Letter)\s*(?:No\.?|Number))?|DPIN|UDIN|URN|ARN|Receipt\s*(?:No\.?|Number)|Ack(?:nowledg(?:e)?ment)?\s*(?:No\.?|Number))\s*(?:is|bearing)?\s*[:\-#]?\s*(?<val>(?:[I1l][T1]BA|CBIC|CPC)[A-Z0-9_()/\-]{6,48}|[A-Z0-9]{2,}(?:[/\-_][A-Z0-9()]{1,}){2,}|[0-9]{4}\s?[0-9]{4}(?!\d)|[0-9A-Z]{10,24})\b",
        RegexOptions.Compiled)]
    private static partial Regex LabeledDinRefRegex();

    // Banking, UPI, IBAN, Passport, Voter ID, DL, DOB, UAN, EVC, IP, Account IDs
    [GeneratedRegex(@"(?i)\b(?:Bank\s*)?(?:A\/c|Ac|Acct|Account|SB\s*A\/c|CA\s*A\/c|OD\s*A\/c|CC\s*A\/c)(?:\s*\([^)\n]{1,20}\))?\s*(?:No\.?|Number|#)?\s*[:\-]?\s*(?<val>[0-9][0-9\s\-]{7,19}[0-9]|[Xx*]{4,}[\s\-]?[0-9]{4})\b", RegexOptions.Compiled)]
    private static partial Regex BankAccountRegex();

    [GeneratedRegex(@"\b[A-Z]{2}[0-9]{2}(?:[ \t]?[A-Z0-9]{4}){2,7}(?:[ \t]?[A-Z0-9]{1,4})?\b", RegexOptions.Compiled)]
    private static partial Regex IbanRegex();

    [GeneratedRegex(@"(?i)\b[A-Za-z0-9._\-]{2,}@(?:ok\w+|ybl|ibl|axl|upi|paytm|hdfcbank|icici|sbi|axisbank|kotak|apl|fbl|indus|rbl)\b", RegexOptions.Compiled)]
    private static partial Regex UpiRegex();

    [GeneratedRegex(@"(?i)\bPassport\s*(?:No\.?|Number|#)?\s*[:\-]?\s*(?<val>[A-PR-WY][0-9]{7})\b", RegexOptions.Compiled)]
    private static partial Regex PassportRegex();

    [GeneratedRegex(@"(?i)\b(?:Voter(?:\s*ID)?|EPIC)\s*(?:No\.?|Number|#)?\s*[:\-]?\s*(?<val>[A-Z]{3}[0-9]{7})\b", RegexOptions.Compiled)]
    private static partial Regex VoterIdRegex();

    [GeneratedRegex(@"(?i)\b(?:DL|Driving\s+Licen[cs]e)\s*(?:No\.?|Number|#)?\s*[:\-]?\s*(?<val>[A-Z]{2}[\s\-]?[0-9]{2}[\s\-]?(?:[0-9]{11}|[0-9]{4}[\s\-][0-9]{7}))\b", RegexOptions.Compiled)]
    private static partial Regex DrivingLicenseRegex();

    [GeneratedRegex(@"(?i)\b(?:DOB|D\.O\.B\.?|Date\s+of\s+Birth|जन्म\s*(?:तिथि|दिनांक))\s*(?:\([^)\n]{1,16}\))?\s*[:#.\-]?\s*(?<val>[0-9]{1,2}[-/.][0-9]{1,2}[-/.][0-9]{2,4}|[0-9]{1,2}[\s\-](?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)[a-z]*[\s\-][0-9]{2,4})\b", RegexOptions.Compiled)]
    private static partial Regex DobRegex();

    [GeneratedRegex(@"(?i)\bUAN\s*(?:No\.?|Number|#)?\s*[:\-]?\s*(?<val>[0-9]{4}[\s\-]?[0-9]{4}[\s\-]?[0-9]{4})\b", RegexOptions.Compiled)]
    private static partial Regex UanRegex();

    [GeneratedRegex(@"(?i)\b(?:Electronic\s+Verification\s+Code|EVC)\s*(?:No\.?|Number)?\s*[:#.\-]?\s*(?<val>[A-Z0-9]{8,12})\b", RegexOptions.Compiled)]
    private static partial Regex EvcRegex();

    [GeneratedRegex(@"(?i)\bIP\s*Address\s*[:\-]?\s*(?<val>[0-9]{1,3}(?:\.[0-9]{1,3}){3})\b", RegexOptions.Compiled)]
    private static partial Regex IpAddressRegex();

    [GeneratedRegex(@"(?i)\b(?:Customer\s+ID|CIF|Folio|Demat|DP\s*ID|Client\s+ID|Loan\s*(?:Account|A/c))\s*(?:No\.?|Number)?\s*[:#.\-]?\s*(?<val>(?=[A-Z/\-]*[0-9])[A-Z0-9/\-]{6,20})\b", RegexOptions.Compiled)]
    private static partial Regex AccountIdRegex();

    // --- Smart Client Candidate Extraction Regexes (Names, Entities, Addresses) ---

    [GeneratedRegex(@"(?i)\b(?:income[\s\-]*tax|gst|cgst|sgst|igst|cbdt|cbic|itba|itat|high\s+court|supreme\s+court|tribunal|commissioner|assessing\s+officer|faceless|ministry\s+of\s+finance|government\s+of|assessment\s+order|demand\s+notice|show\s+cause|total\s+income|returned\s+income|assessed\s+income|computation|annexure|section\s+\d+|act,\s*(?:19|20)\d\d|department|directorate|state\s+bank|reserve\s+bank|bank\s+of\s+\w+|aaya?kar\s+bhaw?an|municipal|nagar\s+nigam|central\s+processing)\b", RegexOptions.Compiled)]
    private static partial Regex PublicOrLegalNoiseRegex();

    [GeneratedRegex(@"(?i)(?:₹|\b(?:rs\.?|inr|rupees?|amount|demand|addition|disallowance|penalty|interest|turnover|total\s+income|balance|payable|refund)\b)", RegexOptions.Compiled)]
    private static partial Regex CurrencyContextRegex();

    [GeneratedRegex(@"(?i)\b(?:vs?\.?|versus)\b", RegexOptions.Compiled)]
    private static partial Regex CaseCitationRegex();

    [GeneratedRegex(@"(?i)\b(?:Name\s+of\s+(?:the\s+)?(?:Assessee|Applicant|Appellant|Taxpayer|Deductee|Client|Party|Proprietor|Partner|Director|Trustee|Noticee|Beneficiary|Account\s+Holder)|(?:Assessee|Applicant|Appellant|Client|Taxpayer|Noticee|Proprietor)\s*(?:'s)?\s*Name|(?:Assessee|Applicant|Appellant|Client|Taxpayer|Noticee|Proprietor)\s*[:\-])\s*[:\-]?\s*(?<val>[^\n\r,;]{3,75})", RegexOptions.Compiled)]
    private static partial Regex CandidateAssesseeLabelRegex();

    [GeneratedRegex(@"(?i)\b(?:Name\s+of\s+(?:the\s+)?(?:Company|Firm|HUF|Trust|Society|Institution|Entity|Business|Enterprise)|(?:Company|Firm|Entity|Trust|Legal|Trade|Business)\s+Name)\s*[:\-]\s*(?<val>[^\n\r,;]{3,85})", RegexOptions.Compiled)]
    private static partial Regex CandidateEntityLabelRegex();

    [GeneratedRegex(@"(?im)^[ \t]*(?:To|From)[ \t]*[,:]?[ \t]*\n(?:[ \t]*\n)?[ \t]*(?<val>[^\n]{3,80})", RegexOptions.Compiled)]
    private static partial Regex CandidateToBlockRegex();

    [GeneratedRegex(@"(?i)\b(?:(?:Sh|Smt|Mr|Mrs|Ms|Dr)\.[ \t]*|(?:Shri|Smt|Sri|Kumari|Mr|Mrs|Ms|Dr)[ \t]+)(?<val>(?:[A-Z][a-z]+|[A-Z]{2,})(?:[ \t]+(?:[A-Z][a-z]+|[A-Z]{2,}|[A-Z]\.)){1,3})", RegexOptions.Compiled)]
    private static partial Regex CandidateHonorificRegex();

    [GeneratedRegex(@"(?i)\b(?:[SDWC]/o|son\s+of|daughter\s+of|wife\s+of)\.?[ \t:]*((?:Shri|Smt|Mr|Mrs|Late)\.?\s+)?(?<val>[A-Z][A-Za-z. ]{2,50})(?=[,\n\r(]|$)", RegexOptions.Compiled)]
    private static partial Regex CandidateRelativeRegex();

    [GeneratedRegex(@"(?i)\bI[ \t]*,[ \t]*(?:(?:Shri|Smt|Mr|Mrs|Ms)\.?\s+)?(?<val>[A-Z][A-Za-z. ]{3,50})[ \t]*,?[ \t]*(?:son\s*/\s*daughter|son|daughter|wife|[SDWC]/o)\s+of\b", RegexOptions.Compiled)]
    private static partial Regex CandidateDeclarantRegex();

    [GeneratedRegex(@"(?i)(?<!Email\s)(?<!E-mail\s)(?<!IP\s)\b(?:Registered\s+Office|Office\s+Address|Residential\s+Address|Communication\s+Address|Address\s+of\s+(?:the\s+)?(?:Assessee|Applicant|Appellant|Employee|Noticee|Deductee)|R/o|Residing\s+at|Address)\s*[:\-]\s*(?<val>[^\n\r]{8,125})", RegexOptions.Compiled)]
    private static partial Regex CandidateAddressLabelRegex();

    [GeneratedRegex(@"(?im)^[ \t]*(?<val>(?:Flat|Plot|House|Door|H\.?)\s*No\.?,?[ \t]*[A-Z0-9][^\n]{5,115})", RegexOptions.Compiled)]
    private static partial Regex CandidateFlatAddressRegex();

    // Hindi / Devanagari labeled names & addresses (e-stamps, land deeds, bilingual tax/court notices)
    [GeneratedRegex(@"(?:करदाता[ \t]+का[ \t]+नाम|आवेदक[ \t]+का[ \t]+नाम|अपीलार्थी[ \t]+का[ \t]+नाम|निर्धारिती[ \t]+का[ \t]+नाम|पिता[ \t]+का[ \t]+नाम|पति[ \t]+का[ \t]+नाम|कंपनी[ \t]+का[ \t]+नाम|नाम|श्री|श्रीमती|सुश्री)[ \t]*[:\-]?[ \t]*(?<val>[\u0900-\u097F A-Za-z\.]{4,70})")]
    private static partial Regex HindiNameLabelRegex();

    [GeneratedRegex(@"(?:स्थायी[ \t]+पता|निवास[ \t]+पता|कार्यालय[ \t]+पता|पूरा[ \t]+पता|पता)[ \t]*[:\-][ \t]*(?<val>[^\n\r]{8,125})")]
    private static partial Regex HindiAddressLabelRegex();

    [GeneratedRegex(@"\b(?<val>(?:[A-Z][A-Za-z0-9.'\-]*)(?:[ \t]+(?:&[ \t]+|of[ \t]+)?[A-Z][A-Za-z0-9.'\-]*){0,5}[ \t]+(?:Pvt\.?[ \t]*Ltd\.?|Private[ \t]+Limited|Limited|Ltd\.?|LLP|\(\s*HUF\s*\)|&\s*(?:Co\.?|Sons|Brothers|Associates)|Enterprises|Industries|Traders|Jewellers|Builders|Developers|Capital|Finance|Trust|Foundation|Samiti|Sansthan))\b", RegexOptions.Compiled)]
    private static partial Regex CandidateLegalEntityRegex();

    [GeneratedRegex(@"(?i)\b(?:Rs\.?|INR|AY|FY|u/s|Section|Income\s*Tax\s*Officer|ITO|DCIT|ACIT|CIT|PCIT|AO|Assessing\s*Officer|Standing\s*Counsel|Hon|Justice|PAN|TAN|GSTIN|DIN)\b", RegexOptions.Compiled)]
    private static partial Regex CandidateNoiseTokenRegex();

    [GeneratedRegex(@"(?<!\d)[1-9][0-9]{5}(?!\d)", RegexOptions.Compiled)]
    private static partial Regex Pin6Regex();

    [GeneratedRegex(@"(?i)\b(?:Challan|BSR|Ack(?:nowledg(?:e)?ment)?|Receipt|Invoice|Bill|Voucher|Cheque|UTR|Ref(?:erence)?|Policy|SRN|ARN)\b[^\n]{0,20}[:#\-\s]\s*$", RegexOptions.Compiled)]
    private static partial Regex NonPhoneLabelRegex();

    [GeneratedRegex(@"(?i)(?:[₹$€£]|\b(?:Rs\.?|INR))\s*$", RegexOptions.Compiled)]
    private static partial Regex CurrencyPrefixRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z0-9]{9,10}(?![A-Za-z0-9])", RegexOptions.Compiled)]
    private static partial Regex FuzzyAlnumTokenRegex();

    [GeneratedRegex(@"\b(?<p1>[A-Z]{4}[0-9]{1,2})\s+(?<p2>[0-9]{3,4}[A-Z])\b", RegexOptions.Compiled)]
    private static partial Regex WrappedTanRegex();

    [GeneratedRegex(@"(?<!\d)[0-9]{9,18}(?!\d)", RegexOptions.Compiled)]
    private static partial Regex BankAcctDigitsRegex();

    // Verhoeff checksum tables for strict 12-digit ID validation
    private static readonly int[,] VerhoeffD =
    {
        {0,1,2,3,4,5,6,7,8,9},{1,2,3,4,0,6,7,8,9,5},{2,3,4,0,1,7,8,9,5,6},{3,4,0,1,2,8,9,5,6,7},{4,0,1,2,3,9,5,6,7,8},
        {5,9,8,7,6,0,4,3,2,1},{6,5,9,8,7,1,0,4,3,2},{7,6,5,9,8,2,1,0,4,3},{8,7,6,5,9,3,2,1,0,4},{9,8,7,6,5,4,3,2,1,0}
    };
    private static readonly int[,] VerhoeffP =
    {
        {0,1,2,3,4,5,6,7,8,9},{1,5,7,6,2,8,3,0,9,4},{5,8,0,3,7,9,6,1,4,2},{8,9,1,6,0,4,3,5,2,7},
        {9,4,5,3,1,2,6,8,7,0},{4,2,8,6,5,7,3,9,0,1},{2,7,9,3,8,0,6,4,1,5},{7,0,4,6,9,1,3,2,5,8}
    };

    // --- Public Validators ---

    public static bool IsValidAadhaar(string candidate)
    {
        Span<int> digits = stackalloc int[12];
        int n = 0;
        foreach (char ch in candidate)
        {
            char asc = MapDevanagariDigit(ch);
            if (char.IsDigit(asc))
            {
                if (n >= 12) return false;
                digits[n++] = asc - '0';
            }
        }
        if (n != 12 || digits[0] < 2) return false;

        int c = 0;
        for (int i = 0; i < 12; i++)
            c = VerhoeffD[c, VerhoeffP[i % 8, digits[11 - i]]];
        return c == 0;
    }

    public static bool IsValidPan(string candidate)
    {
        string compact = StripWhitespace(candidate).ToUpperInvariant();
        if (compact.Length != 10) return false;
        for (int i = 0; i < 5; i++) if (compact[i] is < 'A' or > 'Z') return false;
        if (!ValidPanEntityCodes.Contains(compact[3])) return false;
        for (int i = 5; i < 9; i++) if (compact[i] is < '0' or > '9') return false;
        return compact[9] is >= 'A' and <= 'Z';
    }

    public static bool IsValidGstin(string candidate)
    {
        string s = StripWhitespace(candidate).ToUpperInvariant();
        if (s.Length != 15 || !ValidGstStates.Contains(s[..2]) || s[13] != 'Z') return false;
        if (!IsValidPan(s.Substring(2, 10))) return false;
        int total = 0;
        for (int i = 0; i < 14; i++)
        {
            int idx = GstAlphabet.IndexOf(s[i]);
            if (idx < 0) return false;
            int prod = idx * (i % 2 == 0 ? 1 : 2);
            total += (prod / 36) + (prod % 36);
        }
        char expected = GstAlphabet[(36 - (total % 36)) % 36];
        return s[14] == expected;
    }

    public static bool IsValidIban(string candidate)
    {
        string s = StripWhitespace(candidate).ToUpperInvariant();
        if (s.Length is < 15 or > 34) return false;
        if (s[0] is < 'A' or > 'Z' || s[1] is < 'A' or > 'Z' || !char.IsDigit(s[2]) || !char.IsDigit(s[3])) return false;
        string rearranged = s[4..] + s[..4];
        int mod = 0;
        foreach (char ch in rearranged)
        {
            if (char.IsDigit(ch))
            {
                mod = (mod * 10 + (ch - '0')) % 97;
            }
            else if (ch is >= 'A' and <= 'Z')
            {
                int val = ch - 'A' + 10;
                mod = (mod * 100 + val) % 97;
            }
            else return false;
        }
        return mod == 1;
    }

    public static bool IsGovtEmail(string email)
        => GovtEmailRegex().IsMatch(StripWhitespace(email));

    public static bool IsValidDinValue(string candidate)
    {
        string s = candidate.Trim();
        if (s.Length < 8) return false;
        if (Regex.IsMatch(s, @"^\d{1,2}[-/.]\d{1,2}[-/.]\d{2,4}$")) return false;
        int digits = 0;
        foreach (char c in s) if (char.IsDigit(c)) digits++;
        return digits >= 4;
    }

    public static bool IsValidBankAccount(string candidate)
    {
        if (candidate.Contains('X', StringComparison.OrdinalIgnoreCase) || candidate.Contains('*'))
            return true;
        int digits = 0;
        foreach (char c in candidate) if (char.IsDigit(c)) digits++;
        return digits is >= 9 and <= 18;
    }

    private static char MapDevanagariDigit(char c)
        => OcrRedactionBridge.NormalizeUnicodeDigit(c);

    private static string StripWhitespace(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) if (!char.IsWhiteSpace(c)) sb.Append(MapDevanagariDigit(c));
        return sb.ToString();
    }

    private static string DigitsOnly(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            char m = MapDevanagariDigit(c);
            if (char.IsDigit(m)) sb.Append(m);
        }
        return sb.ToString();
    }

    private sealed record TextStream(string Text, int[] StartIndices, int[] EndIndices);

    private sealed record DiscoveredCandidate(string Value, string Category, string Source, bool Preselect);

    // --- Public Scanning APIs ---

    public static List<PiiCandidate> ScanForPii(PdfEngine engine, PiiScanOptions options, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var results = new List<PiiCandidate>();
        var pageLayouts = new Dictionary<int, PageTextLayout>();
        var pageStreams = new Dictionary<int, (TextStream Space, TextStream Bridge)>();
        var besides = new Besides(engine);

        for (int p = 0; p < engine.PageCount; p++)
        {
            ct.ThrowIfCancellationRequested();
            PageTextLayout layout = besides.With(p, engine.GetTextLayout(p));
            if (layout.CharCount == 0) continue;
            pageLayouts[p] = layout;
            var space = BuildNormalizedDigitalStream(layout, bridgeLineWraps: false);
            var bridge = BuildNormalizedDigitalStream(layout, bridgeLineWraps: true);
            pageStreams[p] = (space, bridge);
            ScanDigitalPage(p, layout, space, bridge, options, results);
        }

        RunCrossPagePropagations(pageLayouts, pageStreams, options, results);
        AppLogger.Action("Redact", $"PII scan completed across {engine.PageCount} page(s): {results.Count} match(es) in {sw.ElapsedMilliseconds}ms");
        return results;
    }

    public static async Task<(List<PiiCandidate> Candidates, int ScannedPagesOcrd)> ScanForPiiAsync(
        PdfEngine engine,
        PiiScanOptions options,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        IList<int>? failedOcrPages = null)
    {
        var sw = Stopwatch.StartNew();
        var results = new List<PiiCandidate>();
        var pageLayouts = new Dictionary<int, PageTextLayout>();
        var pageStreams = new Dictionary<int, (TextStream Space, TextStream Bridge)>();
        var besides = new Besides(engine);
        var ocrPages = new Dictionary<int, (PdfPageSize Size, OcrPageResult Ocr, PageCoordMap CoordMap)>();
        int ocrdPages = 0;

        for (int p = 0; p < engine.PageCount; p++)
        {
            ct.ThrowIfCancellationRequested();
            if (engine.PageCount > 4)
                progress?.Report($"Scanning page {p + 1} / {engine.PageCount}...");

            PageTextLayout layout = await Task.Run(() => engine.GetTextLayout(p), ct).ConfigureAwait(false);
            if (layout.CharCount >= 15)
            {
                await Task.Run(() =>
                {
                    PageTextLayout all = besides.With(p, layout);
                    pageLayouts[p] = all;
                    var space = BuildNormalizedDigitalStream(all, bridgeLineWraps: false);
                    var bridge = BuildNormalizedDigitalStream(all, bridgeLineWraps: true);
                    pageStreams[p] = (space, bridge);
                    ScanDigitalPage(p, all, space, bridge, options, results);
                }, ct).ConfigureAwait(false);

                // Hybrid & broken-font page support: check text quality first; if font encoding/CMap is garbled,
                // escalate to full-page OCR so zero PII leaks through unreadable digital text layers!
                if (options.AutoOcrScannedPages)
                {
                    try
                    {
                        TextQualityReport quality = await TrueText.JudgeAsync(engine, p, pageStreams[p].Space.Text, ct).ConfigureAwait(false);
                        if (DocumentOcrIndexService.TryGetPage(engine.ContentHash, p, PdfOcrService.DefaultLanguageTag, out IndexedOcrPage? cachedHyb) && cachedHyb is not null &&
                            (!quality.NeedsOcrFallback || (!cachedHyb.IsDigitalOnly && !cachedHyb.IsHybrid)))
                        {
                            if (!cachedHyb.IsDigitalOnly && cachedHyb.Ocr.Words.Count > 0)
                            {
                                ocrdPages++;
                                PageCoordMap hybridMap = engine.GetPageCoordMap(p, cachedHyb.Ocr.ImageWidth, cachedHyb.Ocr.ImageHeight, 0);
                                ScanOcrPage(p, engine.PageSizes[p], cachedHyb.Ocr, options, results, hybridMap, cachedHyb.Bridge);
                                ocrPages[p] = (engine.PageSizes[p], cachedHyb.Ocr, hybridMap);
                            }
                        }
                        else if (quality.NeedsOcrFallback)
                        {
                            progress?.Report($"OCR rescue on garbled/broken-font page {p + 1} / {engine.PageCount}...");
                            var ocrSw = Stopwatch.StartNew();
                            OcrPageResult rescueOcr = await PdfOcrService.RecognizePageAsync(engine, p, languageTag: null, dpi: 300, ct: ct).ConfigureAwait(false);
                            PageCoordMap rescueMap = engine.GetPageCoordMap(p, rescueOcr.ImageWidth, rescueOcr.ImageHeight, 0);
                            OcrBridgeDocument rescueBridge = OcrRedactionBridge.Build(rescueOcr, engine.PageSizes[p], rescueMap);
                            DocumentOcrIndexService.StorePage(engine.ContentHash, PdfOcrService.DefaultLanguageTag,
                                new IndexedOcrPage(p, rescueOcr, rescueBridge, engine.PageSizes[p], IsHybrid: false, IsDigitalOnly: false, ocrSw.ElapsedMilliseconds, DateTime.UtcNow));
                            if (rescueOcr.Words.Count > 0)
                            {
                                ocrdPages++;
                                ScanOcrPage(p, engine.PageSizes[p], rescueOcr, options, results, rescueMap, rescueBridge);
                                ocrPages[p] = (engine.PageSizes[p], rescueOcr, rescueMap);
                                AppLogger.Action("Redact", $"Broken-font OCR rescue on page {p + 1} ({quality.Reason}): {rescueOcr.Words.Count} words scanned");
                            }
                        }
                        else
                        {
                            List<PdfRect> untextedImgs = await Task.Run(() => PdfOcrService.FindUntextedImageRegions(engine, p, layout), ct).ConfigureAwait(false);
                            if (untextedImgs.Count > 0)
                            {
                                progress?.Report($"OCR {Words.N(untextedImgs.Count, "embedded scan")} on page {p + 1} / {engine.PageCount}...");
                                var ocrSw = Stopwatch.StartNew();
                                OcrPageResult hybridOcr = await PdfOcrService.RecognizeImageRegionsAsync(engine, p, untextedImgs, languageTag: null, dpi: 300, ct: ct).ConfigureAwait(false);
                                PageCoordMap hybridMap = engine.GetPageCoordMap(p, hybridOcr.ImageWidth, hybridOcr.ImageHeight, 0);
                                OcrBridgeDocument hybridBridge = OcrRedactionBridge.Build(hybridOcr, engine.PageSizes[p], hybridMap);
                                DocumentOcrIndexService.StorePage(engine.ContentHash, PdfOcrService.DefaultLanguageTag,
                                    new IndexedOcrPage(p, hybridOcr, hybridBridge, engine.PageSizes[p], IsHybrid: true, IsDigitalOnly: false, ocrSw.ElapsedMilliseconds, DateTime.UtcNow));
                                if (hybridOcr.Words.Count > 0)
                                {
                                    ocrdPages++;
                                    ScanOcrPage(p, engine.PageSizes[p], hybridOcr, options, results, hybridMap, hybridBridge);
                                    ocrPages[p] = (engine.PageSizes[p], hybridOcr, hybridMap);
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("Redact", $"Hybrid/broken-font OCR failed on page {p + 1}", ex.Message);
                        if (failedOcrPages is not null && !failedOcrPages.Contains(p + 1)) failedOcrPages.Add(p + 1);
                    }
                }
            }
            else if (options.AutoOcrScannedPages)
            {
                try
                {
                    OcrPageResult ocr;
                    OcrBridgeDocument bridge;
                    PageCoordMap ocrMap;
                    if (DocumentOcrIndexService.TryGetPage(engine.ContentHash, p, PdfOcrService.DefaultLanguageTag, out IndexedOcrPage? cachedScan) &&
                        cachedScan is not null && !cachedScan.IsDigitalOnly)
                    {
                        ocr = cachedScan.Ocr;
                        ocrMap = engine.GetPageCoordMap(p, ocr.ImageWidth, ocr.ImageHeight, 0);
                        bridge = cachedScan.Bridge;
                    }
                    else
                    {
                        progress?.Report($"Running offline OCR on scanned page {p + 1} / {engine.PageCount}...");
                        var ocrSw = Stopwatch.StartNew();
                        ocr = await PdfOcrService.RecognizePageAsync(engine, p, languageTag: null, dpi: 300, ct: ct).ConfigureAwait(false);
                        ocrMap = engine.GetPageCoordMap(p, ocr.ImageWidth, ocr.ImageHeight, 0);
                        bridge = OcrRedactionBridge.Build(ocr, engine.PageSizes[p], ocrMap);
                        DocumentOcrIndexService.StorePage(engine.ContentHash, PdfOcrService.DefaultLanguageTag,
                            new IndexedOcrPage(p, ocr, bridge, engine.PageSizes[p], IsHybrid: false, IsDigitalOnly: false, ocrSw.ElapsedMilliseconds, DateTime.UtcNow));
                    }
                    if (ocr.Words.Count > 0)
                    {
                        ocrdPages++;
                        ScanOcrPage(p, engine.PageSizes[p], ocr, options, results, ocrMap, bridge);
                        ocrPages[p] = (engine.PageSizes[p], ocr, ocrMap);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLogger.Warn("Redact", $"Auto-OCR failed on page {p + 1}", ex.Message);
                    if (failedOcrPages is not null && !failedOcrPages.Contains(p + 1)) failedOcrPages.Add(p + 1);
                }
            }

            // What is typed is read as it is written, however little it is and whatever reading the picture gave: on a scan that is a number typed on it, or the fields that lie over it
            if (layout.CharCount < 15 && (layout.CharCount > 0 || besides.On(p)))
            {
                PageTextLayout all = besides.With(p, layout);
                pageLayouts[p] = all;
                pageStreams[p] = (BuildNormalizedDigitalStream(all, bridgeLineWraps: false), BuildNormalizedDigitalStream(all, bridgeLineWraps: true));
                ScanDigitalPage(p, all, pageStreams[p].Space, pageStreams[p].Bridge, options, results);
            }

            if (options.RedactQrCodes)
            {
                try
                {
                    PdfPageSize psz = engine.PageSizes[p];
                    List<PdfRect> qrRects = await Task.Run(() =>
                    {
                        double scale = Math.Min(180.0 / 72.0, 1800.0 / Math.Max(1.0, Math.Max(psz.WidthPt, psz.HeightPt)));
                        int rw = Math.Clamp((int)Math.Round(psz.WidthPt * scale), 64, 1800);
                        int rh = Math.Clamp((int)Math.Round(psz.HeightPt * scale), 64, 1800);
                        BitmapSource bmp = engine.RenderPage(p, rw, rh, rotationSteps: 0, dpi: 180, forPrint: false, lcdText: false);
                        PageCoordMap qrMap = engine.GetPageCoordMap(p, rw, rh, 0);
                        return DetectQrCodeRects(bmp, psz.WidthPt, psz.HeightPt, qrMap);
                    }, ct).ConfigureAwait(false);

                    for (int qi = 0; qi < qrRects.Count; qi++)
                    {
                        results.Add(new PiiCandidate
                        {
                            Selected = true,
                            PageIndex = p,
                            Category = "QR Code",
                            MatchedText = $"QR Code #{qi + 1}",
                            Rects = [qrRects[qi]],
                            Source = "Auto-QR"
                        });
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLogger.Warn("Redact", $"Page {p + 1} could not be searched for QR codes", ex.Message);
                    if (failedOcrPages is not null && !failedOcrPages.Contains(p + 1)) failedOcrPages.Add(p + 1);
                }
            }
        }

        await Task.Run(() => RunCrossPagePropagations(pageLayouts, pageStreams, options, results, ocrPages), ct).ConfigureAwait(false);
        AppLogger.Action("Redact", $"Async PII scan across {engine.PageCount} page(s) ({ocrdPages} OCR'd): {results.Count} match(es) in {sw.ElapsedMilliseconds}ms");
        return (results, ocrdPages);
    }

    // --- Core Digital & OCR Page Scanners ---

    private static void ScanDigitalPage(
        int pageIndex,
        PageTextLayout layout,
        TextStream spaceStream,
        TextStream bridgedStream,
        PiiScanOptions options,
        List<PiiCandidate> output)
    {
        var pageHits = new List<PiiCandidate>();

        void RunPattern(string category, Regex rx, TextStream stream, Func<string, bool>? validator = null, bool useValGroup = false, bool preselect = true, string source = "Auto-ID")
        {
            foreach (Match m in rx.Matches(stream.Text))
            {
                if (!m.Success) continue;
                Group g = (useValGroup && m.Groups["val"].Success) ? m.Groups["val"] : m;
                if (g.Length <= 0) continue;
                string val = g.Value.Trim();
                if (string.IsNullOrEmpty(val)) continue;
                if (category is "ITBA DIN" or "CPC DIN")
                    val = StripWhitespace(val);
                if (validator is not null && !validator(val)) continue;

                // Phone & Ack context guards: skip currency amounts and challan/invoice IDs
                if (category is "Mobile" or "Ack No.")
                {
                    int preStart = Math.Max(0, g.Index - 28);
                    string pre = stream.Text[preStart..g.Index];
                    if (CurrencyPrefixRegex().IsMatch(pre)) continue;
                    if (category == "Mobile" && NonPhoneLabelRegex().IsMatch(pre)) continue;
                }

                int startChar = stream.StartIndices[g.Index];
                int endChar = stream.EndIndices[g.Index + g.Length - 1];
                if (startChar < 0 || endChar < startChar) continue;

                List<PdfRect> rects = layout.BuildMergedSelectionRects(startChar, endChar);
                if (rects.Count > 0)
                {
                    pageHits.Add(new PiiCandidate
                    {
                        Selected = preselect,
                        PageIndex = pageIndex,
                        Category = category,
                        MatchedText = val,
                        Rects = rects,
                        Source = source
                    });
                }
            }
        }

        // Order: longest / most specific first so overlap dedup keeps GSTIN over inner PAN, full ITBA DIN over fragments
        if (options.Gstin)
        {
            RunPattern("GSTIN", GstinRegex(), spaceStream, IsValidGstin);
            RunPattern("GSTIN", GstinRegex(), bridgedStream, IsValidGstin);
            RunPattern("GSTIN", LabeledGstinRegex(), spaceStream, v => v.Count(char.IsDigit) >= 5, useValGroup: true);
        }
        if (options.DinCin)
        {
            RunPattern("ITBA DIN", ItbaDinRegex(), bridgedStream);
            RunPattern("ITBA DIN", ItbaDinRegex(), spaceStream);
            RunPattern("ITBA DIN", TruncatedItbaDinRegex(), spaceStream);
            RunPattern("ITBA DIN", EllipsisDinRegex(), spaceStream, useValGroup: true);
            RunPattern("CPC DIN", CpcDinRegex(), spaceStream);
            RunPattern("CBIC DIN", CbicDinRegex(), spaceStream);
            RunPattern("CBIC DIN", CbicDinRegex(), bridgedStream);
            RunPattern("UDIN", UdinRegex(), spaceStream);
            RunPattern("UDIN", UdinRegex(), bridgedStream);
            RunPattern("DIN", NumericDin20Regex(), spaceStream);
            RunPattern("DIN", NumericDin20Regex(), bridgedStream);
            RunPattern("CIN", CinRegex(), spaceStream);
            RunPattern("CIN", CinRegex(), bridgedStream);
            RunPattern("URN", Form10AcUrnRegex(), spaceStream);
            RunPattern("Challan CIN", ChallanCinRegex(), spaceStream);
            RunPattern("LLPIN", LlpinRegex(), spaceStream, useValGroup: true);
            RunPattern("Ack No.", UnlabeledAck15Regex(), spaceStream, useValGroup: true);
            RunPattern("DIN/Ref", LabeledDinRefRegex(), spaceStream, IsValidDinValue, useValGroup: true);
            RunPattern("DIN/Ref", LabeledDinRefRegex(), bridgedStream, IsValidDinValue, useValGroup: true);
            RunPattern("UDYAM", UdyamRegex(), spaceStream);
            RunPattern("Post Track", SpeedPostRegex(), spaceStream);
        }
        if (options.Pan)
        {
            RunPattern("PAN", PanRegex(), spaceStream, IsValidPan);
            RunPattern("PAN", PanRegex(), bridgedStream, IsValidPan);
            RunPattern("PAN", GluedPanRegex(), spaceStream, IsValidPan, useValGroup: true);
            RunPattern("PAN", LabeledPanRegex(), spaceStream, IsValidPan, useValGroup: true);
        }
        if (options.Tan)
        {
            RunPattern("TAN", TanRegex(), spaceStream);
            RunPattern("TAN", TanRegex(), bridgedStream);
            RunPattern("TAN", LabeledTanRegex(), spaceStream, v => v.Count(char.IsDigit) >= 4, useValGroup: true);
            CollectWrappedTansDigital(pageIndex, layout, spaceStream, pageHits);
        }
        if (options.Aadhaar)
        {
            RunPattern("Aadhaar", AadhaarRegex(), spaceStream, IsValidAadhaar);
            RunPattern("Aadhaar", AadhaarRegex(), bridgedStream, IsValidAadhaar);
            RunPattern("Aadhaar", MaskedAadhaarRegex(), spaceStream);
        }
        if (options.Ifsc)
        {
            RunPattern("IFSC", IfscRegex(), spaceStream);
            RunPattern("IFSC", IfscRegex(), bridgedStream);
        }
        if (options.Email)
        {
            RunPattern("Email", EmailRegex(), spaceStream, v => !IsGovtEmail(v));
            RunPattern("Email", EmailRegex(), bridgedStream, v => !IsGovtEmail(v));
        }
        if (options.Mobile)
        {
            RunPattern("Mobile", MobileRegex(), spaceStream, v => DigitsOnly(v).Length is >= 10 and <= 15);
            RunPattern("Phone", LabeledPhoneRegex(), spaceStream, v => DigitsOnly(v).Length is >= 10 and <= 15, useValGroup: true);
        }
        if (options.BankPassport)
        {
            RunPattern("Bank A/C", BankAccountRegex(), spaceStream, IsValidBankAccount, useValGroup: true);
            RunPattern("Bank A/C", IbanRegex(), spaceStream, IsValidIban);
            RunPattern("UPI", UpiRegex(), spaceStream);
            RunPattern("Passport", PassportRegex(), spaceStream, useValGroup: true);
            RunPattern("Voter ID", VoterIdRegex(), spaceStream, useValGroup: true);
            RunPattern("DL", DrivingLicenseRegex(), spaceStream, useValGroup: true);
            RunPattern("DOB", DobRegex(), spaceStream, useValGroup: true);
            RunPattern("UAN", UanRegex(), spaceStream, useValGroup: true);
            RunPattern("EVC", EvcRegex(), spaceStream, useValGroup: true);
            RunPattern("IP Addr", IpAddressRegex(), spaceStream, useValGroup: true);
            RunPattern("Account ID", AccountIdRegex(), spaceStream, useValGroup: true);
            CollectIfscLineBankAccountsDigital(pageIndex, layout, spaceStream, pageHits);
        }

        // Multi-line aware custom keyword matching
        foreach (string rawKw in options.CustomKeywords)
        {
            string kw = CollapseSpaces(rawKw);
            if (kw.Length < 2) continue;
            CollectPhraseMatchesDigital(pageIndex, layout, spaceStream, kw, "Keyword", "Custom", preselect: true, pageHits);
        }

        DeduplicateAndAppend(pageHits, output);
    }

    private static void CollectWrappedTansDigital(int pageIndex, PageTextLayout layout, TextStream stream, List<PiiCandidate> hits)
    {
        // Catches 2-line wrapped TANs in narrow tables (e.g., MUMT0 + space/wrap + 0001B) validated by known Indian TAN city prefixes
        foreach (Match m in WrappedTanRegex().Matches(stream.Text))
        {
            string p1 = m.Groups["p1"].Value;
            string p2 = m.Groups["p2"].Value;
            if (p1.Length + p2.Length != 10 || !TanPrefixes.Contains(p1[..3])) continue;
            int s = stream.StartIndices[m.Index];
            int e = stream.EndIndices[m.Index + m.Length - 1];
            if (s < 0 || e < s) continue;
            List<PdfRect> rects = layout.BuildMergedSelectionRects(s, e);
            if (rects.Count > 0)
                hits.Add(new PiiCandidate { PageIndex = pageIndex, Category = "TAN", MatchedText = p1 + p2, Rects = rects, Source = "Wrapped TAN" });
        }
    }

    private static void CollectIfscLineBankAccountsDigital(int pageIndex, PageTextLayout layout, TextStream stream, List<PiiCandidate> hits)
    {
        // Pairs 9-18 digit bank account numbers appearing near a valid IFSC code (ITR Part B-TTI, Form 3CD, bank mandates)
        foreach (Match ifscM in IfscRegex().Matches(stream.Text))
        {
            int winStart = Math.Max(0, ifscM.Index - 90);
            int winEnd = Math.Min(stream.Text.Length, ifscM.Index + ifscM.Length + 90);
            string window = stream.Text[winStart..winEnd];
            foreach (Match nm in BankAcctDigitsRegex().Matches(window))
            {
                int absIdx = winStart + nm.Index;
                string pre = stream.Text[Math.Max(0, absIdx - 10)..absIdx];
                if (CurrencyPrefixRegex().IsMatch(pre)) continue;
                int s = stream.StartIndices[absIdx];
                int e = stream.EndIndices[absIdx + nm.Length - 1];
                if (s < 0 || e < s) continue;
                List<PdfRect> rects = layout.BuildMergedSelectionRects(s, e);
                if (rects.Count > 0)
                    hits.Add(new PiiCandidate { PageIndex = pageIndex, Category = "Bank A/C", MatchedText = nm.Value, Rects = rects, Source = "IFSC row" });
            }
        }
    }

    private static void CollectPhraseMatchesDigital(
        int pageIndex,
        PageTextLayout layout,
        TextStream stream,
        string phrase,
        string category,
        string source,
        bool preselect,
        List<PiiCandidate> target)
    {
        string kw = CollapseSpaces(phrase);
        if (kw.Length < 2) return;
        int searchFrom = 0;
        while (searchFrom < stream.Text.Length)
        {
            int hit = stream.Text.IndexOf(kw, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (hit < 0) break;

            // Word-boundary check on alphanumeric edges so short names don't slice inside longer words
            bool startOk = hit == 0 || !char.IsLetterOrDigit(kw[0]) || !char.IsLetterOrDigit(stream.Text[hit - 1]);
            int endPos = hit + kw.Length;
            bool endOk = endPos >= stream.Text.Length || !char.IsLetterOrDigit(kw[^1]) || !char.IsLetterOrDigit(stream.Text[endPos]);
            if (startOk && endOk)
            {
                int s = stream.StartIndices[hit];
                int e = stream.EndIndices[endPos - 1];
                if (s >= 0 && e >= s)
                {
                    List<PdfRect> rects = layout.BuildMergedSelectionRects(s, e);
                    if (rects.Count > 0)
                    {
                        target.Add(new PiiCandidate
                        {
                            Selected = preselect,
                            PageIndex = pageIndex,
                            Category = category,
                            MatchedText = stream.Text.Substring(hit, kw.Length),
                            Rects = rects,
                            Source = source
                        });
                    }
                }
            }
            searchFrom = hit + kw.Length;
        }
    }

    /// <summary>
    /// Document-wide second pass:
    /// 1. Fuzzy OCR recovery for already-verified PANs & TANs across all pages (e.g. DUMPM8888Z -> DUMPMB888Z).
    /// 2. Deterministic client Name, Entity & Address candidate extraction + cross-page propagation.
    /// </summary>
    private static void RunCrossPagePropagations(
        Dictionary<int, PageTextLayout> layouts,
        Dictionary<int, (TextStream Space, TextStream Bridge)> streams,
        PiiScanOptions options,
        List<PiiCandidate> results,
        Dictionary<int, (PdfPageSize Size, OcrPageResult Ocr, PageCoordMap CoordMap)>? ocrPages = null)
    {
        if (layouts.Count == 0 && (ocrPages is null || ocrPages.Count == 0)) return;

        // 1. Document-local fuzzy PAN/TAN OCR recovery
        var verifiedIds = results
            .Where(r => r.Category is "PAN" or "TAN")
            .Select(r => (r.Category, Key: StripWhitespace(r.MatchedText).ToUpperInvariant()))
            .Where(x => x.Key.Length == 10)
            .Distinct()
            .ToList();

        if (verifiedIds.Count > 0)
        {
            foreach ((int p, var stPair) in streams)
            {
                var extra = new List<PiiCandidate>();
                foreach (Match mt in FuzzyAlnumTokenRegex().Matches(stPair.Space.Text))
                {
                    string tok = mt.Value.ToUpperInvariant();
                    if (tok.Length != 10 || !tok.Any(char.IsLetter) || !tok.Any(char.IsDigit)) continue;
                    foreach ((string cat, string vkey) in verifiedIds)
                    {
                        if (tok == vkey) break;
                        int same = 0;
                        bool allConf = true;
                        for (int k = 0; k < 10; k++)
                        {
                            if (tok[k] == vkey[k]) same++;
                            else if (!AreOcrConfusable(tok[k], vkey[k])) { allConf = false; break; }
                        }
                        if (allConf && same >= 6)
                        {
                            int s = stPair.Space.StartIndices[mt.Index];
                            int e = stPair.Space.EndIndices[mt.Index + mt.Length - 1];
                            if (s >= 0 && e >= s)
                            {
                                List<PdfRect> rects = layouts[p].BuildMergedSelectionRects(s, e);
                                if (rects.Count > 0)
                                    extra.Add(new PiiCandidate { PageIndex = p, Category = cat, MatchedText = mt.Value, Rects = rects, Source = "Fuzzy OCR" });
                            }
                            break;
                        }
                    }
                }
                if (extra.Count > 0)
                    MergeExtraPageHits(p, extra, results);
            }
        }

        // A PAN is also part of every GSTIN and of some reference numbers. Once it is known, it is covered inside longer codes as well.
        foreach ((string cat, string key) in verifiedIds)
        {
            static IEnumerable<int> Inside(string text, string key)
            {
                for (int at = text.IndexOf(key, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(key, at + key.Length, StringComparison.OrdinalIgnoreCase))
                    if ((at > 0 && char.IsLetterOrDigit(text[at - 1])) || (at + key.Length < text.Length && char.IsLetterOrDigit(text[at + key.Length]))) yield return at;
            }
            foreach ((int p, var (space, _)) in streams)
            {
                var extra = new List<PiiCandidate>();
                foreach (int at in Inside(space.Text, key))
                {
                    int s = space.StartIndices[at], e = space.EndIndices[at + key.Length - 1];
                    if (s >= 0 && e >= s && layouts[p].BuildMergedSelectionRects(s, e) is { Count: > 0 } rects)
                        extra.Add(new PiiCandidate { PageIndex = p, Category = cat, MatchedText = key, Rects = rects, Source = "Inside a longer code" });
                }
                if (extra.Count > 0) MergeExtraPageHits(p, extra, results);
            }
            foreach ((int p, var op) in ocrPages ?? [])
            {
                OcrBridgeDocument scan = OcrRedactionBridge.Build(op.Ocr, op.Size, op.CoordMap);
                var extra = new List<PiiCandidate>();
                foreach (int at in Inside(scan.SpaceText, key))
                    if (scan.ProjectRangeToPdfRects(scan.SpaceTokenIndices, scan.SpaceCharOffsets, at, at + key.Length - 1) is { Count: > 0 } rects)
                        extra.Add(new PiiCandidate { PageIndex = p, Category = cat, MatchedText = key, Rects = rects, Source = "Inside a longer code" });
                if (extra.Count > 0) MergeExtraPageHits(p, extra, results);
            }
        }

        // 2. Smart Client Candidate Checklist (Names, Firms & Addresses) extracted from raw line-preserving page text
        if (options.ClientNamesAddresses)
        {
            var discovered = new List<DiscoveredCandidate>();
            var seenDisc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach ((int p, PageTextLayout layout) in layouts.OrderBy(kv => kv.Key))
            {
                string lineText = BuildLinePreservingText(layout);
                ExtractCandidatesFromText(lineText, discovered, seenDisc);
            }
            if (ocrPages is not null)
            {
                foreach ((int p, var op) in ocrPages.OrderBy(kv => kv.Key))
                {
                    if (!string.IsNullOrWhiteSpace(op.Ocr.FullText))
                        ExtractCandidatesFromText(op.Ocr.FullText, discovered, seenDisc);
                }
            }

            // Propagate every discovered candidate across all digital & OCR pages so Page 1 To: names/addresses also box on Page 2..N
            if (discovered.Count > 0)
            {
                discovered.Sort((a, b) => b.Value.Length.CompareTo(a.Value.Length));
                foreach ((int p, var stPair) in streams.OrderBy(kv => kv.Key))
                {
                    var pageExtra = new List<PiiCandidate>();
                    foreach (DiscoveredCandidate dc in discovered)
                        CollectPhraseMatchesDigital(p, layouts[p], stPair.Space, dc.Value, dc.Category, dc.Source, dc.Preselect, pageExtra);

                    if (pageExtra.Count > 0)
                        MergeExtraPageHits(p, pageExtra, results);
                }
                if (ocrPages is not null)
                {
                    foreach ((int p, var op) in ocrPages.OrderBy(kv => kv.Key))
                    {
                        var pageExtra = new List<PiiCandidate>();
                        CollectOcrCandidates(p, op.Size, op.Ocr, discovered, pageExtra, op.CoordMap);
                        if (pageExtra.Count > 0)
                            MergeExtraPageHits(p, pageExtra, results);
                    }
                }
            }
        }
    }

    private static void MergeExtraPageHits(int pageIndex, List<PiiCandidate> extra, List<PiiCandidate> results)
    {
        var existingOnPage = results.Where(r => r.PageIndex == pageIndex).ToList();
        var toAdd = new List<PiiCandidate>();
        foreach (PiiCandidate cand in extra)
        {
            if (existingOnPage.Any(ex => CandidateBoxesOverlap(cand.Rects, ex.Rects))) continue;
            if (toAdd.Any(ex => CandidateBoxesOverlap(cand.Rects, ex.Rects))) continue;
            toAdd.Add(cand);
        }
        results.AddRange(toAdd);
    }

    private static bool AreOcrConfusable(char a, char b)
    {
        if (a == b) return true;
        ReadOnlySpan<string> groups = ["0ODQ", "1IL7", "5S", "8BAR", "2Z", "6G", "9G", "4AN"];
        foreach (string g in groups)
        {
            if (g.Contains(a) && g.Contains(b)) return true;
        }
        return false;
    }

    private static string BuildLinePreservingText(PageTextLayout layout)
    {
        var sb = new StringBuilder(layout.CharCount);
        int prevLine = -1;
        for (int i = 0; i < layout.CharCount; i++)
        {
            TextCharBox box = layout.Chars[i];
            uint cp = box.Unicode;
            if (cp == 0 || cp == 0x00AD || cp == 0x200B || cp == 0xFEFF) continue;
            char ch = cp <= char.MaxValue ? MapDevanagariDigit((char)cp) : ' ';
            if (prevLine >= 0 && box.LineId != prevLine && sb.Length > 0 && sb[^1] != '\n')
                sb.Append('\n');
            if (ch != '\r') sb.Append(ch);
            prevLine = box.LineId;
        }
        return sb.ToString();
    }

    private static void ExtractCandidatesFromText(string text, List<DiscoveredCandidate> output, HashSet<string> seen)
    {
        void AddCand(string raw, string category, string source, bool preselect)
        {
            string val = Regex.Split(raw, @"\s{2,}|\t|\|")[0];
            val = CollapseSpaces(val).Trim(' ', ',', '.', ';', ':', '-', '"', '\'', '(', ')');
            val = Regex.Replace(val, @"^(?:M\s*/\s*s\.?|Messrs\.?|Shri|Smt\.?|Sri|Mr\.?|Mrs\.?|Ms\.?|Dr\.?|Late)\s+", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim(' ', ',', '.', ';', ':', '-');
            if (category == "Name")
                val = Regex.Replace(val, @"\s+(?:\(?PAN|TAN|Age|Aged|Status|Son|Daughter|Wife|Address|Date|Resident|AY|FY)\b.*$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim(' ', ',', '.', ';', ':', '-');

            if (val.Length < 4 || val.Length > 110) return;
            if (NameStopwords.Contains(val)) return;
            if (PublicOrLegalNoiseRegex().IsMatch(val)) return;
            if (CaseCitationRegex().IsMatch(val)) return;
            if (category != "Address" && CandidateNoiseTokenRegex().IsMatch(val)) return;
            if (category == "Address" && CurrencyContextRegex().IsMatch(val) && !Regex.IsMatch(val, @"(?i)\b(?:flat|plot|house|road|street|nagar|sector|building)\b", RegexOptions.CultureInvariant)) return;

            if (category == "Entity")
            {
                string stem = Regex.Replace(val, @"\s+(?:Pvt\.?\s*Ltd\.?|Private\s+Limited|Limited|Ltd\.?|LLP|Trust|Enterprises|Industries|Traders|Associates)\.?$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
                if (EntityGenericStems.Contains(stem)) return;
            }
            else if (category == "Name")
            {
                string[] words = val.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length < 2 || words.Length > 5) return;
                if (words.Any(w => w.Any(char.IsDigit))) return;
            }

            if (seen.Add(val))
                output.Add(new DiscoveredCandidate(val, category, source, preselect));
        }

        foreach (Match m in CandidateAssesseeLabelRegex().Matches(text))
            AddCand(m.Groups["val"].Value, "Name", "Header label", preselect: true);

        foreach (Match m in CandidateEntityLabelRegex().Matches(text))
            AddCand(m.Groups["val"].Value, "Entity", "Entity label", preselect: true);

        foreach (Match m in CandidateToBlockRegex().Matches(text))
            AddCand(m.Groups["val"].Value, "Name", "To: block", preselect: true);

        foreach (Match m in CandidateHonorificRegex().Matches(text))
            AddCand(m.Groups["val"].Value, "Name", "Honorific", preselect: true);

        foreach (Match m in CandidateRelativeRegex().Matches(text))
            AddCand(m.Groups["val"].Value, "Name", "Relative", preselect: true);

        foreach (Match m in CandidateDeclarantRegex().Matches(text))
            AddCand(m.Groups["val"].Value, "Name", "Declarant", preselect: true);

        foreach (Match m in CandidateAddressLabelRegex().Matches(text))
            AddCand(m.Groups["val"].Value, "Address", "Address label", preselect: true);

        foreach (Match m in CandidateFlatAddressRegex().Matches(text))
            AddCand(m.Groups["val"].Value, "Address", "Flat/Plot addr", preselect: true);

        // Legal entities shown unselected by default (lets user quickly tick client firm vs skip employer)
        foreach (Match m in CandidateLegalEntityRegex().Matches(text))
            AddCand(m.Groups["val"].Value, "Entity", "Legal entity", preselect: false);

        foreach (Match m in HindiNameLabelRegex().Matches(text))
            AddCand(m.Groups["val"].Value, "Name", "Hindi label", preselect: true);

        foreach (Match m in HindiAddressLabelRegex().Matches(text))
            AddCand(m.Groups["val"].Value, "Address", "Hindi addr", preselect: true);

        // Standalone 6-digit Indian PIN address lines
        foreach (string rawLn in text.Split('\n'))
        {
            string ln = rawLn.Trim();
            if (ln.Length is < 10 or > 120) continue;
            if (Pin6Regex().IsMatch(ln) && !CurrencyContextRegex().IsMatch(ln) && !PublicOrLegalNoiseRegex().IsMatch(ln))
                AddCand(ln, "Address", "PIN line", preselect: true);
        }
    }

    // --- Heuristic Self-Audit Engine (Gear 1: Instant Offline Verification) ---

    public static RedactionAuditReport RunHeuristicAudit(PdfEngine engine, IReadOnlyList<PiiCandidate> candidates)
    {
        var falseFlags = new List<RedactionAuditFlag>();
        var missedFlags = new List<RedactionAuditFlag>();
        var seenFalse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenMissed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Inspect selected candidates for possible false redactions
        foreach (PiiCandidate c in candidates)
        {
            if (!c.Selected || falseFlags.Count >= 25) continue;
            string v = c.MatchedText.Trim();
            if (!seenFalse.Add(v)) continue;
            string? reason = null;
            if (c.Category is "Name" or "Entity" or "Address" or "Keyword")
            {
                if (PublicOrLegalNoiseRegex().IsMatch(v))
                    reason = "an authority, a bank or a heading";
                else if (v.Length <= 4)
                    reason = "very short";
                else if (c.Category == "Name" && v.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 6)
                    reason = "may be a sentence, not a name";
            }
            if (reason is not null)
                falseFlags.Add(new RedactionAuditFlag(c.PageIndex, v, reason, c.Rects));
        }

        // 2. Scan pages for unredacted high-risk survivors not covered by any selected candidate
        var selectedByPage = candidates
            .Where(c => c.Selected)
            .GroupBy(c => c.PageIndex)
            .ToDictionary(g => g.Key, g => g.SelectMany(x => x.Rects).ToList());

        var besides = new Besides(engine);
        for (int p = 0; p < engine.PageCount && missedFlags.Count < 25; p++)
        {
            PageTextLayout layout = besides.With(p, engine.GetTextLayout(p));
            if (layout.CharCount == 0) continue;
            TextStream st = BuildNormalizedDigitalStream(layout, bridgeLineWraps: false);
            selectedByPage.TryGetValue(p, out List<PdfRect>? covered);

            bool IsCovered(int idx, int len)
            {
                if (covered is null || covered.Count == 0) return false;
                int s = st.StartIndices[idx];
                int e = st.EndIndices[idx + len - 1];
                if (s < 0 || e < s) return false;
                List<PdfRect> rects = layout.BuildMergedSelectionRects(s, e);
                return rects.Count > 0 && CandidateBoxesOverlap(rects, covered);
            }

            List<PdfRect> Place(Match m) => layout.BuildMergedSelectionRects(st.StartIndices[m.Index], st.EndIndices[m.Index + m.Length - 1]);

            foreach (Match m in EmailRegex().Matches(st.Text))
            {
                if (missedFlags.Count >= 25) break;
                if (IsGovtEmail(m.Value) || IsCovered(m.Index, m.Length)) continue;
                if (seenMissed.Add(m.Value))
                    missedFlags.Add(new RedactionAuditFlag(p, m.Value, "an email address", Place(m)));
            }

            foreach (Match m in Regex.Matches(st.Text, @"(?<!\d)[0-9]{10,16}(?!\d)"))
            {
                if (missedFlags.Count >= 25) break;
                if (m.Value.StartsWith("202", StringComparison.Ordinal) && m.Value.Length == 14) continue;
                string pre = st.Text[Math.Max(0, m.Index - 10)..m.Index];
                if (CurrencyPrefixRegex().IsMatch(pre) || IsCovered(m.Index, m.Length)) continue;
                if (seenMissed.Add(m.Value))
                    missedFlags.Add(new RedactionAuditFlag(p, m.Value, "a long number", Place(m)));
            }
        }

        return new RedactionAuditReport(falseFlags, missedFlags);
    }

    /// <summary>
    /// Post-burn leak verifier: re-opens the burned PDF via PDFium and verifies that NONE of the
    /// expected redacted strings remain extractable in page text.
    /// </summary>
    public static List<string> VerifyRedactedPdfLeaks(byte[] redactedPdfBytes, string? password, IReadOnlyList<string> burnedTerms)
        => VerifyRedactedPdfLeaksDetailed(redactedPdfBytes, password, burnedTerms, out _);

    /// <summary>
    /// Verifies that burned terms cannot be extracted anywhere in the PDF (pages, annotations/comments, AcroForms,
    /// metadata, or bookmarks) and reports the exact non-sensitive container locations (e.g. "Page 2", "Comments")
    /// so the user knows immediately where to clean remaining copies.
    /// </summary>
    /// <exception cref="NotCheckedException">A part could not be read. The document may be clean, but nobody can say so.</exception>
    public static List<string> VerifyRedactedPdfLeaksDetailed(
        byte[] redactedPdfBytes,
        string? password,
        IReadOnlyList<string> burnedTerms,
        out List<string> leakLocations)
    {
        var leaks = new List<string>();
        leakLocations = [];
        if (redactedPdfBytes is null || redactedPdfBytes.Length == 0 || burnedTerms.Count == 0) return leaks;
        var targets = burnedTerms
            .Select(t => CollapseSpaces(TextQualitySanitizer.BuildPiiMatchStream(t ?? string.Empty).CleanText))
            .Where(t => t.Length >= 4)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (targets.Count == 0) return leaks;

        using var eng = PdfEngine.OpenBytes(redactedPdfBytes, "leak_verify.pdf", "leak_verify.pdf", password);
        var chunks = new List<(string Location, string Text, string Norm)>();
        void AddChunk(string loc, string raw)
        {
            string c = CollapseSpaces(TextQualitySanitizer.BuildPiiMatchStream(raw ?? string.Empty).CleanText);
            if (!string.IsNullOrEmpty(c))
                chunks.Add((loc, c, NormalizeAlnum(c)));
        }

        for (int p = 0; p < eng.PageCount; p++)
            AddChunk($"Page {p + 1}", eng.GetPageText(p));

        var unread = new List<string>();
        void NotRead(string part, Exception ex)
        {
            AppLogger.Warn("Redact", $"The check after redacting could not read the {part}", ex.Message);
            if (!unread.Contains(part)) unread.Add(part);
        }

        try
        {
            CheckFault?.Invoke("comments");
            foreach (PdfAnnotInfo a in eng.ReadAllAnnotations())
            {
                string loc = $"Comments / Markups (Page {a.PageIndex + 1})";
                if (!string.IsNullOrWhiteSpace(a.Contents)) AddChunk(loc, a.Contents);
                if (!string.IsNullOrWhiteSpace(a.Author)) AddChunk(loc, a.Author);
            }
        }
        catch (Exception ex) { NotRead("comments", ex); }

        try
        {
            // What a stamp, note or field shows can differ from the text that is stored with it
            List<int> marked = eng.PagesWithAnnotations();
            if (marked.Count > 0)
            {
                using var _ = LeftOut.Listen(); // only looked at, nothing of it is kept
                using var shown = PdfEngine.OpenBytes(PdfOperations.FlattenAnnotations(redactedPdfBytes, password, marked), "leak_shown.pdf", "leak_shown.pdf");
                foreach (int p in marked)
                    if (shown.GetPageText(p) is { } all && all != eng.GetPageText(p)) AddChunk($"Comments / Markups (Page {p + 1})", all);
            }
        }
        catch (Exception ex) { NotRead("comments", ex); }

        try
        {
            CheckFault?.Invoke("form fields");
            foreach (PdfFormFieldInfo f in eng.ReadFormFields())
            {
                if (!string.IsNullOrWhiteSpace(f.Value)) AddChunk($"AcroForm Fields (Page {f.PageIndex + 1})", f.Value);
            }
        }
        catch (Exception ex) { NotRead("form fields", ex); }

        try
        {
            CheckFault?.Invoke("document details");
            PdfMetadataInfo meta = eng.ReadMetadata();
            foreach (string? mv in new[] { meta.Title, meta.Author, meta.Subject, meta.Keywords })
                if (!string.IsNullOrWhiteSpace(mv)) AddChunk("Document Metadata", mv);
        }
        catch (Exception ex) { NotRead("document details", ex); }

        try
        {
            void WalkBookmarks(IReadOnlyList<BookmarkItem> items, int depth)
            {
                if (depth > 24) return;
                foreach (BookmarkItem bm in items)
                {
                    if (!string.IsNullOrWhiteSpace(bm.Title)) AddChunk("Bookmarks (TOC)", bm.Title);
                    if (bm.Children.Count > 0) WalkBookmarks(bm.Children, depth + 1);
                }
            }
            CheckFault?.Invoke("bookmarks");
            WalkBookmarks(eng.GetBookmarks(), 0);
        }
        catch (Exception ex) { NotRead("bookmarks", ex); }

        var hitLocs = new HashSet<string>(StringComparer.Ordinal);
        foreach (string t in targets)
        {
            string nt = NormalizeAlnum(t);
            bool found = false;
            foreach (var (loc, text, norm) in chunks)
            {
                if (text.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                    (nt.Length >= 6 && norm.Contains(nt, StringComparison.Ordinal)))
                {
                    found = true;
                    hitLocs.Add(loc);
                }
            }
            if (found) leaks.Add(t);
        }

        leakLocations = hitLocs.OrderBy(l => l, StringComparer.Ordinal).ToList();
        // What was found is said in any case; without a find "clean" would be a guess
        if (leaks.Count == 0 && unread.Count > 0) throw new NotCheckedException(unread);
        return leaks;
    }

    /// <summary>Lets a test make one part of the check fail.</summary>
    internal static Action<string>? CheckFault { get; set; }

    internal sealed class NotCheckedException(IReadOnlyList<string> parts)
        : InvalidOperationException($"After redacting, the {string.Join(", ", parts)} of this PDF could not be checked for copies of the redacted text.");

    private static string NormalizeAlnum(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToUpperInvariant(c));
        return sb.ToString();
    }

    /// <summary>
    /// Text that sits under manually drawn redaction boxes (a character counts as covered when its centre lies
    /// inside a box). Lets the post-burn leak check cover hand-drawn boxes too. Best-effort: never throws,
    /// and the returned text must never be logged.
    /// </summary>
    public static List<string> ExtractTextUnderRegions(PdfEngine engine, IReadOnlyList<RedactionRegion> regions)
    {
        var terms = new List<string>();
        try
        {
            foreach (IGrouping<int, RedactionRegion> group in regions.GroupBy(x => x.PageIndex))
            {
                if (group.Key < 0 || group.Key >= engine.PageCount) continue;
                PageTextLayout layout = engine.GetTextLayout(group.Key);
                List<PdfRect> rects = group.Select(x => x.Rect).ToList();
                var run = new StringBuilder();

                void FlushRun()
                {
                    string text = CollapseSpaces(run.ToString());
                    if (text.Length >= 4) terms.Add(text);
                    run.Clear();
                }

                int runLineId = -1;
                int runRectIdx = -1;
                foreach (TextCharBox ch in layout.Chars)
                {
                    // PDFium marks spaces with HasBox=false (zero height); keep them inside an active run so
                    // multi-word names & spaced IDs (e.g. "1234 5678 9012") stay intact instead of splitting on spaces.
                    if (!ch.HasBox)
                    {
                        if (ch.Unicode is '\r' or '\n') { FlushRun(); runLineId = -1; runRectIdx = -1; }
                        else if (run.Length > 0 && (ch.Unicode == ' ' || ch.Unicode == '\t' || ch.Unicode == 0x00A0))
                            run.Append(' ');
                        continue;
                    }

                    int covIdx = -1;
                    for (int ri = 0; ri < rects.Count; ri++)
                    {
                        PdfRect rc = rects[ri];
                        if (ch.MidX >= Math.Min(rc.Left, rc.Right) && ch.MidX <= Math.Max(rc.Left, rc.Right) &&
                            ch.MidY >= Math.Min(rc.Bottom, rc.Top) && ch.MidY <= Math.Max(rc.Bottom, rc.Top))
                        {
                            covIdx = ri;
                            break;
                        }
                    }
                    if (covIdx < 0) { FlushRun(); runLineId = -1; runRectIdx = -1; continue; }
                    if ((runLineId >= 0 && ch.LineId != runLineId) || (runRectIdx >= 0 && covIdx != runRectIdx))
                        FlushRun();

                    runLineId = ch.LineId;
                    runRectIdx = covIdx;
                    if (ch.Unicode == 0 || ch.Unicode > 0x10FFFF || (ch.Unicode >= 0xD800 && ch.Unicode <= 0xDFFF)) continue;
                    run.Append(ch.Unicode < 32 ? " " : char.ConvertFromUtf32((int)ch.Unicode));
                }
                FlushRun();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Redact", "Could not read text under redaction boxes", ex.Message);
            LeftOut.Say("The text under the redaction boxes could not be read. It was removed there, but not looked for in the rest of the PDF.");
        }
        return terms.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // --- OCR Page Scanner ---

    internal static PdfRect MapImageBoxToPdfRect(double x0, double y0, double x1, double y1, PdfPageSize pageSize, int imgW, int imgH, PageCoordMap? coordMap)
    {
        if (coordMap is { IsValid: true } cmap)
        {
            System.Windows.Point p1 = cmap.DipToPdf(new System.Windows.Point(x0, y0));
            System.Windows.Point p2 = cmap.DipToPdf(new System.Windows.Point(x1, y0));
            System.Windows.Point p3 = cmap.DipToPdf(new System.Windows.Point(x0, y1));
            System.Windows.Point p4 = cmap.DipToPdf(new System.Windows.Point(x1, y1));
            double minX = Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X));
            double maxX = Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X));
            double minY = Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y));
            double maxY = Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y));
            return new PdfRect(minX, maxY, maxX, minY);
        }
        double scaleX = pageSize.WidthPt / Math.Max(1, imgW);
        double scaleY = pageSize.HeightPt / Math.Max(1, imgH);
        return new PdfRect(x0 * scaleX, pageSize.HeightPt - (y0 * scaleY), x1 * scaleX, pageSize.HeightPt - (y1 * scaleY));
    }

    private static void CollectOcrCandidates(
        int pageIndex,
        PdfPageSize pageSize,
        OcrPageResult ocr,
        IReadOnlyList<DiscoveredCandidate> candidates,
        List<PiiCandidate> target,
        PageCoordMap? coordMap,
        OcrBridgeDocument? prebuiltBridge = null)
    {
        if (ocr.Words.Count == 0 || candidates.Count == 0) return;
        OcrBridgeDocument bridge = prebuiltBridge ?? OcrRedactionBridge.Build(ocr, pageSize, coordMap);

        void MatchInStream(string text, int[] tokIdx, int[] charOff, DiscoveredCandidate dc, string kw, bool useOrigLen)
        {
            int from = 0;
            while (from < text.Length)
            {
                int hit = text.IndexOf(kw, from, StringComparison.OrdinalIgnoreCase);
                if (hit < 0) break;
                bool startOk = hit == 0 || !char.IsLetterOrDigit(kw[0]) || !char.IsLetterOrDigit(text[hit - 1]);
                int endPos = hit + kw.Length;
                bool endOk = endPos >= text.Length || !char.IsLetterOrDigit(kw[^1]) || !char.IsLetterOrDigit(text[endPos]);
                if (startOk && endOk)
                {
                    List<PdfRect> rects = bridge.ProjectRangeToPdfRects(tokIdx, charOff, hit, endPos - 1, useOriginalLength: useOrigLen);
                    if (rects.Count > 0)
                        target.Add(new PiiCandidate { Selected = dc.Preselect, PageIndex = pageIndex, Category = dc.Category, MatchedText = text.Substring(hit, kw.Length), Rects = rects, Source = dc.Source });
                }
                from = hit + kw.Length;
            }
        }

        foreach (DiscoveredCandidate dc in candidates)
        {
            string kw = CollapseSpaces(OcrRedactionBridge.NormalizeUnicodeDigits(dc.Value));
            if (kw.Length < 3) continue;
            MatchInStream(bridge.SpaceText, bridge.SpaceTokenIndices, bridge.SpaceCharOffsets, dc, kw, useOrigLen: false);
            if (bridge.TranslatedTokenCount > 0)
                MatchInStream(bridge.RawSpaceText, bridge.RawSpaceTokenIndices, bridge.RawSpaceCharOffsets, dc, kw, useOrigLen: true);
        }
    }

    private static void ScanOcrPage(int pageIndex, PdfPageSize pageSize, OcrPageResult ocr, PiiScanOptions options, List<PiiCandidate> output, PageCoordMap? coordMap = null, OcrBridgeDocument? prebuiltBridge = null)
    {
        if (ocr.Words.Count == 0 || ocr.ImageWidth <= 0 || ocr.ImageHeight <= 0) return;

        OcrBridgeDocument bridge = prebuiltBridge ?? OcrRedactionBridge.Build(ocr, pageSize, coordMap);
        var spaceStream = new TextStream(bridge.SpaceText, bridge.SpaceTokenIndices, bridge.SpaceCharOffsets);
        var bridgeStream = new TextStream(bridge.BridgeText, bridge.BridgeTokenIndices, bridge.BridgeCharOffsets);

        var pageHits = new List<PiiCandidate>();
        void RunOcrPattern(string category, Regex rx, TextStream stream, Func<string, bool>? validator = null, bool useValGroup = false)
        {
            foreach (Match m in rx.Matches(stream.Text))
            {
                if (!m.Success) continue;
                Group g = (useValGroup && m.Groups["val"].Success) ? m.Groups["val"] : m;
                if (g.Length <= 0) continue;
                string val = g.Value.Trim();
                if (string.IsNullOrEmpty(val)) continue;
                if (category is "ITBA DIN" or "CPC DIN")
                    val = StripWhitespace(val);
                if (validator is not null && !validator(val)) continue;

                if (category is "Mobile" or "Ack No.")
                {
                    int preStart = Math.Max(0, g.Index - 28);
                    string pre = stream.Text[preStart..g.Index];
                    if (CurrencyPrefixRegex().IsMatch(pre)) continue;
                    if (category == "Mobile" && NonPhoneLabelRegex().IsMatch(pre)) continue;
                }

                List<PdfRect> rects = bridge.ProjectRangeToPdfRects(stream.StartIndices, stream.EndIndices, g.Index, g.Index + g.Length - 1);
                if (rects.Count > 0)
                    pageHits.Add(new PiiCandidate { PageIndex = pageIndex, Category = category, MatchedText = val, Rects = rects, Source = "OCR" });
            }
        }

        if (options.Gstin)
        {
            RunOcrPattern("GSTIN", GstinRegex(), spaceStream, IsValidGstin);
            RunOcrPattern("GSTIN", GstinRegex(), bridgeStream, IsValidGstin);
            RunOcrPattern("GSTIN", LabeledGstinRegex(), spaceStream, v => v.Count(char.IsDigit) >= 5, useValGroup: true);
        }
        if (options.DinCin)
        {
            RunOcrPattern("ITBA DIN", ItbaDinRegex(), bridgeStream);
            RunOcrPattern("ITBA DIN", ItbaDinRegex(), spaceStream);
            RunOcrPattern("ITBA DIN", TruncatedItbaDinRegex(), spaceStream);
            RunOcrPattern("ITBA DIN", EllipsisDinRegex(), spaceStream, useValGroup: true);
            RunOcrPattern("CPC DIN", CpcDinRegex(), spaceStream);
            RunOcrPattern("CBIC DIN", CbicDinRegex(), spaceStream);
            RunOcrPattern("CBIC DIN", CbicDinRegex(), bridgeStream);
            RunOcrPattern("UDIN", UdinRegex(), spaceStream);
            RunOcrPattern("UDIN", UdinRegex(), bridgeStream);
            RunOcrPattern("DIN", NumericDin20Regex(), spaceStream);
            RunOcrPattern("DIN", NumericDin20Regex(), bridgeStream);
            RunOcrPattern("CIN", CinRegex(), spaceStream);
            RunOcrPattern("CIN", CinRegex(), bridgeStream);
            RunOcrPattern("URN", Form10AcUrnRegex(), spaceStream);
            RunOcrPattern("Challan CIN", ChallanCinRegex(), spaceStream);
            RunOcrPattern("LLPIN", LlpinRegex(), spaceStream, useValGroup: true);
            RunOcrPattern("Ack No.", UnlabeledAck15Regex(), spaceStream, useValGroup: true);
            RunOcrPattern("DIN/Ref", LabeledDinRefRegex(), spaceStream, IsValidDinValue, useValGroup: true);
            RunOcrPattern("DIN/Ref", LabeledDinRefRegex(), bridgeStream, IsValidDinValue, useValGroup: true);
            RunOcrPattern("UDYAM", UdyamRegex(), spaceStream);
            RunOcrPattern("Post Track", SpeedPostRegex(), spaceStream);
        }
        if (options.Pan)
        {
            RunOcrPattern("PAN", PanRegex(), spaceStream, IsValidPan);
            RunOcrPattern("PAN", PanRegex(), bridgeStream, IsValidPan);
            RunOcrPattern("PAN", GluedPanRegex(), spaceStream, IsValidPan, useValGroup: true);
            RunOcrPattern("PAN", LabeledPanRegex(), spaceStream, IsValidPan, useValGroup: true);
        }
        if (options.Tan)
        {
            RunOcrPattern("TAN", TanRegex(), spaceStream);
            RunOcrPattern("TAN", TanRegex(), bridgeStream);
            RunOcrPattern("TAN", LabeledTanRegex(), spaceStream, v => v.Count(char.IsDigit) >= 4, useValGroup: true);
        }
        if (options.Aadhaar)
        {
            RunOcrPattern("Aadhaar", AadhaarRegex(), spaceStream, IsValidAadhaar);
            RunOcrPattern("Aadhaar", AadhaarRegex(), bridgeStream, IsValidAadhaar);
            RunOcrPattern("Aadhaar", MaskedAadhaarRegex(), spaceStream);
        }
        if (options.Ifsc)
        {
            RunOcrPattern("IFSC", IfscRegex(), spaceStream);
            RunOcrPattern("IFSC", IfscRegex(), bridgeStream);
        }
        if (options.Email)
        {
            RunOcrPattern("Email", EmailRegex(), spaceStream, v => !IsGovtEmail(v));
            RunOcrPattern("Email", EmailRegex(), bridgeStream, v => !IsGovtEmail(v));
        }
        if (options.Mobile)
        {
            RunOcrPattern("Mobile", MobileRegex(), spaceStream, v => DigitsOnly(v).Length is >= 10 and <= 15);
            RunOcrPattern("Phone", LabeledPhoneRegex(), spaceStream, v => DigitsOnly(v).Length is >= 10 and <= 15, useValGroup: true);
        }
        if (options.BankPassport)
        {
            RunOcrPattern("Bank A/C", BankAccountRegex(), spaceStream, IsValidBankAccount, useValGroup: true);
            RunOcrPattern("Bank A/C", IbanRegex(), spaceStream, IsValidIban);
            RunOcrPattern("UPI", UpiRegex(), spaceStream);
            RunOcrPattern("Passport", PassportRegex(), spaceStream, useValGroup: true);
            RunOcrPattern("Voter ID", VoterIdRegex(), spaceStream, useValGroup: true);
            RunOcrPattern("DL", DrivingLicenseRegex(), spaceStream, useValGroup: true);
            RunOcrPattern("DOB", DobRegex(), spaceStream, useValGroup: true);
            RunOcrPattern("UAN", UanRegex(), spaceStream, useValGroup: true);
            RunOcrPattern("EVC", EvcRegex(), spaceStream, useValGroup: true);
            RunOcrPattern("IP Addr", IpAddressRegex(), spaceStream, useValGroup: true);
            RunOcrPattern("Account ID", AccountIdRegex(), spaceStream, useValGroup: true);
        }
        void ScanOcrKeywordInStream(string text, int[] tokIdx, int[] charOff, string kw, bool useOrigLen)
        {
            int from = 0;
            while (from < text.Length)
            {
                int hit = text.IndexOf(kw, from, StringComparison.OrdinalIgnoreCase);
                if (hit < 0) break;
                bool startOk = hit == 0 || !char.IsLetterOrDigit(kw[0]) || !char.IsLetterOrDigit(text[hit - 1]);
                int endPos = hit + kw.Length;
                bool endOk = endPos >= text.Length || !char.IsLetterOrDigit(kw[^1]) || !char.IsLetterOrDigit(text[endPos]);
                if (startOk && endOk)
                {
                    List<PdfRect> rects = bridge.ProjectRangeToPdfRects(tokIdx, charOff, hit, endPos - 1, useOriginalLength: useOrigLen);
                    if (rects.Count > 0)
                        pageHits.Add(new PiiCandidate { PageIndex = pageIndex, Category = "Keyword", MatchedText = text.Substring(hit, kw.Length), Rects = rects, Source = "OCR" });
                }
                from = hit + kw.Length;
            }
        }

        foreach (string rawKw in options.CustomKeywords)
        {
            string kw = CollapseSpaces(OcrRedactionBridge.NormalizeUnicodeDigits(rawKw));
            if (kw.Length < 2) continue;
            ScanOcrKeywordInStream(bridge.SpaceText, bridge.SpaceTokenIndices, bridge.SpaceCharOffsets, kw, useOrigLen: false);
            if (bridge.TranslatedTokenCount > 0)
                ScanOcrKeywordInStream(bridge.RawSpaceText, bridge.RawSpaceTokenIndices, bridge.RawSpaceCharOffsets, kw, useOrigLen: true);
        }
        if (options.ClientNamesAddresses && !string.IsNullOrWhiteSpace(ocr.FullText))
        {
            var localCands = new List<DiscoveredCandidate>();
            var seenLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ExtractCandidatesFromText(bridge.SpaceText, localCands, seenLocal);
            ExtractCandidatesFromText(ocr.FullText, localCands, seenLocal);
            if (localCands.Count > 0)
                CollectOcrCandidates(pageIndex, pageSize, ocr, localCands, pageHits, coordMap, bridge);
        }

        DeduplicateAndAppend(pageHits, output);
    }

    // --- Stream & Geometry Utilities ---

    private static TextStream BuildNormalizedDigitalStream(PageTextLayout layout, bool bridgeLineWraps)
    {
        var sb = new StringBuilder(layout.CharCount);
        var starts = new List<int>(layout.CharCount);
        var ends = new List<int>(layout.CharCount);

        int prevVisibleIdx = -1;
        char prevVisibleChar = '\0';
        bool prevTokenHasLower = false;
        bool pendingWs = false;
        bool pendingNewline = false;
        int wsStartIdx = -1;

        (bool HasLower, bool HasDigit) InspectNextToken(int startIdx)
        {
            bool hasLower = false, hasDigit = false;
            int lineId = layout.Chars[startIdx].LineId;
            for (int k = startIdx; k < layout.CharCount; k++)
            {
                TextCharBox b = layout.Chars[k];
                if (b.LineId != lineId) break;
                uint u = b.Unicode;
                if (u == 0 || u == 0x00AD || u == 0x200B || u == 0xFEFF) continue;
                char c = u <= char.MaxValue ? MapDevanagariDigit((char)u) : ' ';
                if (char.IsWhiteSpace(c) || c == '\u00A0') break;
                if (char.IsLower(c)) hasLower = true;
                if (char.IsDigit(c)) hasDigit = true;
            }
            return (hasLower, hasDigit);
        }

        for (int i = 0; i < layout.CharCount; i++)
        {
            TextCharBox box = layout.Chars[i];
            uint cp = box.Unicode;
            if (TextQualitySanitizer.IsZeroWidthOrInvisibleJunk(cp)) continue;

            string? expanded = TextQualitySanitizer.ExpandLigatureOrFullWidth(cp);
            char ch = expanded is not null
                ? MapDevanagariDigit(expanded[0])
                : (cp <= char.MaxValue ? MapDevanagariDigit((char)cp) : ' ');

            if (char.IsWhiteSpace(ch) || ch is '\u00A0' or (>= '\u2000' and <= '\u200A') or '\u202F' or '\u205F' or '\u3000')
            {
                if (!pendingWs) wsStartIdx = i;
                pendingWs = true;
                if (ch is '\r' or '\n') pendingNewline = true;
                continue;
            }

            if (prevVisibleIdx >= 0)
            {
                TextCharBox prevBox = layout.Chars[prevVisibleIdx];
                bool lineChanged = box.LineId != prevBox.LineId;
                bool isLineBreak = pendingNewline || lineChanged;

                (bool nextHasLower, bool nextHasDigit) = isLineBreak && bridgeLineWraps ? InspectNextToken(i) : (false, false);
                if (isLineBreak && bridgeLineWraps && ShouldBridgeWrappedChars(prevBox, box, prevVisibleChar, ch, prevTokenHasLower, nextHasLower, nextHasDigit))
                {
                    // Bridge across closely stacked wrapped lines so 2-line DINs/CINs/TANs/UDINs match seamlessly
                }
                else if (pendingWs || lineChanged)
                {
                    sb.Append(' ');
                    starts.Add(wsStartIdx >= 0 ? wsStartIdx : prevVisibleIdx);
                    ends.Add(i);
                    prevTokenHasLower = false;
                }
            }

            pendingWs = false;
            pendingNewline = false;
            wsStartIdx = -1;

            if (expanded is not null && expanded.Length > 1)
            {
                foreach (char ec in expanded)
                {
                    char mc = MapDevanagariDigit(ec);
                    sb.Append(mc);
                    starts.Add(i);
                    ends.Add(i);
                    prevVisibleChar = mc;
                    if (char.IsLower(mc)) prevTokenHasLower = true;
                }
            }
            else
            {
                sb.Append(ch);
                starts.Add(i);
                ends.Add(i);
                prevVisibleChar = ch;
                if (char.IsLower(ch)) prevTokenHasLower = true;
            }
            prevVisibleIdx = i;
        }

        return new TextStream(sb.ToString(), starts.ToArray(), ends.ToArray());
    }

    private static bool ShouldBridgeWrappedChars(TextCharBox prev, TextCharBox next, char prevCh, char nextCh, bool prevTokenHasLower, bool nextTokenHasLower, bool nextTokenHasDigit)
    {
        if (!IsIdBridgeChar(prevCh) || !IsIdStartChar(nextCh)) return false;
        bool isHardConnector = prevCh is '/' or '-' or '_' or '@';
        bool isEmailDot = prevCh == '.' && nextTokenHasLower;
        // Never glue prose/headings OR a pure-letter word (like "ICAI") onto a preceding numeric ID line
        if (!isHardConnector && !isEmailDot && (prevTokenHasLower || nextTokenHasLower || !nextTokenHasDigit))
            return false;
        if (!prev.HasBox || !next.HasBox) return true;
        double lineH = Math.Max(6.0, Math.Max(prev.Height, next.Height));
        double vertGap = prev.Bottom - next.Top;
        return vertGap >= -lineH * 0.5 && vertGap <= lineH * 2.4;
    }

    private static bool IsIdBridgeChar(char c) => char.IsLetterOrDigit(c) || c is '/' or '-' or '_' or '@' or '.';
    private static bool IsIdStartChar(char c) => char.IsLetterOrDigit(c) || c is '(' or '/' or '_' or '.';
    internal static bool EndsWithIdChar(string s) => s.Length > 0 && IsIdBridgeChar(s[^1]);
    internal static bool StartsWithIdChar(string s) => s.Length > 0 && IsIdStartChar(s[0]);

    private static string CollapseSpaces(string s)
    {
        var sb = new StringBuilder(s.Length);
        bool inWs = false;
        foreach (char c in s.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                if (!inWs) sb.Append(' ');
                inWs = true;
            }
            else
            {
                sb.Append(MapDevanagariDigit(c));
                inWs = false;
            }
        }
        return sb.ToString();
    }

    internal static List<PdfRect> MergeAdjacentLineRects(List<PdfRect> rects)
    {
        if (rects.Count <= 1) return rects;
        var merged = new List<PdfRect> { rects[0] };
        for (int i = 1; i < rects.Count; i++)
        {
            PdfRect prev = merged[^1];
            PdfRect cur = rects[i];
            double midPrev = (prev.Top + prev.Bottom) * 0.5;
            double midCur = (cur.Top + cur.Bottom) * 0.5;
            double h = Math.Max(prev.Top - prev.Bottom, cur.Top - cur.Bottom);
            if (Math.Abs(midPrev - midCur) <= h * 0.55 && cur.Left - prev.Right <= h * 2.5)
            {
                merged[^1] = new PdfRect(
                    Math.Min(prev.Left, cur.Left),
                    Math.Max(prev.Top, cur.Top),
                    Math.Max(prev.Right, cur.Right),
                    Math.Min(prev.Bottom, cur.Bottom));
            }
            else
            {
                merged.Add(cur);
            }
        }
        return merged;
    }

    private static void DeduplicateAndAppend(List<PiiCandidate> pageHits, List<PiiCandidate> output)
    {
        var kept = new List<PiiCandidate>();
        foreach (PiiCandidate cand in pageHits)
        {
            bool dup = false;
            for (int i = 0; i < kept.Count; i++)
            {
                if (CandidateBoxesOverlap(cand.Rects, kept[i].Rects))
                {
                    if (cand.MatchedText.Length > kept[i].MatchedText.Length + 2)
                    {
                        if (kept[i].Selected && !cand.Selected)
                            cand.Selected = true;
                        kept[i] = cand;
                    }
                    else if (cand.Selected && !kept[i].Selected)
                    {
                        kept[i].Selected = true;
                    }
                    dup = true;
                    break;
                }
            }
            if (!dup) kept.Add(cand);
        }

        kept.Sort((a, b) =>
        {
            double ay = a.Rects.Count > 0 ? a.Rects[0].Top : 0;
            double by = b.Rects.Count > 0 ? b.Rects[0].Top : 0;
            int cmpY = by.CompareTo(ay);
            if (cmpY != 0) return cmpY;
            double ax = a.Rects.Count > 0 ? a.Rects[0].Left : 0;
            double bx = b.Rects.Count > 0 ? b.Rects[0].Left : 0;
            return ax.CompareTo(bx);
        });
        output.AddRange(kept);
    }

    private static bool CandidateBoxesOverlap(List<PdfRect> a, List<PdfRect> b)
    {
        foreach (PdfRect ra in a)
        {
            double areaA = Math.Max(1.0, (ra.Right - ra.Left) * (ra.Top - ra.Bottom));
            foreach (PdfRect rb in b)
            {
                double ix0 = Math.Max(ra.Left, rb.Left);
                double ix1 = Math.Min(ra.Right, rb.Right);
                double iy0 = Math.Max(ra.Bottom, rb.Bottom);
                double iy1 = Math.Min(ra.Top, rb.Top);
                if (ix1 <= ix0 || iy1 <= iy0) continue;
                double inter = (ix1 - ix0) * (iy1 - iy0);
                double areaB = Math.Max(1.0, (rb.Right - rb.Left) * (rb.Top - rb.Bottom));
                if (inter / Math.Min(areaA, areaB) >= 0.65)
                    return true;
            }
        }
        return false;
    }

    // --- Permanent Pixel Burn-In & Lossless Page Splice ---

    /// <summary>Runs the shared checksum-verified PII + keyword engine over plain text (used by .docx, .xlsx, and .txt bulk redaction).</summary>
    public static List<TextPiiMatch> ScanTextForPii(string rawText, PiiScanOptions options, Func<string, bool>? wanted = null)
    {
        var raw = new List<TextPiiMatch>();
        if (string.IsNullOrWhiteSpace(rawText)) return raw;

        MappedTextStream mapped = TextQualitySanitizer.BuildPiiMatchStream(rawText);
        string text = mapped.CleanText;
        if (text.Length == 0) return raw;

        (int OrigIdx, int OrigLen, string OrigSlice) MapRange(int cleanStart, int cleanLen)
        {
            int endIdx = Math.Min(mapped.OrigEnd.Length - 1, cleanStart + cleanLen - 1);
            int s = mapped.OrigStart[cleanStart];
            int e = mapped.OrigEnd[endIdx];
            int len = Math.Max(1, e - s + 1);
            return (s, len, rawText.Substring(s, Math.Min(len, rawText.Length - s)));
        }

        void Run(string category, Regex rx, Func<string, bool>? validator = null, bool useValGroup = false)
        {
            foreach (Match m in rx.Matches(text))
            {
                if (!m.Success) continue;
                Group g = (useValGroup && m.Groups["val"].Success) ? m.Groups["val"] : m;
                if (g.Length <= 0) continue;
                var (origIdx, origLen, origSlice) = MapRange(g.Index, g.Length);
                string val = origSlice.Trim();
                if (string.IsNullOrEmpty(val)) continue;
                string checkVal = category is "ITBA DIN" or "CPC DIN" ? StripWhitespace(g.Value.Trim()) : g.Value.Trim();
                if (validator is not null && !validator(checkVal)) continue;

                if (category is "Mobile" or "Ack No.")
                {
                    int preStart = Math.Max(0, g.Index - 28);
                    string pre = text[preStart..g.Index];
                    if (CurrencyPrefixRegex().IsMatch(pre)) continue;
                    if (category == "Mobile" && NonPhoneLabelRegex().IsMatch(pre)) continue;
                }

                raw.Add(new TextPiiMatch(category, val, origIdx, origLen));
            }
        }

        if (options.Gstin)
        {
            Run("GSTIN", GstinRegex(), IsValidGstin);
            Run("GSTIN", LabeledGstinRegex(), v => v.Count(char.IsDigit) >= 5, useValGroup: true);
        }
        if (options.DinCin)
        {
            Run("ITBA DIN", ItbaDinRegex());
            Run("ITBA DIN", TruncatedItbaDinRegex());
            Run("ITBA DIN", EllipsisDinRegex(), useValGroup: true);
            Run("CPC DIN", CpcDinRegex());
            Run("CBIC DIN", CbicDinRegex());
            Run("UDIN", UdinRegex());
            Run("DIN", NumericDin20Regex());
            Run("CIN", CinRegex());
            Run("URN", Form10AcUrnRegex());
            Run("Challan CIN", ChallanCinRegex());
            Run("LLPIN", LlpinRegex(), useValGroup: true);
            Run("Ack No.", UnlabeledAck15Regex(), useValGroup: true);
            Run("DIN/Ref", LabeledDinRefRegex(), IsValidDinValue, useValGroup: true);
            Run("UDYAM", UdyamRegex());
            Run("Post Track", SpeedPostRegex());
        }
        if (options.Pan)
        {
            Run("PAN", PanRegex(), IsValidPan);
            Run("PAN", GluedPanRegex(), IsValidPan, useValGroup: true);
            Run("PAN", LabeledPanRegex(), IsValidPan, useValGroup: true);
        }
        if (options.Tan)
        {
            Run("TAN", TanRegex());
            Run("TAN", LabeledTanRegex(), v => v.Count(char.IsDigit) >= 4, useValGroup: true);
        }
        if (options.Aadhaar)
        {
            Run("Aadhaar", AadhaarRegex(), IsValidAadhaar);
            Run("Aadhaar", MaskedAadhaarRegex());
        }
        if (options.Ifsc) Run("IFSC", IfscRegex());
        if (options.Email) Run("Email", EmailRegex(), v => !IsGovtEmail(v));
        if (options.Mobile)
        {
            Run("Mobile", MobileRegex(), v => DigitsOnly(v).Length is >= 10 and <= 15);
            Run("Phone", LabeledPhoneRegex(), v => DigitsOnly(v).Length is >= 10 and <= 15, useValGroup: true);
        }
        if (options.BankPassport)
        {
            Run("Bank A/C", BankAccountRegex(), IsValidBankAccount, useValGroup: true);
            Run("Bank A/C", IbanRegex(), IsValidIban);
            Run("UPI", UpiRegex());
            Run("Passport", PassportRegex(), useValGroup: true);
            Run("Voter ID", VoterIdRegex(), useValGroup: true);
            Run("DL", DrivingLicenseRegex(), useValGroup: true);
            Run("DOB", DobRegex(), useValGroup: true);
            Run("UAN", UanRegex(), useValGroup: true);
            Run("EVC", EvcRegex(), useValGroup: true);
            Run("IP Addr", IpAddressRegex(), useValGroup: true);
            Run("Account ID", AccountIdRegex(), useValGroup: true);
        }

        foreach (string rawKw in options.CustomKeywords)
        {
            string kw = CollapseSpaces(rawKw);
            if (kw.Length < 2) continue;
            int searchAt = 0;
            while (searchAt < text.Length)
            {
                int hit = text.IndexOf(kw, searchAt, StringComparison.OrdinalIgnoreCase);
                if (hit < 0) break;
                var (oi, ol, os) = MapRange(hit, kw.Length);
                raw.Add(new TextPiiMatch("Keyword", os, oi, ol));
                searchAt = hit + kw.Length;
            }
        }

        // Smart client Name, Firm & Address detection (shared with PDF scanner — zero regex duplication!)
        if (options.ClientNamesAddresses)
        {
            var discovered = new List<DiscoveredCandidate>();
            var seenDisc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ExtractCandidatesFromText(text, discovered, seenDisc);
            foreach (DiscoveredCandidate dc in discovered)
            {
                if (!dc.Preselect) continue;
                int searchAt = 0;
                while (searchAt < text.Length)
                {
                    int hit = text.IndexOf(dc.Value, searchAt, StringComparison.OrdinalIgnoreCase);
                    if (hit < 0) break;
                    var (oi, ol, os) = MapRange(hit, dc.Value.Length);
                    raw.Add(new TextPiiMatch(dc.Category, os, oi, ol));
                    searchAt = hit + dc.Value.Length;
                }
            }
        }

        // Before the overlaps are resolved: an unwanted address must not hide the phone number inside it.
        if (wanted is not null) raw.RemoveAll(m => !wanted(m.Category));

        // Longest-first overlap deduplication (keeps GSTIN over embedded PAN)
        raw.Sort((a, b) =>
        {
            int c = b.Length.CompareTo(a.Length);
            return c != 0 ? c : a.Index.CompareTo(b.Index);
        });
        var kept = new List<TextPiiMatch>();
        foreach (TextPiiMatch item in raw)
        {
            int iEnd = item.Index + item.Length;
            bool overlaps = kept.Any(k => item.Index < (k.Index + k.Length) && iEnd > k.Index);
            if (!overlaps) kept.Add(item);
        }
        kept.Sort((a, b) => a.Index.CompareTo(b.Index));
        return kept;
    }

    /// <summary>Finds exact bounding boxes across all pages of a PDF for propagated cross-file terms or manual review keywords.</summary>
    internal static async Task<List<PiiCandidate>> FindTermsInPdfAsync(
        PdfEngine engine,
        IReadOnlyList<(string Category, string Term)> terms,
        bool autoOcrScannedPages = true,
        CancellationToken ct = default)
    {
        var found = new List<PiiCandidate>();
        var cleanTerms = terms
            .Select(t => (t.Category, Term: CollapseSpaces(t.Term)))
            .Where(t => t.Term.Length >= 3)
            .DistinctBy(t => t.Term, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(t => t.Term.Length)
            .ToList();
        if (cleanTerms.Count == 0) return found;

        var besides = new Besides(engine);
        for (int p = 0; p < engine.PageCount; p++)
        {
            ct.ThrowIfCancellationRequested();
            PageTextLayout layout = await Task.Run(() => engine.GetTextLayout(p), ct).ConfigureAwait(false);
            bool needOcrProp = layout.CharCount < 10;
            if (besides.On(p))
            {
                var typed = new List<PiiCandidate>();
                PageTextLayout all = besides.With(p, layout);
                TextStream line = BuildNormalizedDigitalStream(all, bridgeLineWraps: false);
                foreach (var (cat, term) in cleanTerms) CollectPhraseMatchesDigital(p, all, line, term, cat, "Cross-File", preselect: true, typed);
                DeduplicateAndAppend(typed, found);
            }
            if (layout.CharCount > 0)
            {
                string spaceTxt = await Task.Run(() =>
                {
                    TextStream space = BuildNormalizedDigitalStream(layout, bridgeLineWraps: false);
                    var pageHits = new List<PiiCandidate>();
                    foreach (var (cat, term) in cleanTerms)
                        CollectPhraseMatchesDigital(p, layout, space, term, cat, "Cross-File", preselect: true, pageHits);
                    DeduplicateAndAppend(pageHits, found);
                    return space.Text;
                }, ct).ConfigureAwait(false);
                if (autoOcrScannedPages && (await TrueText.JudgeAsync(engine, p, spaceTxt, ct).ConfigureAwait(false)).NeedsOcrFallback)
                    needOcrProp = true;
            }
            // A typed page can hold a scan of something else, with the same name on it
            List<PdfRect> scans = needOcrProp || !autoOcrScannedPages ? [] : await Task.Run(() => PdfOcrService.FindUntextedImageRegions(engine, p, layout), ct).ConfigureAwait(false);
            if ((needOcrProp || scans.Count > 0) && autoOcrScannedPages)
            {
                try
                {
                    OcrPageResult ocr = needOcrProp ? await PdfOcrService.RecognizePageAsync(engine, p, null, dpi: 220, ct).ConfigureAwait(false)
                        : await PdfOcrService.RecognizeImageRegionsAsync(engine, p, scans, languageTag: null, dpi: 300, ct: ct).ConfigureAwait(false);
                    if (ocr.Words.Count > 0)
                    {
                        var kwOpts = new PiiScanOptions(false, false, false, false, false, false, false,
                            cleanTerms.Select(t => t.Term).ToList(), Tan: false, BankPassport: false, AutoOcrScannedPages: false, ClientNamesAddresses: false, RedactQrCodes: false);
                        PageCoordMap termMap = engine.GetPageCoordMap(p, ocr.ImageWidth, ocr.ImageHeight, 0);
                        ScanOcrPage(p, engine.PageSizes[p], ocr, kwOpts, found, termMap);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { throw new InvalidOperationException($"Page {p + 1} could not be read.", ex); }
            }
        }
        return found;
    }

    internal static List<PiiCandidate> ScanOcrPageResult(int pageIndex, PdfPageSize pageSize, OcrPageResult ocr, PiiScanOptions options, PageCoordMap? coordMap = null)
    {
        var list = new List<PiiCandidate>();
        ScanOcrPage(pageIndex, pageSize, ocr, options, list, coordMap);
        return list;
    }

    /// <summary>
    /// Pure-C# ISO 18004 QR code finder-pattern (1:1:3:1:1) detector using dual-pass thresholding:
    /// (1) Fast O(W*H) integral-image local adaptive threshold (handles shaded gray headers, banners & faint scans),
    /// (2) Global luminance threshold pass — deduplicated into exact PDF page bounding boxes.
    /// </summary>
    public static List<PdfRect> DetectQrCodeRects(BitmapSource bmp, double pageWidthPt, double pageHeightPt, PageCoordMap? coordMap = null)
    {
        var results = new List<PdfRect>();
        var bgra = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        if (w < 48 || h < 48) return results;

        int stride = w * 4;
        byte[] px = new byte[stride * h];
        bgra.CopyPixels(px, stride, 0);

        byte[] lum = new byte[w * h];
        long[] integral = new long[(w + 1) * (h + 1)];
        long lumSum = 0;
        int iw = w + 1;

        for (int y = 0; y < h; y++)
        {
            int rowOff = y * stride;
            int outOff = y * w;
            long rowAcc = 0;
            int intRow = (y + 1) * iw;
            int prevRow = y * iw;
            for (int x = 0; x < w; x++)
            {
                int o = rowOff + x * 4;
                byte g = (byte)((px[o + 2] * 77 + px[o + 1] * 150 + px[o] * 29) >> 8);
                lum[outOff + x] = g;
                lumSum += g;
                rowAcc += g;
                integral[intRow + x + 1] = integral[prevRow + x + 1] + rowAcc;
            }
        }

        int meanLum = (int)(lumSum / (w * h));
        int globalThresh = Math.Clamp(Math.Min(150, meanLum - 30), 60, 155);
        int halfWin = Math.Clamp(Math.Min(w, h) / 36, 14, 40);

        bool IsDarkGlobal(int x, int y) => lum[y * w + x] < globalThresh;
        bool IsDarkAdaptive(int x, int y)
        {
            int x1 = Math.Max(0, x - halfWin);
            int y1 = Math.Max(0, y - halfWin);
            int x2 = Math.Min(w, x + halfWin + 1);
            int y2 = Math.Min(h, y + halfWin + 1);
            long sum = integral[y2 * iw + x2] - integral[y1 * iw + x2] - integral[y2 * iw + x1] + integral[y1 * iw + x1];
            int area = Math.Max(1, (x2 - x1) * (y2 - y1));
            int localMean = (int)(sum / area);
            // Cap threshold <= 188 and require >= 26 contrast delta so faint gray borders/tables are never binarized as dark QR modules
            int thr = Math.Min(188, Math.Max(40, localMean - 26));
            return lum[y * w + x] < thr;
        }

        void RunQrPass(Func<int, int, bool> isDark)
        {
            static bool IsFinderRatio(int c0, int c1, int c2, int c3, int c4, out double moduleSize)
            {
                moduleSize = 0;
                int total = c0 + c1 + c2 + c3 + c4;
                if (total < 14) return false;
                double m = total / 7.0;
                double maxVar = m * 0.44;
                if (Math.Abs(c0 - m) > maxVar || Math.Abs(c1 - m) > maxVar || Math.Abs(c2 - 3.0 * m) > 2.2 * maxVar ||
                    Math.Abs(c3 - m) > maxVar || Math.Abs(c4 - m) > maxVar)
                    return false;
                moduleSize = m;
                return true;
            }

            // Measures the exact finder module size directly along the candidate QR's own orthogonal (u, v) axes
            // at 0.5px sub-pixel steps so neither 0° upright nor 15°–45° rotated finders suffer sqrt(2) scale distortion.
            double MeasureOrientedFinderModuleSize(double cx, double cy, double ux, double uy, double vx, double vy)
            {
                double TraceAxis(double ax, double ay)
                {
                    const double maxT = 96.0;
                    double t = 0.0;
                    while (t < maxT)
                    {
                        int px = (int)Math.Round(cx + ax * t), py = (int)Math.Round(cy + ay * t);
                        if (px < 0 || px >= w || py < 0 || py >= h || !isDark(px, py)) break;
                        t += 0.5;
                    }
                    double c2Pos = t, t0 = t;
                    while (t < maxT)
                    {
                        int px = (int)Math.Round(cx + ax * t), py = (int)Math.Round(cy + ay * t);
                        if (px < 0 || px >= w || py < 0 || py >= h || isDark(px, py)) break;
                        t += 0.5;
                    }
                    double c3 = t - t0; t0 = t;
                    while (t < maxT)
                    {
                        int px = (int)Math.Round(cx + ax * t), py = (int)Math.Round(cy + ay * t);
                        if (px < 0 || px >= w || py < 0 || py >= h || !isDark(px, py)) break;
                        t += 0.5;
                    }
                    double c4 = t - t0;

                    t = 0.5;
                    while (t < maxT)
                    {
                        int px = (int)Math.Round(cx - ax * t), py = (int)Math.Round(cy - ay * t);
                        if (px < 0 || px >= w || py < 0 || py >= h || !isDark(px, py)) break;
                        t += 0.5;
                    }
                    double c2Neg = t - 0.5; t0 = t;
                    while (t < maxT)
                    {
                        int px = (int)Math.Round(cx - ax * t), py = (int)Math.Round(cy - ay * t);
                        if (px < 0 || px >= w || py < 0 || py >= h || isDark(px, py)) break;
                        t += 0.5;
                    }
                    double c1 = t - t0; t0 = t;
                    while (t < maxT)
                    {
                        int px = (int)Math.Round(cx - ax * t), py = (int)Math.Round(cy - ay * t);
                        if (px < 0 || px >= w || py < 0 || py >= h || !isDark(px, py)) break;
                        t += 0.5;
                    }
                    double c0 = t - t0;

                    double c2 = c2Neg + c2Pos;
                    double total = c0 + c1 + c2 + c3 + c4;
                    if (total < 12.0) return 0.0;
                    double m = total / 7.0;
                    double mv = m * 0.45;
                    if (Math.Abs(c0 - m) > mv || Math.Abs(c1 - m) > mv || Math.Abs(c2 - 3.0 * m) > 2.4 * mv ||
                        Math.Abs(c3 - m) > mv || Math.Abs(c4 - m) > mv)
                        return 0.0;
                    return m;
                }

                double mU = TraceAxis(ux, uy);
                double mV = TraceAxis(vx, vy);
                if (mU > 0.0 && mV > 0.0 && Math.Abs(mU - mV) <= Math.Max(1.6, Math.Min(mU, mV) * 0.35))
                    return (mU + mV) * 0.5;
                return 0.0;
            }

            // Strict 49-point oriented 2D concentric square check (3x3 dark core, 5x5 light moat, 7x7 dark frame)
            // plus inward 1-module white separator check along the QR's own (u, v) axes.
            bool VerifyFinder2D(double cx, double cy, double mod, double ux, double uy, double vx, double vy, int sepSignU, int sepSignV)
            {
                if (mod < 1.8) return false;
                int coreDark = 0, coreTotal = 0;
                int moatLight = 0, moatTotal = 0;
                int ringDark = 0, ringTotal = 0;
                for (int gy = -3; gy <= 3; gy++)
                {
                    for (int gx = -3; gx <= 3; gx++)
                    {
                        int px = (int)Math.Round(cx + (gx * ux + gy * vx) * mod);
                        int py = (int)Math.Round(cy + (gx * uy + gy * vy) * mod);
                        if (px < 0 || px >= w || py < 0 || py >= h) return false;
                        bool d = isDark(px, py);
                        int cheb = Math.Max(Math.Abs(gx), Math.Abs(gy));
                        if (cheb <= 1) { coreTotal++; if (d) coreDark++; }
                        else if (cheb == 2) { moatTotal++; if (!d) moatLight++; }
                        else { ringTotal++; if (d) ringDark++; }
                    }
                }
                if (coreDark < 8 || moatLight < 13 || ringDark < 19)
                    return false;

                // Verify the mandatory 1-module light quiet/separator strip on the two inward-facing sides of the finder
                int sepLight = 0, sepTotal = 0;
                for (int s = -3; s <= 3; s++)
                {
                    int px1 = (int)Math.Round(cx + (sepSignU * 4.0 * ux + s * vx) * mod);
                    int py1 = (int)Math.Round(cy + (sepSignU * 4.0 * uy + s * vy) * mod);
                    if (px1 >= 0 && px1 < w && py1 >= 0 && py1 < h)
                    {
                        sepTotal++;
                        if (!isDark(px1, py1)) sepLight++;
                    }
                    int px2 = (int)Math.Round(cx + (s * ux + sepSignV * 4.0 * vx) * mod);
                    int py2 = (int)Math.Round(cy + (s * uy + sepSignV * 4.0 * vy) * mod);
                    if (px2 >= 0 && px2 < w && py2 >= 0 && py2 < h)
                    {
                        sepTotal++;
                        if (!isDark(px2, py2)) sepLight++;
                    }
                }
                return sepTotal >= 8 && sepLight * 10 >= sepTotal * 7;
            }

            // Verifies that the interior of the candidate QR bounding square actually contains a 2D QR data matrix
            // (balanced dark/light density, high 2D horizontal & vertical module transitions, and populated 4th quadrant)
            // so 3 checkboxes, table intersections, or decorative corners on white paper can NEVER trigger a false QR hit.
            bool VerifyQrInteriorDataMatrix(
                double ox, double oy,
                double px, double py,
                double qx, double qy,
                double avgMod, double lp, double lq)
            {
                double spanMods = ((lp + lq) * 0.5) / Math.Max(1.0, avgMod);
                int totalMods = Math.Clamp((int)Math.Round(spanMods) + 7, 21, 177);
                int step = Math.Max(1, totalMods / 25);
                int gridN = (totalMods + step - 1) / step;
                if (gridN < 12) return false;

                double dux = (px - ox) / Math.Max(1.0, spanMods);
                double duy = (py - oy) / Math.Max(1.0, spanMods);
                double dvx = (qx - ox) / Math.Max(1.0, spanMods);
                double dvy = (qy - oy) / Math.Max(1.0, spanMods);

                var sampled = new sbyte[gridN, gridN]; // -1 = finder/skip, 0 = light, 1 = dark
                int dataTotal = 0, dataDark = 0;
                int q4Total = 0, q4Dark = 0;
                int halfMod = totalMods / 2;

                for (int r = 0; r < gridN; r++)
                {
                    int gv = Math.Min(totalMods - 1, r * step);
                    for (int c = 0; c < gridN; c++)
                    {
                        int gu = Math.Min(totalMods - 1, c * step);
                        bool inFinderZone =
                            (gu < 8 && gv < 8) ||
                            (gu >= totalMods - 8 && gv < 8) ||
                            (gu < 8 && gv >= totalMods - 8);
                        if (inFinderZone)
                        {
                            sampled[r, c] = -1;
                            continue;
                        }

                        int sx = (int)Math.Round(ox + (gu - 3.0) * dux + (gv - 3.0) * dvx);
                        int sy = (int)Math.Round(oy + (gu - 3.0) * duy + (gv - 3.0) * dvy);
                        if (sx < 0 || sx >= w || sy < 0 || sy >= h)
                        {
                            sampled[r, c] = -1;
                            continue;
                        }

                        bool dark = isDark(sx, sy);
                        sampled[r, c] = dark ? (sbyte)1 : (sbyte)0;
                        dataTotal++;
                        if (dark) dataDark++;

                        if (gu >= halfMod && gv >= halfMod)
                        {
                            q4Total++;
                            if (dark) q4Dark++;
                        }
                    }
                }

                if (dataTotal < 40 || q4Total < 12) return false;
                double darkFrac = (double)dataDark / dataTotal;
                double q4DarkFrac = (double)q4Dark / q4Total;
                if (darkFrac < 0.18 || darkFrac > 0.82) return false;
                if (q4DarkFrac < 0.15 || q4DarkFrac > 0.85) return false;

                int hPairs = 0, hTrans = 0, vPairs = 0, vTrans = 0;
                for (int r = 0; r < gridN; r++)
                {
                    for (int c = 0; c < gridN; c++)
                    {
                        sbyte cur = sampled[r, c];
                        if (cur < 0) continue;
                        if (c > 0 && sampled[r, c - 1] >= 0)
                        {
                            hPairs++;
                            if (cur != sampled[r, c - 1]) hTrans++;
                        }
                        if (r > 0 && sampled[r - 1, c] >= 0)
                        {
                            vPairs++;
                            if (cur != sampled[r - 1, c]) vTrans++;
                        }
                    }
                }

                if (hPairs < 25 || vPairs < 25) return false;
                double hRate = (double)hTrans / hPairs;
                double vRate = (double)vTrans / vPairs;
                return hRate >= 0.16 && vRate >= 0.16;
            }

            bool VerifyVerticalFinder(int cx, int cy, double expectedMod, out double centerY, out double vMod)
            {
                centerY = cy;
                vMod = expectedMod;
                if (cx < 0 || cx >= w || cy < 0 || cy >= h || !isDark(cx, cy)) return false;

                int y = cy;
                int c2 = 0, c1 = 0, c0 = 0, c3 = 0, c4 = 0;
                while (y >= 0 && isDark(cx, y)) { c2++; y--; }
                int topCenter = y + 1;
                while (y >= 0 && !isDark(cx, y)) { c1++; y--; }
                while (y >= 0 && isDark(cx, y)) { c0++; y--; }

                y = cy + 1;
                while (y < h && isDark(cx, y)) { c2++; y++; }
                int botCenter = y - 1;
                while (y < h && !isDark(cx, y)) { c3++; y++; }
                while (y < h && isDark(cx, y)) { c4++; y++; }

                if (!IsFinderRatio(c0, c1, c2, c3, c4, out vMod)) return false;
                if (Math.Abs(vMod - expectedMod) > Math.Max(1.8, expectedMod * 0.45)) return false;
                centerY = (topCenter + botCenter) * 0.5;
                return true;
            }

            var centers = new List<(double X, double Y, double Mod, int Hits)>();
            int stepY = h > 1100 ? 2 : 1;
            int[] state = new int[5];

            for (int y = 2; y < h - 2; y += stepY)
            {
                Array.Clear(state);
                int curState = 0;
                for (int x = 0; x < w; x++)
                {
                    bool dark = isDark(x, y);
                    if (dark)
                    {
                        if ((curState & 1) == 1) curState++;
                        state[curState]++;
                    }
                    else
                    {
                        if ((curState & 1) == 0)
                        {
                            if (curState == 4)
                            {
                                if (IsFinderRatio(state[0], state[1], state[2], state[3], state[4], out double mod))
                                {
                                    int cx = (int)Math.Round(x - state[4] - state[3] - state[2] * 0.5);
                                    if (VerifyVerticalFinder(cx, y, mod, out double cy, out double vMod))
                                    {
                                        double avgMod = (mod + vMod) * 0.5;
                                        bool merged = false;
                                        for (int k = 0; k < centers.Count; k++)
                                        {
                                            var p = centers[k];
                                            if (Math.Abs(p.X - cx) <= Math.Max(6.0, avgMod * 2.5) &&
                                                Math.Abs(p.Y - cy) <= Math.Max(6.0, avgMod * 2.5))
                                            {
                                                int nh = p.Hits + 1;
                                                centers[k] = ((p.X * p.Hits + cx) / nh, (p.Y * p.Hits + cy) / nh, (p.Mod * p.Hits + avgMod) / nh, nh);
                                                merged = true;
                                                break;
                                            }
                                        }
                                        if (!merged) centers.Add((cx, cy, avgMod, 1));
                                    }
                                }
                                state[0] = state[2]; state[1] = state[3]; state[2] = state[4];
                                state[3] = 1; state[4] = 0;
                                curState = 3;
                            }
                            else
                            {
                                curState++;
                                state[curState]++;
                            }
                        }
                        else
                        {
                            state[curState]++;
                        }
                    }
                }
            }

            // Diagonal 45°/135° finder scan catches 15°–45° tilted phone-scan QR codes missed by axis-aligned scans
            bool VerifyAntiDiagFinder(int cx, int cy, double expectedMod, out double outX, out double outY, out double dMod)
            {
                outX = cx; outY = cy; dMod = expectedMod;
                if (cx < 0 || cx >= w || cy < 0 || cy >= h || !isDark(cx, cy)) return false;
                int c0 = 0, c1 = 0, c2 = 0, c3 = 0, c4 = 0;
                int x = cx, y = cy;
                while (x >= 0 && y < h && isDark(x, y)) { c2++; x--; y++; }
                int xA = x + 1, yA = y - 1;
                while (x >= 0 && y < h && !isDark(x, y)) { c1++; x--; y++; }
                while (x >= 0 && y < h && isDark(x, y)) { c0++; x--; y++; }
                x = cx + 1; y = cy - 1;
                while (x < w && y >= 0 && isDark(x, y)) { c2++; x++; y--; }
                int xB = x - 1, yB = y + 1;
                while (x < w && y >= 0 && !isDark(x, y)) { c3++; x++; y--; }
                while (x < w && y >= 0 && isDark(x, y)) { c4++; x++; y--; }
                if (!IsFinderRatio(c0, c1, c2, c3, c4, out dMod)) return false;
                if (Math.Abs(dMod - expectedMod) > Math.Max(2.2, expectedMod * 0.50)) return false;
                outX = (xA + xB) * 0.5;
                outY = (yA + yB) * 0.5;
                return true;
            }

            int diagStep = Math.Max(2, stepY * 2);
            for (int start = -(h - 4); start < w - 4; start += diagStep)
            {
                Array.Clear(state);
                int curState = 0;
                int x0 = Math.Max(0, start);
                int y0 = Math.Max(0, -start);
                for (int x = x0, y = y0; x < w && y < h; x++, y++)
                {
                    bool dark = isDark(x, y);
                    if (dark)
                    {
                        if ((curState & 1) == 1) curState++;
                        state[curState]++;
                    }
                    else
                    {
                        if ((curState & 1) == 0)
                        {
                            if (curState == 4)
                            {
                                if (IsFinderRatio(state[0], state[1], state[2], state[3], state[4], out double dMod1))
                                {
                                    int back = (int)Math.Round(state[4] + state[3] + state[2] * 0.5);
                                    int cx = x - back, cy = y - back;
                                    if (VerifyAntiDiagFinder(cx, cy, dMod1, out double rx, out double ry, out double dMod2))
                                    {
                                        // Diagonal step spans sqrt(2) pixels per step -> convert to module size in pixels
                                        double avgMod = ((dMod1 + dMod2) * 0.5) * 1.4142;
                                        bool merged = false;
                                        for (int k = 0; k < centers.Count; k++)
                                        {
                                            var p = centers[k];
                                            if (Math.Abs(p.X - rx) <= Math.Max(7.0, avgMod * 2.8) &&
                                                Math.Abs(p.Y - ry) <= Math.Max(7.0, avgMod * 2.8))
                                            {
                                                // Keep existing center/Mod intact so diagonal hits never inflate upright finder module size by sqrt(2)
                                                centers[k] = (p.X, p.Y, p.Mod, p.Hits + 1);
                                                merged = true;
                                                break;
                                            }
                                        }
                                        if (!merged) centers.Add((rx, ry, avgMod, 1));
                                    }
                                }
                                state[0] = state[2]; state[1] = state[3]; state[2] = state[4];
                                state[3] = 1; state[4] = 0;
                                curState = 3;
                            }
                            else { curState++; state[curState]++; }
                        }
                        else state[curState]++;
                    }
                }
            }

            var confirmed = centers.Where(c => c.Hits >= 2).ToList();
            if (confirmed.Count < 3) return;

            var used = new bool[confirmed.Count];
            double scaleX = pageWidthPt / w;
            double scaleY = pageHeightPt / h;

            for (int i = 0; i < confirmed.Count; i++)
            {
                if (used[i]) continue;
                var a = confirmed[i];
                for (int j = i + 1; j < confirmed.Count; j++)
                {
                    if (used[j]) continue;
                    var b = confirmed[j];
                    if (Math.Abs(a.Mod - b.Mod) > Math.Max(2.0, Math.Min(a.Mod, b.Mod) * 0.45)) continue;
                    for (int k = j + 1; k < confirmed.Count; k++)
                    {
                        if (used[k]) continue;
                        var c = confirmed[k];
                        double avgMod = (a.Mod + b.Mod + c.Mod) / 3.0;
                        if (Math.Abs(a.Mod - c.Mod) > Math.Max(2.0, avgMod * 0.45)) continue;

                        static double Dist(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);
                        double dab = Dist(a.X - b.X, a.Y - b.Y);
                        double dac = Dist(a.X - c.X, a.Y - c.Y);
                        double dbc = Dist(b.X - c.X, b.Y - c.Y);
                        double[] d = [dab, dac, dbc];
                        Array.Sort(d);
                        if (d[0] < 18.0 || d[1] > Math.Min(w, h) * 0.85) continue;
                        if (Math.Abs(d[1] - d[0]) > d[0] * 0.18) continue;
                        double expectedHyp = (d[0] + d[1]) * 0.5 * 1.4142;
                        if (Math.Abs(d[2] - expectedHyp) > expectedHyp * 0.14) continue;

                        // Identify right-angle corner O and leg corners P, Q, verify orthogonality
                        (double X, double Y, double Mod, int Hits) oPt, pPt, qPt;
                        if (dab >= dac && dab >= dbc) { oPt = c; pPt = a; qPt = b; }
                        else if (dac >= dab && dac >= dbc) { oPt = b; pPt = a; qPt = c; }
                        else { oPt = a; pPt = b; qPt = c; }

                        double lp = Math.Max(1.0, Dist(pPt.X - oPt.X, pPt.Y - oPt.Y));
                        double lq = Math.Max(1.0, Dist(qPt.X - oPt.X, qPt.Y - oPt.Y));
                        double ux = (pPt.X - oPt.X) / lp, uy = (pPt.Y - oPt.Y) / lp;
                        double vx = (qPt.X - oPt.X) / lq, vy = (qPt.Y - oPt.Y) / lq;
                        if (Math.Abs(ux * vx + uy * vy) > 0.16) continue;

                        // Measure exact module size along the QR's own (u, v) axes on all 3 finders (angle-invariant!)
                        double mO = MeasureOrientedFinderModuleSize(oPt.X, oPt.Y, ux, uy, vx, vy);
                        double mP = MeasureOrientedFinderModuleSize(pPt.X, pPt.Y, ux, uy, vx, vy);
                        double mQ = MeasureOrientedFinderModuleSize(qPt.X, qPt.Y, ux, uy, vx, vy);
                        if (mO < 1.8 || mP < 1.8 || mQ < 1.8) continue;
                        double minMod = Math.Min(mO, Math.Min(mP, mQ));
                        double maxMod = Math.Max(mO, Math.Max(mP, mQ));
                        if (maxMod > minMod * 1.38) continue;
                        avgMod = (mO + mP + mQ) / 3.0;

                        // ISO 18004 Versions 1..40 strictly span 14..170 modules between finder centers
                        double minSpan = avgMod * 12.0;
                        double maxSpan = Math.Min(Math.Min(w, h) * 0.85, avgMod * 175.0);
                        if (d[0] < minSpan || d[1] > maxSpan) continue;

                        if (!VerifyFinder2D(oPt.X, oPt.Y, avgMod, ux, uy, vx, vy, +1, +1) ||
                            !VerifyFinder2D(pPt.X, pPt.Y, avgMod, ux, uy, vx, vy, -1, +1) ||
                            !VerifyFinder2D(qPt.X, qPt.Y, avgMod, ux, uy, vx, vy, +1, -1))
                            continue;

                        if (!VerifyQrInteriorDataMatrix(oPt.X, oPt.Y, pPt.X, pPt.Y, qPt.X, qPt.Y, avgMod, lp, lq))
                            continue;

                        // Project the 4th corner opposite the right-angle finder so rotated QR codes are 100% enclosed
                        double d4x = pPt.X + qPt.X - oPt.X;
                        double d4y = pPt.Y + qPt.Y - oPt.Y;

                        double padPx = avgMod * 4.8;
                        double minX = Math.Max(0, Math.Min(Math.Min(a.X, b.X), Math.Min(c.X, d4x)) - padPx);
                        double maxX = Math.Min(w, Math.Max(Math.Max(a.X, b.X), Math.Max(c.X, d4x)) + padPx);
                        double minY = Math.Max(0, Math.Min(Math.Min(a.Y, b.Y), Math.Min(c.Y, d4y)) - padPx);
                        double maxY = Math.Min(h, Math.Max(Math.Max(a.Y, b.Y), Math.Max(c.Y, d4y)) + padPx);

                        PdfRect candRect = MapImageBoxToPdfRect(minX, minY, maxX, maxY, new PdfPageSize(pageWidthPt, pageHeightPt), w, h, coordMap);

                        bool dup = results.Any(ex =>
                        {
                            double ox = Math.Min(ex.Right, candRect.Right) - Math.Max(ex.Left, candRect.Left);
                            double oy = Math.Min(ex.Top, candRect.Top) - Math.Max(ex.Bottom, candRect.Bottom);
                            if (ox <= 0 || oy <= 0) return false;
                            double inter = ox * oy;
                            double minA = Math.Max(1.0, Math.Min((ex.Right - ex.Left) * (ex.Top - ex.Bottom), (candRect.Right - candRect.Left) * (candRect.Top - candRect.Bottom)));
                            return inter / minA >= 0.45;
                        });
                        if (!dup) results.Add(candRect);
                        used[i] = used[j] = used[k] = true;
                        break;
                    }
                    if (used[i]) break;
                }
            }
        }

        RunQrPass(IsDarkAdaptive);
        RunQrPass(IsDarkGlobal);
        return results;
    }

    /// <param name="terms">What is being blacked out, if the caller knows it. Needed for scans, where nothing can be read under a box.</param>
    public static byte[] ApplyPermanentRedactions(
        byte[] pdfBytes,
        string? password,
        IReadOnlyList<RedactionRegion> regions,
        int burnDpi = 300,
        CancellationToken ct = default,
        IReadOnlyList<string>? terms = null)
        => Redact(pdfBytes, password, regions, burnDpi, ct, terms).Pdf;

    /// <summary>The redacted document, and the pages (from 1) that could not keep their text and became pictures.</summary>
    public sealed record RedactionResult(byte[] Pdf, IReadOnlyList<int> PicturePages, IReadOnlyDictionary<int, string> Why)
    {
        /// <summary>Files that were attached to the document. They are not looked into, so they do not stay.</summary>
        public int FilesTakenOut { get; init; }

        /// <summary>For the user: which pages lost their text, or that none did.</summary>
        public string Note => PageNote + (FilesTakenOut == 0 ? "" : $" {Words.N(FilesTakenOut, "attached file")} {(FilesTakenOut == 1 ? "was" : "were")} taken out of the PDF, because {(FilesTakenOut == 1 ? "it" : "they")} could contain the same.");

        private string PageNote => PicturePages.Count == 0
            ? "The rest of each page is still real text."
            : $"{(PicturePages.Count == 1 ? "Page" : "Pages")} {string.Join(", ", PicturePages.Take(12))}{(PicturePages.Count > 12 ? $" and {PicturePages.Count - 12} more" : "")} became {(PicturePages.Count == 1 ? "a picture" : "pictures")}, because removing only the covered parts could not be proven safe there. Run OCR to search {(PicturePages.Count == 1 ? "it" : "them")}.";
    }

    /// <summary>
    /// Takes everything under the boxes out of the file and leaves the rest of the page as it is, so it can still be edited, marked and searched.
    /// Every other text of the file (comments, form fields, words for screen readers) loses what was blacked out too; without any box only that is done.
    /// Each page is then compared with the original. A page that this cannot be proven for becomes a picture without any text.
    /// </summary>
    public static RedactionResult Redact(byte[] pdfBytes, string? password, IReadOnlyList<RedactionRegion> regions, int burnDpi = 300, CancellationToken ct = default, IReadOnlyList<string>? terms = null)
    {
        if (pdfBytes is null || pdfBytes.Length == 0 || regions.Count == 0 && terms is not { Count: > 0 }) return new(pdfBytes ?? [], [], new Dictionary<int, string>());
        var sw = Stopwatch.StartNew();
        int dpi = Math.Clamp(burnDpi, 150, 300);
        Dictionary<int, List<PdfRect>> byPage = regions.GroupBy(r => r.PageIndex).ToDictionary(g => g.Key, g => g.Select(x => x.Rect).ToList());

        PdfEngine asGiven = PdfEngine.OpenBytes(pdfBytes, "redact_src.pdf", "redact_src.pdf", password), engine = asGiven;
        try
        {
            // Fail closed: a redaction that cannot be applied must never be silently dropped.
            List<int> missingPages = byPage.Keys.Where(k => k < 0 || k >= engine.PageCount).OrderBy(k => k).ToList();
            if (missingPages.Count > 0)
                throw new InvalidOperationException(
                    $"Nothing was redacted: some areas are on pages that do not exist in this document ({string.Join(", ", missingPages.Select(k => k + 1))}). Nothing was changed.");
            List<PdfPageSize> sizes = [.. engine.PageSizes];
            (Func<string, bool, bool> reveals, Func<string, bool, string> without) = RevealTest(engine, regions, terms ?? []);

            try
            {
                byte[]? ready = null;
                if (engine.PagesWithAnnotations().Count > 0)
                {
                    byte[] plain = PdfComposer.Prepare(pdfBytes, password);
                    ready = PdfComposer.BlackNotes(plain, without) is { } blacked ? PdfComposer.Prepare(blacked, null) : null;
                    // A highlight may come without a picture of itself; the viewer draws it. On the page it needs one
                    if (PdfComposer.PagesWithBareNotes(ready ?? plain, byPage.Keys) is { Count: > 0 } bare) ready = PdfOperations.WithDrawnNotes(ready ?? plain, bare);
                }
                if (ready is not null)
                {
                    (pdfBytes, password) = (ready, null);
                    engine.Dispose();
                    engine = PdfEngine.OpenBytes(pdfBytes, "redact_src.pdf", "redact_src.pdf");
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or FormatException or ArgumentException or InvalidCastException or NotSupportedException) { AppLogger.Warn("Redact", "Comments and fields were not looked through", ex.Message); }

            var why = new Dictionary<int, string>(); // without anything from the document
            var pictures = new Dictionary<int, BurnedPage>();
            BurnedPage Picture(int page)
            {
                ct.ThrowIfCancellationRequested();
                return pictures.TryGetValue(page, out BurnedPage? done) ? done : pictures[page] = PictureOf(engine, page, byPage[page], dpi);
            }

            try
            {
                byte[] prepared = PdfComposer.Prepare(pdfBytes, password);
                var asPicture = new HashSet<int>();
                while (true)
                {
                    byte[] result = PdfComposer.Burn(prepared, byPage, Picture, asPicture, reveals, without, why, out Dictionary<int, CutReport> cut, out int files);
                    asPicture.UnionWith(pictures.Keys);
                    List<int> doubtful = VerifyBurned(engine, result, sizes, asPicture, byPage, cut, why, ct);
                    if (doubtful.Count > 0) { asPicture.UnionWith(doubtful); continue; }
                    AppLogger.Action("Redact", $"Permanently applied {regions.Count} redaction(s) on {byPage.Count} page(s), {asPicture.Count} of them as pictures, in {sw.ElapsedMilliseconds}ms");
                    foreach (var (p, reason) in why) AppLogger.Info("Redact", $"Page {p + 1} became a picture: {reason}");
                    return new(result, [.. asPicture.Order().Select(p => p + 1)], why) { FilesTakenOut = files };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLogger.Warn("Redact", "The document structure is unusual", ex.Message);
                LeftOut.Say(PdfOperations.OnlyPages);
                byte[] rebuilt = SpliceBurnedPages(pdfBytes, password, byPage.Keys.ToDictionary(p => p, Picture), sizes);
                // The notes of the other pages came along
                try { rebuilt = PdfComposer.Burn(PdfComposer.Prepare(rebuilt, null), new Dictionary<int, List<PdfRect>>(), Picture, new HashSet<int>(), reveals, without, [], out _, out _); }
                catch (Exception again) when (again is not OperationCanceledException) { AppLogger.Warn("Redact", "Comments of the rebuilt document were not searched", again.Message); }
                return new(rebuilt, [.. byPage.Keys.Order().Select(p => p + 1)], byPage.Keys.ToDictionary(p => p, _ => "unusual document"));
            }
        }
        finally { engine.Dispose(); asGiven.Dispose(); }
    }

    private static BurnedPage PictureOf(PdfEngine engine, int pageIdx, List<PdfRect> rects, int dpi)
    {
        PdfPageSize sz = engine.PageSizes[pageIdx];
        double rawW = sz.WidthPt / 72.0 * dpi;
        double rawH = sz.HeightPt / 72.0 * dpi;
        double maxSide = Math.Max(rawW, rawH);
        if (maxSide > 3800.0)
        {
            double shrink = 3800.0 / maxSide;
            rawW *= shrink;
            rawH *= shrink;
        }
        int pxW = Math.Max(64, (int)Math.Round(rawW));
        int pxH = Math.Max(64, (int)Math.Round(rawH));

        BitmapSource rendered = engine.RenderPage(pageIdx, pxW, pxH, rotationSteps: 0, dpi: dpi, forPrint: false, lcdText: false);
        PageCoordMap map = engine.GetPageCoordMap(pageIdx, pxW, pxH, rotationSteps: 0);

        var wb = new WriteableBitmap(new FormatConvertedBitmap(rendered, PixelFormats.Bgr32, null, 0));
        int stride = wb.BackBufferStride;
        byte[] pixels = new byte[stride * pxH];
        wb.CopyPixels(pixels, stride, 0);

        if (!map.IsValid)
            throw new InvalidOperationException($"Redaction aborted: invalid page coordinate transform on page {pageIdx + 1}.");

        foreach (PdfRect r in rects)
        {
            System.Windows.Rect pxRect = map.PdfRectToDip(r);
            if (pxRect.IsEmpty || double.IsNaN(pxRect.Left) || double.IsInfinity(pxRect.Left))
                continue;
            int x0 = Math.Clamp((int)Math.Floor(pxRect.Left) - 3, 0, pxW - 1);
            int y0 = Math.Clamp((int)Math.Floor(pxRect.Top) - 3, 0, pxH - 1);
            int x1 = Math.Clamp((int)Math.Ceiling(pxRect.Right) + 3, 0, pxW);
            int y1 = Math.Clamp((int)Math.Ceiling(pxRect.Bottom) + 3, 0, pxH);

            for (int y = y0; y < y1; y++)
            {
                int rowOffset = y * stride + x0 * 4;
                int byteLen = (x1 - x0) * 4;
                if (byteLen > 0)
                    Array.Clear(pixels, rowOffset, byteLen);
            }
        }

        return PackPage(pixels, stride, pxW, pxH, map);
    }

    /// <summary>
    /// Tells whether a text outside the pages would give away something that was blacked out. Strict: one common word is enough, which costs
    /// little because such a heading becomes "Page 5". Where nothing can be read under a box, every heading counts as revealing.
    /// </summary>
    private static (Func<string, bool, bool> Reveals, Func<string, bool, string> Without) RevealTest(PdfEngine engine, IReadOnlyList<RedactionRegion> regions, IReadOnlyList<string> known)
    {
        List<string> terms = [.. known, .. ExtractTextUnderRegions(engine, regions)];
        bool blind = known.Count == 0 && regions.Any(r => !engine.GetTextLayout(r.PageIndex).Chars.Any(c => c.HasBox
            && c.MidX >= Math.Min(r.Rect.Left, r.Rect.Right) && c.MidX <= Math.Max(r.Rect.Left, r.Rect.Right)
            && c.MidY >= Math.Min(r.Rect.Bottom, r.Rect.Top) && c.MidY <= Math.Max(r.Rect.Bottom, r.Rect.Top)));
        static IEnumerable<string> Words(string s) => WordRegex().Matches(s).Select(m => m.Value.ToUpperInvariant()).Where(w => w.Length >= 3);
        var words = terms.SelectMany(Words).ToHashSet(StringComparer.Ordinal);
        // A box drawn by hand covers a letter of the next word too; the number under it counts by itself, longest first
        List<string> whole = [.. terms.Concat(terms.SelectMany(t => t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Where(w => w.Count(char.IsDigit) >= 5))
            .Select(NormalizeAlnum).Where(t => t.Length >= 4).Distinct().OrderByDescending(t => t.Length)];
        // One plain word under a box drawn by hand ("Total") is no reason to black out every stamp and field that shows it
        HashSet<string> searched = [.. known.Select(NormalizeAlnum)];
        HashSet<string> single = [.. terms.Where(t => !t.Trim().Any(char.IsWhiteSpace) && t.Count(char.IsDigit) < 5).Select(NormalizeAlnum).Where(t => !searched.Contains(t))];
        List<string> sure = [.. whole.Where(t => !single.Contains(t))];
        string Without(string text, bool seen)
        {
            List<string> gone = seen ? sure : whole;
            if (string.IsNullOrWhiteSpace(text) || gone.Count == 0) return text;
            string left = text;
            while (true)
            {
                var at = new List<int>();
                for (int i = 0; i < left.Length; i++) if (char.IsLetterOrDigit(left[i])) at.Add(i);
                string flat = NormalizeAlnum(left);
                int from = -1, to = -1;
                foreach (string term in gone)
                {
                    for (int i = flat.IndexOf(term, StringComparison.Ordinal); i >= 0; i = flat.IndexOf(term, i + 1, StringComparison.Ordinal))
                    {
                        int a = at[i], z = at[i + term.Length - 1];
                        // A name inside a longer word is another word; a number may be glued to anything
                        if (!term.Any(char.IsDigit) && (a > 0 && char.IsLetter(left[a - 1]) || z + 1 < left.Length && char.IsLetter(left[z + 1]))) continue;
                        (from, to) = (a, z);
                        break;
                    }
                    if (from >= 0) break;
                }
                if (from < 0) break;
                left = left[..from] + "█████" + left[(to + 1)..];
            }
            if (!ReferenceEquals(left, text)) return left;
            string open = Uri.UnescapeDataString(text);
            return open != text && !ReferenceEquals(Without(open, seen), open) ? "█████" : text;
        }
        return ((text, strict) =>
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (strict && (blind || Words(text).Any(words.Contains))) return true;
            string flat = NormalizeAlnum(text), open = NormalizeAlnum(Uri.UnescapeDataString(text));
            return whole.Exists(t => flat.Contains(t, StringComparison.Ordinal) || open.Contains(t, StringComparison.Ordinal));
        }, Without);
    }

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+")]
    private static partial Regex WordRegex();

    /// <summary>The blacked-out picture in the form a PDF stores it; pages without colour take a third of the space.</summary>
    private static BurnedPage PackPage(byte[] bgr32, int stride, int w, int h, PageCoordMap map)
    {
        bool gray = true;
        for (int y = 0; y < h && gray; y++)
            for (int x = 0, i = y * stride; x < w; x++, i += 4)
                if (bgr32[i] != bgr32[i + 1] || bgr32[i] != bgr32[i + 2]) { gray = false; break; }
        int line = gray ? w : w * 3;
        byte[] above = new byte[line], row = new byte[line], difference = new byte[line + 1];
        difference[0] = 2; // PNG filter "up"
        using var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            for (int y = 0; y < h; y++)
            {
                for (int x = 0, i = y * stride, o = 0; x < w; x++, i += 4)
                    if (gray) row[o++] = bgr32[i];
                    else { row[o++] = bgr32[i + 2]; row[o++] = bgr32[i + 1]; row[o++] = bgr32[i]; }
                for (int k = 0; k < line; k++) difference[k + 1] = (byte)(row[k] - above[k]);
                z.Write(difference);
                (above, row) = (row, above);
            }
        System.Windows.Point at = map.DipToPdf(new(0, h)), right = map.DipToPdf(new(w, h)), up = map.DipToPdf(new(0, 0));
        return new BurnedPage(w, h, gray, ms.ToArray(), [right.X - at.X, right.Y - at.Y, up.X - at.X, up.Y - at.Y, at.X, at.Y]);
    }

    /// <summary>
    /// Same pages in the same size; no text on pages that became pictures. A page that kept its text must have lost every letter under the boxes,
    /// kept every other one, and look the same elsewhere. Pages that fail this are returned.
    /// </summary>
    private static List<int> VerifyBurned(PdfEngine source, byte[] pdf, List<PdfPageSize> sizes, HashSet<int> pictures, Dictionary<int, List<PdfRect>> boxes, Dictionary<int, CutReport> cut, Dictionary<int, string> why, CancellationToken ct)
    {
        using var check = PdfEngine.OpenBytes(pdf, "burned.pdf", "burned.pdf");
        if (check.PageCount != sizes.Count) throw new InvalidDataException($"Expected {sizes.Count} pages, got {check.PageCount}.");
        for (int i = 0; i < sizes.Count; i++)
            if (Math.Abs(check.PageSizes[i].WidthPt - sizes[i].WidthPt) > 0.5 || Math.Abs(check.PageSizes[i].HeightPt - sizes[i].HeightPt) > 0.5)
                throw new InvalidDataException($"Page {i + 1} changed its size.");
        foreach (int p in pictures)
            if (check.GetPageCharCount(p) != 0) throw new InvalidDataException($"Page {p + 1} still holds text.");
        var doubtful = new List<int>();
        foreach (var (p, report) in cut)
        {
            ct.ThrowIfCancellationRequested();
            if (WhyNotProven(source, check, p, boxes[p], report) is not { } reason) continue;
            why[p] = reason;
            doubtful.Add(p);
        }
        return doubtful;
    }

    internal static string? WhyNotProven(PdfEngine source, PdfEngine result, int page, List<PdfRect> boxes, CutReport report)
    {
        static bool In(PdfRect r, double x, double y) => x >= Math.Min(r.Left, r.Right) && x <= Math.Max(r.Left, r.Right) && y >= Math.Min(r.Bottom, r.Top) && y <= Math.Max(r.Bottom, r.Top);
        static IEnumerable<TextCharBox> Letters(PdfEngine e, int page) => e.GetTextLayout(page).Chars.Where(c => c.HasBox && c.Unicode > 32 && c.Unicode is not (0xA0 or 0xFFFE or 0xAD));
        List<TextCharBox> after = [.. Letters(result, page)];
        if (after.Exists(c => boxes.Exists(b => In(b, c.MidX, c.MidY)))) {
            TextCharBox c = after.First(c => boxes.Exists(b => In(b, c.MidX, c.MidY)));
            return $"a letter is left under a box (at {c.MidX:0},{c.MidY:0}, width {c.Right - c.Left:0.0}, height {c.Top - c.Bottom:0.0}, in {boxes.Max(b => Math.Min(Math.Min(c.MidX - b.Left, b.Right - c.MidX), Math.Min(b.Top - c.MidY, c.MidY - b.Bottom))):0.0})";
        }

        // Letters cut although their middle lies outside a box may be missing, all others must be there.
        static (uint, int, int) Key(TextCharBox c) => (c.Unicode, (int)Math.Round(c.MidX), (int)Math.Round(c.MidY));
        var have = new Dictionary<(uint, int, int), int>();
        foreach (TextCharBox c in after) have[Key(c)] = have.GetValueOrDefault(Key(c)) + 1;
        bool Take(TextCharBox c)
        {
            var (u, x, y) = Key(c);
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    if (have.TryGetValue((u, x + dx, y + dy), out int n) && n > 0) { have[(u, x + dx, y + dy)] = n - 1; return true; }
            return false;
        }
        foreach (TextCharBox c in Letters(source, page))
            if (!Take(c) && !boxes.Exists(b => In(b, c.MidX, c.MidY)) && !report.Changed.Exists(a => c.MidX >= a.L && c.MidX <= a.R && c.MidY >= a.B && c.MidY <= a.T))
                return $"a letter outside the boxes was lost (at {c.MidX:0},{c.MidY:0})";
        // The letters of a stamp or field are on the page now; that they look the same is checked below
        foreach (var k in have.Keys.ToList()) if (report.Notes.Exists(n => k.Item2 >= n.L - 1 && k.Item2 <= n.R + 1 && k.Item3 >= n.B - 1 && k.Item3 <= n.T + 1)) have[k] = 0;
        if (have.FirstOrDefault(h => h.Value > 0) is { Value: > 0 } extra)
        {
            var near = source.GetTextLayout(page).Chars.Where(c => c.Unicode == extra.Key.Item1).Select(c => (c.HasBox, D: Math.Max(Math.Abs(c.MidX - extra.Key.Item2), Math.Abs(c.MidY - extra.Key.Item3)))).OrderBy(c => c.D).FirstOrDefault();
            return $"a letter moved ({have.Values.Sum()} letters, by {near.D:0.0} points, {near.HasBox})";
        }

        PdfPageSize size = source.PageSizes[page];
        double scale = Math.Min(110.0 / 72, 2200 / Math.Max(size.WidthPt, size.HeightPt));
        int w = Math.Max(32, (int)(size.WidthPt * scale)), h = Math.Max(32, (int)(size.HeightPt * scale));
        PageCoordMap map = source.GetPageCoordMap(page, w, h, rotationSteps: 0);
        if (!map.IsValid) return "the page has no clear size";
        byte[] Shot(PdfEngine e)
        {
            var bmp = new FormatConvertedBitmap(e.RenderPage(page, w, h, rotationSteps: 0, dpi: 72 * scale, forPrint: false, lcdText: false), PixelFormats.Bgr32, null, 0);
            byte[] px = new byte[w * 4 * h];
            bmp.CopyPixels(px, w * 4, 0);
            return px;
        }
        byte[] x = Shot(source), y = Shot(result);
        var skip = new bool[w * h];
        void Leave(double l, double b, double r, double t, double grow)
        {
            System.Windows.Rect a = map.PdfRectToDip(new PdfRect(l - grow, t + grow, r + grow, b - grow));
            for (int row = Math.Max(0, (int)a.Top - 1); row < Math.Min(h, a.Bottom + 2); row++)
                for (int col = Math.Max(0, (int)a.Left - 1); col < Math.Min(w, a.Right + 2); col++) skip[row * w + col] = true;
        }
        foreach (PdfRect b in boxes) Leave(Math.Min(b.Left, b.Right), Math.Min(b.Bottom, b.Top), Math.Max(b.Left, b.Right), Math.Max(b.Bottom, b.Top), 1);
        foreach (var (l, b, r, t) in report.Changed) Leave(l, b, r, t, 0.5);
        int differ = 0;
        static int Apart(byte[] a, int i, byte[] b, int j) => Math.Max(Math.Abs(a[i] - b[j]), Math.Max(Math.Abs(a[i + 1] - b[j + 1]), Math.Abs(a[i + 2] - b[j + 2])));
        // The viewer sets a note on whole points of the screen, the page does not: there each point is compared as the mean of its neighbourhood, one point to each side
        List<System.Windows.Rect> notes = [.. report.Notes.Select(n => map.PdfRectToDip(new PdfRect(n.L, n.T, n.R, n.B)))];
        bool Beside(byte[] a, byte[] b, int k)
        {
            int col = k % w, row = k / w;
            byte[] here = Mean(a, row, col);
            for (int r = Math.Max(0, row - 1); r <= Math.Min(h - 1, row + 1); r++)
                for (int c = Math.Max(0, col - 1); c <= Math.Min(w - 1, col + 1); c++)
                    if (Apart(here, 0, Mean(b, r, c), 0) <= 48) return true;
            return false;
        }
        byte[] Mean(byte[] a, int row, int col)
        {
            int n = 0, p0 = 0, p1 = 0, p2 = 0;
            for (int r = Math.Max(0, row - 1); r <= Math.Min(h - 1, row + 1); r++)
                for (int c = Math.Max(0, col - 1); c <= Math.Min(w - 1, col + 1); c++, n++)
                {
                    int i = (r * w + c) * 4;
                    p0 += a[i]; p1 += a[i + 1]; p2 += a[i + 2];
                }
            return [(byte)(p0 / n), (byte)(p1 / n), (byte)(p2 / n)];
        }
        for (int i = 0, k = 0; k < skip.Length; i += 4, k++)
            if (!skip[k] && Apart(x, i, y, i) > 64
                && !(notes.Exists(n => k % w >= n.Left - 2 && k % w <= n.Right + 2 && k / w >= n.Top - 2 && k / w <= n.Bottom + 2) && Beside(x, y, k) && Beside(y, x, k))) differ++;
        return differ > (report.Pictures > 0 ? 80 : 20) ? $"it looks different outside the boxes ({differ} points)" : null;
    }

    /// <summary>The way out for damaged documents: PDFium copies page content only, so bookmarks, jumps and form data are lost.</summary>
    private static byte[] SpliceBurnedPages(byte[] pdfBytes, string? password, Dictionary<int, BurnedPage> burnedPages, List<PdfPageSize> sizes)
    {
        var scrubbedPagePdfs = burnedPages.ToDictionary(p => p.Key, p => PdfComposer.PicturePage(p.Value, sizes[p.Key]));
        lock (PdfiumNative.SyncRoot)
        {
            SafeHGlobalBuffer? srcMem = null;
            IntPtr srcDoc = IntPtr.Zero;
            IntPtr destDoc = IntPtr.Zero;
            try
            {
                srcMem = SafeHGlobalBuffer.FromBytes(pdfBytes);
                srcDoc = PdfiumNative.FPDF_LoadMemDocument(srcMem.Pointer, pdfBytes.Length, password);
                if (srcDoc == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to load source PDF for redaction splice.");

                destDoc = PdfiumNative.FPDF_CreateNewDocument();
                if (destDoc == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to create output document for redaction.");
                int totalPages = PdfiumNative.FPDF_GetPageCount(srcDoc);
                int cursor = 0;

                for (int p = 0; p < totalPages; p++)
                {
                    if (scrubbedPagePdfs.TryGetValue(p, out byte[]? scrubbedBytes))
                    {
                        SafeHGlobalBuffer? scMem = null;
                        IntPtr scDoc = IntPtr.Zero;
                        try
                        {
                            scMem = SafeHGlobalBuffer.FromBytes(scrubbedBytes);
                            scDoc = PdfiumNative.FPDF_LoadMemDocument(scMem.Pointer, scrubbedBytes.Length, null);
                            if (scDoc == IntPtr.Zero)
                                throw new InvalidOperationException($"Failed to load scrubbed page {p + 1}.");
                            int[] zero = [0];
                            if (!PdfiumNative.FPDF_ImportPagesByIndex(destDoc, scDoc, zero, 1, cursor))
                                throw new InvalidOperationException($"Failed to splice scrubbed page {p + 1}.");
                        }
                        finally
                        {
                            if (scDoc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(scDoc);
                            scMem?.Dispose();
                        }
                    }
                    else
                    {
                        int[] idxArr = [p];
                        if (!PdfiumNative.FPDF_ImportPagesByIndex(destDoc, srcDoc, idxArr, 1, cursor))
                            throw new InvalidOperationException($"Failed to copy untouched page {p + 1}.");
                    }
                    cursor++;
                }

                PdfiumNative.FPDF_CopyViewerPreferences(destDoc, srcDoc);
                return SavePdfiumDocDirectLocked(destDoc);
            }
            finally
            {
                if (destDoc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(destDoc);
                if (srcDoc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(srcDoc);
                srcMem?.Dispose();
            }
        }
    }

    private static byte[] SavePdfiumDocDirectLocked(IntPtr doc)
    {
        using var ms = new MemoryStream(65536);
        byte[]? scratch = null;
        PdfiumNative.WriteBlockCallback writer = (_, pData, size) =>
        {
            if (size == 0) return 1;
            int len = checked((int)size);
            if (scratch is null || scratch.Length < len)
                scratch = new byte[Math.Max(len, 65536)];
            Marshal.Copy(pData, scratch, 0, len);
            ms.Write(scratch, 0, len);
            return 1;
        };
        var fw = new PdfiumNative.FPDF_FILEWRITE { Version = 1, WriteBlock = writer };
        bool ok = PdfiumNative.FPDF_SaveAsCopy(doc, ref fw, PdfiumNative.FPDF_NO_INCREMENTAL);
        GC.KeepAlive(writer);
        if (!ok) throw new InvalidOperationException("PDFium failed to save redacted PDF.");
        return ms.ToArray();
    }
}
