using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Permanent, cross-run registry that "locks" each FILE_LIST.xlsx pattern row (scoped to
    /// System+Client+Enable+the row's own pattern text) to its single best-fitting candidate SHAPE -
    /// added 2026-08-25 (see notes/Fuzzy_Confirm.md). Explicit, repeated user requirement: when
    /// several real files could all satisfy the SAME pattern row (e.g. one file is an exact
    /// structural match, another only a loose fuzzy match, or two files differ only by extension),
    /// only files matching the objectively best-fitting shape+extension for that row should ever be
    /// processed - "if you have got the exact match file pattern then please process those file alone
    /// and leave rest of the file for that file pattern line item." Ranking, strictly in this order:
    /// (1) an exact structural match always beats a fuzzy-only match, (2) among the same match type,
    /// the higher fuzzy score wins, (3) only when BOTH of the above are tied does the configured
    /// extension-priority order break the tie ("priority is the highest matching percentage or exact
    /// match file pattern with extension only if both file extension having same fuzzy match then
    /// only .txt file I said as priority").
    ///
    /// PERSISTED so a later run's newly-discovered files correctly compete against an ALREADY-SETTLED
    /// historical lock without needing to re-scan every prior file - once a row stabilizes on its
    /// true best-fit shape, that decision survives indefinitely (until a future scoring-ALGORITHM
    /// change bumps LockLogicVersion below and forces one clean re-evaluation, the same
    /// fingerprint-and-invalidate discipline this codebase already uses for ScanFolderCache/
    /// InventoryFolderCheckpoint).
    ///
    /// KNOWN, ACCEPTED LIMITATION - not an oversight, called out explicitly rather than silently left:
    /// Scanner processes files in parallel, in whatever order it happens to discover them, not as one
    /// sorted batch. If a weaker-fitting file is discovered and accepted BEFORE a strictly-better one
    /// arrives later in the SAME run, the lock upgrades for every file processed AFTER that point, but
    /// the earlier, already-copied weaker file cannot be retroactively un-copied from here. A fully
    /// global "look at every candidate before deciding anything" guarantee would require a much larger
    /// two-pass design (discover everything first, then decide, then copy) - not what was requested.
    /// This self-corrects going forward, and on any re-run (fresh or incremental) with the lock already
    /// persisted, is applied correctly from the very first file - which is the actual reason this is
    /// PERSISTED rather than kept purely in-memory for one run.
    /// </summary>
    internal sealed class PatternRowLockRegistry : IDisposable
    {
        // Bumped 2026-08-31. This file is a PERMANENT record of "which shape won each pattern row",
        // so it must be invalidated whenever the SCORING that produced those decisions changes -
        // the same fingerprint discipline ScanFolderCache/InventoryFolderCheckpoint already follow.
        // It was NOT bumped for the 2026-08-29 (per-folder winners, extension rule, synonyms) or
        // 2026-08-30/31 (MMDD, MON/MONTH masks) rounds, and a real production file showed exactly
        // why that is unsafe: 55,970 entries recorded under the OLD logic, including rows locked to
        // an extension the row's own pattern does not name (e.g. a ".xlsx" winner on a
        // "MM-DD-YYYY - COLLECTIONS.CSV" row). A stale entry like that can out-rank the genuinely
        // correct file and reject it, silently reinstating the bug those rounds fixed. Bumping
        // discards the file and rebuilds it from the corrected logic on the next run - no manual
        // deletion required.
        // Bumped again 2026-08-29 (notes/Dup_File_Handling.md): the scoring changed materially again
        // (prefix-only partial credit, conditional extension rule, new date masks, shape-scored
        // all-placeholder patterns), so every settled decision in the file was reached under logic
        // that no longer applies and must be re-earned.
        // Bumped 2026-09-10 (notes/Cleansing_Issue.md): ExtensionRank below now treats an
        // EQUIVALENT extension as the row's own, so a row that settled on a ".txt" purely because
        // the real ".xlsm"/".xls" was mis-ranked would keep rejecting the correct file forever from
        // a stale entry. Every settled decision was reached under the old ranking and must be
        // re-earned.
        // Bumped 2026-10-14 (notes/enableless.md): a candidate that QUALIFIES on its own (exact, or
        // fuzzy >= fileEnableMatchThresholdPercent) is no longer rejected for scoring below the row's
        // settled best - see TryAcceptCandidate - so locks settled under the old rule are stale.
        private const string LockLogicVersion = "2026-10-14-enableless";

        private struct LockEntry
        {
            public bool IsExact;
            public double Score;
            public string Extension;
        }

        private readonly bool _enabled;

        private readonly List<string> _extensionPriorityOrder;

        private readonly ConcurrentDictionary<string, LockEntry> _locks =
            new ConcurrentDictionary<string, LockEntry>(StringComparer.OrdinalIgnoreCase);

        private AsyncFileAppender _appender;

        public PatternRowLockRegistry(string path, bool enabled, List<string> extensionPriorityOrder)
        {
            _enabled = enabled;
            _extensionPriorityOrder = extensionPriorityOrder ?? new List<string>();

            if (!_enabled)
            {
                return;
            }

            string folder = Path.GetDirectoryName(path);

            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
            }

            bool trustExisting = false;

            if (File.Exists(path))
            {
                string[] lines;

                try { lines = File.ReadAllLines(path); }
                catch { lines = new string[0]; }

                if (lines.Length > 0 && lines[0] == "VERSION=" + LockLogicVersion)
                {
                    trustExisting = true;

                    for (int i = 1; i < lines.Length; i++)
                    {
                        string line = lines[i];

                        if (string.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }

                        // Format: "<key>|<isExact>|<score>|<extension>" - last line for a given key
                        // wins (append-only file, same convention as every other cache in this
                        // codebase).
                        string[] parts = line.Split(new[] { '|' }, 4);

                        if (parts.Length != 4)
                        {
                            continue;
                        }

                        bool isExact;
                        double score;

                        if (!bool.TryParse(parts[1], out isExact)) continue;

                        if (!double.TryParse(
                                parts[2],
                                NumberStyles.Float,
                                CultureInfo.InvariantCulture,
                                out score))
                        {
                            continue;
                        }

                        _locks[parts[0]] = new LockEntry
                        {
                            IsExact = isExact,
                            Score = score,
                            Extension = parts[3]
                        };
                    }
                }
            }

            // A version mismatch (or no file at all) starts fresh - the old file's content (if any)
            // is simply not loaded above; the first write below re-establishes the header.
            _appender = new AsyncFileAppender(path, trustExisting);

            if (!trustExisting)
            {
                _appender.WriteLine("VERSION=" + LockLogicVersion);
            }
        }

        public int KnownLockCount { get { return _locks.Count; } }

        private static string BuildKey(string system, string clientFolder, string enable, string patternText)
        {
            return
                (system ?? "").Trim().ToUpperInvariant() + "|" +
                (clientFolder ?? "").Trim().ToUpperInvariant() + "|" +
                (enable ?? "").Trim().ToUpperInvariant() + "|" +
                (patternText ?? "").Trim().ToUpperInvariant();
        }

        /// <summary>
        /// Rank of <paramref name="ext"/> for tie-break purposes - LOWER is better. The pattern
        /// row's OWN literal extension always ranks best (-1), ahead of every entry in the
        /// configured global priority order; anything unranked sorts last.
        ///
        /// The pattern-extension-first rule was added 2026-08-26 (see notes/Fuzzy_File_Match.md) per
        /// explicit user revision of the earlier ".txt is always the priority" instruction: "please
        /// now look for the extension and pick from the file pattern ... whatever extension you can
        /// see in the file pattern should be the first priority ... if you cant find extension in
        /// the file pattern then maximum match pattern with the file has to be the first priority".
        /// The global order remains the fallback for rows whose pattern names no extension at all
        /// (real case: FOX VALLEY's "FOX TO MRS (DATE)" row, where .csv must beat .xlsx).
        /// </summary>
        private int ExtensionRank(string ext, string patternExtension)
        {
            if (string.IsNullOrEmpty(ext))
            {
                return int.MaxValue;
            }

            // EQUIVALENT counts as the row's own extension (2026-09-10,
            // notes/Cleansing_Issue.md) - .xlsx/.xls/.xlsm are one family, and a transposed
            // workbook typo like ".XSLX" is still ".XLSX". Exact string equality ranked Crawford
            // County's real ".xlsm" behind an unrelated ".txt" on its "...for H&R.XLSX" row,
            // because .xlsm fell through to the global priority order where .txt comes first. Both
            // Scanner.RankExtension and PlacementReconciler.ExtensionRank judge this the same way;
            // this one was the odd one out, so the three could reach different winners for the
            // same row.
            if (!string.IsNullOrEmpty(patternExtension) &&
                PatternMatcher.ExtensionsEquivalentPublic(patternExtension, ext))
            {
                return -1;
            }

            for (int i = 0; i < _extensionPriorityOrder.Count; i++)
            {
                if (string.Equals(_extensionPriorityOrder[i], ext, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return int.MaxValue;
        }

        private bool IsStrictlyBetter(LockEntry candidate, LockEntry existing, string patternExtension)
        {
            if (candidate.IsExact != existing.IsExact)
            {
                return candidate.IsExact;
            }

            // EXTENSION outranks score (2026-09-01, notes/Issues_Encountered.md). Score used to come
            // first, so a file with a DIFFERENT extension but a higher score kept upgrading the lock
            // and was accepted - and whatever had already been copied under the previous extension
            // stayed on disk. That is how HOOPESTON EMERGENCY's RETMAIL enable (row
            // "returned mail.xlsx") ended up holding both .xlsx and .csv files.
            //
            // "One extension per pattern row" only actually holds if the row's settled extension
            // cannot be displaced by a better-scoring file of another type, so it is compared first.
            int candidateRank = ExtensionRank(candidate.Extension, patternExtension);
            int existingRank = ExtensionRank(existing.Extension, patternExtension);

            if (candidateRank != existingRank)
            {
                return candidateRank < existingRank;
            }

            if (!candidate.IsExact)
            {
                if (candidate.Score > existing.Score + 0.0001) return true;
                if (candidate.Score < existing.Score - 0.0001) return false;
            }

            return false;
        }

        private static bool SameTier(LockEntry a, LockEntry b)
        {
            if (a.IsExact != b.IsExact) return false;
            if (!a.IsExact && Math.Abs(a.Score - b.Score) > 0.0001) return false;
            return string.Equals(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Registers this file's own (isExact, score, extension) as a candidate for the row identified
        /// by (system, clientFolder, enable, patternText) - scoped per CLIENT and per ENABLE, never
        /// globally, since the same Enable name can recur across different clients - and returns true
        /// only if this file QUALIFIES under the row's current (possibly just-upgraded) settled lock,
        /// i.e. this file's own tier equals the best tier reached so far, not a strictly worse one.
        /// Always returns true when disabled (no lock enforcement at all - every candidate that
        /// otherwise passes normal gating is accepted, the pre-2026-08-25 behavior).
        /// </summary>
        /// <param name="qualifies">
        /// True when this candidate would be placed on its own merit - an exact structural match, or
        /// a fuzzy score at or above fileEnableMatchThresholdPercent. Such a file is never rejected
        /// for scoring below the row's settled best; only an extension the row's settled winner
        /// out-ranks still rejects it (one extension per pattern row).
        ///
        /// WHY (2026-10-14, notes/enableless.md): the tier comparison below is decided by whichever
        /// file a thread happens to reach FIRST. With an exact "..._20260811.txt" and a qualifying
        /// "..._20260811 C.txt" in one folder, the C variant was kept when its thread won the race
        /// and dropped when it lost - so the same folder produced different files on different runs,
        /// and on the two servers. It also contradicted the per-folder rule settled on 2026-08-25
        /// (SELF REGIONAL HARMONY): "a file that qualifies independently is never eliminated by a
        /// sibling". Sub-threshold candidates keep the tier rule exactly as before - that is the
        /// Aspen Dental case this class exists for - and PlacementReconciler applies the same rule
        /// to what is already on disk, so the end state no longer depends on scan order.
        /// </param>
        public bool TryAcceptCandidate(
            string system,
            string clientFolder,
            string enable,
            string patternText,
            bool isExact,
            double score,
            string extension,
            string patternExtension,
            bool qualifies = false)
        {
            if (!_enabled)
            {
                return true;
            }

            string key = BuildKey(system, clientFolder, enable, patternText);

            LockEntry candidate = new LockEntry
            {
                IsExact = isExact,
                Score = score,
                Extension = (extension ?? "").ToLowerInvariant()
            };

            LockEntry final = _locks.AddOrUpdate(
                key,
                candidate,
                (k, existing) => IsStrictlyBetter(candidate, existing, patternExtension) ? candidate : existing);

            bool accepted =
                qualifies
                    ? ExtensionRank(candidate.Extension, patternExtension) <=
                      ExtensionRank(final.Extension, patternExtension)
                    : SameTier(candidate, final);

            if (accepted)
            {
                // The row's SETTLED entry is what is persisted, not this candidate's own tier: a
                // qualifying file accepted below the settled best must not overwrite (and so
                // downgrade) the lock that the next run reloads - last line for a key wins.
                _appender.WriteLine(
                    key + "|" + final.IsExact + "|" +
                    final.Score.ToString(CultureInfo.InvariantCulture) + "|" +
                    final.Extension);
            }

            return accepted;
        }

        /// <summary>
        /// Teaches the lock about a file that is ALREADY in the normalized tree and staying there -
        /// called by PlacementReconciler for every file it keeps, before the scan starts (2026-10-14).
        /// In memory only: the tree is re-read every run, so there is nothing to persist, and
        /// appending one line per placed file per run would grow the lock file without bound.
        ///
        /// Without it the lock knows only what earlier scans happened to pass through it - nothing at
        /// all right after a LockLogicVersion bump - so a weaker file in another folder could be
        /// copied before the scan reached the better one already sitting in the tree, and only the
        /// NEXT run's reconciliation would remove it again.
        /// </summary>
        public void Seed(
            string system,
            string clientFolder,
            string enable,
            string patternText,
            bool isExact,
            double score,
            string extension,
            string patternExtension)
        {
            if (!_enabled)
            {
                return;
            }

            LockEntry candidate = new LockEntry
            {
                IsExact = isExact,
                Score = score,
                Extension = (extension ?? "").ToLowerInvariant()
            };

            _locks.AddOrUpdate(
                BuildKey(system, clientFolder, enable, patternText),
                candidate,
                (k, existing) => IsStrictlyBetter(candidate, existing, patternExtension) ? candidate : existing);
        }

        public void Dispose()
        {
            if (_appender != null)
            {
                try { _appender.Dispose(); } catch { }
            }
        }
    }
}
