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

        private static readonly string[] Patterns =
        {
            //---------------------------------------------------------
            // Numeric Dates (exact 8/6-digit runs are handled by TryNumericRunDate, which also
            // tolerates a short stray prefix/suffix - see MaxStrayDigits)
            //---------------------------------------------------------

            @"\b\d{4}-\d{2}-\d{2}\b",            // YYYY-MM-DD

            @"\b\d{4}_\d{2}_\d{2}\b",            // YYYY_MM_DD

            @"\b\d{4}/\d{2}/\d{2}\b",            // YYYY/MM/DD

            @"\b\d{2}-\d{2}-\d{4}\b",            // MM-DD-YYYY

            @"\b\d{2}/\d{2}/\d{4}\b",            // MM/DD/YYYY

            @"\b\d{2}\.\d{2}\.\d{4}\b",          // MM.DD.YYYY

            @"\b\d{2}_\d{2}_\d{4}\b",            // MM_DD_YYYY

            @"\b\d{2}-\d{2}-\d{2}\b",            // MM-DD-YY

            @"\b\d{2}/\d{2}/\d{2}\b",            // MM/DD/YY

            @"\b\d{2}\.\d{2}\.\d{2}\b",          // MM.DD.YY

            @"\b\d{2}_\d{2}_\d{2}\b",            // MM_DD_YY

            @"\b\d{1}-\d{1}-\d{4}\b",            // M-D-YYYY

            @"\b\d{1}/\d{1}/\d{4}\b",            // M/D/YYYY

            @"\b\d{1}\.\d{1}\.\d{4}\b",          // M.D.YYYY

            @"\b\d{1}-\d{1}-\d{2}\b",            // M-D-YY

            @"\b\d{1}/\d{1}/\d{2}\b",            // M/D/YY

            @"\b\d{1}\.\d{1}\.\d{2}\b",          // M.D.YY

            //---------------------------------------------------------
            // Month-Year only
            //---------------------------------------------------------

            @"\b\d{2}-\d{4}\b",                  // MM-YYYY

            @"\b\d{2}\.\d{4}\b",                 // MM.YYYY

            @"\b\d{2}_\d{4}\b",                  // MM_YYYY

            @"\b\d{2}/\d{4}\b",                  // MM/YYYY

            //---------------------------------------------------------
            // Timestamp formats
            //---------------------------------------------------------

            @"\b\d{8}_\d{4}\b",                  // YYYYMMDD_HHMM

            @"\b\d{8}_\d{6}\b",                  // YYYYMMDD_HHMMSS

            @"\b\d{4}_\d{2}_\d{2}_\d{6}\b",      // YYYY_MM_DD_HHMMSS

            @"\b\d{4}-\d{2}-\d{2}-\d{6}\b",      // YYYY-MM-DD-HHMMSS

            @"\b\d{2}_\d{2}_\d{2}_\d{2}_\d{2}_\d{2}\b", // MM_DD_YY_HH_MM_SS

            @"\b\d{14}\b",                       // YYYYMMDDHHMMSS

            //---------------------------------------------------------
            // Month Names
            //---------------------------------------------------------

            @"\b(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)\d{4}\b",

            @"\b(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)\d{4}\b",

            @"\b(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)\s\d{4}\b",

            @"\b(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)\s\d{4}\b",

            //---------------------------------------------------------
            // YYYYMonthDD
            //---------------------------------------------------------

            @"\b\d{4}(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)\d{2}\b",

            @"\b\d{4}(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)\d{2}\b",

            //---------------------------------------------------------
            // MonthDDYYYY
            //---------------------------------------------------------

            @"\b(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)\d{2}\d{4}\b",

            @"\b(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)\d{2}\d{4}\b",

            //---------------------------------------------------------
            // DDMonthYYYY
            //---------------------------------------------------------

            @"\b\d{2}(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)\d{4}\b",

            @"\b\d{2}(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)\d{4}\b",

            //---------------------------------------------------------
            // Mixed separators
            //---------------------------------------------------------

            @"\b(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)-\d{2}-\d{4}\b",

            @"\b(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)-\d{2}-\d{4}\b",

            @"\b\d{4}\.(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)\.\d{2}\b",

            @"\b\d{4}_(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)_\d{2}\b"
        };

        public static bool TryGetPattern(
    string fileName,
    out string matchedPattern)
        {
            matchedPattern = "";

            if (string.IsNullOrWhiteSpace(fileName))
                return false;

            string numericMatch;

            if (TryNumericRunDate(fileName, out numericMatch))
            {
                matchedPattern = numericMatch;
                return true;
            }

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
                    "MM-dd-yyyy",
                    "MM/dd/yyyy",
                    "MM_dd_yyyy",
                    "MM.dd.yyyy"
                            },
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.None,
                            out dt))
                    {
                        matchedPattern = value;
                        return true;
                    }

                    if (Regex.IsMatch(
                            value,
                            "[A-Za-z]",
                            RegexOptions.IgnoreCase))
                    {
                        matchedPattern = value;
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Finds an 8-digit (YYYYMMDD / MMDDYYYY) or 6-digit (MMDDYY) date inside any run of digits in
        /// the filename, even when the source system glues a short sequence/version marker directly
        /// onto it with no separator (e.g. "COL202607031.txt" -&gt; date 20260703, trailing "1" is a
        /// same-day sequence number; "COL202605291 (2).txt" -&gt; date 20260529). Every offset within the
        /// run is tried against the 8-digit and then the 6-digit window, and the extracted date must
        /// both parse as a real calendar date AND fall in a sane year window - so a run that merely
        /// happens to be 6 or 8 digits long (a random ID/account number) is rejected rather than waved
        /// through just because of its length. Runs longer than the core length plus
        /// <see cref="MaxStrayDigits"/> are not considered at all, so this stays a tight allowance for a
        /// stray digit or two, not a license to hunt for a date buried anywhere in a long numeric ID.
        /// </summary>
        private static bool TryNumericRunDate(string fileName, out string matched)
        {
            matched = "";

            foreach (Match run in Regex.Matches(fileName, @"\d+"))
            {
                string digits = run.Value;

                if (digits.Length >= 8 && digits.Length <= 8 + MaxStrayDigits)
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
                            && IsSaneYear(dt.Year))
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

                        if (DateTime.TryParseExact(
                                candidate,
                                "MMddyy",
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.None,
                                out dt)
                            && IsSaneYear(dt.Year))
                        {
                            matched = candidate;
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        // Sane window for a parsed numeric-run year: 2000 .. (this year + 1). Keeps a technically
        // parseable but nonsensical date (e.g. a "MMddyyyy" reading with a huge trailing digit run
        // interpreted as a far-future year) from being accepted as a real date.
        private const int MinSaneYear = 2000;
        private static int MaxSaneYear { get { return DateTime.UtcNow.Year + 1; } }
        private static bool IsSaneYear(int year) { return year >= MinSaneYear && year <= MaxSaneYear; }
    }
}