namespace KoraKagaz;

/// <summary>What the bar above a signed PDF says. Kept apart from the viewer so that every case can be tested.</summary>
internal static class SignedBar
{
    internal enum Tone { Good, Unclear, Bad }

    /// <param name="Offer">Whether the online check is still worth offering.</param>
    internal sealed record Message(string Text, Tone Tone, bool Offer);

    /// <param name="asked">The issuers' servers were already asked about this document.</param>
    /// <param name="mayAsk">False in strict offline mode, where nothing is ever offered that goes online.</param>
    internal static Message? For(IReadOnlyList<SignatureVerificationResult> signatures, bool asked, bool mayAsk)
    {
        if (signatures.Count == 0) return null;

        if (signatures.FirstOrDefault(s => s.Verdict == SignatureVerdict.Invalid) is { } bad)
        {
            string why = bad.PostSignChange is PostSignChangeKind.ContentModified or PostSignChangeKind.DocMdpLockViolated
                ? $"This PDF was changed after {bad.SignerName} signed it."
                : !bad.IntegrityValid ? $"The signature of {bad.SignerName} does not match this PDF."
                : bad.StatusSummary.Contains("REVOKED", StringComparison.Ordinal) ? $"The certificate of {bad.SignerName} was cancelled by its issuer."
                : $"The certificate of {bad.SignerName} was not valid for this signature.";
            return new($"{why} Do not rely on this signature.", Tone.Bad, false);
        }

        string start = $"Signed by {Names(signatures)}. Not changed since.";
        if (signatures.All(s => s.Verdict == SignatureVerdict.Valid))
            return new($"{start} The certificate is valid.", Tone.Good, false);

        if (!asked && mayAsk)
            return new($"{start} Check online whether the certificate is still valid?", Tone.Unclear, true);
        if (!asked)
            return new($"{start} The certificate was not checked online, because strict offline mode is on.", Tone.Unclear, false);

        bool unknownIssuer = signatures.Any(s => s.Verdict == SignatureVerdict.Unknown &&
            s.StatusSummary.Contains("Trusted Root", StringComparison.OrdinalIgnoreCase));
        return unknownIssuer
            ? new($"{start} This PC does not know the issuer of the certificate, so who signed is not proven.", Tone.Unclear, false)
            : new($"{start} The issuer's server gave no answer about the certificate.", Tone.Unclear, mayAsk);
    }

    /// <summary>What was found out about one signature, in one or two sentences.</summary>
    internal static string InWords(SignatureVerificationResult s)
    {
        if (s.Verdict == SignatureVerdict.Invalid)
            return s.PostSignChange == PostSignChangeKind.DocMdpLockViolated ? "Changed after signing, although the signer did not allow any change"
                : s.PostSignChange == PostSignChangeKind.ContentModified ? "Changed after it was signed"
                : !s.IntegrityValid ? "Does not match this PDF: it is damaged or was changed"
                : s.StatusSummary.Contains("REVOKED", StringComparison.Ordinal) ? "The certificate was cancelled by its issuer"
                : "The certificate was not valid for this signature";
        string start = s.CoversFullDocument ? "Not changed since it was signed" : "What was signed is unchanged, another signature was added later";
        if (s.Verdict == SignatureVerdict.Valid) return $"{start}. The certificate is valid.";
        if (s.StatusSummary.Contains("Trusted Root", StringComparison.OrdinalIgnoreCase)) return $"{start}. Windows does not know who issued the certificate, so who signed is not proven.";
        if (s.StatusSummary.Contains("expired", StringComparison.OrdinalIgnoreCase)) return $"{start}. The certificate has expired by now, and the time of signing is not proven.";
        return $"{start}. Whether the certificate was cancelled could not be checked.";
    }

    private static string Names(IReadOnlyList<SignatureVerificationResult> signatures)
    {
        string[] names = signatures.Select(s => s.SignerName).Distinct(StringComparer.Ordinal).ToArray();
        return names.Length switch { 1 => names[0], 2 => $"{names[0]} and {names[1]}", _ => $"{names[0]} and {names.Length - 1} others" };
    }
}
