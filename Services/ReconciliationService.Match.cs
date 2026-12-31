using System.Diagnostics;
using System.Text.RegularExpressions;

namespace KoraKagaz;

/// <summary>
/// The matching. Rules that hold throughout: different document numbers are never a match, a blank is never a match,
/// and when two partners are equally good the row is marked for review instead of guessed.
/// </summary>
public static partial class ReconciliationService
{
    private sealed record Candidate(int A, int B, double Score, ReconcileMatchStatus Status, string Key, decimal Variance, string Reason);

    /// <summary>A document number in comparable form. "INV/25-26/0101", "inv-25-26-101" and "INV25260101" are the same.</summary>
    private readonly record struct RefKey(string Plain, string Parts, bool HasSeparators, string LastNumber)
    {
        public bool IsBlank => Plain.Length < 2;

        public static RefKey Of(string? raw)
        {
            string plain = NormalizeReferenceKey(raw);
            if (plain.Length < 2) return new("", "", false, "");
            string[] parts = [.. Regex.Matches(OcrRedactionBridge.NormalizeUnicodeDigits(raw!).ToUpperInvariant(), @"\d+|\p{L}+").Select(m => char.IsDigit(m.Value[0]) ? m.Value.TrimStart('0') is { Length: > 0 } n ? n : "0" : m.Value)];
            return new(plain, string.Join('|', parts), Regex.IsMatch(raw!.Trim(), @"[\s\-_/\\:;\.#]"), parts.LastOrDefault(p => char.IsDigit(p[0])) ?? "");
        }

        public bool SameAs(RefKey o) => !IsBlank && !o.IsBlank && (Parts == o.Parts || (Plain == o.Plain && !(HasSeparators && o.HasSeparators)));

        /// <summary>One wrong character, or only the running number written on one side.</summary>
        public bool AlmostSameAs(RefKey o) => !IsBlank && !o.IsBlank
            && ((LastNumber.Length >= 2 && LastNumber == o.LastNumber && (Parts == LastNumber || o.Parts == o.LastNumber))
                || (Math.Min(Plain.Length, o.Plain.Length) >= 5 && LevenshteinDistance(Plain, o.Plain, 99) <= 1));
    }

    public static ReconciliationResult Reconcile(
        string sourceALabel,
        IReadOnlyList<ReconcileRecord> recordsA,
        string sourceBLabel,
        IReadOnlyList<ReconcileRecord> recordsB,
        ReconcileOptions? options = null)
    {
        var sw = Stopwatch.StartNew();
        ReconcileOptions opt = options ?? new ReconcileOptions();
        (List<ReconcileRecord> listA, List<ReconcileRecord> listB) = OnTheSameAmount(recordsA, recordsB);

        RefKey[] refA = [.. listA.Select(r => opt.MatchByReference ? RefKey.Of(r.ReferenceKey) : default)];
        RefKey[] refB = [.. listB.Select(r => opt.MatchByReference ? RefKey.Of(r.ReferenceKey) : default)];
        var byRef = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int j = 0; j < refB.Length; j++)
            if (!refB[j].IsBlank)
                foreach (string k in new[] { "p" + refB[j].Plain, "t" + refB[j].Parts }) Put(byRef, k, j);

        // A bank's reference and our own voucher number never agree. Then the numbers say nothing, neither for nor against a match.
        int withRefA = refA.Count(r => !r.IsBlank), withRefB = refB.Count(r => !r.IsBlank);
        bool refsComparable = Math.Min(withRefA, withRefB) < 5
            || refA.Count(r => !r.IsBlank && (byRef.ContainsKey("p" + r.Plain) || byRef.ContainsKey("t" + r.Parts))) * 10 >= Math.Min(withRefA, withRefB);

        bool sourceAHasAmounts = listA.Any(x => x.Amount.HasValue), sourceBHasAmounts = listB.Any(x => x.Amount.HasValue);
        bool bothHaveDates = listA.Any(x => x.Date.HasValue) && listB.Any(x => x.Date.HasValue);

