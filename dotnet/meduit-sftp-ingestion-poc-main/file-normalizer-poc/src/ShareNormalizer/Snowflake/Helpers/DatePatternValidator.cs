using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Meduit.ShareNormalizer.Snowflake.Helpers
{
    /// <summary>
    /// Validates whether a filename contains a recognizable date.
    ///
    /// Supported Examples
    /// ------------------
    /// 20250704
    /// 07042025
    /// 070425
    /// 2025-07-04
    /// 2025_07_04
    /// 07-04-2025
    /// 07-04-25
    /// 07.04.2025
    /// 07.04.25
    /// 7-4-2025
    /// 7.4.25
    /// 04_07_25
    /// 2025-0704
    /// 20250704_1945
    /// 2025_07_04_194510
    /// 07_04_25_19_45_10
    /// Jul2025
    /// July2025
    /// Jul 2025
    /// July 2025
    /// 2025Aug04
    /// 2025August04
    /// Aug042025
    /// August042025
    /// 04Aug2025
    /// 04August2025
    /// Jul-04-2025
    /// July-04-2025
    /// 2025.Jul.04
    /// 2025_Jul_04
    /// 07-2025
    /// 07.2025
    /// 07_2025
    /// 07/2025
    /// </summary>
    internal static class DatePatternValidator
    {
        // How many stray digits (a source-system sequence/version marker glued directly onto the
        // date, e.g. the "1" in "COL202607031.txt" -> date 20260703 + "1") we tolerate immediately
        // before or after the date core. Handled by TryNumericRunDate below, not by a Patterns regex,
        // since it needs to try every offset within the run rather than a single fixed-width match.
        private const int MaxStrayDigits = 2;

        // Upper bound on a digit run's length before TryNumericRunDate even tries windowing it (see
        // below) - not a per-core-length window like MaxStrayDigits above, just a sane ceiling so a
        // pathological/huge digit run doesn't get scanned at every offset. 20 comfortably covers a
        // date glued to a full HHMMSS time (14 digits, e.g. "20260624114659") or HHMMSSfff (17
        // digits) plus a couple of stray digits on top - the real, reported cases this widening
        // exists for (see notes/Normalization_Enable_Issue.md) - without being unbounded.
        private const int MaxDigitRunLength = 20;

        // Every pattern below is bounded by (?&lt;![A-Za-z0-9]) / (?![A-Za-z0-9]) instead of \b. .NET
        // regex's \b treats '_' as a word character (same as letters/digits), so a date immediately
        // touching an underscore - a common real filename decoration, e.g. "4.28.26_RELIST.xlsx" or
        // "CAI_20260101_v2.txt" - would NOT be a \b boundary at all and silently fail to match, even
        // though the date is perfectly readable. See notes/Date_Pattern_Fail_Issue_Auto_Close.md:
        // "CMRE Atlantic 4.28.26_RELIST.xlsx" was quarantined for exactly this reason. The explicit
        // character-class lookaround only blocks a match when truly embedded in a LONGER alphanumeric
        // token (the actual goal of a boundary check here), while treating '_' the same as any other
        // separator ('.', '-', space, start/end of string) - never blocking on it.
        private static readonly string[] Patterns =
        {
            //---------------------------------------------------------
            // Numeric Dates (exact 8/6-digit runs are handled by TryNumericRunDate, which also
            // tolerates a short stray prefix/suffix - see MaxStrayDigits)
            //---------------------------------------------------------

            @"(?<![A-Za-z0-9])\d{4}-\d{2}-\d{2}(?![A-Za-z0-9])",            // YYYY-MM-DD

            @"(?<![A-Za-z0-9])\d{4}_\d{2}_\d{2}(?![A-Za-z0-9])",            // YYYY_MM_DD

            @"(?<![A-Za-z0-9])\d{4}/\d{2}/\d{2}(?![A-Za-z0-9])",            // YYYY/MM/DD

            @"(?<![A-Za-z0-9])\d{2}-\d{2}-\d{4}(?![A-Za-z0-9])",            // MM-DD-YYYY

            @"(?<![A-Za-z0-9])\d{2}/\d{2}/\d{4}(?![A-Za-z0-9])",            // MM/DD/YYYY

            @"(?<![A-Za-z0-9])\d{2}\.\d{2}\.\d{4}(?![A-Za-z0-9])",          // MM.DD.YYYY

            @"(?<![A-Za-z0-9])\d{2}_\d{2}_\d{4}(?![A-Za-z0-9])",            // MM_DD_YYYY

            @"(?<![A-Za-z0-9])\d{2}-\d{2}-\d{2}(?![A-Za-z0-9])",            // MM-DD-YY

            @"(?<![A-Za-z0-9])\d{2}/\d{2}/\d{2}(?![A-Za-z0-9])",            // MM/DD/YY

            @"(?<![A-Za-z0-9])\d{2}\.\d{2}\.\d{2}(?![A-Za-z0-9])",          // MM.DD.YY

            @"(?<![A-Za-z0-9])\d{2}_\d{2}_\d{2}(?![A-Za-z0-9])",            // MM_DD_YY

            @"(?<![A-Za-z0-9])\d{1}-\d{1}-\d{4}(?![A-Za-z0-9])",            // M-D-YYYY

            @"(?<![A-Za-z0-9])\d{1}/\d{1}/\d{4}(?![A-Za-z0-9])",            // M/D/YYYY

            @"(?<![A-Za-z0-9])\d{1}\.\d{1}\.\d{4}(?![A-Za-z0-9])",          // M.D.YYYY

            @"(?<![A-Za-z0-9])\d{1}-\d{1}-\d{2}(?![A-Za-z0-9])",            // M-D-YY

            @"(?<![A-Za-z0-9])\d{1}/\d{1}/\d{2}(?![A-Za-z0-9])",            // M/D/YY

            @"(?<![A-Za-z0-9])\d{1}\.\d{1}\.\d{2}(?![A-Za-z0-9])",          // M.D.YY

            // Mixed single-digit-month + double-digit-day - e.g. "5.15.26", "2.27.2026" - a shape
            // that was entirely missing before (only MM.DD.* and M.D.* were covered, not M.DD.*).
            @"(?<![A-Za-z0-9])\d{1}-\d{2}-\d{2}(?![A-Za-z0-9])",            // M-DD-YY

            @"(?<![A-Za-z0-9])\d{1}/\d{2}/\d{2}(?![A-Za-z0-9])",            // M/DD/YY

            @"(?<![A-Za-z0-9])\d{1}\.\d{2}\.\d{2}(?![A-Za-z0-9])",          // M.DD.YY

            @"(?<![A-Za-z0-9])\d{1}_\d{2}_\d{2}(?![A-Za-z0-9])",            // M_DD_YY

            @"(?<![A-Za-z0-9])\d{1}-\d{2}-\d{4}(?![A-Za-z0-9])",            // M-DD-YYYY

            @"(?<![A-Za-z0-9])\d{1}/\d{2}/\d{4}(?![A-Za-z0-9])",            // M/DD/YYYY

            @"(?<![A-Za-z0-9])\d{1}\.\d{2}\.\d{4}(?![A-Za-z0-9])",          // M.DD.YYYY

            @"(?<![A-Za-z0-9])\d{1}_\d{2}_\d{4}(?![A-Za-z0-9])",            // M_DD_YYYY

            // SPACE-separated dates - added 2026-08-29 (notes/Dedup_Issue.md). Every other separator
            // (-, /, ., _) was covered but a plain space was not, so real files were quarantined for
            // "no date pattern" while carrying a perfectly readable one: the reported
            // "Meduit ACOLWNPAY 1 5 26.xlsx" (M D YY) and "... 5 29 26.xlsx" (M DD YY). One entry
            // covers M/MM and D/DD because \d{1,2} accepts either width.
            @"(?<![A-Za-z0-9])\d{1,2} \d{1,2} \d{4}(?![A-Za-z0-9])",         // M D YYYY / MM DD YYYY

            @"(?<![A-Za-z0-9])\d{1,2} \d{1,2} \d{2}(?![A-Za-z0-9])",         // M D YY / MM DD YY

            // YYYY-MMDD (4-digit year, one separator, then a 4-digit MMDD run with no separator of
            // its own) - e.g. "2026-0428". Already listed in this class's own doc comment as
            // supported ("2025-0704") but never actually had a matching pattern.
            @"(?<![A-Za-z0-9])\d{4}-\d{4}(?![A-Za-z0-9])",                  // YYYY-MMDD

            //---------------------------------------------------------
            // Month-Year only
            //---------------------------------------------------------

            @"(?<![A-Za-z0-9])\d{2}-\d{4}(?![A-Za-z0-9])",                  // MM-YYYY

            @"(?<![A-Za-z0-9])\d{2}\.\d{4}(?![A-Za-z0-9])",                 // MM.YYYY

            @"(?<![A-Za-z0-9])\d{2}_\d{4}(?![A-Za-z0-9])",                  // MM_YYYY

            @"(?<![A-Za-z0-9])\d{2}/\d{4}(?![A-Za-z0-9])",                  // MM/YYYY

            //---------------------------------------------------------
            // Timestamp formats
            //---------------------------------------------------------

            @"(?<![A-Za-z0-9])\d{8}_\d{4}(?![A-Za-z0-9])",                  // YYYYMMDD_HHMM

            @"(?<![A-Za-z0-9])\d{8}_\d{6}(?![A-Za-z0-9])",                  // YYYYMMDD_HHMMSS

            @"(?<![A-Za-z0-9])\d{4}_\d{2}_\d{2}_\d{6}(?![A-Za-z0-9])",      // YYYY_MM_DD_HHMMSS

            @"(?<![A-Za-z0-9])\d{4}-\d{2}-\d{2}-\d{6}(?![A-Za-z0-9])",      // YYYY-MM-DD-HHMMSS

            @"(?<![A-Za-z0-9])\d{2}_\d{2}_\d{2}_\d{2}_\d{2}_\d{2}(?![A-Za-z0-9])", // MM_DD_YY_HH_MM_SS

            @"(?<![A-Za-z0-9])\d{14}(?![A-Za-z0-9])",                       // YYYYMMDDHHMMSS

            //---------------------------------------------------------
            // Month Names
            //---------------------------------------------------------

            @"(?<![A-Za-z0-9])(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)\d{4}(?![A-Za-z0-9])",

            @"(?<![A-Za-z0-9])(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)\d{4}(?![A-Za-z0-9])",

            // \s+ (one or more), not \s (exactly one) - real filenames sometimes have extra spaces
            // between the month name and year, e.g. "collections for march  2026" (double space).
            @"(?<![A-Za-z0-9])(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)\s+\d{4}(?![A-Za-z0-9])",

            @"(?<![A-Za-z0-9])(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)\s+\d{4}(?![A-Za-z0-9])",

            //---------------------------------------------------------
            // YYYYMonthDD
            //---------------------------------------------------------

            @"(?<![A-Za-z0-9])\d{4}(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)\d{2}(?![A-Za-z0-9])",

            @"(?<![A-Za-z0-9])\d{4}(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)\d{2}(?![A-Za-z0-9])",

            //---------------------------------------------------------
            // MonthDDYYYY
            //---------------------------------------------------------

            @"(?<![A-Za-z0-9])(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)\d{2}\d{4}(?![A-Za-z0-9])",

            @"(?<![A-Za-z0-9])(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)\d{2}\d{4}(?![A-Za-z0-9])",

            //---------------------------------------------------------
            // DDMonthYYYY
            //---------------------------------------------------------

            @"(?<![A-Za-z0-9])\d{2}(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)\d{4}(?![A-Za-z0-9])",

            @"(?<![A-Za-z0-9])\d{2}(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)\d{4}(?![A-Za-z0-9])",

            //---------------------------------------------------------
            // Mixed separators
            //---------------------------------------------------------

            @"(?<![A-Za-z0-9])(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)-\d{2}-\d{4}(?![A-Za-z0-9])",

            @"(?<![A-Za-z0-9])(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)-\d{2}-\d{4}(?![A-Za-z0-9])",

            @"(?<![A-Za-z0-9])\d{4}\.(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)\.\d{2}(?![A-Za-z0-9])",

            @"(?<![A-Za-z0-9])\d{4}_(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)_\d{2}(?![A-Za-z0-9])"
        };

        /// <summary>
        /// Convenience overload using the original, loose sane-year window (2000..thisYear+1) - kept
        /// only so any caller without a natural minYear (e.g. ad-hoc tooling) still gets a working
        /// default. The live validation path (<see cref="FileValidator"/>) always calls the
        /// 4-argument overload below with a window tied to <c>Config.MinYear</c>.
        /// </summary>
        public static bool TryGetPattern(
    string fileName,
    out string matchedPattern)
        {
            return TryGetPattern(fileName, DefaultMinSaneYear, DefaultMaxSaneYear, out matchedPattern);
        }

        /// <summary>
        /// Same as the 2-argument overload, but the year-sanity check applied to EVERY acceptance
        /// path below (numeric-run scan, exact-format parse, and the month-name "shape looks textual"
        /// fallback) uses <paramref name="minYear"/>/<paramref name="maxYear"/> instead of the wide
        /// 2000..thisYear+1 default. Per notes/Normalization_Enable_Issue.md: files were getting
        /// auto-quarantined despite carrying an obviously valid date because (a) a date glued
        /// directly to a full HHMMSS/HHMMSSfff timestamp (a 14+ digit run) was never even scanned for
        /// an embedded 8-digit date, and (b) some acceptance paths performed no year-sanity check at
        /// all - a filename containing a wildly implausible year (1998, 2056, ...) that merely
        /// LOOKED like a date shape would previously have been accepted. Narrowing the accepted
        /// window close to the real business year (minYear..minYear+span, not a fixed multi-decade
        /// range) fixes both without reopening the door to random long numbers being misread as dates.
        /// </summary>
        public static bool TryGetPattern(
            string fileName,
            int minYear,
            int maxYear,
            out string matchedPattern)
        {
            matchedPattern = "";

            if (string.IsNullOrWhiteSpace(fileName))
                return false;

            // Defensive fast-path, not just an optimization: every acceptance path below requires at
            // least one digit (a numeric run, or a 4-digit year alongside a month name) - a filename
            // with NO digits at all can never contain a date, full stop. Made explicit so this can
            // never regress silently via some future change to the patterns/scan logic below - see
            // notes/Date_Check_Failure_Reopen.md ("COREWELL HEALTH WEST DESTINATION DUP RPT", zero
            // digits, must always be rejected).
            if (!ContainsDigit(fileName))
                return false;

            string numericMatch;

            if (TryNumericRunDate(fileName, minYear, maxYear, out numericMatch))
            {
                matchedPattern = numericMatch;
                return true;
            }

            // Every shape in Patterns is UNAMBIGUOUS - each one requires either a separator between
            // the date's parts ("10-02-24", "2026-0428", "4.28.26") or a spelled-out month name
            // ("JAN2026"). A random ID or account number does not accidentally contain
            // hyphen-separated date-shaped groups, so there is no false-positive surface here to
            // defend against, and the narrow business-year window is the wrong tool: it was added
            // (2026-08-04) purely to stop long digit RUNS from being misread as dates. Applying it
            // here instead rejected files carrying a perfectly readable date merely because that
            // date is a year or two older than the run's MinYear - the reported PETVET file
            // "Raw Transfer File 17776 AZPetVet 10-02-24 - For JPRMP (2).xlsx" (MM-DD-YY = 2024).
            // See DateConfidence in the class remarks and notes/Quarantine_Issues.md.
            int wideMin = DefaultMinSaneYear;
            int wideMax = DefaultMaxSaneYear;

            foreach (string pattern in Patterns)
            {
                MatchCollection matches =
                    Regex.Matches(
                        fileName,
                        pattern,
                        RegexOptions.IgnoreCase);

                foreach (Match match in matches)
                {
                    string value = match.Value;

                    DateTime dt;

                    if (DateTime.TryParseExact(
                            value,
                            new[]
                            {
                    "yyyyMMdd",
                    "MMddyyyy",
                    "MMddyy",
                    "yyyy-MM-dd",
                    "yyyy_MM_dd",
                    "yyyy/MM/dd",
                    "yyyy-MMdd",
                    "MM-dd-yyyy",
                    "MM/dd/yyyy",
                    "MM_dd_yyyy",
                    "MM.dd.yyyy",
                    // Single "M"/"d" tokens accept EITHER a 1- or 2-digit value (unlike "MM"/"dd",
                    // which require exactly 2) - one flexible entry per separator/year-width below
                    // therefore covers every M-D/M-DD/MM-D/MM-DD combination for that separator, so
                    // it also retroactively fixes the M-D-YYYY/M-D-YY/M.D.YY-style patterns above,
                    // which already matched via regex but were previously silently rejected here
                    // (no corresponding parse format existed for them at all).
                    "M-d-yyyy",
                    "M/d/yyyy",
                    "M.d.yyyy",
                    "M_d_yyyy",
                    "M-d-yy",
                    "M/d/yy",
                    "M.d.yy",
                    "M_d_yy",
                    // Space-separated, to match the two patterns added above.
                    "M d yyyy",
                    "M d yy",
                    "M-yyyy",
                    "M/yyyy",
                    "M.yyyy",
                    "M_yyyy"
                            },
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.None,
                            out dt))
                    {
                        if (!IsSaneYear(dt.Year, wideMin, wideMax))
                            continue;

                        matchedPattern = value;
                        return true;
                    }

                    // Month-name shapes (e.g. "JAN2026", "2026.Jul.04") aren't in the parse-format
                    // list above, so they never reach the branch above - previously this just trusted
                    // the regex SHAPE match blindly (any 4-digit year at all, no validity check). Now
                    // requires the embedded 4-digit year to still fall in the sane window.
                    if (Regex.IsMatch(
                            value,
                            "[A-Za-z]",
                            RegexOptions.IgnoreCase))
                    {
                        Match yearMatch = Regex.Match(value, @"\d{4}");
                        int embeddedYear;

                        if (yearMatch.Success &&
                            int.TryParse(yearMatch.Value, out embeddedYear) &&
                            !IsSaneYear(embeddedYear, wideMin, wideMax))
                        {
                            continue;
                        }

                        matchedPattern = value;
                        return true;
                    }
                }
            }

            // "MMDD.YY" closing the name - the date IS the extension (2026-11-24). APS MED's real
            // files are "VPMA0112.26" (12 Jan 2026), and FILE_LIST declares exactly that shape
            // ("VPMAMMDD.YY"), but the four digits are glued to the letters before them, which every
            // pattern above deliberately refuses, so each real file was quarantined for "no date"
            // while its "VPMA 011326 LD.TXT" copy passed. Anchored to the very end of the name and
            // held to the NARROW business-year window, so a random number cannot pass as a date.
            Match tail = Regex.Match(fileName, @"(?<!\d)(\d{4})\.(\d{2})$");

            if (tail.Success)
            {
                DateTime tailDate;

                if (DateTime.TryParseExact(
                        tail.Groups[1].Value + tail.Groups[2].Value,
                        "MMddyy",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out tailDate) &&
                    IsSaneYear(tailDate.Year, minYear, maxYear))
                {
                    matchedPattern = tail.Value;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Finds an 8-digit (YYYYMMDD / MMDDYYYY), 6-digit (MMDDYY/YYMMDD) or 5-digit (MDDYY) date
        /// inside any run of digits in the filename.
        ///
        /// The 8-digit window is allowed to search a run LONGER than its own core length (up to
        /// <see cref="MaxDigitRunLength"/>), e.g. a source system gluing a short sequence/version
        /// marker onto it with no separator ("COL202607031.txt" -&gt; date 20260703, trailing "1" is a
        /// same-day sequence number), OR a date glued directly to a full HHMMSS/HHMMSSfff timestamp
        /// ("BRA_20260624114659.csv" -&gt; date 20260624; "..._20260101052047" -&gt; date 20260101) - see
        /// notes/Normalization_Enable_Issue.md. This stays safe even scanned across a long run
        /// because 8 digits both forming a real calendar date AND landing within minYear..maxYear (a
        /// narrow ~2-4 year window, not 2000..thisYear+1) is a low-probability coincidence for a
        /// genuinely random ID/account number.
        ///
        /// The 6-digit and 5-digit windows are DELIBERATELY NOT given that same allowance - they stay
        /// bounded to <c>core length + <see cref="MaxStrayDigits"/></c> (i.e. the run must basically
        /// BE the date, not an arbitrary slice of something much bigger). Fewer digits means far
        /// fewer constraints to coincidentally satisfy, especially once BOTH MMDDYY and YYMMDD
        /// readings are tried per window (see below) - confirmed by a real false positive in
        /// notes/Date_Check_Failure_Reopen.md: "DATA_XMVAA2511015037961" is a 13-digit ID with no
        /// real date at all, but the 6-digit substring "251101" starting at offset 0 happens to read
        /// as a valid YYMMDD (Nov 1, 2025) purely by chance. Restricting these two windows to short
        /// runs only removes that false-positive surface without affecting any run genuinely shaped
        /// like "6-digit date + a couple of stray digits", which is all they were ever meant to catch.
        /// </summary>
        private static bool TryNumericRunDate(string fileName, int minYear, int maxYear, out string matched)
        {
            matched = "";

            foreach (Match run in Regex.Matches(fileName, @"\d+"))
            {
                string digits = run.Value;

                if (digits.Length > MaxDigitRunLength)
                    continue;   // pathological run - not a realistic date(+stray digits/time) shape

                // WHICH YEAR WINDOW APPLIES TO THIS RUN (2026-09-02, notes/Quarantine_Issues.md).
                //
                // The narrow minYear..maxYear window exists for exactly one reason: a date-shaped
                // slice found INSIDE a longer digit run can be pure coincidence
                // ("DATA_XMVAA2511015037961" has no date, but offset 0 reads as a valid yyMMdd).
                // When the digit run's length EQUALS the shape being tried, there is no slice and no
                // coincidence to guard against - the token simply IS a date, written without
                // separators, and the only sane check left is that it is a plausible calendar year
                // at all.
                //
                // Applying the narrow window to that case rejected files whose date is perfectly
                // readable and merely older than the run's MinYear - the reported CAW file
                // "Commercial Account FormNewAccounts 102324.txt" (a standalone 6-digit MMDDYY =
                // 2024). Scoping the window to sliced runs only fixes that whole class without
                // reopening the false-positive door, and is what keeps the user's own counter-example
                // "SMRMC_RMP_Withdrawal_10110102_0000.txt" correctly quarantined: its run is a
                // standalone 8 digits, so the WIDE window applies - and 10110102 reads as year 1011
                // (YYYYMMDD) or 0102 (MMDDYYYY), both below 2000, so it is still rejected.
                bool exactlyEight = digits.Length == 8;
                bool exactlySix = digits.Length == 6;
                bool exactlyFive = digits.Length == 5;

                if (digits.Length >= 8)
                {
                    for (int offset = 0; offset <= digits.Length - 8; offset++)
                    {
                        string candidate = digits.Substring(offset, 8);
                        DateTime dt;

                        if (DateTime.TryParseExact(
                                candidate,
                                new[] { "yyyyMMdd", "MMddyyyy" },
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.None,
                                out dt)
                            && IsSaneYearFor(dt.Year, exactlyEight, minYear, maxYear))
                        {
                            matched = candidate;
                            return true;
                        }
                    }
                }

                if (digits.Length >= 6 && digits.Length <= 6 + MaxStrayDigits)
                {
                    for (int offset = 0; offset <= digits.Length - 6; offset++)
                    {
                        string candidate = digits.Substring(offset, 6);
                        DateTime dt;

                        // MMddyy tried first (the far more common convention on this share), yyMMdd
                        // as a fallback ONLY when MMddyy doesn't parse at all (e.g. "260113" has no
                        // valid MMddyy reading since month 26 doesn't exist, but is a perfectly valid
                        // yyMMdd - 2026-01-13 - see notes/Date_Pattern_Fail_Issue_Auto_Close.md). This
                        // ordering means every filename that already worked via MMddyy is completely
                        // unaffected; yyMMdd only ever kicks in for a run MMddyy could never have
                        // accepted anyway.
                        if (DateTime.TryParseExact(
                                candidate,
                                new[] { "MMddyy", "yyMMdd" },
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.None,
                                out dt)
                            && IsSaneYearFor(dt.Year, exactlySix, minYear, maxYear))
                        {
                            matched = candidate;
                            return true;
                        }
                    }
                }

                // 5-digit MDDYY - a single-digit month with no separator, e.g. "41526" -> Apr 15
                // 2026 (M=4, DD=15, YY=26). Zero-pad the month digit to reuse the exact same
                // MMddyy parse already proven above, rather than parsing a variable-width "M"
                // directly against a fixed-width run (ambiguous with no separator to mark where
                // the month digit ends).
                if (digits.Length >= 5 && digits.Length <= 5 + MaxStrayDigits)
                {
                    for (int offset = 0; offset <= digits.Length - 5; offset++)
                    {
                        string candidate = digits.Substring(offset, 5);
                        string padded = "0" + candidate;
                        DateTime dt;

                        if (DateTime.TryParseExact(
                                padded,
                                "MMddyy",
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.None,
                                out dt)
                            && IsSaneYearFor(dt.Year, exactlyFive, minYear, maxYear))
                        {
                            matched = candidate;
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        // Loose default window (2000..thisYear+1), used only by the 2-argument TryGetPattern
        // overload - see its doc comment. The live path always supplies its own tight minYear/maxYear.
        private const int DefaultMinSaneYear = 2000;
        private static int DefaultMaxSaneYear { get { return DateTime.UtcNow.Year + 1; } }

        private static bool IsSaneYear(int year, int minYear, int maxYear) { return year >= minYear && year <= maxYear; }

        /// <summary>
        /// Applies the WIDE calendar-sanity window (2000..thisYear+1) when the date shape is
        /// unambiguous - i.e. the digit run being read IS the date, with no surrounding digits it
        /// could have been sliced out of - and the NARROW business-year window
        /// (<paramref name="minYear"/>..<paramref name="maxYear"/>) when it is not. See the
        /// explanation in <see cref="TryNumericRunDate"/> for why the two cases need different
        /// windows rather than one compromise value.
        /// </summary>
        private static bool IsSaneYearFor(int year, bool unambiguous, int minYear, int maxYear)
        {
            return unambiguous
                ? IsSaneYear(year, DefaultMinSaneYear, DefaultMaxSaneYear)
                : IsSaneYear(year, minYear, maxYear);
        }

        private static bool ContainsDigit(string s)
        {
            foreach (char c in s)
            {
                if (c >= '0' && c <= '9')
                    return true;
            }
            return false;
        }
    }
}
