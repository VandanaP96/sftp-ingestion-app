using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Pure path/filename heuristics used to bucket a file: whether to skip it (in-flight folder),
    /// which <c>System</c> and <c>Client</c> it belongs to, its <c>yyyy-MM</c> bucket, and a
    /// best-guess INPUT/OUTPUT <c>Kind</c>. Every result is a HINT only - the SME confirms later.
    /// </summary>
    internal sealed class Classifier
    {
        private readonly Config _cfg;
        private readonly FileListCatalog _catalog;   // may be null (no FILE_LIST.xlsx loaded)

        // Date tokens recognised in a filename, most specific first: YYYYMMDD, MMDDYYYY, MMDDYY.
        private static readonly string[] DatePatterns =
        {
            "(?<![0-9])(?<y>20[0-9]{2})(?<m>0[1-9]|1[0-2])(?<d>0[1-9]|[12][0-9]|3[01])",
            "(?<![0-9])(?<m>0[1-9]|1[0-2])(?<d>0[1-9]|[12][0-9]|3[01])(?<y>20[0-9]{2})(?![0-9])",
            "(?<![0-9])(?<m>0[1-9]|1[0-2])(?<d>0[1-9]|[12][0-9]|3[01])(?<y>[0-9]{2})(?![0-9])"
        };

        // A folder segment that is just a 4-digit year, e.g. "2026".
        private static readonly Regex YearFolderRx = new Regex("^(19|20)[0-9]{2}$");

        // A 6-digit run embedded ANYWHERE in a folder name, bounded by a non-digit (or the string's
        // start/end) on both sides - candidate for an MMDDYY date-stamp folder (the source system's own
        // business-date bucket, one level under the year folder). Not anchored to the whole segment:
        // real folders sometimes carry extra descriptive text alongside the date, e.g.
        // "042126 - RELIST FROM 041726" (a re-sent batch, still dated 04/21/26 or 04/17/26).
        private static readonly Regex DateStampFolderRx = new Regex(@"(?<!\d)\d{6}(?!\d)");

        // A month-only folder name, e.g. "01. JANUARY", "01-JAN", "JANUARY", "JAN 01" - carries the
        // MONTH only, so it must be combined with an ancestor bare-year folder to form a yyyy-MM bucket
        // (unlike an MMDDYY date-stamp folder, which is self-contained). The leading/trailing digit, if
        // present, is not itself trusted for the month - only used to recognize the shape; the month
        // name is authoritative.
        private static readonly Regex MonthNameFolderRx =
            new Regex(@"^(?:(0?[1-9]|1[0-2])\s+)?([A-Za-z]+)(?:\s+(0?[1-9]|1[0-2]))?$");

        private static readonly Dictionary<string, int> MonthNameToNumber =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            { "JAN", 1 }, { "JANUARY", 1 },
            { "FEB", 2 }, { "FEBRUARY", 2 },
            { "MAR", 3 }, { "MARCH", 3 },
            { "APR", 4 }, { "APRIL", 4 },
            { "MAY", 5 },
            { "JUN", 6 }, { "JUNE", 6 },
            { "JUL", 7 }, { "JULY", 7 },
            { "AUG", 8 }, { "AUGUST", 8 },
            { "SEP", 9 }, { "SEPT", 9 }, { "SEPTEMBER", 9 },
            { "OCT", 10 }, { "OCTOBER", 10 },
            { "NOV", 11 }, { "NOVEMBER", 11 },
            { "DEC", 12 }, { "DECEMBER", 12 },
        };

        public Classifier(Config cfg, FileListCatalog catalog)
        {
            _cfg = cfg;
            _catalog = catalog;
        }

        /// <summary>
        /// True when any folder segment CONTAINS a configured in-flight / working folder name (e.g.
        /// SkipFolderNames="to process" also matches a real segment like "CLIENT TO PROCESS BATCH 2") -
        /// a substring/"contains" check, not exact equality, since the real share's working-folder names
        /// are not always a clean, standalone segment.
        /// </summary>
        public bool ShouldSkip(string[] dirSegs)
        {
            foreach (var seg in dirSegs)
                foreach (var skip in _cfg.SkipFolderNames)
                    if (seg.IndexOf(skip, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        /// <summary>
        /// True when the file's path is under an "included" folder. The inverse of <see cref="ShouldSkip"/>:
        /// when <c>IncludeFolderNames</c> is configured (non-empty), only paths where at least one segment
        /// CONTAINS one of those names are read at all - e.g. IncludeFolderNames=PROCESSED means files
        /// outside a "PROCESSED" folder (in-flight working trees, stray top-level files, etc.) are never
        /// picked up, regardless of what SkipFolderNames says. Like <see cref="ShouldSkip"/>, this is a
        /// substring/"contains" check, not exact equality. An empty IncludeFolderNames (the default) means
        /// no restriction - every path not explicitly skipped is eligible.
        /// </summary>
        public bool IsIncluded(string[] dirSegs)
        {
            if (_cfg.IncludeFolderNames == null || _cfg.IncludeFolderNames.Count == 0) return true;

            foreach (var seg in dirSegs)
                foreach (var include in _cfg.IncludeFolderNames)
                    if (seg.IndexOf(include, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        /// <summary>
        /// System for a file: the FILE_LIST.xlsx catalog is the authority (the system is not in the
        /// folder path); fall back to a literal MCD1/MCD2/MCD3/BOPC token in the path, else UNKNOWN.
        /// </summary>
        public string ResolveSystem(string[] dirSegs)
        {
            if (_catalog != null)
            {
                string fromCatalog = _catalog.ResolveSystem(dirSegs);
                if (fromCatalog != null) return fromCatalog;
            }
            foreach (var seg in dirSegs)
                foreach (var tok in _cfg.SystemTokens)
                    if (Regex.IsMatch(seg, "\\b" + Regex.Escape(tok) + "\\b", RegexOptions.IgnoreCase))
                        return tok.ToUpperInvariant();
            return "UNKNOWN";
        }

        /// <summary>
        /// Client: the canonical folder name from FILE_LIST.xlsx's <paramref name="system"/> sheet ONLY,
        /// when a path segment is an EXACT match (case/whitespace-insensitive) to that sheet's "folder
        /// name" column - per notes/Normalization_Folder_Creation_Rule.md, a folder that doesn't match
        /// is not a client folder, full stop. No cross-system fallback, no substring/"contains" match,
        /// and no structural guessing (e.g. "the folder above PROCESSED") - all of those previously let
        /// a folder that merely LOOKS like a client (a reseller/region grouping folder, or a client that
        /// belongs to a *different* system's sheet, or a folder whose name happens to contain a shorter
        /// unrelated client's name) get treated as one. Returns null when there is no catalog, or no
        /// exact match anywhere in the path - the caller must not copy the file in that case (see
        /// <see cref="Scanner"/>, action <c>SKIPPED_NO_CLIENT</c>).
        /// </summary>
        public string ResolveClient(string[] dirSegs, string system)
        {
            return _catalog == null ? null : _catalog.ResolveClient(dirSegs, system);
        }

        /// <summary>True when a folder segment is a bare 4-digit year; yields the year.</summary>
        public static bool TryYearFolder(string seg, out int year)
        {
            year = 0;
            if (seg == null) return false;
            seg = seg.Trim();
            if (!YearFolderRx.IsMatch(seg)) return false;
            year = int.Parse(seg);
            return true;
        }

        /// <summary>
        /// True when a folder name contains a real MMDDYY date-stamp (e.g. "041026" -&gt; 2026-04-10, or
        /// embedded in "042126 - RELIST FROM 041726" -&gt; 2026-04-21, the FIRST embedded date wins), the
        /// source system's own business-date bucket that normally sits directly under a year folder
        /// (…\PROCESSED\2026\041026\&lt;files&gt;). Every 6-digit run in the name is tried in order; a run
        /// is accepted only when it is both a real calendar date (rejects e.g. "023126" - Feb 31) and
        /// within the sane year window - so a folder that merely happens to contain 6 consecutive digits
        /// that ISN'T a plausible date (a batch/ticket number, say) is correctly rejected rather than
        /// waved through just because of its length.
        /// </summary>
        public static bool TryDateStampFolder(string seg, out int year, out int month)
        {
            year = 0;
            month = 0;
            if (seg == null) return false;

            foreach (Match m in DateStampFolderRx.Matches(seg))
            {
                DateTime dt;
                if (DateTime.TryParseExact(
                        m.Value,
                        "MMddyy",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out dt)
                    && IsSaneYear(dt.Year))
                {
                    year = dt.Year;
                    month = dt.Month;
                    return true;
                }
            }
            return false;
        }

        // The date-stamp folder (MMDDYY) closest to the file wins - it is normally the file's direct
        // parent, but scan from the deepest segment backward in case files sit one level under it.
        private static bool TryResolveDateFolder(string[] dirSegs, out int year, out int month)
        {
            for (int i = dirSegs.Length - 1; i >= 0; i--)
                if (TryDateStampFolder(dirSegs[i], out year, out month))
                    return true;

            year = 0;
            month = 0;
            return false;
        }

        /// <summary>
        /// True when a folder segment names a month with no digits beyond an optional leading/trailing
        /// 1-2 digit number (e.g. "01. JANUARY", "01-JAN", "JAN", "JAN 01"). Normalizes every non-
        /// alphanumeric separator to a single space first, so ". ", "-", "_" etc. are all accepted.
        /// </summary>
        public static bool TryMonthNameFolder(string seg, out int month)
        {
            month = 0;
            if (string.IsNullOrWhiteSpace(seg)) return false;

            string normalized = Regex.Replace(seg.Trim(), "[^A-Za-z0-9]+", " ").Trim();
            Match m = MonthNameFolderRx.Match(normalized);
            if (!m.Success) return false;

            return MonthNameToNumber.TryGetValue(m.Groups[2].Value, out month);
        }

        // The month-name folder closest to the file wins, mirroring TryResolveDateFolder.
        private static bool TryResolveMonthNameFolder(string[] dirSegs, out int month)
        {
            for (int i = dirSegs.Length - 1; i >= 0; i--)
                if (TryMonthNameFolder(dirSegs[i], out month))
                    return true;

            month = 0;
            return false;
        }

        // The bare 4-digit year folder closest to the file wins - it is a month-name folder's only
        // possible source of a year, since the month-name folder itself never carries one.
        private static bool TryResolveYearFolder(string[] dirSegs, out int year)
        {
            for (int i = dirSegs.Length - 1; i >= 0; i--)
                if (TryYearFolder(dirSegs[i], out year) && IsSaneYear(year))
                    return true;

            year = 0;
            return false;
        }

        /// <summary>
        /// The file's effective (year, month), tried in order:
        ///   1. The MMDDYY date-stamp folder closest to the file (e.g. "041026" -&gt; 2026-04) - self-
        ///      contained, needs nothing else.
        ///   2. A month-name folder closest to the file (e.g. "01. JANUARY") combined with the nearest
        ///      ancestor bare-year folder (e.g. "2026") -&gt; 2026-01. The month format inside a year
        ///      folder varies by client, so both shapes are checked.
        ///   3. "Today" (the scan run's current date) - deliberately NOT the file's Date Modified, which
        ///      is filesystem metadata that copy/extract/zip tools do not reliably preserve across
        ///      environments (a file re-extracted on the server can get a fresh Date Modified even
        ///      though the source share never changed, which used to silently collapse every year_month
        ///      bucket for a client into whatever month the copy happened to run in). A client with no
        ///      year folder, or files sitting directly under a year/PROCESSED folder with no date-stamp
        ///      or month-name subfolder, has no authoritative business date, so those files land in the
        ///      current run's year_month bucket.
        /// </summary>
        public void ResolveEffectiveDate(string[] dirSegs, out int year, out int month)
        {
            if (TryResolveDateFolder(dirSegs, out year, out month)) return;

            int monthFromName;
            int yearFromFolder;
            if (TryResolveMonthNameFolder(dirSegs, out monthFromName) &&
                TryResolveYearFolder(dirSegs, out yearFromFolder))
            {
                year = yearFromFolder;
                month = monthFromName;
                return;
            }

            DateTime now = DateTime.Now;
            year = now.Year;
            month = now.Month;
        }

        /// <summary>
        /// The file's year for the recency filter. Default (modified) mode: the effective date-stamp
        /// folder's year, else the current year (see <see cref="ResolveEffectiveDate"/>). Filename mode:
        /// a year folder, else a filename date, else last-modified (out-of-range years ignored).
        /// </summary>
        public int ResolveYear(string[] dirSegs, string fileName, DateTime lastWrite)
        {
            if (_cfg.YearFromModified)
            {
                int y, m;
                ResolveEffectiveDate(dirSegs, out y, out m);
                return y;
            }

            int deepest = -1;
            foreach (var seg in dirSegs)
            {
                int y;
                if (TryYearFolder(seg, out y) && IsSaneYear(y)) deepest = y;   // keep deepest sane year folder
            }
            if (deepest > 0) return deepest;

            int fy, fm;
            if (TryFilenameDate(fileName, out fy, out fm)) return fy;
            return lastWrite.Year;
        }

        /// <summary>
        /// The yyyy-MM bucket. Default (modified) mode: the effective date-stamp folder's year_month,
        /// else the current run's year_month (see <see cref="ResolveEffectiveDate"/>). Filename mode: a
        /// filename date wins (out-of-range years ignored), else last-modified.
        /// </summary>
        public string ResolveYearMonth(string[] dirSegs, string fileName, DateTime lastWrite)
        {
            if (_cfg.YearFromModified)
            {
                int year, month;
                ResolveEffectiveDate(dirSegs, out year, out month);
                return string.Format(
    CultureInfo.InvariantCulture,
    "{0:D4}_{1:D2}",
    year,
    month);
            }

            int y, m;
            if (TryFilenameDate(fileName, out y, out m))
                return string.Format(
    CultureInfo.InvariantCulture,
    "{0:D4}_{1:D2}",
    y,
    m);
            return lastWrite.ToString(
    "yyyy_MM",
    CultureInfo.InvariantCulture);
        }

        // Sane window for a parsed/folder year: 2000 .. (this year + 1). Files are recent, so a year
        // beyond next year is almost certainly a misread number in the filename.
        private const int MinSaneYear = 2000;
        private static int MaxSaneYear { get { return DateTime.UtcNow.Year + 1; } }
        private static bool IsSaneYear(int y) { return y >= MinSaneYear && y <= MaxSaneYear; }

        // First in-range date found in the filename, scanning each pattern's matches in order.
        private static bool TryFilenameDate(
    string fileName,
    out int year,
    out int month)
        {
            year = 0;
            month = 0;

            string baseName =
                Path.GetFileNameWithoutExtension(fileName);

            foreach (var rx in DatePatterns)
            {
                foreach (Match m in Regex.Matches(baseName, rx))
                {
                    string y = m.Groups["y"].Value;

                    if (y.Length == 2)
                        y = "20" + y;

                    int yi =
                        int.Parse(
                            y,
                            CultureInfo.InvariantCulture);

                    if (!IsSaneYear(yi))
                        continue;

                    year = yi;

                    month =
                        int.Parse(
                            m.Groups["m"].Value,
                            CultureInfo.InvariantCulture);

                    return true;
                }
            }

            //
            // NEW LOGIC
            // Handles:
            // COL202602061
            // COL202602201
            // COL202606191
            //
            for (int i = 0; i <= baseName.Length - 8; i++)
            {
                string token =
                    baseName.Substring(i, 8);

                if (!Regex.IsMatch(token, @"^\d{8}$"))
                    continue;

                DateTime dt;

                if (DateTime.TryParseExact(
                        token,
                        "yyyyMMdd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out dt))
                {
                    year = dt.Year;
                    month = dt.Month;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Triage flag: OUTPUT_CANDIDATE / INPUT_CANDIDATE / INPUT_MAYBE / UNKNOWN. A hint, not a filter -
        /// nothing is dropped on the strength of this.
        /// </summary>
        public string ResolveKind(string fileName)
        {
            string lower = fileName.ToLowerInvariant();
            foreach (string mk in _cfg.OutputFileMarkers)
{
    if (string.IsNullOrWhiteSpace(mk))
        continue;

    string token =
        mk.Trim().ToLowerInvariant();

    if (lower.Contains(token))
        return "OUTPUT_CANDIDATE";
}

            string ext = Path.GetExtension(lower);
            bool hasDate = Regex.IsMatch(fileName, "(?<![0-9])[0-9]{6}(?:[0-9]{2})?(?![0-9])");
            bool dataExt = _cfg.DataExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
            if (dataExt && hasDate) return "INPUT_CANDIDATE";
            if (dataExt) return "INPUT_MAYBE";
            return "UNKNOWN";
        }

        /// <summary>
        /// True when the file should NOT be copied (acknowledgment / message / output file). A plain
        /// pattern matches as a case-insensitive suffix (".ack.txt", ".msg"); a pattern containing
        /// '*' is a wildcard over the whole name (e.g. "*ack*").
        /// </summary>
        public bool IsExcluded(string fileName)
{
    if (string.IsNullOrWhiteSpace(fileName))
        return false;

    string lowerName =
        Path.GetFileName(fileName)
            .ToLowerInvariant();

    //
    // 1. Output markers
    //
    foreach (string marker in _cfg.OutputFileMarkers)
    {
        if (string.IsNullOrWhiteSpace(marker))
            continue;

        string token =
            marker.Trim().ToLowerInvariant();

        if (lowerName.Contains(token))
            return true;
    }

    //
    // 2. Exclude patterns
    //
    foreach (string pattern in _cfg.ExcludeFilePatterns)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            continue;

        string p =
            pattern.Trim().ToLowerInvariant();

        if (p.Contains("*"))
        {
            string regex =
                "^" +
                Regex.Escape(p)
                    .Replace("\\*", ".*") +
                "$";

            if (Regex.IsMatch(
                    lowerName,
                    regex,
                    RegexOptions.IgnoreCase))
            {
                return true;
            }
        }
        else
        {
            if (lowerName.EndsWith(
                    p,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string token =
                p.TrimStart('.');

            if (lowerName.Contains(token))
            {
                return true;
            }
        }
    }

    return false;
}

        public bool IsAllowedExtension(string fileName)
{
    string extension =
        Path.GetExtension(fileName);

    if (string.IsNullOrWhiteSpace(extension))
        return false;

    return _cfg.DataExtensions.Any(
        x => x.Equals(
            extension,
            StringComparison.OrdinalIgnoreCase));
}

        /// <summary>Sanitise a folder/client name into a safe single path segment.</summary>
        public static string SafeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "UNKNOWN";
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name.Trim().Trim('.');
        }
    }
}