        // Many rows carry the same few names, so each pair of texts is compared only once.
        (int[] textA, string[] textsA, HashSet<string>[] wordsA) = DistinctTexts(listA);
        (int[] textB, string[] textsB, HashSet<string>[] wordsB) = DistinctTexts(listB);
        var similarity = new Dictionary<long, double>();
        bool namesRepeat = (textsA.Length + textsB.Length) * 2 < listA.Count + listB.Count;
        double floor = opt.MatchByDescription ? Math.Min(0.76, opt.MinTextSimilarity) : 0;
        double Similarity(int i, int j, bool full)
        {
            if (full || !namesRepeat) return ComputeTextSimilarity(textsA[textA[i]], textsB[textB[j]], wordsA[textA[i]], wordsB[textB[j]], full ? 0 : floor);
            long key = (long)textA[i] * textsB.Length + textB[j]; // (i << 32 | j) would give neighbouring rows the same hash
            if (!similarity.TryGetValue(key, out double v))
                similarity[key] = v = ComputeTextSimilarity(textsA[textA[i]], textsB[textB[j]], wordsA[textA[i]], wordsB[textB[j]], floor);
            return v;
        }

        var candidates = new List<Candidate>();
        var lastA = new int[listB.Count]; // 1 + the row of A that B's row was last compared with

