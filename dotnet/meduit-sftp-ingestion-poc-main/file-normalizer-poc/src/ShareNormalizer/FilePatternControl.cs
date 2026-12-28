using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Two controls over which FILE_LIST.xlsx pattern applies to a file (2026-12-15):
    ///
    /// 1. confirmedFilePatterns (normalizer.conf) - replaces one enable's workbook pattern(s) with the
    ///    pattern(s) given in the conf, and makes that enable STRICT: only an exact match or a score
    ///    at/above fileEnableMatchThresholdPercent is placed there. Everything else that would have
    ///    reached it becomes "no pattern match" - skipped by the scan, and removed from organized AND
    ///    quarantine by the reconcile (only rows nobody has acted on). Applies to every month.
    ///    Reported case: MCD3 / MBMS / MBMSNB, workbook "IHS-MMYY-COLLECT.txt", wanted "SDI-MMYY.txt".
    ///
    /// 2. Pattern history (patternChangeForwardOnly, pattern-history.txt) - when a client's patterns in
    ///    the workbook change, the new patterns apply from the month the change is first seen
    ///    (yyyy_MM folders of that month and later). Files of earlier months are judged by the patterns
    ///    that were in force for them: the scan places a late historical file by those, and the
    ///    reconcile leaves a client's earlier-month files alone. A client covered by
    ///    confirmedFilePatterns is exempt (its patterns apply to every month).
    /// </summary>
    /// <summary>
    /// One client whose FILE_LIST patterns differ from the last run (or, in review mode, a client that
    /// kept older patterns for earlier months), and the answer to "all files or from this month on".
    /// </summary>
    internal sealed class PatternChange
    {
        public string Key;          // system|client key (pattern-history.txt)
        public string System;
        public string ClientName;
        /// <summary>First month the new patterns apply to when not applied to all files.</summary>
        public string Month;
        /// <summary>enable, file type, pattern</summary>
        public List<string[]> OldRows = new List<string[]>();
        public List<string[]> NewRows = new List<string[]>();
        /// <summary>True = an earlier forward-only decision offered again (--review-pattern-changes).</summary>
        public bool IsReview;
        /// <summary>The answer: true = every month, false = from <see cref="Month"/> on.</summary>
        public bool ApplyToAllFiles;
        /// <summary>Who or what decided, for the log ("chosen in the window by ...", "unattended run ...").</summary>
        public string DecidedBy;

        public IEnumerable<string[]> Removed { get { return OldRows.Where(o => !NewRows.Any(n => SameRow(n, o))); } }
        public IEnumerable<string[]> Added { get { return NewRows.Where(n => !OldRows.Any(o => SameRow(n, o))); } }
        public int Unchanged { get { return NewRows.Count(n => OldRows.Any(o => SameRow(n, o))); } }

        private static bool SameRow(string[] a, string[] b)
        {
            return string.Equals(a[0], b[0], StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(a[1], b[1], StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(a[2], b[2], StringComparison.OrdinalIgnoreCase);
        }

        public static string Describe(string[] row)
        {
            string enable = string.IsNullOrWhiteSpace(row[0]) ? "(no enable)" : row[0];
            string type = string.IsNullOrWhiteSpace(row[1]) ? "" : " (" + row[1] + ")";
            return enable + type + " : " + (string.IsNullOrWhiteSpace(row[2]) ? "(blank pattern)" : row[2]);
        }
    }

    internal sealed partial class FileListCatalog
    {
        // =========================================================================================
        // confirmedFilePatterns
        // =========================================================================================

        internal sealed class ConfirmedPattern
        {
            public string System;
            public string Client;
            public string Enable;
            public List<string> Patterns = new List<string>();
        }

        // PlacementConfidence.Key(system, client folder, enable folder) of every confirmed enable.
        private HashSet<string> _confirmedEnableKeys =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // system + "|" + NormKey(client) of every client with at least one confirmed enable.
        private HashSet<string> _confirmedClientKeys =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Parses "System|Client|Enable=pattern[;pattern], System|Client|Enable=pattern, ...".
        /// Bad entries are reported in <paramref name="problems"/> and skipped.
        /// </summary>
        public static List<ConfirmedPattern> ParseConfirmedPatterns(string raw, List<string> problems)
        {
            List<ConfirmedPattern> result = new List<ConfirmedPattern>();

            if (string.IsNullOrWhiteSpace(raw))
                return result;

            // Entries are separated by ','. A piece with no '=' (a comma inside a pattern) is put back
            // onto the entry before it.
            List<string> pieces = new List<string>();

            foreach (string part in raw.Split(','))
            {
                if (pieces.Count > 0 && part.IndexOf('=') < 0)
                    pieces[pieces.Count - 1] += "," + part;
                else
                    pieces.Add(part);
            }

            foreach (string piece in pieces)
            {
                string item = piece.Trim();

                if (item.Length == 0)
                    continue;

                int eq = item.IndexOf('=');
                string[] target = eq > 0 ? item.Substring(0, eq).Split('|') : new string[0];

                if (eq <= 0 || target.Length != 3 ||
                    target.Any(t => t.Trim().Length == 0))
                {
                    problems.Add("'" + item + "' is not System|Client|Enable=pattern");
                    continue;
                }

                ConfirmedPattern cp = new ConfirmedPattern
                {
                    System = target[0].Trim().ToUpperInvariant().Replace(" ", ""),
                    Client = target[1].Trim(),
                    Enable = target[2].Trim()
                };

                foreach (string p in item.Substring(eq + 1).Split(';'))
                {
                    if (p.Trim().Length > 0)
                        cp.Patterns.Add(p.Trim());
                }

                if (cp.Patterns.Count == 0)
                {
                    problems.Add("'" + item + "' has no pattern after '='");
                    continue;
                }

                result.Add(cp);
            }

            return result;
        }

        /// <summary>
        /// Replaces each listed enable's workbook rows with the confirmed pattern(s), keeping the
        /// row's Enable / FileType / ClientCode. Returns the number of enables changed. An entry naming
        /// a client or enable the workbook does not have is reported and ignored.
        /// </summary>
        public int ApplyConfirmedPatterns(IList<ConfirmedPattern> list, Logger log)
        {
            int applied = 0;

            if (list == null)
                return 0;

            foreach (ConfirmedPattern cp in list)
            {
                SystemCatalog sc;

                if (!_bySystem.TryGetValue(cp.System, out sc))
                {
                    Log(log, "WARNING : confirmedFilePatterns - system '" + cp.System
                             + "' is not in FILE_LIST.xlsx; '" + cp.Client + "|" + cp.Enable + "' ignored.");
                    continue;
                }

                string clientKey = FindClientKey(sc, cp.Client);
                List<FileEntry> entries;

                if (clientKey == null || !sc.EntriesByClient.TryGetValue(clientKey, out entries))
                {
                    Log(log, "WARNING : confirmedFilePatterns - client '" + cp.Client + "' is not on the "
                             + cp.System + " sheet of FILE_LIST.xlsx; ignored.");
                    continue;
                }

                List<FileEntry> rows =
                    entries.Where(e => string.Equals((e.Enable ?? "").Trim(), cp.Enable,
                                                     StringComparison.OrdinalIgnoreCase)).ToList();

                if (rows.Count == 0)
                {
                    Log(log, "WARNING : confirmedFilePatterns - enable '" + cp.Enable + "' is not a row of "
                             + cp.System + " / " + sc.ClientCanonical[clientKey]
                             + " in FILE_LIST.xlsx; ignored.");
                    continue;
                }

                FileEntry template = rows[0];
                int at = entries.IndexOf(template);
                string before = string.Join(" ; ", rows.Select(r => r.FilePattern));

                entries.RemoveAll(e => rows.Contains(e));

                List<FileEntry> replacement =
                    cp.Patterns
                      .Select(p => CreateEntry(template.System, template.Dir, template.ClientFolder,
                                               template.Enable, template.ClientCode, template.FileType, p, true))
                      .ToList();

                entries.InsertRange(Math.Min(at, entries.Count), replacement);
                ComputeEffectiveExtensions(entries);

                _confirmedEnableKeys.Add(
                    PlacementConfidence.Key(cp.System, Classifier.SafeName(template.ClientFolder),
                                            Classifier.SafeName((template.Enable ?? "").Trim())));

                _confirmedClientKeys.Add(cp.System + "|" + clientKey);

                applied++;

                Log(log, "CONFIRMED PATTERN : " + cp.System + " / " + template.ClientFolder + " / "
                         + template.Enable.Trim() + " -> '" + string.Join(" ; ", cp.Patterns)
                         + "' (workbook says '" + before + "'). Only files matching it exactly, or scoring "
                         + "at least " + FileEnableMatchThresholdPercent.ToString("F0", CultureInfo.InvariantCulture)
                         + "%, go to this enable - in every month.");
            }

            return applied;
        }

        /// <summary>True when this enable (folder names, as in the normalized tree) is confirmed.</summary>
        public bool IsConfirmedEnable(string system, string clientFolder, string enableFolder)
        {
            return _confirmedEnableKeys.Count > 0 &&
                   _confirmedEnableKeys.Contains(PlacementConfidence.Key(system, clientFolder, enableFolder));
        }

        /// <summary>
        /// A confirmed enable takes only confident files: anything else that resolved to it is turned
        /// into "no pattern match" (skipped by the scan, removed by the reconcile).
        /// </summary>
        private EnableResolution EnforceConfirmed(EnableResolution r)
        {
            if (r == null || r.Entry == null || !r.Entry.IsConfirmed)
                return r;

            if (PlacementConfidence.IsConfident(r, FileEnableMatchThresholdPercent))
                return r;

            return new EnableResolution
            {
                NoPatternMatch = true,
                Score = r.Score,
                ResolvedClientFolder = r.ResolvedClientFolder
            };
        }

        /// <summary>
        /// The date a file carries according to its CONFIRMED pattern's own date mask - e.g.
        /// "SDI-MMYY.txt" reads "SDI-1225.TXT" as December 2025, which the generic date validator
        /// cannot (a bare 4-digit run is too ambiguous to read without the pattern). Only for an enable
        /// in confirmedFilePatterns, only when the whole file name matches that pattern, and only when
        /// the year falls inside [minYear, maxYear]. Workbook patterns are not consulted.
        /// </summary>
        public bool TryGetConfirmedPatternDate(
            string system, string clientFolder, string fileName, int minYear, int maxYear, out string label)
        {
            label = "";

            if (_confirmedClientKeys.Count == 0 || string.IsNullOrEmpty(fileName))
                return false;

            List<string> keys = MatchClientKeysAll(new[] { clientFolder }, system);

            if (keys == null)
                return false;

            foreach (FileEntry e in PooledEntries(system, keys))
            {
                if (!e.IsConfirmed || string.IsNullOrWhiteSpace(e.FilePattern))
                    continue;

                Regex dated = BuildDateCaptureRegex(e.FilePattern);

                if (dated == null)
                    continue;

                Match m = dated.Match(fileName);

                if (!m.Success)
                    continue;

                int year =
                    m.Groups["YYYY"].Success ? int.Parse(m.Groups["YYYY"].Value, CultureInfo.InvariantCulture)
                    : m.Groups["YY"].Success ? 2000 + int.Parse(m.Groups["YY"].Value, CultureInfo.InvariantCulture)
                    : 0;

                int month = m.Groups["MM"].Success ? int.Parse(m.Groups["MM"].Value, CultureInfo.InvariantCulture) : 0;
                int day = m.Groups["DD"].Success ? int.Parse(m.Groups["DD"].Value, CultureInfo.InvariantCulture) : 1;

                if (year < minYear || year > maxYear || month < 1 || month > 12 ||
                    day < 1 || day > DateTime.DaysInMonth(year, month))
                {
                    continue;
                }

                label = e.FilePattern + " (confirmedFilePatterns)";
                return true;
            }

            return false;
        }

        /// <summary>
        /// A regex for a confirmed pattern with its date mask captured: a run of only Y/M/D letters
        /// standing on its own (not part of a word such as "SUMMARY") made of YYYY / YY / MM / DD. '#'
        /// is one letter or digit, '*' anything; the extension matches whatever the file has. Null when
        /// the pattern has no month in its date mask.
        /// </summary>
        private static Regex BuildDateCaptureRegex(string pattern)
        {
            string p = pattern.Trim();
            string ext = Path.GetExtension(p);

            if (!string.IsNullOrEmpty(ext) && Regex.IsMatch(ext, @"^\.[A-Za-z0-9]{1,6}$"))
                p = p.Substring(0, p.Length - ext.Length);
            else
                ext = "";

            StringBuilder sb = new StringBuilder("^");
            bool hasMonth = false;
            int i = 0;

            while (i < p.Length)
            {
                char ch = p[i];

                if ("YMDymd".IndexOf(ch) >= 0 && (i == 0 || !char.IsLetter(p[i - 1])))
                {
                    int j = i;

                    while (j < p.Length && "YMDymd".IndexOf(p[j]) >= 0)
                        j++;

                    string run = p.Substring(i, j - i).ToUpperInvariant();
                    string groups;

                    if ((j == p.Length || !char.IsLetter(p[j])) && TryMaskGroups(run, out groups))
                    {
                        sb.Append(groups);
                        hasMonth |= run.Contains("MM");
                        i = j;
                        continue;
                    }
                }

                if (ch == '#')
                    sb.Append("[A-Za-z0-9]");
                else if (ch == '*')
                    sb.Append(".*");
                else if (char.IsWhiteSpace(ch))
                    sb.Append(@"\s*");
                else
                    sb.Append(Regex.Escape(ch.ToString()));

                i++;
            }

            if (!hasMonth)
                return null;

            // Any extension (or none): the extension is a separate rule, not part of the date.
            sb.Append(@"(\.[A-Za-z0-9]{1,6})?$");

            return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private static bool TryMaskGroups(string run, out string groups)
        {
            StringBuilder sb = new StringBuilder();
            HashSet<string> used = new HashSet<string>();
            int i = 0;

            while (i < run.Length)
            {
                string token =
                    run.Length - i >= 4 && run.Substring(i, 4) == "YYYY" ? "YYYY"
                    : run.Length - i >= 2 && run.Substring(i, 2) == "YY" ? "YY"
                    : run.Length - i >= 2 && run.Substring(i, 2) == "MM" ? "MM"
                    : run.Length - i >= 2 && run.Substring(i, 2) == "DD" ? "DD"
                    : null;

                string group = token == "YYYY" || token == "YY" ? "Y" : token;

                if (token == null || !used.Add(group))
                {
                    groups = null;
                    return false;
                }

                sb.Append("(?<").Append(token).Append(">\\d{").Append(token.Length).Append("})");
                i += token.Length;
            }

            groups = sb.ToString();
            return true;
        }

        private static string FindClientKey(SystemCatalog sc, string client)
        {
            string key = NormKey(client);

            if (sc.ClientCanonical.ContainsKey(key))
                return key;

            // The normalized-tree folder name (SafeName of the canonical) is accepted too.
            foreach (KeyValuePair<string, string> kv in sc.ClientCanonical)
            {
                if (string.Equals(NormKey(Classifier.SafeName(kv.Value)), key, StringComparison.OrdinalIgnoreCase))
                    return kv.Key;
            }

            return null;
        }

        /// <summary>One FileEntry, built exactly as IngestSheet builds a workbook row.</summary>
        private static FileEntry CreateEntry(
            string system, string dir, string clientFolder, string enable, string clientCode,
            string fileType, string rawPattern, bool confirmed)
        {
            string pattern = InsertMissingExtensionDot(rawPattern);

            return new FileEntry
            {
                System = system,
                Dir = dir,
                ClientFolder = clientFolder,
                Enable = enable,
                ClientCode = clientCode,
                FileType = fileType,
                FilePattern = pattern,
                FileNameRegex = BuildPatternRegex(pattern),
                LiteralExtension = ExtractLiteralExtension(pattern),
                BaseNameRegex = BuildPatternRegex(pattern, true),
                IsConfirmed = confirmed
            };
        }

        private static void Log(Logger log, string line)
        {
            if (log != null)
                log.Log(line);
        }

        // =========================================================================================
        // Pattern history (forward-only pattern changes)
        // =========================================================================================

        private sealed class PatternVersion
        {
            /// <summary>"*" = every month (the baseline); otherwise the first yyyy_MM it applies to.</summary>
            public string Effective;

            public string ClientName;

            /// <summary>enable, file type, pattern.</summary>
            public List<string[]> Rows = new List<string[]>();
        }

        private const string AllMonths = "*";

        // system|clientKey -> versions, oldest first. The last one is the current workbook.
        private Dictionary<string, List<PatternVersion>> _history =
            new Dictionary<string, List<PatternVersion>>(StringComparer.OrdinalIgnoreCase);

        // system|clientKey -> first month of the current patterns, only for clients with a change.
        private Dictionary<string, string> _currentSince =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // PlacementConfidence.ClientKey(system, client folder) -> same month (for tree lookups).
        private Dictionary<string, string> _currentSinceByFolder =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private ConcurrentDictionary<string, Lazy<FileListCatalog>> _monthViews =
            new ConcurrentDictionary<string, Lazy<FileListCatalog>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Number of clients whose earlier months follow older patterns.</summary>
        public int ForwardOnlyClientCount { get { return _currentSince.Count; } }

        /// <summary>
        /// Loads pattern-history.txt, records the current workbook against it, and writes it back when
        /// anything changed. First run (no file) = everything recorded as the baseline, nothing
        /// restricted. <paramref name="forwardOnly"/> false = every client's current patterns apply to
        /// every month (the history is reset to the current workbook).
        /// </summary>
        public void ApplyPatternHistory(string path, bool forwardOnly, DateTime now, Logger log)
        {
            ApplyPatternHistory(path, forwardOnly, now, log, null, false);
        }

        /// <summary>
        /// As above, but every detected change is first handed to <paramref name="decide"/> (2026-12-24, see
        /// PatternChangeDialog), which sets <see cref="PatternChange.ApplyToAllFiles"/> per client: true = the
        /// new patterns apply to every month (files already normalized are judged again), false = from this
        /// month on (the safe default). <paramref name="review"/> also offers the clients that kept older
        /// patterns for earlier months, so such an earlier decision can be changed to "all files".
        /// </summary>
        public void ApplyPatternHistory(string path, bool forwardOnly, DateTime now, Logger log,
                                        Action<List<PatternChange>> decide, bool review)
        {
            string thisMonth = now.ToString("yyyy_MM", CultureInfo.InvariantCulture);

            bool existed = File.Exists(path);

            Dictionary<string, List<PatternVersion>> history =
                existed ? ReadHistory(path, log) : new Dictionary<string, List<PatternVersion>>(StringComparer.OrdinalIgnoreCase);

            if (history == null)
            {
                // Unreadable: nothing is restricted this run and the file is left as it is.
                Log(log, "WARNING : pattern history '" + path + "' could not be read - every client's "
                         + "current FILE_LIST patterns apply to all months this run.");
                return;
            }

            bool changed = !existed;
            int newChanges = 0;
            List<PatternChange> pending = new List<PatternChange>();

            foreach (KeyValuePair<string, SystemCatalog> sys in _bySystem)
            {
                foreach (KeyValuePair<string, List<FileEntry>> client in sys.Value.EntriesByClient)
                {
                    string key = sys.Key + "|" + client.Key;
                    string name = sys.Value.ClientCanonical.ContainsKey(client.Key)
                        ? sys.Value.ClientCanonical[client.Key]
                        : client.Key;

                    List<string[]> rows = SnapshotRows(client.Value);
                    List<PatternVersion> versions;
                    history.TryGetValue(key, out versions);

                    PatternVersion baseline = new PatternVersion { Effective = AllMonths, ClientName = name, Rows = rows };

                    // No history yet, forward-only off, or the client is confirmed: current = all months.
                    if (versions == null || versions.Count == 0 || !forwardOnly ||
                        _confirmedClientKeys.Contains(key))
                    {
                        if (versions == null || versions.Count != 1 ||
                            versions[0].Effective != AllMonths || !SameRows(versions[0].Rows, rows))
                        {
                            history[key] = new List<PatternVersion> { baseline };
                            changed = true;
                        }

                        continue;
                    }

                    PatternVersion last = versions[versions.Count - 1];

                    if (SameRows(last.Rows, rows))
                    {
                        // Kept older patterns for earlier months - offered again in review mode.
                        if (review && versions.Count >= 2 && last.Effective != AllMonths)
                        {
                            pending.Add(new PatternChange
                            {
                                Key = key, System = sys.Key, ClientName = name, Month = last.Effective,
                                OldRows = versions[versions.Count - 2].Rows, NewRows = rows, IsReview = true
                            });
                        }

                        continue;
                    }

                    pending.Add(new PatternChange
                    {
                        Key = key, System = sys.Key, ClientName = name, Month = thisMonth,
                        OldRows = last.Rows, NewRows = rows, IsReview = false
                    });
                }
            }

            // Ask (or apply the default) once for every change, then record the answers.
            if (pending.Count > 0 && decide != null)
            {
                try { decide(pending); }
                catch (Exception ex)
                {
                    foreach (PatternChange pcg in pending) { pcg.ApplyToAllFiles = false; pcg.DecidedBy = "default (the question failed: " + ex.Message + ")"; }
                }
            }

            foreach (PatternChange change in pending)
            {
                string key = change.Key;
                List<PatternVersion> versions = history[key];

                if (change.ApplyToAllFiles)
                {
                    history[key] = new List<PatternVersion>
                    {
                        new PatternVersion { Effective = AllMonths, ClientName = change.ClientName, Rows = change.NewRows }
                    };
                    changed = true;
                    if (!change.IsReview) newChanges++;

                    Log(log, "PATTERN CHANGE : " + change.System + " / " + change.ClientName + " - the "
                             + (change.IsReview ? "current" : "new") + " FILE_LIST patterns apply to ALL months; files already "
                             + "normalized are judged again (" + (change.DecidedBy ?? "chosen") + ").");
                    continue;
                }

                if (change.IsReview)
                {
                    Log(log, "PATTERN CHANGE : " + change.System + " / " + change.ClientName + " - kept: current patterns from "
                             + change.Month + " on (" + (change.DecidedBy ?? "unchanged") + ").");
                    continue;
                }

                PatternVersion last = versions[versions.Count - 1];
                List<string[]> rows = change.NewRows;
                string name = change.ClientName;

                PatternVersion next = new PatternVersion { Effective = thisMonth, ClientName = name, Rows = rows };

                if (string.Equals(last.Effective, thisMonth, StringComparison.Ordinal))
                    versions[versions.Count - 1] = next;      // changed again in the same month
                else
                    versions.Add(next);

                // Changed back to what applied before this month: no restriction is needed.
                if (versions.Count >= 2 && SameRows(versions[versions.Count - 2].Rows, rows) &&
                    versions[versions.Count - 1].Effective == thisMonth)
                {
                    versions.RemoveAt(versions.Count - 1);
                }

                changed = true;
                newChanges++;

                Log(log, "PATTERN CHANGE : " + change.System + " / " + name + " - FILE_LIST patterns changed; "
                         + "the new patterns apply from " + thisMonth + " on. Files in earlier months "
                         + "are left as they are (" + (change.DecidedBy ?? "patternChangeForwardOnly") + ").");
            }

            _history = history;
            _currentSince = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _currentSinceByFolder = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (KeyValuePair<string, List<PatternVersion>> kv in history)
            {
                List<PatternVersion> v = kv.Value;

                if (v.Count < 2 || v[v.Count - 1].Effective == AllMonths)
                    continue;

                string system = kv.Key.Substring(0, kv.Key.IndexOf('|'));
                string clientKey = kv.Key.Substring(kv.Key.IndexOf('|') + 1);

                SystemCatalog sc;

                // A client no longer in the workbook has nothing to resolve against.
                if (!_bySystem.TryGetValue(system, out sc) || !sc.EntriesByClient.ContainsKey(clientKey))
                    continue;

                string since = v[v.Count - 1].Effective;

                _currentSince[kv.Key] = since;
                _currentSinceByFolder[PlacementConfidence.ClientKey(system, Classifier.SafeName(sc.ClientCanonical[clientKey]))] = since;
            }

            _monthViews.Clear();

            if (changed)
                WriteHistory(path, history, log);

            if (!existed)
                Log(log, "PATTERN HISTORY : first run - the current FILE_LIST patterns were recorded in '" + path
                         + "'. From now on a changed pattern applies from the month it is first seen.");
            else
                Log(log, "PATTERN HISTORY : " + (forwardOnly ? "forward-only" : "OFF (patternChangeForwardOnly=false)")
                         + " - " + _currentSince.Count + " client(s) keep older patterns for earlier months"
                         + (newChanges > 0 ? " (" + newChanges + " changed this run)" : "") + ".");

            foreach (KeyValuePair<string, string> kv in _currentSince.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                Log(log, "PATTERN HISTORY :   " + kv.Key + " - current patterns from " + kv.Value);
        }

        /// <summary>
        /// The catalog to use for a file whose year_month bucket is <paramref name="yearMonth"/>: this
        /// catalog, or a view in which clients whose patterns changed after that month carry the
        /// patterns that applied then.
        /// </summary>
        public FileListCatalog ForMonth(string yearMonth)
        {
            if (_currentSince.Count == 0 || !IsYearMonthText(yearMonth))
                return this;

            bool anyOlder = false;

            foreach (string since in _currentSince.Values)
            {
                if (string.CompareOrdinal(yearMonth, since) < 0)
                {
                    anyOlder = true;
                    break;
                }
            }

            if (!anyOlder)
                return this;

            return _monthViews.GetOrAdd(
                yearMonth,
                ym => new Lazy<FileListCatalog>(() => BuildMonthView(ym))).Value;
        }

        /// <summary>
        /// True when this client's files in <paramref name="yearMonth"/> belong to an earlier pattern
        /// version - the reconcile leaves them alone (folder names, as in the normalized tree).
        /// </summary>
        public bool IsBeforePatternChange(string system, string clientFolder, string yearMonth)
        {
            if (_currentSinceByFolder.Count == 0 || !IsYearMonthText(yearMonth))
                return false;

            string since;

            return _currentSinceByFolder.TryGetValue(PlacementConfidence.ClientKey(system, clientFolder), out since) &&
                   string.CompareOrdinal(yearMonth, since) < 0;
        }

        /// <summary>True when this client's patterns changed forward-only (folder names).</summary>
        public bool HasPatternChange(string system, string clientFolder)
        {
            return _currentSinceByFolder.Count > 0 &&
                   _currentSinceByFolder.ContainsKey(PlacementConfidence.ClientKey(system, clientFolder));
        }

        private FileListCatalog BuildMonthView(string yearMonth)
        {
            FileListCatalog view = (FileListCatalog)MemberwiseClone();

            Dictionary<string, SystemCatalog> systems =
                new Dictionary<string, SystemCatalog>(_bySystem, StringComparer.OrdinalIgnoreCase);

            foreach (KeyValuePair<string, string> kv in _currentSince)
            {
                if (string.CompareOrdinal(yearMonth, kv.Value) >= 0)
                    continue;

                string system = kv.Key.Substring(0, kv.Key.IndexOf('|'));
                string clientKey = kv.Key.Substring(kv.Key.IndexOf('|') + 1);

                List<PatternVersion> versions = _history[kv.Key];

                PatternVersion applied = versions[0];

                foreach (PatternVersion v in versions)
                {
                    if (v.Effective == AllMonths || string.CompareOrdinal(v.Effective, yearMonth) <= 0)
                        applied = v;
                }

                SystemCatalog current = _bySystem[system];
                List<FileEntry> currentEntries = current.EntriesByClient[clientKey];

                if (currentEntries.Count == 0)
                    continue;

                SystemCatalog copy = systems[system];

                if (ReferenceEquals(copy, current))
                {
                    copy = current.CloneShallow();
                    systems[system] = copy;
                }

                FileEntry template = currentEntries[0];
                List<FileEntry> older = new List<FileEntry>();

                foreach (string[] row in applied.Rows)
                {
                    FileEntry sameEnable =
                        currentEntries.FirstOrDefault(e => string.Equals((e.Enable ?? "").Trim(), row[0],
                                                                          StringComparison.OrdinalIgnoreCase));

                    older.Add(CreateEntry(template.System, template.Dir, template.ClientFolder, row[0],
                                          (sameEnable ?? template).ClientCode, row[1], row[2], false));
                }

                ComputeEffectiveExtensions(older);

                copy.EntriesByClient[clientKey] = older;
            }

            view._bySystem = systems;

            // A view never builds views of its own.
            view._currentSince = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            view._currentSinceByFolder = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            view._monthViews = new ConcurrentDictionary<string, Lazy<FileListCatalog>>(StringComparer.OrdinalIgnoreCase);

            return view;
        }

        private static List<string[]> SnapshotRows(List<FileEntry> entries)
        {
            return entries
                .Select(e => new[] { Clean(e.Enable), Clean(e.FileType), Clean(e.FilePattern) })
                .GroupBy(r => RowKey(r), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(r => RowKey(r), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool SameRows(List<string[]> a, List<string[]> b)
        {
            if (a.Count != b.Count)
                return false;

            HashSet<string> keys = new HashSet<string>(a.Select(RowKey), StringComparer.OrdinalIgnoreCase);

            return b.All(r => keys.Contains(RowKey(r)));
        }

        private static string RowKey(string[] r)
        {
            return r[0] + "\t" + r[1] + "\t" + r[2];
        }

        private static string Clean(string s)
        {
            return Regex.Replace((s ?? "").Replace('\t', ' '), @"\s+", " ").Trim();
        }

        private static bool IsYearMonthText(string ym)
        {
            return ym != null && ym.Length == 7 && ym[4] == '_' &&
                   ym.Where((ch, i) => i != 4).All(char.IsDigit);
        }

        // ---- file format ----------------------------------------------------------------------
        // V <tab> system <tab> client key <tab> effective (* or yyyy_MM) <tab> client name
        // R <tab> enable <tab> file type <tab> pattern
        // Deleting a client's lines makes its current patterns apply to every month again.

        private static Dictionary<string, List<PatternVersion>> ReadHistory(string path, Logger log)
        {
            Dictionary<string, List<PatternVersion>> history =
                new Dictionary<string, List<PatternVersion>>(StringComparer.OrdinalIgnoreCase);

            try
            {
                PatternVersion current = null;

                foreach (string line in File.ReadAllLines(path))
                {
                    if (line.Length == 0 || line[0] == '#')
                        continue;

                    string[] p = line.Split('\t');

                    if (p[0] == "V" && p.Length >= 4)
                    {
                        current = new PatternVersion { Effective = p[3], ClientName = p.Length > 4 ? p[4] : p[2] };

                        string key = p[1] + "|" + p[2];
                        List<PatternVersion> list;

                        if (!history.TryGetValue(key, out list))
                        {
                            list = new List<PatternVersion>();
                            history[key] = list;
                        }

                        list.Add(current);
                    }
                    else if (p[0] == "R" && p.Length >= 4 && current != null)
                    {
                        current.Rows.Add(new[] { p[1], p[2], p[3] });
                    }
                }

                // Oldest first, baseline first.
                foreach (List<PatternVersion> list in history.Values)
                {
                    List<PatternVersion> sorted =
                        list.OrderBy(v => v.Effective == AllMonths ? "" : v.Effective, StringComparer.Ordinal).ToList();

                    list.Clear();
                    list.AddRange(sorted);
                }

                return history;
            }
            catch (Exception ex)
            {
                Log(log, "WARNING : could not read '" + path + "' : " + ex.Message);
                return null;
            }
        }

        private static void WriteHistory(string path, Dictionary<string, List<PatternVersion>> history, Logger log)
        {
            try
            {
                StringBuilder sb = new StringBuilder();

                sb.AppendLine("# ShareNormalizer FILE_LIST pattern history (patternChangeForwardOnly).");
                sb.AppendLine("# One block per client version: a V line (system, client key, first month it");
                sb.AppendLine("# applies to - * = all months - and client name), then its R lines (enable,");
                sb.AppendLine("# file type, pattern). The last version of a client is the current workbook.");
                sb.AppendLine("# Delete a client's lines to make its current patterns apply to every month.");

                foreach (KeyValuePair<string, List<PatternVersion>> kv in history.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    int bar = kv.Key.IndexOf('|');

                    foreach (PatternVersion v in kv.Value)
                    {
                        sb.Append("V\t").Append(kv.Key.Substring(0, bar)).Append('\t')
                          .Append(kv.Key.Substring(bar + 1)).Append('\t').Append(v.Effective).Append('\t')
                          .AppendLine(Clean(v.ClientName));

                        foreach (string[] r in v.Rows)
                            sb.Append("R\t").Append(r[0]).Append('\t').Append(r[1]).Append('\t').AppendLine(r[2]);
                    }
                }

                string folder = Path.GetDirectoryName(path);

                if (!string.IsNullOrEmpty(folder))
                    Directory.CreateDirectory(folder);

                string temp = path + ".tmp";

                File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));

                if (File.Exists(path))
                    File.Replace(temp, path, null);
                else
                    File.Move(temp, path);
            }
            catch (Exception ex)
            {
                Log(log, "WARNING : could not write the pattern history '" + path + "' : " + ex.Message);
            }
        }
    }
}
