using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Whether a file reached its enable by a REAL pattern match or only by a condition
    /// (2026-11-19, Config.MinYearFallbackForWeakEnables).
    ///
    /// Confident = an exact structural match, or a fuzzy score at/above
    /// fileEnableMatchThresholdPercent, or an enable whose rows declare no pattern at all (nothing to
    /// match, so nothing to fall short of). Everything else that still got placed - the filename
    /// keyword guess ("WD" -> withdrawal), the single-enable permissive placement, a best score below
    /// the threshold - is CONDITION-ONLY. A file that matches nothing (NoPatternMatch) is not
    /// confident either.
    /// </summary>
    internal static class PlacementConfidence
    {
        public static bool IsConfident(EnableResolution r, double thresholdPercent)
        {
            if (r == null || r.Entry == null || r.NoPatternMatch)
                return false;

            if (r.IsExactMatch)
                return true;

            if (string.IsNullOrWhiteSpace(r.Entry.FilePattern))
                return true;

            return r.Score >= thresholdPercent - 0.0001;
        }

        /// <summary>True when <paramref name="r"/> places the file in <paramref name="enableFolder"/> (or a twin of it).</summary>
        public static bool ResolvesTo(EnableResolution r, string enableFolder)
        {
            if (r == null || r.Entry == null)
                return false;

            if (SameEnable(r.Entry.Enable, enableFolder))
                return true;

            if (r.AdditionalEnables != null)
            {
                foreach (string e in r.AdditionalEnables)
                {
                    if (SameEnable(e, enableFolder))
                        return true;
                }
            }

            return false;
        }

        public static bool IsConfidentFor(EnableResolution r, string enableFolder, double thresholdPercent)
        {
            return IsConfident(r, thresholdPercent) && ResolvesTo(r, enableFolder);
        }

        public static bool SameEnable(string enable, string enableFolder)
        {
            return string.Equals(
                Classifier.SafeName((enable ?? "").Trim()),
                (enableFolder ?? "").Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>One key for a system / client folder / enable folder, folding case and whitespace.</summary>
        public static string Key(string system, string clientFolder, string enableFolder)
        {
            return Fold(system) + "|" + Fold(clientFolder) + "|" + Fold(enableFolder);
        }

        public static string ClientKey(string system, string clientFolder)
        {
            return Fold(system) + "|" + Fold(clientFolder);
        }

        private static string Fold(string s)
        {
            return Regex.Replace((s ?? "").Trim().ToUpperInvariant(), @"\s+", " ");
        }

        /// <summary>The year in a "yyyy_MM" folder name, or 0 when it is not one.</summary>
        public static int YearOf(string folderName)
        {
            if (string.IsNullOrEmpty(folderName) || folderName.Length != 7 || folderName[4] != '_')
                return 0;

            for (int i = 0; i < 7; i++)
            {
                if (i != 4 && !char.IsDigit(folderName[i]))
                    return 0;
            }

            return int.Parse(folderName.Substring(0, 4), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// The one decision the scan's guard and the reconciler share (2026-11-19,
    /// Config.MinYearFallbackForWeakEnables): must this condition-only file stay out of its enable?
    /// </summary>
    internal static class WeakEnableRules
    {
        /// <summary>
        /// At or above this similarity to the enable's accurate older file, a condition-only file is
        /// treated as the SAME feed with drifted naming and is never removed. Measured on real names:
        /// different feeds score 0-33 ("AH PORT 050226 WD.TXT" vs "ahpl_cmre_withdrawal_20240129.txt"
        /// 33; MBMS's SDI files vs "IHS-0625-COLLECT.csv" 0-33), the same feed 67-100
        /// ("GUTHR_Withdraw_HB_file_20260101.txt" vs "GUTHR_WITHDRAW_HB_20250105.TXT" 100,
        /// "E0-B2026...-00.MTRO" vs "MRN-E0-B2025...-00.MTRO" 67).
        /// </summary>
        public const double SameFeedPercent = 50.0;

        /// <summary>
        /// True when <paramref name="fileName"/> (a condition-only in-window file of this enable) is
        /// superseded: the enable is listed in minYearFallbackForWeakEnables, an accurate older file
        /// is on record for it, the enable has no accurate in-window file, and this file does not look
        /// like that older file.
        /// </summary>
        public static bool IsSuperseded(
            Config cfg,
            WeakEnableRegistry registry,
            EnableTreeSurvey survey,
            string system,
            string clientFolder,
            string enableFolder,
            string fileName)
        {
            if (registry == null || survey == null ||
                !cfg.WeakEnableInScope(system, clientFolder, enableFolder))
            {
                return false;
            }

            WeakEnableRegistry.Entry e;

            if (!registry.TryGetActive(system, clientFolder, enableFolder, out e))
                return false;

            if (survey.Get(system, clientFolder, enableFolder).InWindowConfident)
                return false;

            return !IsSameFeed(e.FileName, fileName);
        }

        /// <summary>
        /// True when this condition-only (or unmatched) in-window file is superseded by an ACCURATE
        /// in-window file of the same enable (2026-11-24, Config.ConditionOnlyFileCleanup): an
        /// accurate file exists for the SAME pattern row and this file does not look like it (a
        /// different feed). A file matching no pattern at all is superseded by any accurate file of
        /// the enable.
        ///
        /// Reported: APS MED's "VPMA 011326 LD.TXT" (50% against "VPMAMMDD.YY") sat in APSMED
        /// while the exact "VPMA0112.26" is in the same month. A same-feed variant ("..._RELIST",
        /// a timestamp prefix) of the accurate file is never superseded.
        /// </summary>
        public static bool IsSupersededBySibling(
            Config cfg,
            EnableTreeSurvey survey,
            string system,
            string clientFolder,
            string enableFolder,
            EnableResolution r,
            string fileName,
            out string sibling)
        {
            sibling = null;

            if (!cfg.ConditionOnlyFileCleanup || survey == null || r == null)
                return false;

            EnableTreeSurvey.Stats s = survey.Get(system, clientFolder, enableFolder);

            if (!s.InWindowConfident)
                return false;

            if (r.NoPatternMatch || r.Entry == null)
            {
                sibling = s.AnyInWindowConfidentFile;
                return sibling != null;
            }

            if (!PlacementConfidence.ResolvesTo(r, enableFolder))
                return false;

            string accurate;

            if (!s.InWindowConfidentByRow.TryGetValue(PlacementReconciler.RowKey(r), out accurate))
                return false;

            if (IsSameFeed(accurate, fileName))
                return false;

            sibling = accurate;
            return true;
        }

        /// <summary>
        /// The two names look like one feed. A name this application prefixed at copy time
        /// ("Relist_", a timestamp) is also compared without the prefix.
        /// </summary>
        public static bool IsSameFeed(string referenceFileName, string fileName)
        {
            string name = Path.GetFileName(fileName ?? "");

            double best = PatternMatcher.NameSimilarityPercent(referenceFileName, name);

            string stripped = PlacementReconciler.StripStoredNamePrefix(name);

            if (stripped != null)
                best = Math.Max(best, PatternMatcher.NameSimilarityPercent(referenceFileName, stripped));

            return best >= SameFeedPercent - 0.0001;
        }
    }

    /// <summary>
    /// What one enable folder holds RIGHT NOW, in the normalized tree and in quarantine together -
    /// read from disk on first use and cached for the life of the instance (2026-11-19). Create a
    /// new instance when the tree may have changed (e.g. after a scan).
    /// </summary>
    internal sealed class EnableTreeSurvey
    {
        internal sealed class Stats
        {
            /// <summary>A file in a minYear-or-later folder that matches THIS enable confidently.</summary>
            public bool InWindowConfident;

            /// <summary>Files in minYear-or-later folders that are only condition-matched (or match nothing).</summary>
            public readonly List<string> InWindowWeak = new List<string>();

            /// <summary>Any file in a minYear-or-later folder of the NORMALIZED tree.</summary>
            public bool InWindowAnyOrganized;

            /// <summary>A file in a pre-minYear folder that matches THIS enable confidently.</summary>
            public bool OldConfident;

            /// <summary>Those older accurate files, latest year_month first.</summary>
            public readonly List<string> OldConfidentFiles = new List<string>();

            /// <summary>
            /// The accurate in-window files by pattern ROW (PlacementReconciler.RowKey) - the first
            /// file name seen for each row. 2026-11-24, see WeakEnableRules.IsSupersededBySibling.
            /// </summary>
            public readonly Dictionary<string, string> InWindowConfidentByRow =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            /// <summary>One accurate in-window file name, or null.</summary>
            public string AnyInWindowConfidentFile;
        }

        private readonly Config _cfg;
        private readonly FileListCatalog _catalog;
        private readonly string _organized;

        private readonly ConcurrentDictionary<string, Lazy<Stats>> _cache =
            new ConcurrentDictionary<string, Lazy<Stats>>(StringComparer.OrdinalIgnoreCase);

        public EnableTreeSurvey(Config cfg, FileListCatalog catalog)
        {
            _cfg = cfg;
            _catalog = catalog;
            _organized =
                string.IsNullOrWhiteSpace(cfg.NormalizedRoot)
                    ? Path.Combine(cfg.OutputRoot, "organized")
                    : cfg.NormalizedRoot;
        }

        public Stats Get(string system, string clientFolder, string enableFolder)
        {
            return _cache.GetOrAdd(
                    PlacementConfidence.Key(system, clientFolder, enableFolder),
                    _ => new Lazy<Stats>(() => Compute(system, clientFolder, enableFolder)))
                .Value;
        }

        private Stats Compute(string system, string clientFolder, string enableFolder)
        {
            Stats s = new Stats();

            double threshold = _cfg.FileEnableMatchThresholdPercent;

            foreach (string root in new[] { _organized, _cfg.QuarantineRoot })
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;

                bool organized = string.Equals(root, _organized, StringComparison.OrdinalIgnoreCase);

                string enableDir = Path.Combine(root, system, clientFolder, enableFolder);

                List<string> months;

                try
                {
                    if (!Directory.Exists(LongPath.ToLongPathSafe(enableDir)))
                        continue;

                    months = Directory.EnumerateDirectories(LongPath.ToLongPathSafe(enableDir))
                                      .Select(LongPath.FromLongPath)
                                      .ToList();
                }
                catch
                {
                    continue;
                }

                foreach (string monthDir in months)
                {
                    int year = PlacementConfidence.YearOf(Path.GetFileName(monthDir));

                    if (year == 0)
                        continue;

                    bool inWindow = _cfg.MinYear <= 0 || year >= _cfg.MinYear;

                    List<string> files;

                    try
                    {
                        files = Directory.EnumerateFiles(LongPath.ToLongPathSafe(monthDir))
                                         .Select(LongPath.FromLongPath)
                                         .ToList();
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (string file in files)
                    {
                        EnableResolution r =
                            PlacementReconciler.Resolve(_catalog, new[] { clientFolder }, system, file);

                        bool confidentHere =
                            PlacementConfidence.IsConfidentFor(r, enableFolder, threshold);

                        if (inWindow)
                        {
                            if (organized)
                                s.InWindowAnyOrganized = true;

                            if (confidentHere)
                            {
                                s.InWindowConfident = true;

                                if (s.AnyInWindowConfidentFile == null)
                                    s.AnyInWindowConfidentFile = Path.GetFileName(file);

                                if (r.Entry != null)
                                {
                                    string row = PlacementReconciler.RowKey(r);

                                    if (!s.InWindowConfidentByRow.ContainsKey(row))
                                        s.InWindowConfidentByRow[row] = Path.GetFileName(file);
                                }
                            }
                            else if (!PlacementConfidence.IsConfident(r, threshold))
                                s.InWindowWeak.Add(file);
                        }
                        else if (confidentHere)
                        {
                            s.OldConfident = true;
                            s.OldConfidentFiles.Add(file);
                        }
                    }
                }
            }

            // Latest year_month first (the parent folder name is yyyy_MM, so it sorts as text).
            s.OldConfidentFiles.Sort((a, b) =>
                string.CompareOrdinal(
                    Path.GetFileName(Path.GetDirectoryName(b)),
                    Path.GetFileName(Path.GetDirectoryName(a))));

            return s;
        }
    }

    /// <summary>
    /// The enables whose condition-only files were replaced by an accurate older file
    /// (2026-11-19, Config.MinYearFallbackForWeakEnables) - kept in
    /// &lt;outputRoot&gt;\weak-enable-fallback.txt so the decision survives the older file being
    /// approved, uploaded, archived or purged: the share still has that accurate file, so the
    /// condition-only files stay out of the enable.
    ///
    /// An entry counts only while its file name still matches the enable confidently under the
    /// CURRENT FILE_LIST.xlsx, so a workbook change that makes the older file no longer fit its
    /// enable switches the entry off by itself. Deleting the file resets every decision.
    /// </summary>
    internal sealed class WeakEnableRegistry
    {
        internal sealed class Entry
        {
            public string System;
            public string Client;
            public string Enable;
            public string FileName;
            public string SourcePath;
            public string PlacedPath;
            public string RecordedUtc;
        }

        private const string Header =
            "# System\tClient\tEnable\tFileName\tSourcePath\tPlacedPath\tRecordedUtc  (see Config.MinYearFallbackForWeakEnables)";

        private readonly string _path;
        private readonly FileListCatalog _catalog;
        private readonly double _threshold;
        private readonly Logger _log;

        private readonly ConcurrentDictionary<string, Entry> _entries =
            new ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        private readonly ConcurrentDictionary<string, bool> _validity =
            new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        public static string PathFor(Config cfg)
        {
            return Path.Combine(cfg.OutputRoot, "weak-enable-fallback.txt");
        }

        public WeakEnableRegistry(Config cfg, FileListCatalog catalog, Logger log)
        {
            _path = PathFor(cfg);
            _catalog = catalog;
            _threshold = cfg.FileEnableMatchThresholdPercent;
            _log = log;

            try
            {
                if (!File.Exists(_path))
                    return;

                foreach (string line in File.ReadAllLines(_path))
                {
                    if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#", StringComparison.Ordinal))
                        continue;

                    string[] c = line.Split('\t');

                    if (c.Length < 4)
                        continue;

                    Entry e = new Entry
                    {
                        System = c[0],
                        Client = c[1],
                        Enable = c[2],
                        FileName = c[3],
                        SourcePath = c.Length > 4 ? c[4] : "",
                        PlacedPath = c.Length > 5 ? c[5] : "",
                        RecordedUtc = c.Length > 6 ? c[6] : ""
                    };

                    _entries[PlacementConfidence.Key(e.System, e.Client, e.Enable)] = e;
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                    _log.Log("WARNING : could not read " + _path + " : " + ex.Message);
            }
        }

        public int Count { get { return _entries.Count; } }

        /// <summary>
        /// True when this enable has a recorded accurate older file that still matches it under the
        /// current workbook.
        /// </summary>
        public bool IsActive(string system, string clientFolder, string enableFolder)
        {
            string key = PlacementConfidence.Key(system, clientFolder, enableFolder);

            Entry e;

            if (!_entries.TryGetValue(key, out e))
                return false;

            return _validity.GetOrAdd(key, _ =>
            {
                try
                {
                    EnableResolution r =
                        _catalog.PreviewEnable(new[] { e.Client }, e.System, e.FileName);

                    return PlacementConfidence.IsConfidentFor(r, e.Enable, _threshold);
                }
                catch
                {
                    return false;
                }
            });
        }

        /// <summary>The recorded entry, when <see cref="IsActive"/>.</summary>
        public bool TryGetActive(string system, string clientFolder, string enableFolder, out Entry entry)
        {
            entry = null;

            if (!IsActive(system, clientFolder, enableFolder))
                return false;

            return _entries.TryGetValue(
                PlacementConfidence.Key(system, clientFolder, enableFolder), out entry);
        }

        public void Record(Entry e)
        {
            e.RecordedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

            string key = PlacementConfidence.Key(e.System, e.Client, e.Enable);

            _entries[key] = e;
            _validity[key] = true;
        }

        public void Save()
        {
            try
            {
                StringBuilder sb = new StringBuilder();

                sb.AppendLine(Header);

                foreach (Entry e in _entries.Values.OrderBy(x => x.System).ThenBy(x => x.Client).ThenBy(x => x.Enable))
                {
                    sb.Append(Clean(e.System)).Append('\t')
                      .Append(Clean(e.Client)).Append('\t')
                      .Append(Clean(e.Enable)).Append('\t')
                      .Append(Clean(e.FileName)).Append('\t')
                      .Append(Clean(e.SourcePath)).Append('\t')
                      .Append(Clean(e.PlacedPath)).Append('\t')
                      .Append(Clean(e.RecordedUtc)).AppendLine();
                }

                string temp = _path + ".saving_" + Guid.NewGuid().ToString("N");

                File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));

                if (File.Exists(_path))
                    File.Delete(_path);

                File.Move(temp, _path);
            }
            catch (Exception ex)
            {
                if (_log != null)
                    _log.Log("WARNING : could not save " + _path + " : " + ex.Message);
            }
        }

        private static string Clean(string s)
        {
            return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }
    }
}