        void Consider(int i, int j)
        {
            ReconcileRecord a = listA[i], b = listB[j];
            bool sameRef = refA[i].SameAs(refB[j]);
            bool refsDiffer = !sameRef && refsComparable && !refA[i].IsBlank && !refB[j].IsBlank;
            bool samePerson = a.PartyId.Length > 0 && a.PartyId == b.PartyId, otherPerson = a.PartyId.Length > 0 && b.PartyId.Length > 0 && !samePerson;

            bool bothHaveAmt = a.Amount.HasValue && b.Amount.HasValue;
            decimal amtA = a.Amount ?? 0m, amtB = b.Amount ?? 0m;
            decimal effB = opt.IgnoreSignOnMatch && bothHaveAmt && Math.Sign(amtA) != Math.Sign(amtB) ? -amtB : amtB;
            decimal variance = Math.Round(amtA - effB, 2), absDiff = Math.Abs(variance);
            bool amtExact = bothHaveAmt && absDiff <= 0.005m, amtWithinTol = bothHaveAmt && absDiff <= opt.AmountTolerance;

            int? days = a.Date.HasValue && b.Date.HasValue ? Math.Abs((a.Date.Value.Date - b.Date.Value.Date).Days) : null;
            bool dateExact = days is null or 0, dateWithinTol = days is null || days <= opt.DateToleranceDays;

            if (!sameRef && (otherPerson || (opt.MatchByDate && !dateWithinTol) || (refsDiffer && !amtWithinTol))) return;
            if (lastA[j] == i + 1) return;
            lastA[j] = i + 1;

            bool dateBlank = opt.MatchByDate && bothHaveDates && a.Date.HasValue != b.Date.HasValue;
            string? amountBlank = a.Amount.HasValue == b.Amount.HasValue ? null
                : sourceAHasAmounts && sourceBHasAmounts ? $"amount missing in {(a.Amount.HasValue ? sourceBLabel : sourceALabel)}" : null;
            bool amountNotCompared = a.Amount.HasValue != b.Amount.HasValue && amountBlank is null;
            string key = FirstNonEmpty(a.ReferenceKey, b.ReferenceKey, ShortDescKey(a.Description));

            void Add(double score, ReconcileMatchStatus status, string reason)
            {
                if (status is ReconcileMatchStatus.ExactMatch or ReconcileMatchStatus.ToleranceMatch)
                {
                    List<string> other = OtherAmountDifferences(a, b, opt.AmountTolerance);
                    if (other.Count > 0) (status, reason) = (ReconcileMatchStatus.ValueMismatch, $"{string.Join(", ", other)}; otherwise: {reason}");
                }
                candidates.Add(new(i, j, score, status, key, variance, reason));
            }

            double text = samePerson ? 1.0 : Similarity(i, j, full: sameRef);

            // 1. The same document number
            if (sameRef)
            {
                if (otherPerson)
                {
                    if (amtWithinTol && dateWithinTol) Add(0.60, ReconcileMatchStatus.NeedsReview, $"Same number, amount and date, but another GSTIN or PAN: {a.PartyId} and {b.PartyId}");
                    return; // number 17 of one supplier has nothing to do with number 17 of another
                }
                if (bothHaveAmt && !amtWithinTol && !dateWithinTol && text < 0.25 && refA[i].Plain.Length <= 4) return; // a short number alone proves nothing
                if (bothHaveAmt && amtExact && !dateBlank && (!opt.MatchByDate || dateExact))
                    Add(1.00, ReconcileMatchStatus.ExactMatch, "Exact reference, amount & date match");
                else if (amtWithinTol && (!opt.MatchByDate || dateWithinTol))
                {
                    var reasons = new List<string>();
                    if (!amtExact) reasons.Add($"amount diff {variance:+#,##0.00;-#,##0.00}");
                    if (days is > 0) reasons.Add($"date drift {days}d");
                    if (dateBlank) reasons.Add("date missing on one side");
                    if (reasons.Count == 0) reasons.Add("matched within tolerance");
                    Add(0.94 - Math.Min(0.06, (double)absDiff * 0.005), ReconcileMatchStatus.ToleranceMatch, $"Ref match ({string.Join(", ", reasons)})");
                }
                else if (bothHaveAmt)
                {
                    var reasons = new List<string>();
                    if (!amtWithinTol) reasons.Add($"amount variance {variance:+#,##0.00;-#,##0.00}{LikelyCause(amtA, amtB)}");
                    if (opt.MatchByDate && !dateWithinTol) reasons.Add($"date drift {days}d");
                    Add(0.85, ReconcileMatchStatus.ValueMismatch, $"Same ref, {string.Join(" & ", reasons)}");
                }
                else if (amountBlank is not null) Add(0.85, ReconcileMatchStatus.ValueMismatch, $"Same ref, {amountBlank}");
                else if (amountNotCompared) Add(0.90, ReconcileMatchStatus.ToleranceMatch, "Ref match, amount not compared: one source has no amounts");
                else if (text >= 0.92 && dateExact && !dateBlank) Add(0.98, ReconcileMatchStatus.ExactMatch, "Exact reference & text match");
                else Add(0.90, ReconcileMatchStatus.ToleranceMatch, $"Ref match ({Math.Round(text * 100)}% text sim)");
                return;
            }

            bool sameText = !opt.MatchByDescription || text >= opt.MinTextSimilarity || (string.IsNullOrWhiteSpace(a.Description) && string.IsNullOrWhiteSpace(b.Description));

            // 2. Two different numbers are two documents, however much the rest agrees. It may also be a typing error, so a person decides.
            if (refsDiffer)
            {
                if (opt.MatchByAmount && sameText)
                    Add((refA[i].AlmostSameAs(refB[j]) ? 0.66 : 0.58) + (amtExact ? 0.01 : 0) + (dateExact ? 0.01 : 0), ReconcileMatchStatus.NeedsReview,
                        $"Same party and amount, but different numbers: {a.ReferenceKey.Trim()} and {b.ReferenceKey.Trim()}");
                return;
            }

            // 3. At least one side has no number: amount, date and text decide
            bool oneRefBlank = refsComparable && refA[i].IsBlank != refB[j].IsBlank;
            if (opt.MatchByAmount && amtWithinTol && sameText)
            {
                if (amtExact && dateExact && !dateBlank && text >= 0.92 && !oneRefBlank)
                {
                    Add(0.96, ReconcileMatchStatus.ExactMatch, "Exact amount, date & description match");
                    return;
                }
                double score = 0.70 + (amtExact ? 0.10 : 0.04) + (dateExact ? 0.06 : 0.04 - 0.02 * (days ?? 0) / Math.Max(1, opt.DateToleranceDays)) + text * 0.08;
                var reasons = new List<string>();
                if (!amtExact) reasons.Add($"amt diff {variance:+#,##0.00;-#,##0.00}");
                if (days is > 0) reasons.Add($"date drift {days}d");
                if (dateBlank) reasons.Add("date missing on one side");
                if (text < 0.95) reasons.Add($"text {Math.Round(text * 100)}%");
                if (oneRefBlank) reasons.Add($"number missing in {(refA[i].IsBlank ? sourceALabel : sourceBLabel)}");
                Add(Math.Min(0.93, score), ReconcileMatchStatus.ToleranceMatch, reasons.Count > 0 ? $"Fuzzy match ({string.Join(", ", reasons)})" : "Amount, date & description match");
                return;
            }

            // 4. The same text with another amount: a changed figure on a named line
            if (!opt.MatchByDescription || text < Math.Max(0.76, opt.MinTextSimilarity)) return;
            if (amountBlank is not null)
                Add(0.62 + text * 0.18, ReconcileMatchStatus.ValueMismatch, $"Description matched ({Math.Round(text * 100)}%), {amountBlank}");
            else if (!bothHaveAmt)
            {
                bool exact = text >= 0.96 && dateExact && !dateBlank && !amountNotCompared && !oneRefBlank;
                Add(0.70 + text * 0.22, exact ? ReconcileMatchStatus.ExactMatch : ReconcileMatchStatus.ToleranceMatch, exact ? "Exact text match" : $"Fuzzy text match ({Math.Round(text * 100)}%)");
            }
            else if (!amtWithinTol)
                Add(0.60 + text * 0.18 + (dateExact ? 0.02 : 0), ReconcileMatchStatus.ValueMismatch,
                    $"Description matched ({Math.Round(text * 100)}%), amount variance {variance:+#,##0.00;-#,##0.00}{LikelyCause(amtA, amtB)}");
        }

