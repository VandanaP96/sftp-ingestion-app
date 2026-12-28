using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Permanent, cross-run skip-ahead cache for the scanner's folder walk - the scan-phase
    /// counterpart to Snowflake.Infrastructure.InventoryFolderCheckpoint, added after a real
    /// production incident (2026-07-28): the process was killed mid-Inventory by a server restart
    /// AFTER the scan had already finished cleanly, and because ScanCheckpoint (see that class) is
    /// deleted on a clean finish, the next run had to re-walk and re-hash the entire multi-hour
    /// scan for zero new information before it could even get back to resuming Inventory.
    ///
    /// Once a folder's own files are processed with this exact file count, that folder is skipped
    /// entirely (no re-listing beyond the cheap file count, no re-hashing, no re-copying) on every
    /// future run - unless its file count changes (self-correcting, same fingerprint idea as
    /// InventoryFolderCheckpoint: a new file arriving changes the count and puts the folder back in
    /// scope). Subfolders are always still walked regardless, to discover anything new.
    ///
    /// UNLIKE InventoryFolderCheckpoint, a folder's classification here (client match, extension,
    /// exclusion, year bucket, ...) depends on MUTABLE configuration - normalizer.conf's
    /// skipFolderNames/includeFolderNames/dataExtensions/excludeFilePatterns/minYear, and
    /// FILE_LIST.xlsx's client/enable catalogue - which the Inventory-phase cache never has to
    /// worry about (a file's classification is already baked into its position on disk by the time
    /// Inventory sees it). If any of those change between runs, a cached "unchanged" folder could
    /// silently keep reproducing a now-stale decision. To stay safe, the ENTIRE cache is scoped to
    /// a fingerprint of those inputs, reloaded only when it still matches on load; any change to
    /// the config or FILE_LIST.xlsx invalidates every cached folder at once (conservative:
    /// everything gets re-walked once, rather than risk a silently wrong skip).
    /// </summary>
    internal sealed class ScanFolderCache : IDisposable
    {
        private readonly bool _enabled;

        private readonly ConcurrentDictionary<string, int> _done =
            new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        private AsyncFileAppender _appender;
        private bool _headerWritten;

        public ScanFolderCache(string path, bool enabled, string fingerprint)
        {
            _enabled = enabled;

            if (!_enabled)
            {
                return;
            }

            string folder =
                Path.GetDirectoryName(path);

            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
            }

            if (File.Exists(path))
            {
                string[] lines = File.ReadAllLines(path);

                if (lines.Length == 0 || lines[0] != "FINGERPRINT=" + fingerprint)
                {
                    // Config or FILE_LIST.xlsx changed since this cache was written (or the file is
                    // from before fingerprinting existed) - its entries can no longer be trusted, so
                    // discard it outright rather than risk reusing a stale classification decision.
                    try { File.Delete(path); } catch { /* best-effort; worst case it gets ignored below */ }
                }
                else
                {
                    _headerWritten = true;

                    for (int i = 1; i < lines.Length; i++)
                    {
                        string line = lines[i];

                        if (string.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }

                        int separator = line.IndexOf('|');

                        if (separator <= 0)
                        {
                            continue;
                        }

                        int count;

                        if (!int.TryParse(line.Substring(0, separator), out count))
                        {
                            continue;
                        }

                        string folderPath = line.Substring(separator + 1);

                        _done[folderPath] = count;
                    }
                }
            }

            // Append when a valid, matching-fingerprint cache was loaded (preserves everything
            // already known); otherwise this is a fresh start (no file, or a stale one already
            // deleted above), so create fresh and write the header first.
            _appender =
                new AsyncFileAppender(path, _headerWritten);

            if (!_headerWritten)
            {
                _appender.WriteLine("FINGERPRINT=" + fingerprint);
                _headerWritten = true;
            }
        }

        public int KnownFolderCount
        {
            get { return _done.Count; }
        }

        /// <summary>True when this folder's own files were already fully processed at exactly this file count.</summary>
        public bool IsFolderUnchanged(string folderPath, int fileCount)
        {
            if (!_enabled)
            {
                return false;
            }

            int recorded;

            return
                _done.TryGetValue(folderPath, out recorded) &&
                recorded == fileCount;
        }

        /// <summary>
        /// Records that this folder's own files finished processing at this file count - safe to
        /// skip next run as long as the count still matches. Handed off to a background writer
        /// thread (see AsyncFileAppender) so a stalled write can never block a traversal worker;
        /// safe to call from many of those at once.
        /// </summary>
        public void MarkFolderDone(string folderPath, int fileCount)
        {
            if (!_enabled)
            {
                return;
            }

            _done[folderPath] = fileCount;

            _appender.WriteLine(fileCount + "|" + folderPath);
        }

        /// <summary>
        /// Takes one folder back out of the cache so its files are processed again on the next
        /// walk (2026-10-14, notes/enableless.md) - used when a file that came from it has to be
        /// re-decided (see Scanner.ForgetSourcesOfNormalizedFiles). -1 can never equal a real file
        /// count, and the last line for a folder wins on load.
        /// </summary>
        public void Invalidate(string folderPath)
        {
            if (!_enabled || string.IsNullOrWhiteSpace(folderPath))
            {
                return;
            }

            int ignored;

            if (_done.TryRemove(folderPath, out ignored))
            {
                _appender.WriteLine("-1|" + folderPath);
            }
        }

        /// <summary>
        /// Drains and closes the background writer. Not required for normal Scanner usage (one
        /// instance lives for the whole process and the OS releases the handle on exit), but good
        /// hygiene - e.g. if this class is ever constructed more than once against the same path
        /// within one process.
        /// </summary>
        public void Dispose()
        {
            if (_appender != null)
            {
                try { _appender.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// Fingerprints every configuration input that can change a file's classification outcome
        /// (skip/include/extension/exclusion/year rules, plus FILE_LIST.xlsx's own content via its
        /// last-write time and size) into one short, comparable string. Any change to these
        /// invalidates the whole cache - see the class remarks for why a coarse, whole-cache
        /// invalidation is the safe choice here rather than per-folder invalidation.
        /// </summary>
        public static string ComputeFingerprint(Config cfg)
        {
            StringBuilder sb = new StringBuilder();

            sb.Append("minYear=").Append(cfg.MinYear).Append(';');
            sb.Append("yearFromModified=").Append(cfg.YearFromModified).Append(';');
            sb.Append("skip=").Append(string.Join(",", cfg.SkipFolderNames)).Append(';');
            sb.Append("include=").Append(string.Join(",", cfg.IncludeFolderNames)).Append(';');
            sb.Append("dataExt=").Append(string.Join(",", cfg.DataExtensions)).Append(';');
            sb.Append("excludePat=").Append(string.Join(",", cfg.ExcludeFilePatterns)).Append(';');
            // Added 2026-08-14 (see notes/Fuzzy_Mismatch.md) - Classifier.IsExcluded uses this to
            // skip a file just like ExcludeFilePatterns above (not just as the ResolveKind hint it
            // might look like at a glance), so it was a real gap: changing outputFileMarkers between
            // runs (a client asking to add/remove a marker) previously left already-cached folders
            // silently un-reprocessed under the OLD marker list, exactly like ExcludeFilePatterns
            // already correctly triggers a rebuild for.
            sb.Append("outputMarkers=").Append(string.Join(",", cfg.OutputFileMarkers)).Append(';');
            sb.Append("systemTokens=").Append(string.Join(",", cfg.SystemTokens)).Append(';');
            sb.Append("fuzzyEnabled=").Append(cfg.ClientFuzzyMatchEnabled).Append(';');
            sb.Append("fuzzyThreshold=").Append(cfg.ClientFuzzyMatchThresholdPercent).Append(';');
            // Added 2026-08-23 (see notes/Fuzzy_Match_Enhance.md) - fileEnableMatch can now cause a
            // file to be SKIPPED entirely (SKIPPED_NO_ENABLE_PATTERN) rather than copied, so toggling
            // it (or its threshold) between runs must invalidate already-cached folders, exactly like
            // every other classification-affecting setting above already does.
            sb.Append("fileEnableMatchEnabled=").Append(cfg.FileEnableMatchEnabled).Append(';');
            sb.Append("fileEnableMatchThreshold=").Append(cfg.FileEnableMatchThresholdPercent).Append(';');
            // Added 2026-08-24 (see notes/Fuzzy_Improvised.md) - the per-row extension-priority order
            // directly changes which enable/pattern a file can match (see PatternMatcher.
            // ResolveGated's ExtensionMatchesWithOverride/IsExtensionAcceptableForRow).
            sb.Append("extPriority=").Append(string.Join(",", cfg.DuplicateExtensionPriorityOrder)).Append(';');
            // Added 2026-08-25 (see notes/Fuzzy_Confirm.md) - PatternRowLockRegistry can now cause a
            // file that would otherwise have been placed (a strictly weaker candidate for a pattern
            // row that already has a better-settled one elsewhere) to be SKIPPED instead - toggling
            // it must invalidate already-cached folders exactly like fileEnableMatchEnabled above.
            sb.Append("patternRowLockEnabled=").Append(cfg.PatternRowLockEnabled).Append(';');
            // Hand-bumped whenever PatternMatcher/FileListCatalog's MATCHING ALGORITHM itself changes
            // in a way that could alter which enable a file resolves to (or whether it resolves at
            // all) - a config-value fingerprint alone cannot detect a pure code change, the same
            // reasoning already established for InventoryFolderCheckpoint.ComputeFingerprint's
            // validationLogicVersion (see CLAUDE.md's 2026-08-10/08-12/08-20/08-21 entries). Bumped
            // 2026-08-23 for: short numeric-token preservation in fuzzy scoring, masked-segment/
            // FileType-code tie-break disambiguation, date-like bracket/paren placeholder handling in
            // BuildPatternRegex, and '#'/'*' wildcards now matching any alphanumeric value instead of
            // only digits. Bumped again 2026-08-24 for: semicolon-separated multi-pattern FilePattern
            // cells, the per-row extension-priority rule, and the multi-enable NEW BUSINESS fallback
            // under fileEnableMatchEnabled=true. Bumped again 2026-08-25 for: PatternRowLockRegistry
            // gating (Step 1 exact-match and Step 2 fuzzy/permissive/NEW-BUSINESS-fallback placements
            // can now be rejected in favor of an already-settled better candidate for the same row).
            // Bumped again 2026-08-26 (notes/Fuzzy_File_Match.md) for the scoring rework: Max()
            // denominator, 2-character tokens kept, date VALUES stripped before separators and long
            // digit runs stripped even when glued between letters, generic extension stripping,
            // extension demoted from elimination filter to tie-break, zero-score files never placed,
            // and a real best-scoring winner now beating the NEW BUSINESS fallback.
            // Bumped again 2026-08-29 (notes/File_Pattern_Fix.md) for: the deterministic per-folder
            // winner selection (Scanner.SelectLosersByPatternRow), the reinstated per-row extension
            // rule with .xls/.xlsx equivalence, brace-alternation and WD/RECALL/INV synonyms in
            // pattern normalization, and zero-score files no longer reaching the NEW BUSINESS
            // fallback. All of these change which enable a file resolves to.
            // Bumped again 2026-08-30 (notes/Client_Skip.md) for the short date masks
            // (MMDD/DDMM/MMYY/YYMM/MMYYYY/YYYY) in both BuildPatternRegex and NormalizePattern -
            // these change which enable a file resolves to, and unblock 53 clients that were
            // producing no output at all.
            // Bumped again 2026-08-29 (notes/Dup_File_Handling.md) for the largest matching change
            // in this engagement: prefix-only PARTIAL credit for substring/near-miss tokens, the
            // per-row extension rule becoming CONDITIONAL instead of an unconditional filter,
            // separator-bearing date masks and standalone mm/dd masks (previously dead code, which
            // is why no WellNow row could match anything), all-placeholder patterns scored by shape,
            // brace alternations, bracket VALUES becoming wildcards, stripExtension finally being
            // implemented, and folder file-type markers deciding between enables that share a
            // pattern. Every one of those changes which enable a cached folder's files resolve to.
            // Bumped again 2026-09-10 (notes/Cleansing_Issue.md): excludeFilePatterns is now
            // absolute (a confident pattern match can no longer keep a .msg/.zip - which changes
            // whether a cached folder's file is copied at all, and which sibling wins its pattern
            // row), and an EQUIVALENT extension now ranks as the row's own in
            // Scanner.RankExtension, which changes which of two siblings is the per-folder winner.
            // Bumped 2026-10-14 (notes/enableless.md): clients are now also resolved from the
            // workbook's "Where file moves to for processing:" path (Banner_MS4 -> Banner MS4
            // AZ/PA/WR, WHITEFISH MO0416, ESI200-...), a client folder named in the workbook is
            // exempt from skipFolderNames substring hits and from being read as a date stamp, and
            // PatternRowLockRegistry accepts every file that qualifies on its own. Folders already
            // cached "done" under the old rules hold exactly the files these changes now place, so
            // they must be walked once more.
            sb.Append("patternMatchLogicVersion=2026-12-16-rowcontest;");   // extension rule before the score contest; nested older date folders

            // 2026-12-15 (FilePatternControl.cs). Appended only when set away from the default, so
            // deploying this build alone does not force a full rescan; adding/changing a confirmed
            // pattern, or turning forward-only off, does (the affected folders hold the files those
            // settings now place differently).
            if (!string.IsNullOrWhiteSpace(cfg.ConfirmedFilePatterns))
                sb.Append("confirmedFilePatterns=").Append(cfg.ConfirmedFilePatterns.Trim()).Append(';');

            if (!cfg.PatternChangeForwardOnly)
                sb.Append("patternChangeForwardOnly=false;");

            // 2026-12-15 (ArchiveExtractor.cs). Same rule: only when away from the default. Removing
            // .zip/.gz from excludeFilePatterns already changes "excludePat" above, which is what
            // makes the folders holding archives get walked again.
            if (!cfg.ArchiveExtractionEnabled)
                sb.Append("archiveExtraction=false;");
            else if (string.Join(",", cfg.ArchiveExtensions) != ".zip,.gz,.tgz")
                sb.Append("archiveExtensions=").Append(string.Join(",", cfg.ArchiveExtensions)).Append(';');

            string fileListPath =
                cfg.ResolveLocalFileListPath();

            try
            {
                if (File.Exists(fileListPath))
                {
                    FileInfo info = new FileInfo(fileListPath);

                    sb.Append("fileList=")
                      .Append(info.LastWriteTimeUtc.Ticks)
                      .Append(':')
                      .Append(info.Length)
                      .Append(';');
                }
                else
                {
                    sb.Append("fileList=missing;");
                }
            }
            catch
            {
                sb.Append("fileList=unknown;");
            }

            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash =
                    sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));

                return BitConverter.ToString(hash).Replace("-", "");
            }
        }
    }
}
