using System;
using System.Collections.Concurrent;
using System.IO;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    /// <summary>
    /// Permanent, cross-run cache of (file path, LastWriteTimeUtc, Length) -&gt; SHA-256 hash, added
    /// 2026-08-23 (see notes/Fuzzy_Match_Enhance.md) to remove the single largest measured cost in a
    /// real 12h44m production run: FileInventoryProcessor.GetHashes re-hashes EVERY file in a
    /// "changed" year-month folder on every pass it's reprocessed - including files that were already
    /// hashed, confirmed registered in Snowflake, and never touched again since. Confirmed directly in
    /// that run's log: 74,830 "Duplicate skipped" lines - each one a full SHA-256 read of a file over
    /// a UNC share, purely to re-derive a hash that was already known, only to find out (again) that
    /// it's already registered. A file's content-derived hash is an objective fact that cannot change
    /// unless the file's own bytes change - and a file's LastWriteTimeUtc/Length are the same cheap,
    /// well-established "did this file actually change" signal Windows/most sync tools already rely
    /// on, requiring only a directory-entry stat (already being read anyway for the file listing),
    /// not the file's own content. When both match a previously-cached value for that exact path, the
    /// expensive full-content SHA-256 read is skipped entirely and the cached hash is reused as-is.
    ///
    /// Deliberately simpler than ScanFolderCache/InventoryFolderCheckpoint: those cache a
    /// PASS/FAIL-shaped DECISION (was this folder validated cleanly?), which depends on mutable
    /// validation logic/config and therefore needs fingerprinting + a hand-bumped algorithm version
    /// whenever that logic changes. This cache stores a pure, algorithm-independent FACT (this
    /// exact byte content hashes to this exact value) - nothing about a future validation-logic
    /// change can ever make a cached (path, mtime, length) -&gt; hash entry wrong, so no fingerprint or
    /// version bump is needed here, ever. A file that genuinely changes gets a different
    /// mtime/length, which naturally misses the cache and is freshly (and correctly) re-hashed - the
    /// same self-correcting principle the other caches use, just for a narrower, safer fact.
    /// </summary>
    internal sealed class InventoryFileHashCache : IDisposable
    {
        private struct Entry
        {
            public long MTimeTicks;
            public long Length;
            public string Hash;
        }

        private readonly bool _enabled;

        private readonly ConcurrentDictionary<string, Entry> _entries =
            new ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        private AsyncFileAppender _appender;

        public InventoryFileHashCache(string path, bool enabled)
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

            bool fileExists =
                File.Exists(path);

            if (fileExists)
            {
                // Best-effort load - a corrupt/partial line is simply skipped (that file just gets
                // freshly re-hashed this pass, same cost as a cache miss, never a correctness issue).
                string[] lines;

                try
                {
                    lines = File.ReadAllLines(path);
                }
                catch
                {
                    lines = new string[0];
                }

                foreach (string line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    // Format: "<mtimeTicks>|<length>|<hash>|<path>" - path last, since it's the only
                    // field that can itself contain '|' (extremely unlikely in a filename, but the
                    // other three fields are never ambiguous to parse from the front regardless).
                    string[] parts =
                        line.Split(
                            new[] { '|' },
                            4);

                    if (parts.Length != 4)
                    {
                        continue;
                    }

                    long mtimeTicks;
                    long length;

                    if (!long.TryParse(parts[0], out mtimeTicks) ||
                        !long.TryParse(parts[1], out length))
                    {
                        continue;
                    }

                    Entry entry;

                    entry.MTimeTicks = mtimeTicks;
                    entry.Length = length;
                    entry.Hash = parts[2];

                    // Last line for a given path wins (append-only file, same convention as
                    // InventoryFolderCheckpoint/ScanFolderCache) - a file re-hashed after a genuine
                    // content change appends a new line rather than rewriting the old one in place.
                    _entries[parts[3]] = entry;
                }
            }

            _appender =
                new AsyncFileAppender(path, fileExists);
        }

        public int KnownFileCount
        {
            get { return _entries.Count; }
        }

        /// <summary>
        /// Returns the cached hash for this exact file if its CURRENT mtime/length still match what
        /// was cached - null on any miss (never cached, or the file has genuinely changed since),
        /// telling the caller to hash it fresh as before.
        /// </summary>
        public string TryGetHash(string path, DateTime lastWriteTimeUtc, long length)
        {
            if (!_enabled)
            {
                return null;
            }

            Entry entry;

            if (!_entries.TryGetValue(path, out entry))
            {
                return null;
            }

            if (entry.MTimeTicks != lastWriteTimeUtc.Ticks ||
                entry.Length != length)
            {
                return null;
            }

            return entry.Hash;
        }

        /// <summary>
        /// Records a freshly-computed hash for this exact file/mtime/length, so a future pass over
        /// the same unchanged file can skip re-hashing it. Safe to call from many threads at once
        /// (ConcurrentDictionary + AsyncFileAppender, same pattern as every other cache in this
        /// codebase) - handed off to a background writer so a stalled write can never block a worker.
        /// </summary>
        public void Store(string path, DateTime lastWriteTimeUtc, long length, string hash)
        {
            if (!_enabled)
            {
                return;
            }

            Entry entry;

            entry.MTimeTicks = lastWriteTimeUtc.Ticks;
            entry.Length = length;
            entry.Hash = hash;

            _entries[path] = entry;

            _appender.WriteLine(
                lastWriteTimeUtc.Ticks + "|" + length + "|" + hash + "|" + path);
        }

        /// <summary>
        /// Drains and closes the background writer. Not required for normal InventoryService usage
        /// (one instance lives for the whole process and the OS releases the handle on exit), but
        /// good hygiene - e.g. if this class is ever constructed more than once against the same path
        /// within one process (self-tests do exactly this).
        /// </summary>
        public void Dispose()
        {
            if (_appender != null)
            {
                try { _appender.Dispose(); } catch { }
            }
        }
    }
}