        Func<int, IEnumerable<int>> partners = (long)listA.Count * listB.Count <= 400_000
            ? _ => Enumerable.Range(0, listB.Count)
            : LikelyPartners(listA, listB, opt, textA, wordsA, textB, wordsB);
        for (int i = 0; i < listA.Count; i++)
        {
            if (!refA[i].IsBlank)
                foreach (string k in new[] { "p" + refA[i].Plain, "t" + refA[i].Parts })
                    if (byRef.TryGetValue(k, out var hits)) foreach (int j in hits) Consider(i, j);
            foreach (int j in partners(i)) Consider(i, j);
        }

        List<ReconcileMatchRow> rows = Assign(candidates, listA, listB, refA, refB, sourceALabel, sourceBLabel);

        // Exceptions first
        static int Order(ReconcileMatchStatus s) => s switch
        {
            ReconcileMatchStatus.ValueMismatch => 0,
            ReconcileMatchStatus.NeedsReview => 1,
            ReconcileMatchStatus.OnlyInA => 2,
            ReconcileMatchStatus.OnlyInB => 3,
            ReconcileMatchStatus.ToleranceMatch => 4,
            _ => 5
        };
        rows = [.. rows.OrderBy(r => Order(r.Status)).ThenByDescending(r => Math.Abs(r.Variance)).ThenBy(r => r.ItemA?.RecordIndex ?? int.MaxValue).ThenBy(r => r.ItemB?.RecordIndex ?? int.MaxValue)];

        // Nothing vanishes and nothing is counted twice.
        if (rows.Count(r => r.ItemA is not null) != listA.Count || rows.Count(r => r.ItemB is not null) != listB.Count
            || rows.Sum(r => r.ItemA?.Amount ?? 0m) != listA.Sum(r => r.Amount ?? 0m) || rows.Sum(r => r.ItemB?.Amount ?? 0m) != listB.Sum(r => r.Amount ?? 0m))
            throw new InvalidOperationException("The result does not contain every row of both files, so it is not shown. Please report this with the log file.");

