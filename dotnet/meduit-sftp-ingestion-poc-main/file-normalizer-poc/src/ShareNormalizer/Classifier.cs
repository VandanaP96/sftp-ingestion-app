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
            return MatchedSkipFolderName(dirSegs) != null;
        }

        /// <summary>
        /// WHICH configured <c>skipFolderNames</c> entry excludes this path, or null. Same matching
        /// as <see cref="ShouldSkip"/> - exposed 2026-08-29 so the coverage report can state the
        /// actual configured reason a client produced nothing instead of attributing it to whatever
        /// else happened to be counted (notes/Dup_File_Handling.md).
        /// </summary>
        public string MatchedSkipFolderName(string[] dirSegs)
        {
            if (dirSegs == null) return null;

            foreach (var seg in dirSegs)
            {
                if (seg == null) continue;

                // A folder the workbook itself names as a CLIENT folder is never an in-flight
                // working folder, whatever text it happens to contain (2026-10-14,
                // notes/enableless.md). skipFolderNames matches by SUBSTRING, so the real client
                // "GASTROINTESTINAL ENDOSCOPY CTR-100809" contains "TEST" and every one of its files
                // was silently dropped. Only that one segment is exempt - a real marker folder
                // ABOVE the client ("_HRA_CUBS_TESTING\Banner_MS4", "_NO LONGER LOADING\...") or
                // below it ("TO PROCESS") still excludes the path exactly as before.
                if (_catalog != null && _catalog.IsKnownClientFolderName(seg)) continue;

                foreach (var skip in _cfg.SkipFolderNames)
                {
                    if (string.IsNullOrEmpty(skip)) continue;

                    if (seg.IndexOf(skip, StringComparison.OrdinalIgnoreCase) >= 0)
                        return skip;
                }
            }

            return null;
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

        /// <summary>
        /// Same as <see cref="ResolveClient(string[], string)"/>, plus the dirSegs index of the
        /// client folder (-1 when unresolved). Needed wherever "the segments at or above the
        /// client" matter: a client resolved from its workbook processing PATH (2026-10-14) has no
        /// single segment that resolves on its own, so probing one segment at a time cannot find it.
        /// </summary>
        public string ResolveClient(string[] dirSegs, string system, out int clientIndex)
        {
            clientIndex = -1;
            return _catalog == null ? null : _catalog.ResolveClient(dirSegs, system, out clientIndex);
        }

        /// <summary>
        /// True when this folder name cannot be a date-stamp folder because the workbook names it
        /// as a real folder (client, office or sub-account) - see
        /// FileListCatalog.IsKnownWorkbookFolderName. Shared by Scanner's minYear pruning and the
        /// date resolution below so the two can never disagree.
        /// </summary>
        public bool IsWorkbookNamedFolder(string seg)
        {
            return _catalog != null && _catalog.IsKnownWorkbookFolderName(seg);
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
        //
        // A folder the workbook names (a client folder such as
        // "ANESTHESIA MEDICAL CONSULTANTS- AMC (011019)") is skipped: its 6 digits are a client
        // code, not a business date (2026-10-14, notes/enableless.md). Without this, a file sitting
        // anywhere in that client's tree with no deeper date folder was dated 2019-01 and dropped as
        // SKIPPED_OLD - or, inside the minYear window, bucketed into the wrong month.
        //
        // A date-stamp folder OLDER than a year or date-stamp folder enclosing it is skipped too
        // (2026-12-16, notes/pass_run): in "...\Processed\2026\012726\101625\<files>" the 2026
        // year folder and the 012726 business-date folder say when the files were processed, and
        // "101625" (16 Oct 2025) only names the period inside - Tulane's real 2026 files. The deepest
        // date used to win, so they were dated 2025 and dropped (the walk even pruned the folder).
        private bool TryResolveDateFolder(string[] dirSegs, out int year, out int month)
        {
            for (int i = dirSegs.Length - 1; i >= 0; i--)
            {
                if (IsWorkbookNamedFolder(dirSegs[i]))
                    continue;

                if (TryDateStampFolder(dirSegs[i], out year, out month))
                {
                    if (year < EnclosingDateYear(dirSegs, i))
                        continue;

                    return true;
                }
            }

            year = 0;
            month = 0;
            return false;
        }

        /// <summary>
        /// The latest year named by a year folder ("2026") or a date-stamp folder ("012726") among
        /// <paramref name="dirSegs"/>[0 .. <paramref name="index"/>-1] - the folders ENCLOSING the one
        /// at <paramref name="index"/>. 0 when none. Workbook-named folders are not dates.
        /// </summary>
        public int EnclosingDateYear(string[] dirSegs, int index)
        {
            int latest = 0;

            for (int j = 0; j < index && j < dirSegs.Length; j++)
            {
                if (IsWorkbookNamedFolder(dirSegs[j]))
                    continue;

                int y, m;
                if (TryYearFolder(dirSegs[j], out y) && IsSaneYear(y))
                {
                    if (y > latest) latest = y;
                }
                else if (TryDateStampFolder(dirSegs[j], out y, out m))
                {
                    if (y > latest) latest = y;
                }
            }

            return latest;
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
        ///   3. A plausible date found in the FILENAME itself (e.g. "All_PCH_02032022" -&gt; 2022-02;
        ///      "BRA_20260624114659.csv" -&gt; 2026-06), via the same <see cref="TryFilenameDate"/> used
        ///      in "filename" mode.
        ///   4. The file's own Date Modified (<paramref name="lastWrite"/>), IF it is at least a SANE
        ///      calendar year (see <see cref="IsSaneYear"/> - guards only against a garbage/epoch
        ///      filesystem timestamp, not against being "old") - added per
        ///      notes/Normalized_Date_Issue.md: "MICHGAN FERTILITY REPORT.xlsx" has no date anywhere
        ///      in its name and sits directly under an enable folder with no date-stamp/month-name
        ///      subfolder (steps 1-3 all fail), so it was falling straight to step 5 ("today") even
        ///      though its own Date Modified plainly reads 2020 - silently normalizing a 6-year-old
        ///      file into the CURRENT run's year_month bucket. Using the real Date Modified year here
        ///      instead is what lets the recency filter in Scanner.cs (which calls
        ///      <see cref="ResolveYear"/>, below - same fallback chain) correctly recognize this file
        ///      as 2020 and exclude it as SKIPPED_OLD, rather than the "today" fallback making it
        ///      look artificially current. This does NOT reintroduce the ORIGINAL reason "modified"
        ///      mode avoided Date Modified as its PRIMARY signal (a copy/extract/zip tool resetting a
        ///      CURRENT file's timestamp on re-copy, silently reshuffling an otherwise-correct
        ///      bucket) - it is only ever reached here as the LAST resort, after three higher-
        ///      confidence signals have already failed to say anything at all.
        ///   5. "Today" (the scan run's current date) - the true last resort: no year/date-stamp
        ///      folder, no month-name+year folder, no recognizable filename date, AND no sane Date
        ///      Modified value either (or the parameter wasn't supplied) - there is no information
        ///      left to use at all.
        ///
        /// Deliberately returns the TRUE, unclamped year - <see cref="ResolveYear"/> (the recency
        /// filter's source) needs the real value to correctly reject anything below MinYear-1;
        /// clamping here would let a genuinely old file (e.g. 2020 when MinYear=2026) slip through
        /// the recency filter by making it look like MinYear. Only <see cref="ResolveYearMonth"/>
        /// (the BUCKET name, never the recency decision) clamps the year up - see its own remarks.
        /// </summary>
        public void ResolveEffectiveDate(string[] dirSegs, string fileName, DateTime? lastWrite, out int year, out int month)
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

            int fy, fm;
            if (fileName != null && TryFilenameDate(fileName, out fy, out fm))
            {
                year = fy;
                month = fm;
                return;
            }

            if (lastWrite.HasValue && IsSaneYear(lastWrite.Value.Year))
            {
                year = lastWrite.Value.Year;
                month = lastWrite.Value.Month;
                return;
            }

            DateTime now = DateTime.Now;
            year = now.Year;
            month = now.Month;
        }

        /// <summary>
        /// The file's year for the recency filter. Default (modified) mode: the effective date-stamp
        /// folder's year, else a plausible filename date, else Date Modified, else the current year
        /// (see <see cref="ResolveEffectiveDate"/>). Filename mode: a year folder, else a filename
        /// date, else last-modified (out-of-range years ignored).
        /// </summary>
        public int ResolveYear(string[] dirSegs, string fileName, DateTime lastWrite)
        {
            if (_cfg.YearFromModified)
            {
                int y, m;
                ResolveEffectiveDate(dirSegs, fileName, lastWrite, out y, out m);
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
        /// else a plausible filename date, else Date Modified, else the current run's year_month (see
        /// <see cref="ResolveEffectiveDate"/>). Filename mode: a filename date wins (out-of-range
        /// years ignored), else last-modified.
        ///
        /// Deliberately does NOT clamp or otherwise second-guess the year here (a prior version did,
        /// then reverted it - see notes/Normalized_Year_Reissue.md): the core requirement is that a
        /// genuine year/date-stamp/month-name FOLDER on the source share is always authoritative for
        /// its bucket, and the recency filter in Scanner.cs (a strict "effective year &gt;= MinYear")
        /// already guarantees any file reaching this method has an effective year that's already
        /// acceptable - there is nothing left to clamp by the time bucketing happens.
        /// </summary>
        public string ResolveYearMonth(string[] dirSegs, string fileName, DateTime lastWrite)
        {
            if (_cfg.YearFromModified)
            {
                int year, month;
                ResolveEffectiveDate(dirSegs, fileName, lastWrite, out year, out month);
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
        // beyond next year is almost certainly a misread number in the filename. Governs FOLDER-based
        // recognition ONLY (TryYearFolder/TryDateStampFolder/TryResolveYearFolder) - deliberately left
        // wide/unchanged, since narrowing it risks rejecting an already-correct, legitimate year FOLDER
        // near a year boundary (e.g. a real "2025" folder for December files arriving in January 2026).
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
            // IsSaneYear is REQUIRED here (see notes/Normalized_Year_Issue.md) - without it, this
            // accepts the FIRST 8-digit window that merely parses as SOME calendar date, even a
            // nonsensical one. A real filename ("081325111401...") had no true date in this part of
            // its name at all, but "13251114" (offset 2) still parses as a technically-valid
            // DateTime (Nov 14, 1325) - it was accepted immediately, well before continuing the scan
            // could ever reach a sane candidate (there wasn't one in this segment), silently
            // producing year=1325 instead of correctly falling through to a later signal (Date
            // Modified). Every other date-detection path in this codebase (the regex loop just
            // above, DatePatternValidator.TryNumericRunDate, TryYearFolder) already gates on
            // IsSaneYear before accepting a match - this one was the sole exception.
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

        /// <summary>
        /// Triage flag: OUTPUT_CANDIDATE / INPUT_CANDIDATE / INPUT_MAYBE / UNKNOWN. A hint, not a filter -
        /// nothing is dropped on the strength of this.
        /// </summary>
        public string ResolveKind(string fileName)
        {
            string lower = fileName.ToLowerInvariant();
            foreach (string mk in _cfg.OutputFileMarkers)
{
    if (MatchesOutputMarker(lower, mk))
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
        /// Matches one OutputFileMarkers entry against an already-lowercased filename. A marker
        /// prefixed with '^' requires the matched text to be preceded by an actual whitespace
        /// character - added 2026-08-22 (see notes/Config_Driven_Process.txt) so a marker like "NB"
        /// can be configured to only match a genuine " NB" occurrence (preceded by a real space, e.g.
        /// "MEDUIT 20260801 NB.txt") rather than any bare substring "nb" anywhere in the name -
        /// including at the very START of the name. Confirmed via explicit user example that
        /// "nbmeduit20260501.txt" must NOT match (its "nb" has nothing but the start of the string
        /// before it, no actual space) - the boundary check is therefore STRICTLY "the previous
        /// character exists and is whitespace"; start-of-string does NOT count as a boundary on its
        /// own (an earlier version of this check treated idx==0 as also satisfying the boundary,
        /// which was wrong and has been removed). Deliberately NOT implemented by embedding a literal
        /// leading space character in the config value - normalizer.conf is a comma-separated list
        /// (<see cref="ConfigLoader"/>'s SplitList trims each token), and leading/trailing whitespace
        /// in a plain-text config file is easy to lose silently (a re-save, a copy-paste, a different
        /// editor) - the '^' prefix is visible, unambiguous, and survives trimming since it's not
        /// whitespace itself.
        /// </summary>
        private static bool MatchesOutputMarker(string lowerName, string rawMarker)
        {
            if (string.IsNullOrWhiteSpace(rawMarker))
                return false;

            string marker = rawMarker.Trim();

            if (marker.Length == 0)
                return false;

            bool requiresBoundary =
                marker.Length > 1 && marker[0] == '^';

            string token =
                (requiresBoundary ? marker.Substring(1) : marker).ToLowerInvariant();

            if (token.Length == 0)
                return false;

            if (!requiresBoundary)
            {
                return lowerName.Contains(token);
            }

            int idx = lowerName.IndexOf(token, StringComparison.Ordinal);

            while (idx >= 0)
            {
                if (idx > 0 && char.IsWhiteSpace(lowerName[idx - 1]))
                {
                    return true;
                }

                idx = lowerName.IndexOf(token, idx + 1, StringComparison.Ordinal);
            }

            return false;
        }

        /// <summary>
        /// True when the file should NOT be copied (acknowledgment / message / output file). A plain
        /// pattern matches as a case-insensitive suffix (".ack.txt", ".msg"); a pattern containing
        /// '*' is a wildcard over the whole name (e.g. "*ack*").
        /// </summary>
        /// <summary>
        /// The FIRST outputFileMarkers entry this filename matches, or null. Exposed 2026-08-24 so
        /// Scanner can decide whether THAT PARTICULAR marker should apply to THIS client - see
        /// FileListCatalog.PatternsContainMarker. A marker like "NB" or "REPORT" is a genuine part
        /// of some clients' real file patterns, and blanket-excluding it silently discarded their
        /// correctly-matching files.
        /// </summary>
        public string MatchedOutputMarker(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return null;

            string lowerName =
                Path.GetFileName(fileName).ToLowerInvariant();

            foreach (string marker in _cfg.OutputFileMarkers)
            {
                if (MatchesOutputMarker(lowerName, marker))
                    return marker;
            }

            return null;
        }

        /// <summary>
        /// True when the file is excluded by something OTHER than an output marker - i.e. by the
        /// structural excludeFilePatterns list (.msg/.zip/.gz). Those are never overridable.
        /// </summary>
        public bool IsExcludedByPattern(string fileName)
        {
            return IsExcludedByFilePattern(fileName);
        }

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
        if (MatchesOutputMarker(lowerName, marker))
            return true;
    }

    //
    // 2. Exclude patterns
    //
    return IsExcludedByFilePattern(lowerName);
}

        /// <summary>
        /// True when the file matches the STRUCTURAL excludeFilePatterns list (.msg / .zip / .gz /
        /// *.ack.txt). This is the half of the exclusion rules a FILE_LIST.xlsx pattern match may
        /// NEVER override - kept separate from the outputFileMarkers half precisely so that
        /// distinction can be enforced rather than merely documented.
        ///
        /// WHY THIS IS SEPARATE (2026-09-10, notes/Cleansing_Issue.md): the workbook-wins override
        /// added on 2026-08-26 for outputFileMarkers was written as
        /// "IsExcluded() &amp;&amp; a confident pattern match -> keep", which also overrode
        /// excludeFilePatterns, even though the code comment right beside it stated those are never
        /// overridable. Von Maur's row is literally "Von Maur Placements Month YYYY" - no extension -
        /// so "Von Maur Placements July 2026.msg" is an EXACT structural match and was copied into
        /// the normalized tree, then out-ranked and displaced the genuine ".txt" for the same
        /// pattern row. A .msg is an Outlook message, never a data file, whatever the pattern says.
        /// </summary>
        public bool IsExcludedByFilePattern(string fileName)
{
    if (string.IsNullOrWhiteSpace(fileName))
        return false;

    string lowerName =
        Path.GetFileName(fileName)
            .ToLowerInvariant();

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

        // Folder segments that declare which FileType the files beneath them are. Added 2026-08-29
        // (notes/Dup_File_Handling.md) at explicit request: when two enables of one client share a
        // file pattern, the SOURCE FOLDER is the only thing that says which of them a given file
        // belongs to - "...\010826\NB\R0-B2026...MTRO" is New Business and
        // "...\010826\RECALL\R0-B2026...MTRO" is the withdrawal copy of the same name.
        //
        // Whole-token matching only (the segment is split on non-alphanumerics): a date-stamp folder
        // like "010826" must never read as a marker, and "NB" must not fire inside "NBCCMC".
        private static readonly Dictionary<string, string> FileTypeFolderMarkers =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "NB", "NB" }, { "NEWBUSINESS", "NB" }, { "PLACEMENT", "NB" }, { "PLACEMENTS", "NB" },
            { "WD", "WD" }, { "WDL", "WD" }, { "RECALL", "WD" }, { "RECALLS", "WD" },
            { "WITHDRAW", "WD" }, { "WITHDRAWAL", "WD" }, { "WITHDRAWALS", "WD" },
            { "DELETE", "WD" }, { "DELETES", "WD" }, { "DELTE", "WD" }, { "CANCEL", "WD" },
            { "INV", "INV" }, { "INVENTORY", "INV" }, { "RECON", "INV" },
            { "DI", "DI" },
        };

        /// <summary>
        /// The FileType group declared by a folder somewhere in this file's path, or null when none
        /// of them says anything. The marker can sit at ANY level below the client (the real trees
        /// put it under the date-stamp folder, but that is not guaranteed), so every segment is
        /// examined - DEEPEST first, because the segment closest to the file is the most specific.
        ///
        /// "NEW BUSINESS" and "NEW_BUSINESS" both normalize to the single token NEWBUSINESS, so the
        /// two-word spelling is recognised without needing its own entry.
        /// </summary>
        public static string ResolveFolderFileTypeGroup(string[] dirSegs)
        {
            if (dirSegs == null) return null;

            for (int i = dirSegs.Length - 1; i >= 0; i--)
            {
                string normalized =
                    Regex.Replace(dirSegs[i] ?? "", "[^A-Za-z0-9]+", " ").Trim();

                if (normalized.Length == 0)
                    continue;

                string[] tokens =
                    normalized.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

                // Longest first, so "NEW BUSINESS" is seen as one marker before the bare tokens are.
                string joined = string.Join("", tokens);

                string group;
                if (FileTypeFolderMarkers.TryGetValue(joined, out group))
                    return group;

                foreach (string token in tokens)
                {
                    if (FileTypeFolderMarkers.TryGetValue(token, out group))
                        return group;
                }
            }

            return null;
        }

        /// <summary>
        /// Which kind of duplicate-copy folder this file sits under, when two source files share a
        /// name: <c>RELIST</c> (a re-send - keep it, under a distinguishing name), <c>SKIP</c> (an
        /// archive/original copy - prefer the other one), or null (nothing to go on).
        ///
        /// Matched per folder segment, on whole tokens after punctuation is normalized to spaces, so
        /// the real shapes on the share all resolve: "RELIST", "073126 - RELIST FROM 072926",
        /// "BYPASS RELIST", "ORIG", "ORIGINALS", "01 - ORG NB FILES",
        /// "061126 - duplicates files not loaded". A marker of 3+ characters also matches as a token
        /// PREFIX, which is what covers "ORIGINAL"/"ORIGINALS" - and the "ORIGIANLS" misspelling that
        /// genuinely exists in the tree - from the single entry "orig".
        ///
        /// SKIP is only ever consulted when a name really does collide (see Scanner) - a lone file in
        /// an ORIGINALS folder is still perfectly normal and is processed as usual.
        /// </summary>
        public string ResolveDuplicateMarkerClass(string[] dirSegs)
        {
            if (dirSegs == null) return null;

            bool relist = false;

            for (int i = dirSegs.Length - 1; i >= 0; i--)
            {
                string normalized =
                    Regex.Replace(dirSegs[i] ?? "", "[^A-Za-z0-9]+", " ").Trim();

                if (normalized.Length == 0)
                    continue;

                if (MarkerListMatches(normalized, _cfg.DuplicateRelistMarkers))
                {
                    // A relist folder wins over an archive marker on the same path: the file is
                    // still a real re-send that must be kept, just under its own name.
                    relist = true;
                    continue;
                }

                if (MarkerListMatches(normalized, _cfg.DuplicateSkipMarkers))
                    return "SKIP";
            }

            return relist ? "RELIST" : null;
        }

        private static bool MarkerListMatches(string normalizedSegment, List<string> markers)
        {
            if (markers == null || markers.Count == 0)
                return false;

            string[] tokens =
                normalizedSegment.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (string raw in markers)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                string marker =
                    Regex.Replace(raw.Trim(), "[^A-Za-z0-9]+", " ").Trim();

                if (marker.Length == 0)
                    continue;

                // Multi-word marker ("duplicates files not loaded") - match as a phrase.
                if (marker.IndexOf(' ') >= 0)
                {
                    if (normalizedSegment.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;

                    continue;
                }

                foreach (string token in tokens)
                {
                    if (string.Equals(token, marker, StringComparison.OrdinalIgnoreCase))
                        return true;

                    if (marker.Length >= 3 &&
                        token.StartsWith(marker, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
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
