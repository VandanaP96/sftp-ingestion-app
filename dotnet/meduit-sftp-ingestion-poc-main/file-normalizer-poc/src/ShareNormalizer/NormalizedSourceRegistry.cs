using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Permanent, cross-run record of every SOURCE file that has already been normalized, keyed by
    /// the source file's own identity - its path plus (LastWriteTimeUtc, Length). Added 2026-09-03
    /// (notes/Folder_Cleanup.md), to an explicit requirement: "once a file from the root folder has
    /// been normalized then the same file should not to be normalized again unless the file has been
    /// edited and modified in the root location."
    ///
    /// WHY copied-hashes.txt WAS NOT ENOUGH
    /// -----------------------------------
    /// Scanner's existing dedup key is <c>SHA-256 + "|" + the destination the file is headed for</c>
    /// (2026-08-29). That correctly skips a re-scan of an unchanged file whose destination is also
    /// unchanged - but the destination is DERIVED from classification, so anything that changes
    /// which enable or year-month a file resolves to changes the key, and the same source file then
    /// looks brand new and is copied again. Every pattern-matching fix in this engagement did
    /// exactly that.
    ///
    /// The reported symptom is the sharpest form of it: a file auto-quarantined for a failed date
    /// check was renamed by an SME in the Streamlit UI, approved, and moved back into the normalized
    /// tree under its NEW name. On the next run the ORIGINAL source file was normalized all over
    /// again - nothing at the destination matched its old name any more, so no existing-file check
    /// could catch it, and the same content came back under the original (bad) name to be
    /// quarantined a second time. Left alone, that repeats on every run, forever.
    ///
    /// Keying on the SOURCE file sidesteps all of it. The question "has this file already been
    /// taken in?" is answered without reference to the file's name, its destination, or what
    /// happened to it downstream - which is what makes it immune to renames, re-classification and
    /// future matching changes alike.
    ///
    /// (LastWriteTimeUtc, Length) is the same cheap change-detector InventoryFileHashCache already
    /// relies on: a file that is genuinely re-issued or edited gets a different timestamp or size,
    /// misses here, and is normalized again exactly as it should be.
    ///
    /// NO FINGERPRINT, DELIBERATELY - unlike ScanFolderCache and InventoryFolderCheckpoint, which
    /// cache a DECISION that depends on config and matching logic and therefore must be invalidated
    /// when either changes. This file records a FACT ("these bytes, at this path, were taken in"),
    /// which no future logic change can make untrue. Delete the file by hand to force a full
    /// re-normalization.
    ///
    /// CONSEQUENCE worth being explicit about: Scanner will no longer re-place a file it has already
    /// normalized, even if a later fix would resolve it to a different enable. Correcting
    /// already-placed files is PlacementReconciler's job (it moves them inside the normalized tree,
    /// which is both faster and does not depend on the source file still existing). The two are
    /// complementary: Scanner takes files in once; the reconciler keeps what is already in the tree
    /// aligned with the current rules.
    /// </summary>
    internal sealed class NormalizedSourceRegistry : IDisposable
    {
        private readonly bool _enabled;

        // sourcePath (case-insensitive) -> "<lastWriteUtcTicks>|<length>"
        private readonly ConcurrentDictionary<string, string> _entries =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private readonly AsyncFileAppender _appender;

        public NormalizedSourceRegistry(string path, bool enabled)
            : this(path, enabled, null, null)
        {
        }

        /// <param name="inventoryCsvPath">
        /// inventory.csv, used ONCE to seed the registry when it does not exist yet - see
        /// <see cref="SeedFromInventory"/>. Pass null to skip seeding.
        /// </param>
        public NormalizedSourceRegistry(
            string path,
            bool enabled,
            string inventoryCsvPath,
            Logger log)
        {
            _enabled = enabled;

            if (!_enabled)
                return;

            bool seedNeeded = !File.Exists(path);

            string folder = Path.GetDirectoryName(path);

            if (!string.IsNullOrWhiteSpace(folder))
                Directory.CreateDirectory(folder);

            if (File.Exists(path))
            {
                string[] lines;

                try { lines = File.ReadAllLines(path); }
                catch { lines = new string[0]; }

                foreach (string line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    // "<ticks>|<length>|<path>" - the path goes LAST because it is the only field
                    // that could contain anything unexpected, and splitting into exactly 3 keeps a
                    // path with a stray separator intact (Windows paths cannot contain '|', so this
                    // is belt-and-braces).
                    string[] parts = line.Split(new[] { '|' }, 3);

                    if (parts.Length != 3)
                        continue;

                    // A tombstone written by Forget() - the file must be evaluated again.
                    if (parts[0] == "FORGOTTEN")
                    {
                        string ignored;
                        _entries.TryRemove(parts[2], out ignored);
                        continue;
                    }

                    _entries[parts[2]] = parts[0] + "|" + parts[1];
                }
            }

            _appender = new AsyncFileAppender(path, true);

            if (seedNeeded && !string.IsNullOrWhiteSpace(inventoryCsvPath))
                SeedFromInventory(inventoryCsvPath, log);
        }

        /// <summary>
        /// Populates a brand-new registry from inventory.csv, the append-only record of every file
        /// this tool has ever processed.
        ///
        /// Without this the registry would start empty, so on the very first run with this build
        /// every already-normalized source file would look new and be taken in one more time -
        /// including the renamed-and-approved files this class exists to stop being re-normalized.
        /// The fix would only start working from the SECOND run, after having caused the exact
        /// problem once more. inventory.csv already carries SourceFullPath, LastWriteUtc, SizeBytes
        /// and Action for all of it, so the history is right there.
        ///
        /// Only the actions that mean "this file entered the normalized tree" are seeded, matching
        /// Scanner.RecordSourceIfTakenIn - a file previously SKIPPED for having no client, an
        /// unconfigured extension or no matching pattern must stay re-evaluable, since those are
        /// exactly the files a later fix is meant to let in.
        ///
        /// Streamed line by line rather than read whole: inventory.csv on the real share is
        /// hundreds of thousands of rows.
        /// </summary>
        private void SeedFromInventory(string inventoryCsvPath, Logger log)
        {
            try
            {
                if (!File.Exists(inventoryCsvPath))
                    return;

                int seeded = 0;

                using (StreamReader reader = new StreamReader(inventoryCsvPath))
                {
                    string line = reader.ReadLine();   // header

                    while ((line = reader.ReadLine()) != null)
                    {
                        string[] cells = SplitCsv(line);

                        // ScanTimeUtc,System,Client,EnableName,ClientCode,FileName,Extension,
                        // SizeBytes,LastWriteUtc,Kind,Action,Sha256,SourceFullPath,NormalizedPath
                        if (cells.Length < 13)
                            continue;

                        string action = cells[10];

                        if (action != "COPIED" &&
                            action != "SKIPPED_EXISTS" &&
                            action != "SKIPPED_DUPLICATE" &&
                            action != "SKIPPED_DUPLICATE_ARCHIVE_COPY")
                        {
                            continue;
                        }

                        string sourcePath = cells[12];

                        if (string.IsNullOrWhiteSpace(sourcePath))
                            continue;

                        // Stored exactly as Stamp() builds it, so the two agree by construction.
                        string stamp = cells[8] + "|" + cells[7];

                        string existing;

                        if (_entries.TryGetValue(sourcePath, out existing) &&
                            string.Equals(existing, stamp, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        // A later row for the same path wins - inventory.csv is append-only, so the
                        // last word about a file is the current one.
                        _entries[sourcePath] = stamp;

                        _appender.WriteLine(stamp + "|" + sourcePath);

                        seeded++;
                    }
                }

                if (log != null)
                {
                    // Report DISTINCT files, not rows appended - inventory.csv legitimately holds
                    // several rows for one file (one per run that touched it), and quoting the row
                    // count next to the distinct count Scanner logs a moment later just reads as a
                    // contradiction.
                    log.Log(
                        string.Format(
                            "NORMALIZED SOURCE REGISTRY seeded from inventory.csv : {0:N0} "
                            + "already-normalized source file(s) recorded from {1:N0} history "
                            + "row(s), so they are not taken in again (source='{2}').",
                            _entries.Count,
                            seeded,
                            inventoryCsvPath));
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.Log(
                        "WARNING : could not seed the normalized-source registry from inventory.csv ("
                        + ex.Message + "). It will build up from this run onward instead, which means "
                        + "already-normalized files may be taken in once more.");
                }
            }
        }

        /// <summary>
        /// Minimal RFC4180 split - enough for inventory.csv, whose only quoted fields are values
        /// containing a comma or a quote (see InventoryWriter.Csv).
        /// </summary>
        private static string[] SplitCsv(string line)
        {
            System.Collections.Generic.List<string> cells =
                new System.Collections.Generic.List<string>();

            System.Text.StringBuilder cell = new System.Text.StringBuilder();

            bool inQuotes = false;

            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];

                if (inQuotes)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"')
                        {
                            cell.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        cell.Append(ch);
                    }
                }
                else if (ch == '"')
                {
                    inQuotes = true;
                }
                else if (ch == ',')
                {
                    cells.Add(cell.ToString());
                    cell.Length = 0;
                }
                else
                {
                    cell.Append(ch);
                }
            }

            cells.Add(cell.ToString());

            return cells.ToArray();
        }

        public int KnownFileCount { get { return _entries.Count; } }

        /// <summary>
        /// The change-detection stamp: last-write time to the SECOND, plus length.
        ///
        /// Seconds rather than raw ticks deliberately, so the registry can be seeded from
        /// inventory.csv (see <see cref="SeedFromInventory"/>), whose LastWriteUtc column is written
        /// in "s" format and therefore has no sub-second component. Nothing meaningful is lost: a
        /// file rewritten within the same second AND at exactly the same length is not
        /// distinguishable by timestamp anyway, which is the same granularity every
        /// mtime-comparison cache in this codebase already accepts.
        /// </summary>
        private static string Stamp(DateTime lastWriteUtc, long length)
        {
            return lastWriteUtc.ToString("s", CultureInfo.InvariantCulture)
                   + "|" + length.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// True when this exact source file has already been normalized and has not been touched
        /// since. A file whose timestamp or size has changed returns false and is taken in again.
        /// </summary>
        public bool IsAlreadyNormalized(string sourcePath, DateTime lastWriteUtc, long length)
        {
            if (!_enabled)
                return false;

            string existing;

            if (!_entries.TryGetValue(sourcePath, out existing))
                return false;

            return string.Equals(existing, Stamp(lastWriteUtc, length), StringComparison.Ordinal);
        }

        /// <summary>
        /// Records a source file as taken in. Called after the file is genuinely in the normalized
        /// tree - whether this run copied it, or found identical content already at the destination.
        /// </summary>
        public void Record(string sourcePath, DateTime lastWriteUtc, long length)
        {
            if (!_enabled)
                return;

            string stamp = Stamp(lastWriteUtc, length);

            // Only append when this is genuinely new information. Re-appending an unchanged entry on
            // every run would grow the file without bound for no benefit.
            string existing;

            if (_entries.TryGetValue(sourcePath, out existing) &&
                string.Equals(existing, stamp, StringComparison.Ordinal))
            {
                return;
            }

            _entries[sourcePath] = stamp;

            _appender.WriteLine(stamp + "|" + sourcePath);
        }

        /// <summary>
        /// Forgets a source file so the next scan evaluates it again under the CURRENT rules. Added
        /// 2026-10-14 (notes/enableless.md) for PlacementReconciler: when it REMOVES a normalized file
        /// because the current rules say it does not belong where an older build put it, the source
        /// has to be re-decided - it may belong to a different client or enable now. Left recorded,
        /// it was skipped as "already normalized" forever on that server, while a server that never
        /// ran the older build placed it correctly - one of the ways two servers drifted apart.
        ///
        /// Append-only, like every other cache here: a tombstone line whose stamp can never equal a
        /// real (time, size) stamp, and the last line for a path wins on load.
        /// </summary>
        public void Forget(string sourcePath)
        {
            if (!_enabled || string.IsNullOrWhiteSpace(sourcePath))
                return;

            string removed;

            if (_entries.TryRemove(sourcePath, out removed))
                _appender.WriteLine("FORGOTTEN|0|" + sourcePath);
        }

        /// <summary>CSV splitter shared with Scanner's source lookup (inventory.csv).</summary>
        internal static string[] SplitCsvLine(string line)
        {
            return SplitCsv(line);
        }

        /// <summary>
        /// Waits for everything recorded so far to reach disk without closing the registry - called
        /// at the end of each scan pass, because with loopSeconds set the same instance is reused
        /// for the next one. A lost tail here would mean re-normalizing files already taken in,
        /// which is the exact behaviour this class exists to prevent.
        /// </summary>
        public void Flush()
        {
            if (_appender != null)
            {
                try { _appender.Flush(); } catch { }
            }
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