        int Count(ReconcileMatchStatus s) => rows.Count(r => r.Status == s);
        decimal totA = listA.Sum(r => r.Amount ?? 0m), totB = listB.Sum(r => r.Amount ?? 0m);
        var result = new ReconciliationResult(sourceALabel, sourceBLabel, listA, listB, rows, Count(ReconcileMatchStatus.ExactMatch), Count(ReconcileMatchStatus.ToleranceMatch),
            Count(ReconcileMatchStatus.ValueMismatch), Count(ReconcileMatchStatus.OnlyInA), Count(ReconcileMatchStatus.OnlyInB), totA, totB, Math.Round(totA - totB, 2), sw.ElapsedMilliseconds)
        { NeedsReviewCount = Count(ReconcileMatchStatus.NeedsReview) };
        AppLogger.Action("Reconcile", $"Reconciled '{sourceALabel}' ({listA.Count}) vs '{sourceBLabel}' ({listB.Count}): {result.ExactCount} exact, {result.ToleranceCount} tol, {result.MismatchCount} mismatch, {result.NeedsReviewCount} review, {result.OnlyInACount} only-A, {result.OnlyInBCount} only-B in {sw.ElapsedMilliseconds}ms");
        return result;
    }

    private static void Put<TKey>(Dictionary<TKey, List<int>> index, TKey key, int row) where TKey : notnull
    {
        if (!index.TryGetValue(key, out var list)) index[key] = list = [];
        list.Add(row);
    }

    private static (int[] TextOfRow, string[] Texts, HashSet<string>[] Words) DistinctTexts(List<ReconcileRecord> rows)
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        int[] ofRow = [.. rows.Select(r => ids.TryGetValue(r.Description, out int id) ? id : ids[r.Description] = ids.Count)];
        string[] texts = [.. ids.OrderBy(p => p.Value).Select(p => p.Key)];
        return (ofRow, [.. texts.Select(PlainText)], [.. texts.Select(TokenizeForFuzzy)]);
    }

    /// <summary>One file leads with the invoice value and the other with the taxable value: then the figure that both have is compared.</summary>
    private static (List<ReconcileRecord>, List<ReconcileRecord>) OnTheSameAmount(IReadOnlyList<ReconcileRecord> a, IReadOnlyList<ReconcileRecord> b)
    {
        static string Main(IReadOnlyList<ReconcileRecord> rows) => rows.GroupBy(r => r.AmountLabel).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? "";
        static bool Has(IReadOnlyList<ReconcileRecord> rows, string label) => label.Length > 0 && rows.Any(r => r.OtherAmounts?.ContainsKey(label) == true);
        static List<ReconcileRecord> By(IReadOnlyList<ReconcileRecord> rows, string label) => [.. rows.Select(r =>
        {
            if (r.AmountLabel == label) return r;
            var others = r.OtherAmounts?.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) ?? [];
            decimal? amount = others.Remove(label, out decimal v) ? v : null;
            if (r.Amount is decimal old && r.AmountLabel.Length > 0) others[r.AmountLabel] = old;
            return r with { Amount = amount, AmountLabel = label, OtherAmounts = others };
        })];
        string mainA = Main(a), mainB = Main(b);
        if (mainA == mainB) return ([.. a], [.. b]);
        if (Has(b, mainA)) return ([.. a], By(b, mainA));
        if (Has(a, mainB)) return (By(a, mainB), [.. b]);
        return ([.. a], [.. b]);
    }

    /// <summary>For large files: only rows with a near amount, or with a rare common word in the same days, are worth comparing.</summary>
    private static Func<int, IEnumerable<int>> LikelyPartners(List<ReconcileRecord> listA, List<ReconcileRecord> listB, ReconcileOptions opt,
        int[] textA, HashSet<string>[] wordsA, int[] textB, HashSet<string>[] wordsB)
    {
        decimal step = Math.Max(1m, opt.AmountTolerance);
        long Bucket(decimal v) => (long)Math.Round(Math.Abs(v) / step);
        int DayOf(ReconcileRecord r) => opt.MatchByDate && r.Date is DateTime d ? (int)(d.Date - DateTime.UnixEpoch).TotalDays : int.MinValue;
        var byAmount = new Dictionary<long, List<int>>();
        var byWord = new Dictionary<(string, int), List<int>>();
        var byWordAnyDay = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int j = 0; j < listB.Count; j++)
        {
            if (listB[j].Amount is decimal v) Put(byAmount, Bucket(v), j);
            foreach (string w in wordsB[textB[j]])
            {
                Put(byWord, (w, DayOf(listB[j])), j);
                Put(byWordAnyDay, w, j);
            }
        }
        return Partners;

        IEnumerable<int> Partners(int i)
        {
            if (listA[i].Amount is decimal v)
                for (long d = -1; d <= 1; d++)
                    if (byAmount.TryGetValue(Bucket(v) + d, out var near)) foreach (int j in near) yield return j;

            int day = DayOf(listA[i]);
            var lists = new List<List<int>>();
            foreach (string w in wordsA[textA[i]])
            {
                if (day == int.MinValue) { if (byWordAnyDay.TryGetValue(w, out var any)) lists.Add(any); continue; }
                if (byWord.TryGetValue((w, int.MinValue), out var undated)) lists.Add(undated);
                for (int d = -opt.DateToleranceDays; d <= opt.DateToleranceDays; d++)
                    if (byWord.TryGetValue((w, day + d), out var then)) lists.Add(then);
            }
            int compared = 0;
            foreach (List<int> l in lists.Where(l => l.Count <= 400).OrderBy(l => l.Count))
            {
                foreach (int j in l) yield return j;
                if ((compared += l.Count) >= 150) break; // rarest words first; what is left are words that every row has
            }
        }
    }

    /// <summary>Best pairs first, each row once. Among equally good pairs as many rows as possible find a partner; if some must go without, that is said.</summary>
    private static List<ReconcileMatchRow> Assign(List<Candidate> candidates, List<ReconcileRecord> listA, List<ReconcileRecord> listB, RefKey[] refA, RefKey[] refB, string labelA, string labelB)
    {
        var rows = new List<ReconcileMatchRow>(Math.Max(listA.Count, listB.Count));
        var usedA = new bool[listA.Count];
        var usedB = new bool[listB.Count];
        var twinOfA = new Dictionary<int, string>();
        var twinOfB = new Dictionary<int, string>();
        static (string, DateTime?, decimal?, string) Content(ReconcileRecord r, RefKey k) => (k.Plain, r.Date, r.Amount, r.Description.Trim().ToUpperInvariant());

        foreach (var level in candidates.GroupBy(c => (Score: Math.Round(c.Score, 4), c.Status)).OrderByDescending(g => g.Key.Score).ThenBy(g => g.Key.Status))
        {
            List<Candidate> free = [.. level.Where(c => !usedA[c.A] && !usedB[c.B]).OrderBy(c => c.A).ThenBy(c => c.B)];
            var ofA = free.GroupBy(c => c.A).ToDictionary(g => g.Key, g => g.ToList());
            var ofB = free.GroupBy(c => c.B).ToDictionary(g => g.Key, g => g.ToList());
            var visited = new HashSet<int>();
            foreach (int start in ofA.Keys)
            {
                if (!visited.Add(start)) continue;
                // Every row that is tied to this one
                var groupA = new List<int> { start };
                var groupB = new List<int>();
                var inB = new HashSet<int>();
                for (int k = 0; k < groupA.Count; k++)
                    foreach (Candidate c in ofA[groupA[k]])
                        if (inB.Add(c.B))
                        {
                            groupB.Add(c.B);
                            foreach (Candidate back in ofB[c.B]) if (visited.Add(back.A)) groupA.Add(back.A);
                        }

                Dictionary<int, Candidate> chosen = PairUp(groupA, ofA);
                bool contested = chosen.Count < groupA.Count || chosen.Count < groupB.Count;
                bool alikeA = groupA.Select(i => Content(listA[i], refA[i])).Distinct().Count() == 1, alikeB = groupB.Select(j => Content(listB[j], refB[j])).Distinct().Count() == 1;
                // With equal rows on the crowded side it does not matter which one is taken.
                bool unsure = contested && level.Key.Status is ReconcileMatchStatus.ExactMatch or ReconcileMatchStatus.ToleranceMatch
                    && ((chosen.Count < groupA.Count && !alikeA) || (chosen.Count < groupB.Count && !alikeB));

                foreach (Candidate c in chosen.Values)
                {
                    usedA[c.A] = usedB[c.B] = true;
                    string reason = c.Reason;
                    ReconcileMatchStatus status = c.Status;
                    if (unsure)
                    {
                        status = ReconcileMatchStatus.NeedsReview;
                        string others = groupB.Count > 1 ? Places(ofA[c.A].Select(x => x.B).Where(j => j != c.B), listB) : Places(groupA.Where(i => i != c.A), listA);
                        reason = $"Equally good partner: {others}. {reason}";
                    }
                    rows.Add(new ReconcileMatchRow(status, c.Score, c.Key, listA[c.A], listB[c.B], c.Variance, reason));
                }
                if (!contested) continue;
                if (alikeA) foreach (int i in groupA.Where(i => !usedA[i])) twinOfA[i] = listA[groupA.First(x => usedA[x])].SourceLocator;
                if (alikeB) foreach (int j in groupB.Where(j => !usedB[j])) twinOfB[j] = listB[groupB.First(x => usedB[x])].SourceLocator;
            }
        }

        for (int i = 0; i < listA.Count; i++)
            if (!usedA[i])
                rows.Add(new(ReconcileMatchStatus.OnlyInA, 0.0, FirstNonEmpty(listA[i].ReferenceKey, ShortDescKey(listA[i].Description)), listA[i], null, listA[i].Amount ?? 0m,
                    $"Present in {labelA}, missing in {labelB}{(twinOfA.TryGetValue(i, out string? twin) ? $". Same as {twin}: possibly entered twice" : "")}"));
        for (int j = 0; j < listB.Count; j++)
            if (!usedB[j])
                rows.Add(new(ReconcileMatchStatus.OnlyInB, 0.0, FirstNonEmpty(listB[j].ReferenceKey, ShortDescKey(listB[j].Description)), null, listB[j], -(listB[j].Amount ?? 0m),
                    $"Present in {labelB}, missing in {labelA}{(twinOfB.TryGetValue(j, out string? twin) ? $". Same as {twin}: possibly entered twice" : "")}"));
        return rows;
    }

    private static string Places(IEnumerable<int> rows, List<ReconcileRecord> list)
    {
        List<string> at = [.. rows.Select(i => list[i].SourceLocator)];
        return string.Join(", ", at.Take(3)) + (at.Count > 3 ? $" and {at.Count - 3} more" : "");
    }

    /// <summary>As many pairs as possible (augmenting paths). Very large groups consist of equal rows, where taking the first free one is as good.</summary>
    private static Dictionary<int, Candidate> PairUp(List<int> groupA, Dictionary<int, List<Candidate>> ofA)
    {
        var byB = new Dictionary<int, Candidate>();
        bool Find(int i, HashSet<int> tried)
        {
            foreach (Candidate c in ofA[i]) if (!byB.ContainsKey(c.B)) { byB[c.B] = c; return true; }
            if (groupA.Count > 400) return false;
            foreach (Candidate c in ofA[i])
                if (tried.Add(c.B) && Find(byB[c.B].A, tried)) { byB[c.B] = c; return true; }
            return false;
        }
        foreach (int i in groupA) Find(i, []);
        return byB;
    }

    /// <summary>What an accountant would suspect when two amounts differ in a typical way.</summary>
    private static string LikelyCause(decimal a, decimal b)
    {
        if (a == 0m || b == 0m || a == b) return "";
        if (a == -b) return " (opposite sign)";
        decimal x = Math.Abs(a), y = Math.Abs(b), more = Math.Max(x, y), less = Math.Min(x, y);
        if (more == less * 10 || more == less * 100) return " (decimal point or a zero too many)";
        static string Digits(decimal v) => new([.. v.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture).Where(char.IsDigit)]);
        string dx = Digits(x), dy = Digits(y);
        if (dx.Length != dy.Length) return "";
        int[] at = [.. Enumerable.Range(0, dx.Length).Where(i => dx[i] != dy[i])];
        return at.Length == 2 && at[1] == at[0] + 1 && dx[at[0]] == dy[at[1]] && dx[at[1]] == dy[at[0]] ? " (two digits swapped)" : at.Length == 1 ? " (one digit differs)" : "";
    }
}
