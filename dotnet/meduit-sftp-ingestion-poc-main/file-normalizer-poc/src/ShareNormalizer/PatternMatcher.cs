using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Meduit.ShareNormalizer
{
    internal static class PatternMatcher
    {
        //
        // Default minimum fuzzy score.
        // Later we can move this to Config.
        //
        private const double MinimumScore = 0.60;

        /// <summary>
        /// How similar two TOKENS must be (edit-distance percentage) before they count as the same
        /// token despite not matching exactly or by substring - see the near-miss block in
        /// CalculateScore. Set high enough that genuinely different codes stay different: "RMPPBD"
        /// vs "RMPBD" is 83.3% and matches, while "RMPBADDEBTDECEASED" vs "RMPBD" is 27.8% and does
        /// not, so a typo is forgiven without the two enables of that client being confused.
        /// </summary>
        private const double NearMissTokenSimilarityPercent = 80.0;

        /// <summary>
        /// Edit-distance similarity of two tokens, as a percentage. Mirrors
        /// FileListCatalog.SimilarityPercent so client-name and pattern-token matching agree on what
        /// "similar" means rather than each having its own notion.
        /// </summary>
        private static double TokenSimilarityPercent(string a, string b)
        {
            if (string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b))
                return 100.0;

            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return 0.0;

            int[] prev = new int[b.Length + 1];
            int[] curr = new int[b.Length + 1];

            for (int j = 0; j <= b.Length; j++)
                prev[j] = j;

            for (int i = 1; i <= a.Length; i++)
            {
                curr[0] = i;

                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;

                    curr[j] =
                        Math.Min(
                            Math.Min(curr[j - 1] + 1, prev[j] + 1),
                            prev[j - 1] + cost);
                }

                int[] swap = prev;
                prev = curr;
                curr = swap;
            }

            int distance = prev[b.Length];
            int max = Math.Max(a.Length, b.Length);

            return (1.0 - (double)distance / max) * 100.0;
        }

        /// <summary>
        /// Internal candidate used while comparing multiple patterns.
        /// </summary>
        private sealed class Candidate
        {
            public FileEntry Entry;

            public double Score;
        }

        /// <summary>
        /// Resolves the correct Enable for the supplied filename. An enable folder is used whenever
        /// the client has ANY real (non-blank, non-"N/A") enable at all - the file is never left
        /// unresolved just because nothing matched confidently (see notes/
        /// Normalization_Process_Issue.md). Returns null ONLY when every row for this client has a
        /// blank/"N/A" Enable value (no real enable exists to place the file into).
        ///
        /// Matching order
        ///
        /// 1. Exact regex match (single match wins outright; multiple matches prefer NEW BUSINESS,
        ///    else the first).
        /// 2. Best fuzzy score among all non-blank-enable entries with a usable pattern - ALWAYS
        ///    picked, even below the confidence threshold (flagged via LowConfidenceMatch, not
        ///    withheld); ties prefer NEW BUSINESS, else the first.
        /// 3. No entry had a scoreable pattern at all - a single remaining non-blank enable is used
        ///    outright; multiple prefer NEW BUSINESS, else the first.
        /// 4. No non-blank enable exists for this client at all -&gt; null (client-level folder, no
        ///    Enable subfolder - the one legitimate case for that layout).
        /// </summary>
        public static EnableResolution Resolve(
            List<FileEntry> entries,
            string fileName)
        {
            if (entries == null || entries.Count == 0)
                return null;

            string input =
                Path.GetFileName(fileName);

            //
            // ---------------------------------------------------------
            // STEP 1
            // Exact regex matching
            // ---------------------------------------------------------
            //
            List<FileEntry> regexMatches =
                new List<FileEntry>();

            foreach (FileEntry entry in entries)
            {
                if (entry.FileNameRegex == null)
                    continue;

                if (entry.FileNameRegex.IsMatch(input))
                {
                    regexMatches.Add(entry);
                }
            }

            if (regexMatches.Count == 1)
            {
                return new EnableResolution
                {
                    Entry = regexMatches[0]
                };
            }

            if (regexMatches.Count > 1)
            {
                FileEntry newBusiness =
                    regexMatches.FirstOrDefault(IsNewBusiness);

                return new EnableResolution
                {
                    Entry = newBusiness ?? regexMatches[0],
                    MultipleMatches = true,
                    UsedNewBusinessFallback = newBusiness != null
                };
            }

            //
            // ---------------------------------------------------------
            // STEP 2
            // Fuzzy Matching - ALWAYS place the file in whichever real (non-blank) enable's pattern
            // scores highest, even below MinimumScore.
            // ---------------------------------------------------------
            // Per notes/Normalization_Process_Issue.md: an enable folder must be used whenever the
            // client has ANY real enable at all - a low fuzzy score is a reason to flag the pick as
            // low-confidence for later SME review (see LowConfidenceMatch below), NOT a reason to
            // leave the file unresolved. The previous MinimumScore gate here caused exactly the
            // reported bug: a client whose only enable is NOT "New Business" typed (e.g. Buena_Epic's
            // sole Inventory-typed BVRIRO, or Community_General_Hospital's sole Inventory-typed
            // CGHRIRO) had every non/low-scoring file fall through this step entirely and land in a
            // bare client-level year_month folder, even though there was nowhere else - and could
            // only ever have gone - but that one enable.
            //

            List<Candidate> candidates =
                new List<Candidate>();

            foreach (FileEntry entry in entries)
            {
                if (IsBlankOrNotApplicable(entry.Enable))
                    continue;

                if (string.IsNullOrWhiteSpace(entry.FilePattern))
                    continue;

                double score =
                    CalculateScore(
                        entry.FilePattern,
                        input);

                candidates.Add(
                    new Candidate
                    {
                        Entry = entry,
                        Score = score
                    });
            }

            if (candidates.Count > 0)
            {
                double highest =
                    candidates.Max(c => c.Score);

                List<Candidate> winners =
                    candidates
                    .Where(c => Math.Abs(c.Score - highest) < 0.0001)
                    .ToList();

                bool lowConfidence = highest < MinimumScore;

                if (winners.Count == 1)
                {
                    return new EnableResolution
                    {
                        Entry = winners[0].Entry,
                        LowConfidenceMatch = lowConfidence
                    };
                }

                Candidate preferred =
                    winners.FirstOrDefault(c => IsNewBusiness(c.Entry));

                return new EnableResolution
                {
                    Entry = preferred != null
                        ? preferred.Entry
                        : winners[0].Entry,

                    MultipleMatches = true,

                    UsedNewBusinessFallback =
                        preferred != null,

                    LowConfidenceMatch = lowConfidence
                };
            }

            //
            // ---------------------------------------------------------
            // STEP 3
            // No entry had a usable (non-blank) FilePattern to score at all - e.g. every row's
            // pattern is free text BuildPatternRegex can't parse (like "USE INVENTORY FILE
            // (PLACEMENT)"). Still place the file in a real enable rather than leaving it
            // unresolved, as long as one exists (regardless of FileType - Inventory/Withdrawal/DI
            // are just as valid a destination as New Business when it's the only option): a single
            // distinct non-blank enable is used outright; multiple distinct non-blank enables prefer
            // a NEW BUSINESS-typed one as the most reasonable default intake path, else just the
            // first. "N/A"/blank-enable rows are excluded from candidacy entirely (see
            // IsBlankOrNotApplicable) - even as the sole remaining candidate, resolving to a
            // placeholder isn't a real answer.
            // ---------------------------------------------------------
            //

            List<FileEntry> nonBlankEntries =
                entries
                .Where(e => !IsBlankOrNotApplicable(e.Enable))
                .ToList();

            if (nonBlankEntries.Count > 0)
            {
                List<string> distinctEnables =
                    nonBlankEntries
                    .Select(e => (e.Enable ?? "").Trim().ToUpperInvariant())
                    .Distinct()
                    .ToList();

                if (distinctEnables.Count == 1)
                {
                    return new EnableResolution
                    {
                        Entry = nonBlankEntries[0]
                    };
                }

                FileEntry newBusinessEntry =
                    nonBlankEntries.FirstOrDefault(IsNewBusiness);

                return new EnableResolution
                {
                    Entry = newBusinessEntry ?? nonBlankEntries[0],
                    MultipleMatches = true,
                    UsedNewBusinessFallback = newBusinessEntry != null
                };
            }

            //
            // ---------------------------------------------------------
            // STEP 4
            // No real enable exists for this client at all - every row's Enable is blank/N-A. This
            // is the ONE legitimate case where the file lands in the client-level year_month folder
            // with no Enable subfolder (see Scanner.cs).
            // ---------------------------------------------------------
            //

            return null;
        }

        /// <summary>
        /// True for a blank Enable cell, or one of the placeholder values ("N/A", "NA") FILE_LIST.xlsx
        /// uses for rows that are intentionally not tied to a real enable (e.g. management-only
        /// payment/transaction files) - these must never be used as a folder name (see Scanner.cs,
        /// which sanitizes an unguarded "N/A" into a literal "N_A" folder - notes/Normalization_
        /// Enable_Issue.md) nor as the sole basis for the Step 3 fallback above.
        /// </summary>
        internal static bool IsBlankOrNotApplicable(string enable)
        {
            if (string.IsNullOrWhiteSpace(enable))
                return true;

            string trimmed = enable.Trim();
            return trimmed.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals("NA", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals("N_A", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// How alike two real FILE NAMES are, 0-100, with the same tokenizer and scoring as a pattern
        /// match - each name is scored against the other and the higher result is kept (2026-11-19,
        /// Config.WeakEnableSameFeedPercent). Used to tell a file from a DIFFERENT feed ("AH PORT
        /// 050226 WD.TXT" against "ahpl_cmre_withdrawal_20240129.txt": 33) from the same feed whose
        /// naming has drifted ("GUTHR_Withdraw_HB_file_20260101.txt" against
        /// "GUTHR_WITHDRAW_HB_20250105.TXT": 75).
        /// </summary>
        public static double NameSimilarityPercent(string fileNameA, string fileNameB)
        {
            if (string.IsNullOrWhiteSpace(fileNameA) || string.IsNullOrWhiteSpace(fileNameB))
                return 0.0;

            string a = Path.GetFileName(fileNameA);
            string b = Path.GetFileName(fileNameB);

            return Math.Max(CalculateScore(a, b), CalculateScore(b, a)) * 100.0;
        }

        /// <summary>
        /// Calculates fuzzy match score.
        ///
        /// Formula:
        ///
        /// (Matched Pattern Tokens)
        /// ------------------------
        /// Max(Pattern Tokens, File Tokens)
        ///
        /// This prevents very long filenames from incorrectly
        /// getting 100% matches.
        /// </summary>
        private static double CalculateScore(
            string pattern,
            string fileName)
        {
            HashSet<string> patternTokens =
                Tokenize(
                    NormalizePattern(pattern));

            HashSet<string> fileTokens =
                Tokenize(
                    NormalizeFileName(fileName));

            // A pattern made ENTIRELY of placeholders has no tokens to score, so it used to return
            // 0 and its files were then dropped by the zero-score rule. Real reported case
            // (2026-08-29, notes/Dup_File_Handling.md): ST JOE EMS's JOEEMSNB row is literally
            // "#########.DAT" and its real file "00010283.DAT" is EIGHT characters against NINE
            // hashes, so the fixed-width structural regex missed it too and the file was skipped
            // entirely. Judge these by SHAPE instead - the right extension and a base name made only
            // of the characters the placeholder allows.
            if (patternTokens.Count == 0)
                return MatchesPlaceholderOnlyShape(pattern, fileName) ? 1.0 : 0.0;

            if (fileTokens.Count == 0)
            {
                return 0;
            }

            double matched = 0;

            foreach (string patternToken in patternTokens)
            {
                //
                // Exact token match
                //
                if (fileTokens.Contains(patternToken))
                {
                    matched += 1.0;
                    continue;
                }

                //
                // Partial (substring) token match. The CONTAINED side must be at least 3 characters
                // - added 2026-08-26 (see notes/Fuzzy_File_Match.md) alongside Tokenize now keeping
                // 2-character tokens: without this guard a short business-rule token like "HB" would
                // loosely substring-match all sorts of unrelated longer tokens, destroying exactly
                // the HB-vs-PB precision it was kept for (real case: GUTHNB's
                // "GUTHR_ASSIGNMENT_HB_YYYYMMDD.TXT" vs GUTHPB's "..._PB_...").
                //
                // PARTIAL CREDIT, added 2026-08-29 (notes/Dup_File_Handling.md). A substring match
                // used to be worth exactly as much as an exact match, which is what made two enables
                // whose patterns differ by one word - or one letter - score IDENTICALLY and get
                // separated only by the New-Business tie-break.
                //
                // The reported case is 003033_ABBEVILLE: ATHENANB is "..._MEDARX_COLLECT.clm" and
                // AMCRTN is "..._MEDARX_STOPCOLLECT.TXT". "COLLECT" is a substring of "STOPCOLLECT",
                // so a real STOPCOLLECT file scored 75% against BOTH rows and the New-Business
                // preference handed it to ATHENANB. Crediting a substring by how much of the longer
                // token it actually accounts for (7/11 = 0.64 here) makes the row that genuinely
                // matches win by a clear margin, in both directions, without any client-specific
                // special-casing - which is exactly the "be precise, some enables differ by one
                // letter" requirement.
                // ...and only a PREFIX relationship earns that credit. This is the part that makes
                // the ABBEVILLE pair come out right in BOTH directions. A prefix is how real
                // abbreviations appear ("GUTHR" for "GUTHRIE", "COLL" for "COLLECTION") - the token
                // starts the same way and simply stops early. A token that merely ENDS with another
                // is a different word built on it: "STOPCOLLECT" is not a longer way of writing
                // "COLLECT", it is its opposite. Crediting suffix/infix overlap is what let the
                // STOPCOLLECT row claim COLLECT files (and vice versa) at an identical score.
                double bestPartial = 0.0;

                foreach (string fileToken in fileTokens)
                {
                    bool prefixRelated =
                        (patternToken.StartsWith(fileToken, StringComparison.Ordinal) &&
                         fileToken.Length >= 3) ||
                        (fileToken.StartsWith(patternToken, StringComparison.Ordinal) &&
                         patternToken.Length >= 3);

                    if (!prefixRelated)
                        continue;

                    double credit =
                        (double)Math.Min(patternToken.Length, fileToken.Length) /
                        Math.Max(patternToken.Length, fileToken.Length);

                    if (credit > bestPartial)
                        bestPartial = credit;
                }

                if (bestPartial > 0.0)
                {
                    matched += bestPartial;
                    continue;
                }

                //
                // NEAR-MISS token match - added 2026-08-25 (notes/Fuzzy_Increase.md).
                //
                // Exact and substring matching both fail completely on a ONE-CHARACTER difference,
                // which is exactly what a typo in the workbook produces. Real reported case:
                // RIVERSIDE SBO's RMCSBONB row reads "rmppbdYYYYMMDD" (double p) while every real
                // file is "rmpbd20260410.txt" (single p). "RMPPBD" is not equal to "RMPBD", and
                // neither contains the other, so the score was 0.00 - and the zero-score rule then
                // skipped the file entirely, so that enable's folder was never created even though
                // hundreds of valid files were sitting in the source folder. The user reports this
                // affects "many clients and enables", which fits: any workbook typo does it.
                //
                // The CLIENT matcher has always used edit distance for precisely this reason (see
                // FileListCatalog.FuzzyMatchSegment); the ENABLE matcher only ever did exact and
                // substring. This closes that gap.
                //
                // Deliberately conservative: both tokens must be at least 4 characters (a
                // near-miss on 2-3 characters is far too easy to hit by accident, and the HB/PB
                // precision from 2026-08-26 must not be undone), and similarity must reach
                // NearMissTokenSimilarityPercent.
                double bestNearMiss = 0.0;

                foreach (string fileToken in fileTokens)
                {
                    if (patternToken.Length < 4 || fileToken.Length < 4)
                        continue;

                    double similarity =
                        TokenSimilarityPercent(patternToken, fileToken);

                    if (similarity >= NearMissTokenSimilarityPercent &&
                        similarity / 100.0 > bestNearMiss)
                    {
                        // Credited by how similar it actually is, for the same reason substring
                        // matches are (above): a forgiven typo must not outrank a genuine match.
                        bestNearMiss = similarity / 100.0;
                    }
                }

                matched += bestNearMiss;
            }

            // Denominator is Max(pattern, file) token count - what this method's own summary above
            // has always documented ("This prevents very long filenames from incorrectly getting
            // 100% matches"), but NOT what the code did: it divided by patternTokens.Count alone, so
            // a SHORT pattern scored a perfect 1.00 against a filename carrying far more content
            // than it accounts for. Fixed 2026-08-26 (see notes/Fuzzy_File_Match.md) - this is the
            // root cause of the reported Carson_Tahoe mis-file, where CTEPNB's
            // "############.CTEPyyyymmddCMRE.txt" and CTEPDI's longer
            // "############.CTEPyyyymmddCMRE Collections Charge Details.txt" BOTH scored exactly
            // 1.00 against a "...Collections Charge Details (2).txt" file, leaving the tie to be
            // broken by New-Business preference - which handed a plainly-CTEPDI file to CTEPNB.
            // Under Max(), the more SPECIFIC pattern correctly wins.
            // ...but an UNMATCHED, purely NUMERIC file token does not count against the file
            // (2026-09-03, notes/Missing_Client.md). A bare number left in a filename after the
            // dates have been stripped is a sequence/batch/run number, not a business word the
            // pattern could reasonably be expected to name - so counting it as content the pattern
            // failed to account for penalises a perfect match for something meaningless.
            //
            // Reported case: HURON VALLEY RADIOLOGY's row is "JCCAI_A.DET02.DAT.MMDDYY" and its
            // real file is "JCCAI.DET02.DAT.010324_649". Both reduce to JCCAI/DET02/DAT, but the
            // trailing same-day sequence "_649" survived as a fourth file token, making the score
            // 3/4 = 0.75 - just under the 80% threshold - so the file was skipped and the client
            // never appeared. Verified: the identical file without that suffix scored high enough
            // and placed correctly, which is what isolated this to the stray number.
            //
            // Deliberately only UNMATCHED numerics: a numeric token that DID match still counts
            // normally, so the EPIC-vs-EPICSPCL precision that depends on short numeric tokens
            // ("..._DEBT_30_..." vs "..._DEBT_31_...", 2026-08-23) is untouched - there the number
            // is the distinguishing match, not leftover noise.
            int unmatchedNumericFileTokens = 0;

            foreach (string fileToken in fileTokens)
            {
                if (!IsAllDigits(fileToken))
                    continue;

                if (patternTokens.Contains(fileToken))
                    continue;

                unmatchedNumericFileTokens++;
            }

            int effectiveFileTokenCount =
                Math.Max(1, fileTokens.Count - unmatchedNumericFileTokens);

            int denominator =
                Math.Max(patternTokens.Count, effectiveFileTokenCount);

            return matched / denominator;
        }

        private static bool IsAllDigits(string token)
        {
            if (string.IsNullOrEmpty(token))
                return false;

            foreach (char ch in token)
            {
                if (ch < '0' || ch > '9')
                    return false;
            }

            return true;
        }

        /// <summary>
        /// For a pattern that is nothing but placeholders plus an extension ("#########.DAT"), the
        /// only thing left to check is the SHAPE: the extension must be the one the row declares (or
        /// an equivalent), and the base name must consist solely of the characters the placeholder
        /// stands for. Length is deliberately NOT required to match exactly - the real ST JOE file
        /// is 8 characters against a 9-hash pattern, and a client sending one digit fewer than the
        /// workbook recorded is a workbook-accuracy issue, not a different file.
        /// </summary>
        private static bool MatchesPlaceholderOnlyShape(
            string pattern,
            string fileName)
        {
            if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(fileName))
                return false;

            string cleaned = pattern.Trim();

            cleaned = Regex.Replace(cleaned, @"\([^)]*\)", " ");
            cleaned = Regex.Replace(cleaned, @"\[[^\]]*\]", " ");

            Match extMatch =
                Regex.Match(cleaned, @"\.[A-Za-z0-9]{1,6}\s*$");

            string patternExtension =
                extMatch.Success ? extMatch.Value.Trim() : "";

            // Only a HASH/STAR pattern qualifies. A pattern that reduced to no tokens because it is
            // pure punctuation is not something to match anything against.
            string body =
                extMatch.Success
                    ? cleaned.Substring(0, extMatch.Index)
                    : cleaned;

            body = body.Trim();

            if (body.Length == 0)
                return false;

            if (!Regex.IsMatch(body, @"^[#*]+$"))
                return false;

            if (patternExtension.Length > 0 &&
                !ExtensionsEquivalent(Path.GetExtension(fileName), patternExtension))
            {
                return false;
            }

            string baseName =
                Path.GetFileNameWithoutExtension(fileName) ?? "";

            return baseName.Length > 0 &&
                   Regex.IsMatch(baseName, @"^[A-Za-z0-9]+$");
        }

        /// <summary>
        /// Canonicalizes business-vocabulary synonyms so a pattern and a filename that mean the same
        /// thing score as the same thing. Added 2026-08-29 (see notes/File_Pattern_Fix.md) at the
        /// user's explicit request: "the file mentioned or contains WD which means WITHDRAW, some
        /// time they also call as RECALL for withdraw ... Inventory in Short INV".
        ///
        /// Real case: Guthrie's "GUTHRIE 022026 HB WD.txt" was landing in GUTHNB (whose pattern is
        /// GUTHR_ASSIGNMENT_HB_YYYYMMDD.TXT) purely because "WD" matched nothing at all, so the file
        /// scored higher against the New-Business row than against the row it obviously belongs to -
        /// GUTHWD, "GUTHR_WITHDRAW_{HB/PB}_YYYYMMDD.TXT". With WD canonicalized to WITHDRAW it now
        /// scores highest against GUTHWD, which is where the user says it belongs.
        ///
        /// Deliberately whole-token only (never substring): "WD" must not rewrite the middle of an
        /// unrelated word. "NB" is deliberately NOT expanded - no FILE_LIST pattern contains the
        /// literal text "NEW BUSINESS", so expanding it could only ever invent matches, never find
        /// real ones (New Business is carried in the FileType column, which PreferBestOfTies already
        /// uses).
        /// </summary>
        private static string ApplySynonyms(
            string text)
        {
            text = Regex.Replace(text, @"(?<![A-Z0-9])(WD|WDL|WITHDRAWAL|RECALL)(?![A-Z0-9])",
                                 " WITHDRAW ");

            text = Regex.Replace(text, @"(?<![A-Z0-9])INV(?![A-Z0-9])",
                                 " INVENTORY ");

            // Month NAMES and month PLACEHOLDERS both collapse to one token, so a pattern and a
            // filename that express the same thing different ways score as equal. Added 2026-08-31
            // at the user's prompt ("MON is nothing but JAN, FEB, MAR month pattern only"): 26
            // distinct real FILE_LIST rows use MONTH/MON, e.g. "HAA MON YYYY.CSV" against a real
            // "HAA JAN 2026.CSV", and "Banner Air Month YYYY Collections" against
            // "Banner Air Jan 2026 Collections".
            //
            // Canonicalizing to a shared token is deliberately better than DELETING both sides: a
            // deleted month contributes nothing, whereas a shared token lets the two agree, so a
            // correctly-dated file scores higher than one with no month at all.
            //
            // Longest first (SEPTEMBER before SEPT before SEP), and every form is bounded so
            // "MONDAY", "AUGUSTA" and "MARCH" inside a longer word are untouched.
            text = Regex.Replace(
                text,
                @"(?<![A-Z0-9])(JANUARY|FEBRUARY|SEPTEMBER|NOVEMBER|DECEMBER|OCTOBER|AUGUST|MARCH|"
                + @"APRIL|JUNE|JULY|SEPT|MONTH|MMM|MON|JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|"
                + @"DEC)(?![A-Z0-9])",
                " MONTHNAME ");

            // A bare two/four-digit YEAR MASK left in a pattern ("MON YY", "Month yyyy") carries no
            // information once the month is canonicalized - drop it so it cannot sit in the token
            // set as unmatchable noise.
            text = Regex.Replace(text, @"(?<![A-Z0-9])(YYYY|YY)(?![A-Z0-9])", " ");

            return text;
        }

        /// <summary>
        /// Strips literal DATE VALUES that still carry their own separators (e.g. "2025-1230",
        /// "1.20.26", "02/25/2026") - and must therefore run BEFORE separator-to-space replacement,
        /// or the date fragments survive as individual 2-4 digit tokens and pollute the score.
        /// Fixed 2026-08-26 (see notes/Fuzzy_File_Match.md): this ordering bug is why
        /// "Aspen Dental Referral 2025-1230.xlsx" scored only 0.60 against its own
        /// "Aspen Dental Referral yyyy-mmdd.XSLX" row - the date became stray "2025"/"1230" tokens
        /// the pattern had no counterpart for, since the pattern's mask was correctly removed.
        /// </summary>
        private static string StripSeparatedDateValues(
            string text)
        {
            // yyyy-mm-dd / yyyy-mmdd / yyyy/mm/dd
            text = Regex.Replace(
                text,
                @"(?<![0-9])\d{4}[-_./]\d{1,2}[-_./]?\d{1,4}(?![0-9])",
                " ");

            // mm-dd-yyyy / m.d.yy / mm/dd/yy
            text = Regex.Replace(
                text,
                @"(?<![0-9])\d{1,2}[-_./]\d{1,2}[-_./]\d{2,4}(?![0-9])",
                " ");

            return text;
        }

        /// <summary>
        /// Strips literal digit runs long enough to be a date/timestamp/sequence value rather than a
        /// meaningful business token - INCLUDING runs glued between letters (e.g. the "20260105" in
        /// "CTEP20260105CMRE", or the "20260101" in "MCFAgencyRecall20260101"). The previous
        /// \b\d{6,8}\b form could not do this: \b never matches between two word characters, so a
        /// date embedded in a longer alphanumeric token survived and made that whole token unique,
        /// preventing it from ever matching its own pattern's token. Fixed 2026-08-26 (see
        /// notes/Fuzzy_File_Match.md) - this is what lets "010626111318.CTEP20260105CMRE Collections
        /// Charge Details" reduce to the same "CTEPCMRE" token its own pattern reduces to.
        /// </summary>
        private static string StripLongDigitRuns(
            string text)
        {
            return Regex.Replace(
                text,
                @"\d{6,}",
                " ");
        }

        /// <summary>
        /// Normalizes the Excel file pattern into meaningful words.
        /// </summary>
        private static string NormalizePattern(
            string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                return "";

            string text =
                pattern.ToUpperInvariant();

            //
            // Remove comments
            //
            text =
                Regex.Replace(
                    text,
                    @"\([^)]*\)",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"\[[^\]]*\]",
                    " ");

            // Braces are an ALTERNATION, not a comment: "GUTHR_WITHDRAW_{HB/PB}_YYYYMMDD.TXT" means
            // the segment is either HB or PB, so both are real, matchable tokens. Only the braces
            // themselves are dropped (2026-08-29) - previously they stayed glued to the text and
            // produced junk tokens like "{HB" and "PB}" that could never match anything.
            text =
                text.Replace("{", " ").Replace("}", " ");

            //
            // Remove the pattern's own trailing extension. Generic (any 1-6 char alphanumeric
            // extension) rather than the previous fixed TXT|CSV|DAT|XLS|XLSX|ZIP|XML list - real
            // FILE_LIST.xlsx rows use plenty of others (.CNB, .MTRO, .PDE, .PRN) and even typo'd
            // ones (".XSLX" on the real Aspen Dental row), every one of which previously survived
            // as a bogus extra pattern token that no real filename could ever match.
            //
            text =
                Regex.Replace(
                    text,
                    @"\.[A-Z0-9]{1,6}$",
                    "");

            //
            // Remove date placeholders (masks). Ordered longest-first so e.g. MMDDYYYY is consumed
            // before the shorter MMDDYY could match a prefix of it.
            //
            text =
                Regex.Replace(
                    text,
                    @"Y{4}[-_./]?M{2}[-_./]?D{2}",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"M{2}[-_./]?D{2}[-_./]?Y{2,4}",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"D{2}[-_./]?M{2}[-_./]?Y{2,4}",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"Y{2}M{2}D{2}",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"Y{4}[-_./]?M{2}",
                    " ");

            // SHORT masks - added 2026-08-30 (notes/Client_Skip.md), AFTER the long forms above have
            // consumed their own letters. Without these, "medrxpMMDD.dat" tokenized as the single
            // token "MEDRXPMMDD", which cannot match the real file's "MEDRXP1228" by exact OR
            // substring - so the file scored 0.00 and the zero-score rule dropped it, taking the
            // whole client's folder with it. Verified against the real FILE_LIST row for
            // 002450_SOUTH JERSEY HEALTH SYS.
            text =
                Regex.Replace(
                    text,
                    @"M{2}[-_./]?Y{4}",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"(M{2}[-_./]?D{2}|D{2}[-_./]?M{2}|M{2}[-_./]?Y{2}|Y{2}[-_./]?M{2}|Y{4})",
                    " ");

            //
            // Remove ##### / ***** wildcard masks
            //
            text =
                Regex.Replace(
                    text,
                    @"#+",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"\*+",
                    " ");

            //
            // Literal date values, then separators, then any remaining long digit run - this ORDER
            // matters (see StripSeparatedDateValues / StripLongDigitRuns remarks).
            //
            text = StripSeparatedDateValues(text);

            text =
                Regex.Replace(
                    text,
                    @"[_\-.,()+&/\\]",
                    " ");

            text = StripLongDigitRuns(text);

            text = ApplySynonyms(text);

            //
            // Remove duplicate spaces
            //
            text =
                Regex.Replace(
                    text,
                    @"\s+",
                    " ");

            return text.Trim();
        }

        /// <summary>
        /// Normalizes discovered filename. Deliberately mirrors NormalizePattern's own step ORDER
        /// (extension, then separator-bearing date values, then separators, then long digit runs) so
        /// a real filename and the pattern it is meant to match reduce to the same token set.
        /// </summary>
        private static string NormalizeFileName(
            string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return "";

            string text =
                Path.GetFileName(fileName)
                    .ToUpperInvariant();

            //
            // Remove extension (generic, same reasoning as NormalizePattern above)
            //
            text =
                Regex.Replace(
                    text,
                    @"\.[A-Z0-9]{1,6}$",
                    "");

            text = StripSeparatedDateValues(text);

            //
            // Replace separators
            //
            text =
                Regex.Replace(
                    text,
                    @"[_\-.,()+&/\\]",
                    " ");

            text = StripLongDigitRuns(text);

            text = ApplySynonyms(text);

            //
            // Collapse spaces
            //
            text =
                Regex.Replace(
                    text,
                    @"\s+",
                    " ");

            return text.Trim();
        }

        /// <summary>
        /// Splits into meaningful words.
        /// </summary>
        private static HashSet<string> Tokenize(
            string value)
        {
            HashSet<string> tokens =
                new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(value))
                return tokens;

            string[] words =
                value.Split(
                    new[]
                    {
                        ' '
                    },
                    StringSplitOptions.RemoveEmptyEntries);

            foreach (string word in words)
            {
                string token =
                    word.Trim();

                // 2-character tokens are KEPT (only bare 1-character non-digits are dropped as
                // noise) - widened 2026-08-26 (see notes/Fuzzy_File_Match.md) from the previous
                // "short NUMERIC tokens only" allowance added 2026-08-23. The numeric case
                // (".._DEBT_30_.." vs ".._DEBT_31_..") was only half the problem: a 2-letter token
                // is just as often the ONLY thing distinguishing two enables of the same client -
                // the real reported case is GUTHNB's "GUTHR_ASSIGNMENT_HB_YYYYMMDD.TXT" vs GUTHPB's
                // "GUTHR_ASSIGNMENT_PB_YYYYMMDD.TXT", where dropping "HB"/"PB" made both patterns
                // tokenize identically, so every PB file tied with, and was then handed to, the
                // New-Business-typed GUTHNB. Real dates/timestamps are already stripped by
                // NormalizePattern/NormalizeFileName before tokenization runs, and CalculateScore
                // refuses to substring-match on a token this short, so keeping them adds precision
                // without adding loose matches. The stopword switch below still drops the genuinely
                // meaningless 2-letter English words (OF/TO/IN/ON/AT/BY).
                bool isSingleDigit =
                    token.Length == 1 &&
                    char.IsDigit(token[0]);

                if (token.Length < 2 && !isSingleDigit)
                    continue;

                switch (token)
                {
                    case "THE":
                    case "AND":
                    case "FOR":
                    case "OF":
                    case "TO":
                    case "IN":
                    case "ON":
                    case "AT":
                    case "BY":
                    case "FILE":
                    case "COPY":
                    case "FINAL":
                    case "TEST":
                    case "TEMP":
                    case "TMP":
                    case "REGULAR":
                        continue;
                }

                tokens.Add(token);
            }

            return tokens;
        }

        /// <summary>
        /// Returns true if FileType == NEW BUSINESS.
        /// </summary>
        private static bool IsNewBusiness(
            FileEntry entry)
        {
            if (entry == null)
                return false;

            return string.Equals(
                entry.FileType,
                "NEW BUSINESS",
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Breaks a tie among two or more equally-scoring (or equally exact-matching) candidates for
        /// the SAME client, added 2026-08-23 (see notes/Fuzzy_Match_Enhance.md) for clients whose
        /// enables share an identical or near-identical FilePattern (e.g. ERMCNB and ERMDELTE both
        /// listing "MRN-E0-BYYYYMMDD##########-##.MTRO") - a plain score comparison can never tell
        /// these apart since the patterns themselves don't differ. Priority, per explicit user
        /// guidance: (1) a masked/hash segment or FileType code actually embedded in the filename
        /// (e.g. a trailing "-DI." segment matching FileType "DI" -&gt; ERMDELTE), (2) a NEW BUSINESS
        /// FileType, (3) an Enable name containing "NB", (4) the first candidate in sheet order -
        /// exactly the pre-existing fallback this replaces, just reached one step later.
        /// </summary>
        private static FileEntry PreferBestOfTies(
            List<FileEntry> tied,
            string fileName)
        {
            if (tied == null || tied.Count == 0)
                return null;

            if (tied.Count == 1)
                return tied[0];

            FileEntry byCode =
                TryDisambiguateByTypeCode(tied, fileName);

            if (byCode != null)
                return byCode;

            // When MORE THAN ONE tied candidate is NEW BUSINESS-typed, don't just grab whichever
            // comes first in sheet order - proceed to the "Enable name contains NB" preference among
            // THOSE NEW BUSINESS candidates specifically (added 2026-08-24, see notes/
            // Fuzzy_Improvised.md - "if more than 1 New Business file type with different enable then
            // ... the one which contains NB in enable name that has first priority"). A single NEW
            // BUSINESS candidate is still returned immediately, unchanged.
            List<FileEntry> newBusinessCandidates =
                tied.Where(IsNewBusiness).ToList();

            if (newBusinessCandidates.Count == 1)
                return newBusinessCandidates[0];

            if (newBusinessCandidates.Count > 1)
            {
                FileEntry nbNamedAmongNb =
                    newBusinessCandidates.FirstOrDefault(e =>
                        !string.IsNullOrWhiteSpace(e.Enable) &&
                        e.Enable.ToUpperInvariant().Contains("NB"));

                return nbNamedAmongNb ?? newBusinessCandidates[0];
            }

            FileEntry nbNamed =
                tied.FirstOrDefault(e =>
                    !string.IsNullOrWhiteSpace(e.Enable) &&
                    e.Enable.ToUpperInvariant().Contains("NB"));

            if (nbNamed != null)
                return nbNamed;

            return tied[0];
        }

        /// <summary>
        /// Looks for a masked-segment/FileType code, or an Enable name, actually embedded in the
        /// filename as its OWN token (bounded by non-alphanumeric characters) that uniquely identifies
        /// exactly one of the tied candidates - see PreferBestOfTies remarks. Returns null when zero
        /// or more than one candidate matches (genuinely ambiguous, defer to the next tie-break rung).
        /// </summary>
        private static FileEntry TryDisambiguateByTypeCode(
            List<FileEntry> tied,
            string fileName)
        {
            string rawUpper =
                Path.GetFileNameWithoutExtension(fileName ?? "")
                    .ToUpperInvariant();

            if (rawUpper.Length == 0)
                return null;

            // FileType code (e.g. "DI") actually embedded as its own segment in the filename - the
            // single strongest signal, since it's a direct, literal encoding of which enable a file
            // belongs to (see the ERMCNB/ERMDELTE example in notes/Fuzzy_Match_Enhance.md). NEW
            // BUSINESS is excluded here since it's handled as its own, later tie-break rung.
            List<FileEntry> byFileType =
                tied.Where(e =>
                    !string.IsNullOrWhiteSpace(e.FileType) &&
                    !IsNewBusiness(e) &&
                    e.FileType.Trim().Length >= 2 &&
                    ContainsAsSegment(rawUpper, e.FileType.Trim().ToUpperInvariant()))
                .ToList();

            if (byFileType.Count == 1)
                return byFileType[0];

            // Enable name (or its distinguishing suffix, e.g. "SPCL"/"DELTE") literally embedded in
            // the filename - a weaker but still useful signal when FileType alone didn't resolve it.
            List<FileEntry> byEnableName =
                tied.Where(e =>
                    !string.IsNullOrWhiteSpace(e.Enable) &&
                    e.Enable.Trim().Length >= 3 &&
                    ContainsAsSegment(rawUpper, e.Enable.Trim().ToUpperInvariant()))
                .ToList();

            if (byEnableName.Count == 1)
                return byEnableName[0];

            return null;
        }

        /// <summary>
        /// True when <paramref name="code"/> appears in <paramref name="text"/> bounded by
        /// non-alphanumeric characters (or the string's own start/end) - guards against a short code
        /// accidentally matching as a substring inside an unrelated, longer alphanumeric run.
        /// </summary>
        private static bool ContainsAsSegment(
            string text,
            string code)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(code))
                return false;

            return Regex.IsMatch(
                text,
                "(?<![A-Z0-9])" + Regex.Escape(code) + "(?![A-Z0-9])");
        }

        /// <summary>
        /// Step 1's exact-match check, now purely STRUCTURAL - true when the filename matches the
        /// row's pattern literally, or when it matches the row's extension-AGNOSTIC form
        /// (<see cref="FileEntry.BaseNameRegex"/>, i.e. both the pattern's and the file's own
        /// extension removed before comparing).
        ///
        /// Reworked 2026-08-26 (see notes/Fuzzy_File_Match.md). Previously an extension swap was
        /// only allowed when the file's extension OUTRANKED the row's own literal extension in
        /// <c>duplicateExtensionPriorityOrder</c> - i.e. extension was a hard ELIMINATION filter.
        /// That is now known to be wrong: the real reported Arrow Ambulance row is
        /// "ArrowBD YYYYMMDD.XLSX" and its genuinely-correct file is "ArrowBD 20260112 455047.xls",
        /// where .xls UNDERRANKS .xlsx and was therefore eliminated outright - discarding the one
        /// file the user confirmed should win. Per this round's explicit guidance, extension is a
        /// TIE-BREAK among otherwise equally-fitting candidates ("priority is the highest matching
        /// percentage or exact match file pattern with extension only if both file extension having
        /// same fuzzy match then only .txt file"), never a reason to reject a better structural fit.
        /// Deciding WHICH extension actually wins a row is now PatternRowLockRegistry's job.
        /// </summary>
        private static bool MatchesStructurally(
            FileEntry entry,
            string fileName)
        {
            if (entry == null)
                return false;

            // A row that names an extension only ever accepts that extension (or an equivalent one)
            // - see RowAcceptsExtension. Without this, BaseNameRegex would happily match a file of
            // any extension at all.
            if (!RowAcceptsExtension(entry, fileName))
                return false;

            if (entry.FileNameRegex != null && entry.FileNameRegex.IsMatch(fileName))
                return true;

            if (entry.BaseNameRegex != null &&
                entry.BaseNameRegex.IsMatch(Path.GetFileNameWithoutExtension(fileName)))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Extensions that mean the same thing for matching purposes. Added 2026-08-29 at the user's
        /// explicit instruction - "(.xlsx and .xls are same when comparing)" - after the real Arrow
        /// Ambulance row ("ArrowBD YYYYMMDD.XLSX") had to accept a genuinely-correct
        /// "ArrowBD 20260112 455047.xls".
        /// </summary>
        private static readonly string[][] EquivalentExtensionGroups =
        {
            new[] { ".xlsx", ".xls", ".xlsm" },
            new[] { ".txt", ".text" },
        };

        /// <summary>
        /// True when two extensions are the same characters in a different order - i.e. a typing
        /// slip rather than a different file type. Added 2026-08-29 after the reinstated extension
        /// rule started rejecting a perfectly good file: the real Aspen Dental row ends ".XSLX",
        /// a transposition of ".XLSX", and its genuine ".xlsx" files would otherwise have been
        /// skipped by a rule meant to catch mismatched TYPES, not workbook typos.
        ///
        /// Restricted to anagrams deliberately - a plain edit-distance-of-1 test would wrongly
        /// equate real, distinct extensions that this codebase actually uses (".r1" vs ".r3").
        /// </summary>
        private static bool IsLikelyExtensionTypo(
            string a,
            string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return false;

            if (a.Length != b.Length || a.Length < 4)
                return false;

            char[] left = a.ToLowerInvariant().ToCharArray();
            char[] right = b.ToLowerInvariant().ToCharArray();

            Array.Sort(left);
            Array.Sort(right);

            return new string(left) == new string(right);
        }

        /// <summary>
        /// Exposes <see cref="ExtensionsEquivalent"/> to PlacementReconciler, which must judge
        /// "same logical extension" the same way the matcher does (.xlsx/.xls/.xlsm are one family,
        /// and a transposed typo like the real workbook's ".XSLX" counts as ".XLSX") - re-deriving
        /// that in a second place is precisely how these two would drift apart.
        /// </summary>
        public static bool ExtensionsEquivalentPublic(string a, string b)
        {
            return ExtensionsEquivalent(a, b);
        }

        private static bool ExtensionsEquivalent(
            string a,
            string b)
        {
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                return true;

            if (IsLikelyExtensionTypo(a, b))
                return true;

            foreach (string[] group in EquivalentExtensionGroups)
            {
                bool hasA = false;
                bool hasB = false;

                foreach (string ext in group)
                {
                    if (string.Equals(ext, a, StringComparison.OrdinalIgnoreCase)) hasA = true;
                    if (string.Equals(ext, b, StringComparison.OrdinalIgnoreCase)) hasB = true;
                }

                if (hasA && hasB)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The "one extension per pattern row" rule, in its DETERMINISTIC half (2026-08-29, see
        /// notes/File_Pattern_Fix.md): when a FILE_LIST row names its own extension, that row can
        /// only ever be satisfied by a file with that extension (or an equivalent one). This needs
        /// no knowledge of what other files exist, so it cannot depend on the order files happen to
        /// be scanned in - which is precisely what went wrong before.
        ///
        /// It is what stops, on the real reported data:
        ///   BANTIMRI ("TIMS_HRA_BANNER_RECON_yyyymmdd.csv")  from taking "...RECON.TXT"
        ///   CCERIRO  ("CCHSHRCollectionsInventory-yyyymmdd.txt") from taking "...RECON INV.CSV"
        ///   AANB     ("ArrowBD YYYYMMDD.XLSX")                from taking "ARROW AMBULANCE ....txt"
        ///
        /// A row that names NO extension (e.g. Banner Air's "Banner Air Month YYYY Collections")
        /// imposes no constraint here - that case genuinely needs to compare the actual files
        /// present, and is settled per-folder by Scanner instead.
        ///
        /// NOTE this reinstates a hard filter that was removed on 2026-08-26 because it discarded
        /// Arrow Ambulance's correct ".xls" against an ".XLSX" row. It is safe now only because of
        /// ExtensionsEquivalent above - remove that and the 2026-08-26 bug comes straight back.
        /// </summary>
        /// <summary>
        /// True when a single-enable client's rows declare an extension and this file carries it (or
        /// an equivalent). See the zero-score branch of <see cref="ResolveGated"/> for why this
        /// narrow case is placed rather than skipped. A client whose rows declare NO extension gives
        /// no signal at all, so it does not qualify.
        /// </summary>
        private static bool SingleEnableAcceptsByExtension(
            List<FileEntry> nonBlankEntries,
            string fileName)
        {
            string extension =
                Path.GetExtension(fileName);

            if (string.IsNullOrEmpty(extension))
                return false;

            foreach (FileEntry entry in nonBlankEntries)
            {
                if (string.IsNullOrEmpty(entry.LiteralExtension))
                    continue;

                if (ExtensionsEquivalent(extension, entry.LiteralExtension))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Does this row's declared extension accept <paramref name="fileName"/>? Exposed so the
        /// per-FOLDER passes (Scanner.SelectLosersByPatternRow, PlacementReconciler) can apply the
        /// sibling-conditional extension rule described in ResolveGated - a mismatched file is only
        /// dropped when another file in the same folder genuinely satisfies the row (2026-09-03,
        /// notes/Missing_Client.md). A row declaring no extension accepts everything.
        /// </summary>
        public static bool RowAcceptsExtensionFor(FileEntry entry, string fileName)
        {
            return RowAcceptsExtension(entry, fileName);
        }

        private static bool RowAcceptsExtension(
            FileEntry entry,
            string fileName)
        {
            if (entry == null || string.IsNullOrEmpty(entry.LiteralExtension))
                return true;

            return ExtensionsEquivalent(
                Path.GetExtension(fileName),
                entry.LiteralExtension);
        }

        /// <summary>
        /// Gated variant of <see cref="Resolve"/>, added 2026-08-23 for the fileEnableMatch feature
        /// (see notes/Fuzzy_Match_Enhance.md and Config.FileEnableMatchEnabled's remarks for the full
        /// behavioral spec) - this is now the entry point FileListCatalog.ResolveEnable actually calls;
        /// Resolve() itself is left completely unmodified/unused in production so its previously
        /// verified behavior stays available for reference.
        ///
        /// An exact regex match (Step 1) is always confident and is placed exactly like Resolve()
        /// would, in EITHER mode - gating only ever applies to a fuzzy-only resolution (Step 2), never
        /// to an exact structural match.
        ///
        /// - fileEnableMatchEnabled=true: a client with exactly ONE real (non-blank) enable still
        ///   places a fuzzy-only match regardless of score (the same "nowhere else it could go"
        ///   permissive behavior Resolve() already had) - flagged LowConfidenceMatch when below
        ///   MinimumScore. A client with MORE than one real enable requires the best fuzzy score to
        ///   reach <paramref name="thresholdPercent"/>, else the file is skipped
        ///   (EnableResolution.NoPatternMatch = true, Entry = null - the caller must not normalize it).
        /// - fileEnableMatchEnabled=false: the single-enable exception above does NOT apply - every
        ///   client, regardless of enable count, requires the best fuzzy score to reach
        ///   thresholdPercent; anything else is skipped.
        ///
        /// A client with NO real enable at all (every row blank/N-A - Step 4) is untouched by gating
        /// and still returns null (client-level folder, no Enable subfolder, exactly like Resolve()) -
        /// this is not a "didn't match a pattern" case, there was never a pattern to match against.
        ///
        /// A client whose non-blank rows have NO scoreable FilePattern at all (Step 3 - e.g. every
        /// pattern is free text BuildPatternRegex can't parse, like "USE INVENTORY FILE (PLACEMENT)")
        /// is ALSO untouched by gating and always places the file, exactly like Resolve() - gating
        /// something that can structurally never produce a non-zero score would make it permanently
        /// impossible to place ANY file for that client, which is not what was requested.
        ///
        /// Added 2026-08-24 (see notes/Fuzzy_Improvised.md):
        /// - Per-row extension-priority rule. SUPERSEDED 2026-08-26 (see notes/Fuzzy_File_Match.md):
        ///   extension is no longer an elimination filter anywhere in this method - it is only ever a
        ///   TIE-BREAK between otherwise equally-fitting candidates, applied inside
        ///   PatternRowLockRegistry (which now ranks the ROW's own literal extension first, then
        ///   <paramref name="extensionPriorityOrder"/>). See MatchesStructurally's remarks for the
        ///   real case that forced this correction.
        /// - fileEnableMatchEnabled=true, multi-enable client, nothing reaches the threshold: instead
        ///   of skipping outright, falls back to this client's NEW BUSINESS-typed enable (preferring
        ///   one whose Enable name contains "NB" when more than one NEW BUSINESS enable exists) -
        ///   revises the original spec, which always skipped here; only skip when this client has no
        ///   NEW BUSINESS-typed enable at all to fall back to. fileEnableMatchEnabled=false is
        ///   unaffected - still strictly skips.
        ///
        /// Added 2026-08-25 (see notes/Fuzzy_Confirm.md and PatternRowLockRegistry's own class
        /// remarks): every real placement decision below (Step 1's exact match, and Step 2's
        /// threshold/NEW-BUSINESS-fallback/single-enable-permissive placements) is additionally gated
        /// through <paramref name="lockRegistry"/> - explicit, repeated user requirement that once a
        /// pattern ROW (System+Client+Enable+the row's own pattern text) has a settled best-fitting
        /// candidate shape (exact beats fuzzy; higher fuzzy score wins; extensionPriorityOrder breaks
        /// a true tie), only files matching that SAME settled shape+extension are ever processed for
        /// that row - applies identically whether fileEnableMatchEnabled is true or false, per the
        /// user's explicit "this condition ... is global" instruction. A Step-1 exact match rejected
        /// by the lock (a different, better-extension-ranked file already owns that row's exact tier)
        /// falls through to Step 2 exactly as if no exact match had been found, rather than being
        /// force-placed - Step 2 independently re-gates whatever it picks. Step 3/Step 4 (no
        /// scoreable pattern / no real enable at all) are deliberately left ungated, matching this
        /// method's own established precedent for FileEnableMatchEnabled gating: there is no
        /// meaningful competing "shape" to lock when a row has no pattern text to key on.
        /// <paramref name="lockRegistry"/> may be null (no lock enforcement - identical to a disabled
        /// registry).
        /// </summary>
        /// <summary>
        /// True when <paramref name="fileName"/> CONFIDENTLY matches at least one of this client's
        /// pattern rows - i.e. it matches one structurally, or its best fuzzy score reaches
        /// <paramref name="thresholdPercent"/>. Added 2026-08-26 (see notes/Stage_Upload_Error.md).
        ///
        /// Deliberately PURE: it scores only, and never touches PatternRowLockRegistry. The caller
        /// (FileListCatalog.HasConfidentPatternMatch, from Scanner's exclusion check) asks this
        /// question BEFORE the real ResolveEnable call for that file, and registering a candidate
        /// twice would corrupt the row lock. It also deliberately does NOT count the
        /// NEW-BUSINESS/permissive fallbacks that ResolveGated can apply - those place a file that
        /// matched NOTHING, which is the opposite of the confidence this is asked for.
        /// </summary>
        internal static bool HasConfidentMatch(
            List<FileEntry> entries,
            string fileName,
            double thresholdPercent)
        {
            if (entries == null || entries.Count == 0)
                return false;

            string input =
                Path.GetFileName(fileName);

            foreach (FileEntry entry in entries)
            {
                if (MatchesStructurally(entry, input))
                    return true;
            }

            foreach (FileEntry entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.FilePattern))
                    continue;

                if (CalculateScore(entry.FilePattern, input) * 100.0 >= thresholdPercent)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The FileType GROUP a FileType cell belongs to. Several spellings mean the same thing in
        /// the workbook - "Inventory" and "Recon" are one concept, "Withdrawal" and "WITHDRAW"
        /// another - so they are folded together before any comparison.
        /// </summary>
        /// <summary>
        /// Other enables whose pattern text is BYTE-IDENTICAL to the chosen one's. Added 2026-08-24
        /// per explicit instruction: when two enables of a client declare exactly the same file
        /// pattern ("APLyyyyMMdd_ini.txt" for both APLNB and APLCLOSE), the file genuinely belongs
        /// to both and must be placed in both - there is no information anywhere that could
        /// distinguish them, so picking one would be arbitrary and would silently starve the other.
        ///
        /// Deliberately requires an EXACT string match on the pattern, "without even a single
        /// character changed" - a near-identical pattern is a different rule and must still resolve
        /// to exactly one enable.
        /// </summary>
        private static List<string> TwinEnables(
            List<FileEntry> matches,
            FileEntry chosen)
        {
            if (matches == null || chosen == null)
                return null;

            List<string> extra = null;

            foreach (FileEntry entry in matches)
            {
                if (entry == chosen)
                    continue;

                if (!string.Equals(entry.FilePattern, chosen.FilePattern, StringComparison.Ordinal))
                    continue;

                if (IsBlankOrNotApplicable(entry.Enable))
                    continue;

                if (string.Equals(entry.Enable, chosen.Enable, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (extra == null)
                    extra = new List<string>();

                if (!extra.Contains(entry.Enable.Trim(), StringComparer.OrdinalIgnoreCase))
                    extra.Add(entry.Enable.Trim());
            }

            return extra;
        }

        private static string FileTypeGroup(string fileType)
        {
            string t = (fileType ?? "").Trim().ToUpperInvariant();

            if (t.Length == 0)
                return "";

            if (t.Contains("NEW BUSINESS") || t == "NB")
                return "NB";

            if (t.Contains("INVENTORY") || t.Contains("RECON"))
                return "INV";

            if (t.Contains("WITHDRAW") || t.Contains("RECALL"))
                return "WD";

            if (t == "DI" || t.Contains("DETAIL"))
                return "DI";

            return t;
        }

        /// <summary>
        /// Infers which FileType group a filename belongs to from the business vocabulary in its
        /// name, or null when nothing recognizable is present. Added 2026-08-24 at the user's
        /// explicit instruction (notes/Client_Enable_Skip.md).
        ///
        /// IMPORTANT - this is a LAST RESORT, never an override. The user was emphatic: a file that
        /// exactly or closely matches a pattern goes where that pattern says, even if its name
        /// happens to contain a word from another group ("311__Demographics_YYYYMMDD.txt" is an
        /// Inventory row, and a file matching it must NOT be pulled into a New Business enable just
        /// because it says "Demographics"). So ResolveGated only consults this once scoring has
        /// already failed to produce a confident answer.
        ///
        /// Ordered longest-first within each group so "demographics" is not classified by a shorter
        /// substring, and every term is word-bounded so "INV" does not fire inside "INVOICE".
        /// </summary>
        private static string InferFileTypeFromName(string fileName)
        {
            string name =
                (Path.GetFileNameWithoutExtension(fileName) ?? "").ToUpperInvariant();

            if (name.Length == 0)
                return null;

            if (HasWord(name, "DEMOGRAPHICS") || HasWord(name, "DEMOGRAPHIC") ||
                HasWord(name, "DEMOGHB") || HasWord(name, "DEMOGH") || HasWord(name, "DEMOG") ||
                HasWord(name, "DEMO") || HasWord(name, "PLACEMENTS") || HasWord(name, "PLACEMENT") ||
                HasWord(name, "NB"))
            {
                return "NB";
            }

            if (HasWord(name, "INVENTORY") || HasWord(name, "RECON") || HasWord(name, "INV"))
                return "INV";

            if (HasWord(name, "WITHDRAWAL") || HasWord(name, "WITHDRAW") ||
                HasWord(name, "RECALL") || HasWord(name, "WDL") || HasWord(name, "WD"))
            {
                return "WD";
            }

            if (HasWord(name, "TRANSACTIONS") || HasWord(name, "TRANSACTION") ||
                HasWord(name, "INSURANCE") || HasWord(name, "CHARGES") || HasWord(name, "CHARGE") ||
                HasWord(name, "NOTES") || HasWord(name, "NOTE") || HasWord(name, "TRANS") ||
                HasWord(name, "TRAN") || HasWord(name, "CHG"))
            {
                return "DI";
            }

            return null;
        }

        /// <summary>
        /// True when <paramref name="term"/> appears in <paramref name="text"/> as its own token -
        /// i.e. not embedded inside a longer alphanumeric run. "RECON" must fire on
        /// "ADHreconhb"? No: that IS embedded, so a plain word-boundary test would miss it. Real
        /// filenames glue these words to surrounding text constantly ("ADHreconhb", "ADHdemoghb"),
        /// so the boundary here is deliberately DIGIT-or-separator aware rather than strict: the
        /// term may be adjacent to letters, but must not be part of a longer word that merely
        /// contains it as a prefix of another word (guarded by the longest-first ordering above).
        /// </summary>
        private static bool HasWord(string text, string term)
        {
            return text.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool AcceptsLockedRow(
            PatternRowLockRegistry lockRegistry,
            FileEntry entry,
            bool isExact,
            double scorePercent,
            string fileName,
            double thresholdPercent)
        {
            if (lockRegistry == null || entry == null)
                return true;

            return lockRegistry.TryAcceptCandidate(
                entry.System,
                entry.ClientFolder,
                entry.Enable,
                entry.FilePattern,
                isExact,
                scorePercent,
                Path.GetExtension(fileName),
                // EffectiveExtension, not LiteralExtension (2026-09-02, notes/Quarantine_Issues.md):
                // a row declaring no extension of its own inherits the single extension its SIBLING
                // rows of the same enable declare, so it no longer falls straight through to the
                // global .txt-first order. See FileEntry.EffectiveExtension.
                entry.EffectiveExtension ?? entry.LiteralExtension,
                // Qualifies on its own merit - see PatternRowLockRegistry.TryAcceptCandidate
                // (2026-10-14): such a file is not rejected merely for scoring below a sibling.
                isExact || scorePercent >= thresholdPercent);
        }

        /// <summary>
        /// Narrows a set of equally-plausible rows to those matching the FileType the SOURCE FOLDER
        /// declared (see Classifier.ResolveFolderFileTypeGroup). Added 2026-08-29
        /// (notes/Dup_File_Handling.md).
        ///
        /// This is the ONLY evidence that can separate two enables of one client that share a file
        /// pattern - McAlester Meditech's MRHCMNB and MRHCMCNL both declare
        /// "R0-BYYYYMMDD00#######-00.MTRO", and the same filename genuinely appears under both an
        /// "...\NB\" folder and a "...\RECALL\" folder. Without this the file was placed in BOTH,
        /// which is only correct when the tree gives no such signal.
        ///
        /// Returns the input unchanged when the folder said nothing, or when NO row matches what it
        /// said - a marker that corresponds to no row of this client is not a reason to discard
        /// every candidate.
        /// </summary>
        private static List<FileEntry> NarrowByFolderFileType(
            List<FileEntry> candidates,
            string folderFileTypeGroup)
        {
            if (candidates == null || candidates.Count < 2 ||
                string.IsNullOrEmpty(folderFileTypeGroup))
            {
                return candidates;
            }

            List<FileEntry> narrowed =
                candidates
                .Where(e => FileTypeGroup(e.FileType) == folderFileTypeGroup)
                .ToList();

            return narrowed.Count > 0 ? narrowed : candidates;
        }

        public static EnableResolution ResolveGated(
            List<FileEntry> entries,
            string fileName,
            bool fileEnableMatchEnabled,
            double thresholdPercent,
            List<string> extensionPriorityOrder,
            PatternRowLockRegistry lockRegistry)
        {
            return ResolveGated(entries, fileName, fileEnableMatchEnabled, thresholdPercent,
                                extensionPriorityOrder, lockRegistry, null);
        }

        public static EnableResolution ResolveGated(
            List<FileEntry> entries,
            string fileName,
            bool fileEnableMatchEnabled,
            double thresholdPercent,
            List<string> extensionPriorityOrder,
            PatternRowLockRegistry lockRegistry,
            string folderFileTypeGroup)
        {
            if (entries == null || entries.Count == 0)
                return null;

            string input =
                Path.GetFileName(fileName);

            //
            // Step 1 - exact regex match(es), never gated. The extension-priority override lets a
            // file whose extension OUTRANKS a row's own literal extension still count as an exact
            // match (see ExtensionMatchesWithOverride).
            //
            List<FileEntry> regexMatches =
                new List<FileEntry>();

            foreach (FileEntry entry in entries)
            {
                if (MatchesStructurally(entry, input))
                    regexMatches.Add(entry);
            }

            // When the folder itself says which FileType these files are, that decides between rows
            // the pattern alone cannot separate - and, critically, the rows of the OTHER type stop
            // being twins, so the file is placed once rather than in both enables.
            regexMatches =
                NarrowByFolderFileType(regexMatches, folderFileTypeGroup);

            FileEntry exactChosen = null;
            bool exactMultiple = false;

            if (regexMatches.Count == 1)
            {
                exactChosen = regexMatches[0];
            }
            else if (regexMatches.Count > 1)
            {
                exactChosen = PreferBestOfTies(regexMatches, input);
                exactMultiple = true;
            }

            if (exactChosen != null)
            {
                if (AcceptsLockedRow(lockRegistry, exactChosen, true, 100.0, input, thresholdPercent))
                {
                    return new EnableResolution
                    {
                        Entry = exactChosen,
                        MultipleMatches = exactMultiple,
                        UsedNewBusinessFallback = exactMultiple && IsNewBusiness(exactChosen),
                        Score = 100.0,
                        IsExactMatch = true,
                        AdditionalEnables = TwinEnables(regexMatches, exactChosen),
                        ResolvedClientFolder = exactChosen.ClientFolder
                    };
                }

                // This file's exact structural match was rejected by the lock - a different file
                // already settled this exact row to a better-ranked extension (see class remarks
                // above). Fall through to Step 2 exactly as if no exact match had been found, rather
                // than force-placing a strictly-worse candidate.
            }

            List<FileEntry> nonBlankEntries =
                entries
                .Where(e => !IsBlankOrNotApplicable(e.Enable))
                .ToList();

            if (nonBlankEntries.Count == 0)
            {
                // Step 4 - no real enable exists for this client at all. Unrelated to gating.
                return null;
            }

            List<string> distinctEnables =
                nonBlankEntries
                .Select(e => (e.Enable ?? "").Trim().ToUpperInvariant())
                .Distinct()
                .ToList();

            //
            // Step 2 - fuzzy scoring across non-blank entries with a usable pattern.
            //
            List<Candidate> candidates =
                new List<Candidate>();

            // Score EVERY row on its NAME first, extension aside. The per-row extension rule is then
            // applied CONDITIONALLY below.
            List<Candidate> scored =
                new List<Candidate>();

            foreach (FileEntry entry in nonBlankEntries)
            {
                if (string.IsNullOrWhiteSpace(entry.FilePattern))
                    continue;

                scored.Add(new Candidate
                {
                    Entry = entry,
                    Score = CalculateScore(entry.FilePattern, input)
                });
            }

            // CONDITIONAL per-row extension rule, corrected 2026-08-29 (notes/Dup_File_Handling.md).
            //
            // It used to be an unconditional filter: a row naming ".TXT" was simply not a candidate
            // for a ".clm" file. That is right when some OTHER row can actually take the file, which
            // is the Banner TIMS / Cass EPIC / Arrow case it was reinstated for on 2026-08-29 - two
            // rows with near-identical names where only the extension distinguishes them.
            //
            // It is badly wrong when eliminating leaves only a row the file does NOT belong to. The
            // reported case: 003033_ABBEVILLE sends "17262_108263_MEDARX_STOPCOLLECT.clm", but the
            // AMCRTN row that plainly describes it declares ".TXT" while the unrelated ATHENANB row
            // declares ".clm". Eliminating AMCRTN handed every STOPCOLLECT file to ATHENANB - a
            // silent mis-file caused by the workbook's extension being out of date, with no signal
            // anywhere that anything had gone wrong.
            //
            // So a row is only discarded for its extension when a row that DOES accept this file's
            // extension fits the NAME at least as well. Extension then still settles the cases it
            // was introduced for, and can no longer overrule a decisive name match.
            double bestAcceptingScore = -1.0;

            foreach (Candidate c in scored)
            {
                if (RowAcceptsExtension(c.Entry, input) && c.Score > bestAcceptingScore)
                    bestAcceptingScore = c.Score;
            }

            // NO row accepts this file's extension, yet at least one row declares one: this client
            // simply does not send this file type for any of its patterns, so the file is not theirs
            // to place. Skipping is what actually enforces "one extension per pattern row" - and it
            // is deterministic, unlike relying on the row lock, which depends on which file the scan
            // happened to reach first.
            //
            // Real case (2026-09-01, notes/Issues_Encountered.md): HOOPESTON EMERGENCY's two rows
            // both declare ".xlsx", yet "RETURN MAIL 012626.csv" was placed into RETMAIL because no
            // accepting row existed to eliminate it against.
            //
            // A row that declares NO extension accepts anything, so a client whose patterns name no
            // extension at all is untouched by this.
            // ...but "no row accepts this extension" is NOT on its own a reason to drop the file,
            // corrected 2026-09-03 (notes/Missing_Client.md) after it silently erased whole clients.
            //
            // The workbook's declared extension is often simply out of date. RIVERSIDE MILLER
            // REHABILITATION's one row declares ".XLSX" and its one real file is
            // "RiversideMillerRehabilitation_022324.csv" - an EXACT name match
            // (HasConfidentPatternMatch=true, verified) - and GREAT LAKES ENERGY declares ".XLSX"
            // while sending only ".csv". Both clients vanished entirely: no folder, no rows.
            //
            // What actually distinguishes HOOPESTON (where rejecting the .csv is right) from these
            // is whether a SIBLING FILE satisfies the declared extension. HOOPESTON's folder holds
            // "returned mail.xlsx" alongside "RETURN MAIL 012626.csv", so the .xlsx is the real one
            // and the .csv must go. Riverside's folder has no .XLSX at all, so its .csv is all there
            // is and the workbook is what is wrong.
            //
            // That question cannot be answered here - this method sees ONE file. So the mismatch is
            // reported as a flag and the decision is made per FOLDER, where the sibling set is
            // known: Scanner.SelectLosersByPatternRow (the real scan) and
            // PlacementReconciler (already-placed files) both drop a mismatched file ONLY when a
            // sibling satisfies the row. Confirmed with the user before changing this.
            // Nothing is returned for it here; the caller asks RowAcceptsExtensionFor about the
            // resolved row when it needs to know, which keeps this method single-file and pure.

            foreach (Candidate c in scored)
            {
                if (!RowAcceptsExtension(c.Entry, input) &&
                    bestAcceptingScore >= c.Score - 0.0001)
                {
                    continue;
                }

                candidates.Add(c);
            }

            // Whether ANY non-blank-enable entry had a non-blank FilePattern to begin with - checked
            // BEFORE extension elimination, so a row that had a real pattern but got extension-
            // eliminated is still treated as "reached Step 2, scored effectively zero" (subject to
            // normal gating below), not as "no pattern to score at all" (Step 3's blind-placement
            // case). Fixed 2026-08-24 (see notes/Fuzzy_Improvised.md) - without this distinction, a
            // client whose only candidate got extension-eliminated fell straight through to Step 3's
            // always-place fallback, silently defeating the extension-priority rule it was supposed
            // to be gated by.
            bool hadScoreablePattern =
                nonBlankEntries.Any(e => !string.IsNullOrWhiteSpace(e.FilePattern));

            if (hadScoreablePattern)
            {
                double highest =
                    candidates.Count > 0 ? candidates.Max(c => c.Score) : 0.0;

                List<FileEntry> winners =
                    NarrowByFolderFileType(
                        candidates
                        .Where(c => Math.Abs(c.Score - highest) < 0.0001)
                        .Select(c => c.Entry)
                        .ToList(),
                        folderFileTypeGroup);

                double highestPercent =
                    highest * 100.0;

                bool passesThreshold =
                    candidates.Count > 0 && highestPercent >= thresholdPercent;

                // A ZERO score means this file shares no meaningful token at all with any of this
                // client's patterns - it is never placed, in EITHER mode, and no permissive/
                // NEW-BUSINESS fallback rescues it. Added 2026-08-26 (see notes/Fuzzy_File_Match.md)
                // for the real reported ALLIED ANESTHESIA case: "664 022526.CSV" scores 0.00 against
                // both of that client's patterns ("FCS MMDDYYYY AAA.xlsx" / "...AAC.xlsx", which
                // reduce to "FCS AAA"/"FCS AAC"), yet was still placed purely because ALLIEDNB is
                // the client's only enable and fileEnableMatch=true made that the permissive
                // "nowhere else it could go" case. "Nowhere else it could go" is not a reason to
                // place a file that matches nothing - the user's requirement is explicit that it
                // must be skipped for not reaching the threshold. Files with a real but sub-
                // threshold signal (e.g. Fox Valley's 0.67) are unaffected and still placed
                // permissively, exactly as before.
                bool hasAnySignal =
                    candidates.Count > 0 && highest > 0.0;

                // Decision order, reworked 2026-08-26 (see notes/Fuzzy_File_Match.md):
                //
                //   1. No signal at all (best score 0)  -> NEW BUSINESS fallback if this is a
                //      multi-enable client in permissive mode, else SKIP.
                //   2. Some signal, below threshold     -> place the BEST-SCORING enable in
                //      permissive mode (flagged LowConfidenceMatch), SKIP in strict mode.
                //   3. At/above threshold               -> place the best-scoring enable.
                //
                // The critical correction is that a real, clearly-best fuzzy winner now beats the
                // NEW BUSINESS fallback instead of being discarded by it. Previously ANY sub-
                // threshold result on a multi-enable client jumped straight to "pick this client's
                // NEW BUSINESS enable", which is how GUTHNB kept swallowing files that scored
                // distinctly higher against GUTHPB (0.75 vs 0.50) purely because GUTHNB is the
                // NB-named one - the single worst symptom in this round's report. The fallback now
                // only covers the case it was actually introduced for on 2026-08-24: a file that
                // resembles NOTHING this client has, where "the more fit enable" really is just a
                // sensible default rather than a measurable match.
                // A ZERO score means this file shares no meaningful token with ANY of this client's
                // pattern rows. It is skipped outright, in BOTH modes, with no NEW BUSINESS rescue.
                //
                // REVISED 2026-08-29 (notes/File_Pattern_Fix.md): until now a zero-score file on a
                // multi-enable client in permissive mode still got dropped into that client's NEW
                // BUSINESS enable. The user reported exactly that as wrong - Christie Clinic's
                // "CHRISTIE CLINIC EPIC 010526.txt" scores 0.00 against both of that client's rows
                // ("CMC_HR_Initial_YYYYMMDD.TXT" / "CMC_HR_Recall_YYYYMMDD.TXT") yet was placed in
                // CHRISTIE anyway: "it doesn't even fit into 80% fuzzy match for me then how come
                // this placed into this enable". Matching nothing is now always a skip.
                //
                // This narrows, but does not contradict, the 2026-08-24 permissive rule: a file with
                // a real-but-weak signal is still placed into its best-scoring enable below. Only
                // files that match literally nothing are refused.
                if (!hasAnySignal)
                {
                    // A file that matches NOTHING is never placed during the scan - in either mode,
                    // single-enable or not.
                    //
                    // A single-enable exception used to live here, added 2026-08-29 so ELECTRA
                    // HOSPITAL DISTRICT-MO0141 (whose only .csv matches its one row by extension
                    // alone) would at least create its folder. It was wrong in this position: being
                    // mid-scan it fires on the FIRST such file the walk reaches, whatever else the
                    // client has. That is how "Submitted 11.04.25 (2).xlsx" - which shares not one
                    // token with "GMCNR NEW BUSINESS FILE mmddyy.xlsx" - was placed into GMCNR
                    // alongside the genuine matches (2026-09-01, notes/Issues_Encountered.md).
                    //
                    // The rescue now happens at the END of the scan instead
                    // (Scanner.PlaceLatestForEmptyClients), where "did this client produce anything
                    // at all?" is actually knowable. Electra still gets its folder; Guthrie, which
                    // has real matches, gets no junk.
                    return new EnableResolution
                    {
                        Entry = null,
                        NoPatternMatch = true
                    };
                }

                // FileType keyword fallback (2026-08-24, notes/Client_Enable_Skip.md). Scoring has
                // NOT produced a confident answer, so fall back to what the filename says about
                // itself: a name containing "demogh"/"placement" is New Business, "recon"/"inv" is
                // Inventory, "recall"/"withdraw"/"wd" is Withdrawal, "charge"/"tran"/"notes" is DI.
                // Narrow the candidates to enables of that FileType and let the best of THOSE win.
                //
                // Deliberately below the threshold check, never above it: a file that matched a
                // pattern confidently must keep that answer regardless of the words in its name.
                // Real case this fixes: "FTZ_ADHdemoghb_20260129.txt" scored only 50% and was
                // landing in TDARIRO (Inventory) when it plainly belongs to TRINARK (New Business).
                if (!passesThreshold)
                {
                    string wanted = InferFileTypeFromName(input);

                    if (wanted != null)
                    {
                        List<Candidate> byType =
                            candidates
                            .Where(c => FileTypeGroup(c.Entry.FileType) == wanted)
                            .ToList();

                        if (byType.Count > 0)
                        {
                            double best = byType.Max(c => c.Score);

                            List<FileEntry> bestOfType =
                                byType
                                .Where(c => Math.Abs(c.Score - best) < 0.0001)
                                .Select(c => c.Entry)
                                .ToList();

                            FileEntry chosenByType =
                                PreferBestOfTies(bestOfType, input);

                            if (AcceptsLockedRow(lockRegistry, chosenByType, false, best * 100.0, input, thresholdPercent))
                            {
                                return new EnableResolution
                                {
                                    Entry = chosenByType,
                                    MultipleMatches = bestOfType.Count > 1,
                                    LowConfidenceMatch = true,
                                    Score = best * 100.0,
                                    IsExactMatch = false,
                                    ResolvedClientFolder = chosenByType.ClientFolder
                                };
                            }

                            // The row lock refused this candidate. Previously execution simply fell
                            // through to the generic best-score path below, which picks the highest
                            // scorer of ANY FileType - so a file the filename itself identifies as
                            // Inventory could end up in a Withdrawal enable. That is the reported
                            // ADVENTISTHEALTH symptom: "bia_cmre_bad_debt_collection_inv_*.csv"
                            // scores 57% against the withdrawal row (via loose token overlap:
                            // bia/cmre/debt plus "coll" inside "collection") and only 33% against
                            // the inventory rows it belongs to, so once the lock declined the
                            // inventory row the withdrawal enable won by default.
                            //
                            // Once the filename has told us which FileType it is, a row of a
                            // DIFFERENT type is not an acceptable answer - skip instead.
                            return new EnableResolution
                            {
                                Entry = null,
                                NoPatternMatch = true
                            };
                        }
                    }
                }

                // Strict mode (fileEnableMatchEnabled=false): a real but sub-threshold signal is
                // still not good enough to place - unchanged behavior, just reached via the new
                // ordering above.
                if (!passesThreshold && !fileEnableMatchEnabled)
                {
                    return new EnableResolution
                    {
                        Entry = null,
                        NoPatternMatch = true
                    };
                }

                // winners is non-empty here by construction (hasAnySignal guarantees at least one
                // candidate scored above zero), but the fallback is kept as a defensive no-crash
                // path rather than assuming it.
                FileEntry chosenFuzzy =
                    winners.Count > 0
                        ? PreferBestOfTies(winners, input)
                        : nonBlankEntries.First(e =>
                            (e.Enable ?? "").Trim().ToUpperInvariant() == distinctEnables[0]);

                bool lowConfidence =
                    winners.Count == 0 || highest < MinimumScore;

                if (!AcceptsLockedRow(lockRegistry, chosenFuzzy, false, highestPercent, input, thresholdPercent))
                {
                    // This row already has a strictly better-fitting settled candidate from another
                    // file (per PatternRowLockRegistry) - global rule, applies the same whether this
                    // placement was reached via the threshold or the single-enable-permissive path.
                    return new EnableResolution
                    {
                        Entry = null,
                        NoPatternMatch = true
                    };
                }

                return new EnableResolution
                {
                    Entry = chosenFuzzy,
                    MultipleMatches = winners.Count > 1,
                    UsedNewBusinessFallback = winners.Count > 1 && IsNewBusiness(chosenFuzzy),
                    LowConfidenceMatch = lowConfidence,
                    Score = highestPercent,
                    IsExactMatch = false,
                    ResolvedClientFolder = chosenFuzzy.ClientFolder,
                    AdditionalEnables = TwinEnables(
                        NarrowByFolderFileType(
                            candidates.Select(c => c.Entry).ToList(), folderFileTypeGroup),
                        chosenFuzzy)
                };
            }

            //
            // Step 3 - no entry had a scoreable pattern at all (every non-blank-enable row's
            // FilePattern cell is itself blank); always place (see remarks above), gating never
            // applies here.
            //
            if (distinctEnables.Count == 1)
            {
                return new EnableResolution
                {
                    Entry = nonBlankEntries[0]
                };
            }

            List<FileEntry> representativePerEnable =
                distinctEnables
                .Select(en => nonBlankEntries.First(e =>
                    (e.Enable ?? "").Trim().ToUpperInvariant() == en))
                .ToList();

            FileEntry chosenStep3 =
                PreferBestOfTies(representativePerEnable, input);

            return new EnableResolution
            {
                Entry = chosenStep3,
                MultipleMatches = true,
                UsedNewBusinessFallback = IsNewBusiness(chosenStep3)
            };
        }
    }
}
