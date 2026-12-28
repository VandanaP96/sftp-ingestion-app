using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Crawls each configured source root and, per file: skip in-flight folders -&gt; classify -&gt;
    /// recency filter -&gt; hash -&gt; dedup -&gt; copy into the normalized layout -&gt; append an inventory
    /// row. Strictly read-only on the source (copy, never move or delete).
    ///
    /// The directory tree itself is walked by a pool of <see cref="Config.ScannerTraversalThreads"/>
    /// worker threads pulling from a shared pending-directory queue (not a single-threaded walk) -
    /// on a share with many small folders, folder-enumeration round-trip latency dominates, so the
    /// walk itself needs to be parallel, not just the per-file hash/copy work. Folder completion is
    /// checkpointed (see <see cref="ScanCheckpoint"/>) so a crash/restart can skip already-finished
    /// folders instead of re-walking and re-hashing the whole tree.
    ///
    /// Output layout:
    ///   &lt;out&gt;\organized\&lt;System&gt;\&lt;Client&gt;\&lt;yyyy-MM&gt;\&lt;original-filename&gt;
    ///   &lt;out&gt;\inventory.csv        (one row per file seen, append-only)
    ///   &lt;out&gt;\copied-hashes.txt    (SHA-256 of every copied file, cross-run dedup record)
    ///   &lt;out&gt;\checkpoint.txt       (completed folders, deleted on a clean full run - see ScanCheckpoint)
    /// </summary>
    internal sealed partial class Scanner
    {
        /// <summary>
        /// What the scan actually did for ONE client - the "what happened" side of the client/enable
        /// coverage report (2026-09-02). Written from many scanner threads, so every counter is
        /// updated with Interlocked and the enable map is concurrent.
        /// </summary>
        private sealed class ClientCoverage
        {
            public string System;
            public string Client;

            public int Normalized;          // COPIED / WOULD_COPY / SKIPPED_EXISTS / duplicate
            public int NoEnablePattern;
            public int NotBestMatch;
            public int Old;                 // failed the recency window at file level
            public int Excluded;            // output markers / exclude patterns
            public int Extension;           // not a configured data extension
            public int ExtensionButMatched; // ...and its NAME did match one of the client's patterns
            public int PrunedOldFolders;    // whole folders skipped during the WALK for minYear

            // The skipFolderNames entry that excluded a path for this client, when one did.
            public string SkippedByFolderName;

            // ...and whether this client ALSO has at least one path that is NOT excluded. A client
            // is only really switched off when EVERY path to it is excluded (2026-09-01,
            // notes/Issues_Encountered.md): the share routinely holds a second, skipped copy of a
            // client - "FCS\_HRA_CUBS_TESTING\Crawford_County\..." beside the live
            // "FCS\HRA_CUBS\Crawford_County\...", or a client that also fuzzy-matches a folder under
            // a TEST tree - and treating ANY skipped path as "this client is off" wrongly excluded
            // 39 perfectly healthy clients.
            public int UnskippedFolders;

            public string RootPath;

            public string SourceFolder;     // where the client's folder lives on the share
            public string ClientRoot;       // the shallowest folder that IS this client

            // ClientRoot's segments relative to the SOURCE ROOT, so the minYear fallback can hand
            // the catalog the file's real folder path - a client resolved from its workbook
            // processing path (2026-10-14) cannot be re-resolved from its canonical name alone.
            public string[] ClientRootSegs;

            public readonly ConcurrentDictionary<string, int> EnableFiles =
                new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }

        // Keyed system|CLIENT-uppercased-whitespace-collapsed, matching FileListCatalog.NormKey - the
        // workbook genuinely spells one client two ways ("Prime Meditech" / "PRIME MEDITECH"), so a
        // case-sensitive key would split it in two and understate coverage.
        private readonly ConcurrentDictionary<string, ClientCoverage> _coverage =
            new ConcurrentDictionary<string, ClientCoverage>(StringComparer.OrdinalIgnoreCase);

        private static string CoverageKey(string system, string client)
        {
            return (system ?? "") + "|" +
                   System.Text.RegularExpressions.Regex.Replace(
                       (client ?? "").Trim().ToUpperInvariant(), @"\s+", " ");
        }

        private ClientCoverage Coverage(string system, string client)
        {
            return _coverage.GetOrAdd(
                CoverageKey(system, client),
                _ => new ClientCoverage { System = system, Client = client });
        }

        /// <summary>
        /// Records one file's outcome against its client. The enable is only supplied when the file
        /// actually normalized - that is the only point at which the resolved enable is known.
        /// </summary>
        private void TallyFile(
            string system,
            string client,
            string action,
            string enable,
            string sourcePath)
        {
            if (string.IsNullOrEmpty(client))
                return;

            ClientCoverage cov = Coverage(system, client);

            if (cov.RootPath == null && !string.IsNullOrEmpty(sourcePath))
            {
                try { cov.RootPath = Path.GetDirectoryName(sourcePath); }
                catch { }
            }

            switch (action)
            {
                case "COPIED":
                case "WOULD_COPY":
                case "SKIPPED_EXISTS":
                case "SKIPPED_DUPLICATE":
                // Already taken in by an earlier run (see NormalizedSourceRegistry) - the client's
                // content IS in the normalized tree, so this counts as output exactly like
                // SKIPPED_EXISTS does. Leaving it uncounted made a client whose files were ALL
                // already normalized look like a client that produced nothing, which had three
                // wrong consequences: the minYear fallback re-admitted an old file for it (caught
                // in testing - the file the fallback placed was the very one the registry had just
                // correctly skipped), the end-of-run "produced no files at all" warning fired for
                // healthy clients, and the coverage report blamed the wrong reason.
                case "SKIPPED_ALREADY_NORMALIZED":
                    System.Threading.Interlocked.Increment(ref cov.Normalized);
                    if (!string.IsNullOrEmpty(enable))
                    {
                        cov.EnableFiles.AddOrUpdate(enable.Trim(), 1, (k, v) => v + 1);
                    }
                    break;

                case "SKIPPED_NO_ENABLE_PATTERN":
                    System.Threading.Interlocked.Increment(ref cov.NoEnablePattern);
                    break;

                case "SKIPPED_NOT_BEST_MATCH":
                // An accurate older file holds this enable instead (2026-11-19).
                case "SKIPPED_WEAK_MATCH":
                    System.Threading.Interlocked.Increment(ref cov.NotBestMatch);
                    break;

                case "SKIPPED_OLD":
                    System.Threading.Interlocked.Increment(ref cov.Old);
                    break;

                case "SKIPPED_EXCLUDED":
                    System.Threading.Interlocked.Increment(ref cov.Excluded);
                    break;

                case "SKIPPED_EXTENSION":
                    System.Threading.Interlocked.Increment(ref cov.Extension);
                    break;
            }
        }

        /// <summary>
        /// Notes that a client's folder exists on the source share. Called for every folder walked,
        /// including ones whose files are then cache-skipped - which is the entire point: an
        /// incremental run does almost no per-file work, so per-file tallies alone cannot tell
        /// "this client is not on the share" apart from "this client was normalized on an earlier
        /// run".
        /// </summary>
        private void TallySeenFolder(
            string dir,
            string src,
            SourceSpec source)
        {
            if (_catalog == null)
                return;

            try
            {
                string rel =
                    dir.Length > src.Length
                        ? dir.Substring(src.Length).TrimStart('\\', '/')
                        : "";

                if (rel.Length == 0)
                    return;

                string[] segs =
                    rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

                if (segs.Length == 0)
                    return;

                string system = source.System ?? _classifier.ResolveSystem(segs);

                int resolvedIndex;
                string client = _classifier.ResolveClient(segs, system, out resolvedIndex);

                if (client == null)
                    return;

                ClientCoverage cov = Coverage(system, client);

                if (cov.SourceFolder == null)
                    cov.SourceFolder = dir;

                // Which configured skipFolderNames value, if any, excludes this CLIENT as a whole.
                // The real case is Mercy New Hampton, whose entire tree sits under
                // "...\HRA_CUBS\_no longer loading\Mercy_New_Hampton\..." - deliberately switched
                // off by configuration, though the report used to blame the recency window instead.
                //
                // Only segments AT OR ABOVE the client count. A marker DEEPER than the client says
                // nothing about the client itself: virtually every client on the share has its own
                // "TO PROCESS" subfolder, and "to process" is in skipFolderNames, so looking at the
                // whole path marked 117 perfectly healthy clients as excluded and made the minYear
                // fallback skip all of them (notes/Dedup_Issue.md - one file was placed where
                // dozens should have been).
                // The resolver reports which segment IS the client folder (2026-10-14). That is
                // required for a client resolved from its workbook processing PATH - Banner_MS4 for
                // the three Banner MS4 clients - which no single segment resolves to on its own, and
                // it avoids re-resolving one segment at a time, which could fuzzy-match a segment to
                // a different client (and log it as if it had been used).
                int clientIndex = resolvedIndex;

                if (clientIndex < 0)
                {
                    for (int i = segs.Length - 1; i >= 0; i--)
                    {
                        if (string.Equals(_classifier.ResolveClient(new[] { segs[i] }, system),
                                          client, StringComparison.OrdinalIgnoreCase))
                        {
                            clientIndex = i;
                            break;
                        }
                    }
                }

                string[] atOrAboveClient =
                    clientIndex >= 0
                        ? segs.Take(clientIndex + 1).ToArray()
                        : segs;

                string marker = _classifier.MatchedSkipFolderName(atOrAboveClient);

                // One folder can serve several workbook clients (Banner_MS4 -> Banner MS4 AZ / PA /
                // WR). Each of them is equally "seen" here - otherwise only the first-listed client
                // would ever get a source folder, a fallback root or a coverage reason.
                List<string> clients =
                    _catalog.ResolveClientsAll(segs, system) ?? new List<string>();

                if (!clients.Contains(client, StringComparer.OrdinalIgnoreCase))
                    clients.Insert(0, client);

                foreach (string each in clients)
                {
                    if (!string.Equals(each, client, StringComparison.OrdinalIgnoreCase))
                    {
                        cov = Coverage(system, each);

                        if (cov.SourceFolder == null)
                            cov.SourceFolder = dir;
                    }

                    lock (cov)
                    {
                        if (marker != null)
                        {
                            if (cov.SkippedByFolderName == null)
                                cov.SkippedByFolderName = marker;
                        }
                        else
                        {
                            cov.UnskippedFolders++;

                            // The SHALLOWEST folder that resolves to this client AND is not itself
                            // excluded is its usable root - the starting point for the minYear
                            // fallback (see PlaceLatestForEmptyClients). Taking the shallowest folder
                            // regardless of the marker meant the fallback could be handed the
                            // skipped copy of a client and then, correctly, refuse to read it.
                            if (cov.ClientRoot == null || dir.Length < cov.ClientRoot.Length)
                            {
                                cov.ClientRoot = dir;
                                cov.ClientRootSegs = segs;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Reporting only - never disturb the walk.
            }
        }

        /// <summary>
        /// Records that a whole folder was pruned during the WALK because its year/date-stamp name is
        /// below MinYear. This is the ONLY record of such files: pruning happens before any file is
        /// examined, so they never reach TallyFile and never appear in inventory.csv. Without it a
        /// client whose data is entirely pre-MinYear is indistinguishable from one whose folder does
        /// not exist - and telling those two apart is exactly what the report is for.
        /// </summary>
        private void TallyPrunedOldFolder(
            string folderPath,
            string src,
            SourceSpec source)
        {
            if (_catalog == null)
                return;

            try
            {
                string rel =
                    folderPath.Length > src.Length
                        ? folderPath.Substring(src.Length).TrimStart('\\', '/')
                        : "";

                string[] segs =
                    rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

                if (segs.Length == 0)
                    return;

                string system = source.System ?? _classifier.ResolveSystem(segs);

                string client = _classifier.ResolveClient(segs, system);

                if (client == null)
                    return;

                ClientCoverage cov = Coverage(system, client);

                System.Threading.Interlocked.Increment(ref cov.PrunedOldFolders);

                if (cov.RootPath == null)
                {
                    cov.RootPath = folderPath;
                }
            }
            catch
            {
                // Best-effort reporting only - never let it disturb the walk.
            }
        }

        /// <summary>
        /// Names every client whose files were ALL skipped for want of a matching pattern. Such a
        /// client has no folder on disk at all, which is indistinguishable from "this client sent
        /// nothing" unless it is called out explicitly - exactly the blind spot that let a
        /// FILE_LIST parsing gap ("medrxpMMDD.dat") quietly cost 53 clients.
        /// </summary>
        private void LogFullySkippedClients()
        {
            List<string> lost = new List<string>();

            foreach (var kv in _coverage)
            {
                ClientCoverage cov = kv.Value;

                if (cov.Normalized == 0 &&
                    (cov.NoEnablePattern > 0 || cov.NotBestMatch > 0))
                {
                    lost.Add(cov.System + "  " + cov.Client
                             + "  (" + (cov.NoEnablePattern + cov.NotBestMatch)
                             + " file(s) skipped)");
                }
            }

            if (lost.Count == 0)
            {
                _log.Log("CLIENT CHECK : every matched client produced at least one normalized file.");
                return;
            }

            lost.Sort(StringComparer.OrdinalIgnoreCase);

            _log.Log("");
            _log.Log("==============================================================");
            _log.Log("WARNING : " + lost.Count + " CLIENT(S) PRODUCED NO FILES AT ALL");
            _log.Log("Every file matched a client folder but no FILE_LIST pattern, so no client");
            _log.Log("folder was created. Check these against FILE_LIST.xlsx - a pattern the");
            _log.Log("matcher cannot parse looks exactly like a client that sent nothing.");
            _log.Log("==============================================================");

            foreach (string line in lost)
            {
                _log.Log("   " + line);
            }

            _log.Log("==============================================================");
        }

        /// <summary>
        /// Reads the NORMALIZED OUTPUT TREE and returns which clients and enables actually exist
        /// there: (system|client) -> set of enable folder names.
        ///
        /// This - not the current run's per-file counters - is what decides "matched" (2026-09-03).
        /// The first version of this report derived matching from what THIS run did, which was
        /// badly wrong: an incremental run legitimately skips almost all per-file work (see
        /// ScanFolderCache), so on a second run nearly every already-normalized client tallied
        /// nothing and was reported "Not matched" - 12 of 599 instead of ~374. The normalized tree
        /// is cumulative and is exactly what the user counts when they look at the output folder.
        ///
        /// Layout is System \ Client \ Enable \ yyyy_MM \ files, with a legitimate
        /// shallower shape (no Enable level) when FILE_LIST resolved no enable - a folder named
        /// like "2026_01" at the enable level is therefore recorded as "no enable", not as an
        /// enable called "2026_01".
        /// </summary>
        private Dictionary<string, HashSet<string>> ScanNormalizedTree()
        {
            Dictionary<string, HashSet<string>> found =
                new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            string organized = _organizedRoot;

            if (string.IsNullOrWhiteSpace(organized) || !Directory.Exists(organized))
                return found;

            foreach (string systemDir in SafeDirs(organized))
            {
                string system = Path.GetFileName(systemDir);

                foreach (string clientDir in SafeDirs(systemDir))
                {
                    string client = Path.GetFileName(clientDir);

                    string key = CoverageKey(system, client);

                    HashSet<string> enables;

                    if (!found.TryGetValue(key, out enables))
                    {
                        enables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        found[key] = enables;
                    }

                    foreach (string enableDir in SafeDirs(clientDir))
                    {
                        string name = Path.GetFileName(enableDir);

                        // A year-month folder here means this client normalized WITHOUT an enable
                        // level - a real, by-design shape, not an enable named "2026_01".
                        if (!IsYearMonthFolder(name))
                            enables.Add(name);
                    }
                }
            }

            return found;
        }

        /// <summary>
        /// Which clients and enables already hold at least one FILE in the normalized tree:
        /// (system|client) -&gt; set of enable folder names, using "" for the legitimate no-enable
        /// shape. An empty set means the client folder exists but nothing is under it.
        ///
        /// WHY THIS EXISTS (2026-09-10, notes/Cleansing_Issue.md) - this is the cumulative-state
        /// answer the minYear fallback needs. It was deciding "this client produced nothing" from
        /// ClientCoverage.Normalized, which counts only what THIS run copied. On an incremental run
        /// almost nothing is copied (the reported run: cacheSkippedFolders=77,592), so 508 of ~600
        /// clients looked empty and the fallback dropped an extra file into each one it could,
        /// EVERY run - 302 placements in one pass, on top of whatever earlier runs had placed.
        /// Every one of the files reported this round (AHTR's stray ".txt", CHS ANESTHESIA's
        /// "...DEFAULT.TXT", Crawford County's second copy, AnMed's BANNER file, ASSOCIATED
        /// PHYSICIANS' 2025_03 file) is a COPIED_MINYEAR_FALLBACK row in that run's own
        /// Normalized_Files_Inventory.xlsx, for a client that already had files on disk.
        ///
        /// Exactly the mistake this file's own history records twice already: a decision about what
        /// EXISTS must be read from the tree, never from one run's activity.
        /// </summary>
        private Dictionary<string, HashSet<string>> ScanNormalizedContent()
        {
            Dictionary<string, HashSet<string>> found =
                new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            // The QUARANTINE tree counts as content too (2026-11-19): a client whose files all wait
            // in quarantine for an SME rename - including a fallback file quarantined for its old
            // date - is not empty, and reading it as empty made the fallback copy a file into it
            // again on every run.
            foreach (string treeRoot in new[] { _organizedRoot, _cfg.QuarantineRoot })
            {
            if (string.IsNullOrWhiteSpace(treeRoot) || !Directory.Exists(treeRoot))
                continue;

            foreach (string systemDir in SafeDirs(treeRoot))
            {
                string system = Path.GetFileName(systemDir);

                foreach (string clientDir in SafeDirs(systemDir))
                {
                    string client = Path.GetFileName(clientDir);
                    string key = CoverageKey(system, client);

                    HashSet<string> enables;

                    if (!found.TryGetValue(key, out enables))
                    {
                        enables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        found[key] = enables;
                    }

                    foreach (string enableDir in SafeDirs(clientDir))
                    {
                        string name = Path.GetFileName(enableDir);

                        if (!HasAnyFileBelow(enableDir))
                            continue;

                        // A year-month folder at this level is the no-enable shape, not an enable
                        // called "2026_01" (same rule as ScanNormalizedTree).
                        enables.Add(IsYearMonthFolder(name) ? "" : name);
                    }
                }
            }
            }

            return found;
        }

        /// <summary>
        /// True when <paramref name="folder"/> contains at least one file at any depth. Lazy - it
        /// stops at the first hit rather than listing the whole subtree.
        /// </summary>
        private static bool HasAnyFileBelow(string folder)
        {
            try
            {
                foreach (string unused in
                    Directory.EnumerateFiles(
                        LongPath.ToLongPathSafe(folder), "*", SearchOption.AllDirectories))
                {
                    return true;
                }
            }
            catch
            {
                // Unreadable is treated as "has content": the fallback's job is to fill a genuine
                // hole, and guessing "empty" here would add a file on the strength of a failure.
                return true;
            }

            return false;
        }

        private static bool IsYearMonthFolder(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length != 7)
                return false;

            if (name[4] != '_')
                return false;

            for (int i = 0; i < name.Length; i++)
            {
                if (i == 4) continue;
                if (!char.IsDigit(name[i])) return false;
            }

            return true;
        }

        private IEnumerable<string> SafeDirs(string path)
        {
            try
            {
                return Directory.EnumerateDirectories(path);
            }
            catch (Exception ex)
            {
                _log.Log("WARNING : could not list '" + path + "' : " + ex.Message);
                return new string[0];
            }
        }

        /// <summary>
        /// Writes the client/enable coverage report: every distinct client and enable in
        /// FILE_LIST.xlsx per source system, whether each was matched, and why not when it was not.
        /// Regenerated on every run.
        ///
        /// "Matched" is decided by the NORMALIZED TREE (see ScanNormalizedTree) so the counts equal
        /// what is actually on disk regardless of how much work this particular run had to do. The
        /// run's own counters are used only to EXPLAIN a gap, never to decide one.
        /// </summary>
        private void WriteClientEnableMatchReport()
        {
            if (_catalog == null)
            {
                _log.Log("Client/enable match report skipped (FILE_LIST.xlsx was not loaded).");
                return;
            }

            string configured =
                (_cfg.ClientEnableMatchReportPath ?? "").Trim();

            if (configured.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                configured.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                _log.Log("Client/enable match report disabled (clientEnableMatchReportPath=" + configured + ").");
                return;
            }

            string path =
                configured.Length == 0
                    ? Path.Combine(_cfg.OutputRoot, "client_enable_match.xlsx")
                    : configured;

            try
            {
                Dictionary<string, HashSet<string>> normalized =
                    ScanNormalizedTree();

                _log.Log("Client/enable report : " + normalized.Count
                         + " client folder(s) found in the normalized tree.");

                List<FileListCatalog.CatalogClient> expected =
                    _catalog.EnumerateClients();

                expected.Sort((a, b) =>
                {
                    int bySystem = string.Compare(a.System, b.System, StringComparison.OrdinalIgnoreCase);
                    return bySystem != 0
                        ? bySystem
                        : string.Compare(a.Client, b.Client, StringComparison.OrdinalIgnoreCase);
                });

                XlsxWriter book = new XlsxWriter();

                XlsxWriter.Sheet detail = book.AddSheet("Detail");
                detail.Headers.AddRange(new[]
                {
                    "Source System", "Client Name", "Client Match", "Enable Name", "Enable Match",
                    "Unmatch Reason", "Normalized Path", "Source Path"
                });

                Dictionary<string, int[]> clientStats =
                    new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, int[]> enableStats =
                    new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, int> reasonTally =
                    new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                foreach (FileListCatalog.CatalogClient client in expected)
                {
                    string safeClient = Classifier.SafeName(client.Client);
                    string key = CoverageKey(client.System, safeClient);

                    HashSet<string> normalizedEnables;
                    bool clientMatched = normalized.TryGetValue(key, out normalizedEnables);

                    ClientCoverage cov;
                    _coverage.TryGetValue(key, out cov);

                    string normalizedPath =
                        clientMatched
                            ? Path.Combine(_organizedRoot, client.System, safeClient)
                            : "";

                    string sourcePath = cov != null ? (cov.SourceFolder ?? "") : "";

                    string clientReason =
                        clientMatched ? "" : ClientReason(cov);

                    if (!clientStats.ContainsKey(client.System))
                        clientStats[client.System] = new int[2];

                    clientStats[client.System][clientMatched ? 0 : 1]++;

                    if (client.Enables.Count == 0)
                    {
                        detail.AddRow(client.System, client.Client, clientMatched ? "Yes" : "No",
                                      "(no enable in FILE_LIST)", clientMatched ? "Yes" : "No",
                                      clientReason, normalizedPath, sourcePath);

                        if (!clientMatched)
                            Bump(reasonTally, clientReason);

                        continue;
                    }

                    foreach (string enable in client.Enables)
                    {
                        string safeEnable = Classifier.SafeName(enable);

                        bool enableMatched =
                            clientMatched && normalizedEnables.Contains(safeEnable);

                        if (!enableStats.ContainsKey(client.System))
                            enableStats[client.System] = new int[2];

                        enableStats[client.System][enableMatched ? 0 : 1]++;

                        string reason;

                        if (enableMatched)
                        {
                            reason = "";
                        }
                        else if (!clientMatched)
                        {
                            reason = clientReason;
                        }
                        else
                        {
                            reason = EnableReason(cov);
                        }

                        detail.AddRow(client.System, client.Client, clientMatched ? "Yes" : "No",
                                      enable, enableMatched ? "Yes" : "No", reason,
                                      enableMatched
                                          ? Path.Combine(normalizedPath, safeEnable)
                                          : normalizedPath,
                                      sourcePath);

                        if (!enableMatched)
                            Bump(reasonTally, reason);
                    }
                }

                AddSummarySheet(book, "Client Summary", "Clients", clientStats);
                AddSummarySheet(book, "Enable Summary", "Enables", enableStats);

                XlsxWriter.Sheet reasons = book.AddSheet("Unmatch Reasons");
                reasons.Headers.AddRange(new[] { "Reason", "Rows" });

                List<KeyValuePair<string, int>> ordered =
                    new List<KeyValuePair<string, int>>(reasonTally);

                ordered.Sort((a, b) => b.Value.CompareTo(a.Value));

                foreach (KeyValuePair<string, int> pair in ordered)
                {
                    reasons.AddRow(pair.Key, pair.Value);
                }

                book.Save(path);

                int cOk = 0, cBad = 0, eOk = 0, eBad = 0;
                foreach (int[] v in clientStats.Values) { cOk += v[0]; cBad += v[1]; }
                foreach (int[] v in enableStats.Values) { eOk += v[0]; eBad += v[1]; }

                _log.Log("");
                _log.Log("CLIENT/ENABLE MATCH REPORT : clients matched " + cOk + " / " + (cOk + cBad)
                         + ", enables matched " + eOk + " / " + (eOk + eBad));
                _log.Log("   " + path);
            }
            catch (Exception ex)
            {
                _log.Log("WARNING : could not write the client/enable match report : " + ex.Message);
            }
        }

        private sealed class FallbackCandidate
        {
            public string Path;
            public FileInfo File;
            public string[] DirSegs;
            public string Enable;
            public string ClientCode;
            public string ResolvedClient;
            public int Year;
            public int Month;

            /// <summary>Its extension is the one this pattern row declares (or an equivalent).</summary>
            public bool RowExtension;

            /// <summary>It matches the row's pattern STRUCTURALLY, not just by fuzzy score.</summary>
            public bool ExactMatch;

            /// <summary>Fuzzy score, 0-100.</summary>
            public double Score;
        }

        /// <summary>
        /// &gt;0 when <paramref name="a"/> is the better file to represent its enable, &lt;0 when worse.
        ///
        /// Added 2026-09-10 (notes/Cleansing_Issue.md). The fallback used to rank on the year/month
        /// alone and break ties by whichever file the directory listing happened to reach first,
        /// with no regard for how well the file fits the pattern row or whether it even carries the
        /// extension the row names. That is how AHTR - whose one row is "CMRE_AHTR_YYYMMDD.cnb" -
        /// was represented by "AHTR 020424.txt": alphabetically first among two files dated the same
        /// month, one of which was the real ".cnb".
        ///
        /// Order: the row's own extension, then an exact structural match, then the higher fuzzy
        /// score, then the latest year/month, then the name (so the choice is reproducible).
        /// </summary>
        private static int CompareFallbackCandidates(FallbackCandidate a, FallbackCandidate b)
        {
            if (a.RowExtension != b.RowExtension)
                return a.RowExtension ? 1 : -1;

            if (a.ExactMatch != b.ExactMatch)
                return a.ExactMatch ? 1 : -1;

            if (Math.Abs(a.Score - b.Score) > 0.0001)
                return a.Score > b.Score ? 1 : -1;

            if (a.Year != b.Year)
                return a.Year > b.Year ? 1 : -1;

            if (a.Month != b.Month)
                return a.Month > b.Month ? 1 : -1;

            return -string.Compare(
                a.File.Name, b.File.Name, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// LAST-RESORT pass, added 2026-08-29 (notes/Dup_File_Handling.md): for a client that
        /// produced NOTHING because none of its data falls inside the minYear window, place exactly
        /// ONE file per enable, taken from the latest year/month that client actually has.
        ///
        /// The point is that a client or enable folder should never be missing merely because the
        /// client has not sent anything recently - "we don't lose creating client or enable due to
        /// file is not present for the yearMonth check fail". The file keeps its OWN real bucket
        /// (a November 2025 file lands in 2025_11), so nothing is relabelled as current - which is
        /// what the 2026-08-09 round established must never happen.
        ///
        /// Deliberately restricted to clients with ZERO normalized files. Applying it per-enable to
        /// a client that DID normalize would re-admit files the strict recency cutoff excluded on
        /// purpose, which is a different rule and was not what was asked for.
        ///
        /// "ZERO normalized files" is read from the NORMALIZED TREE (ScanNormalizedContent), not
        /// from this run's counters - see that method for the reported damage the counter version
        /// caused (2026-09-10, notes/Cleansing_Issue.md).
        /// </summary>
        private void PlaceLatestForEmptyClients(InventoryWriter inv, Counts c)
        {
            if (!_cfg.MinYearFallbackEnabled || _catalog == null || _cfg.MinYear <= 0)
                return;

            // What is ALREADY in the normalized tree, from this run and every run before it. A
            // client or enable that already has files is not a hole this pass has any business
            // filling, however little work this particular run did for it.
            Dictionary<string, HashSet<string>> onDisk =
                ScanNormalizedContent();

            List<ClientCoverage> empty = new List<ClientCoverage>();

            int alreadyPresent = 0;

            foreach (ClientCoverage cov in _coverage.Values)
            {
                if (cov.Normalized != 0 || string.IsNullOrEmpty(cov.ClientRoot))
                    continue;

                HashSet<string> existing;

                if (onDisk.TryGetValue(
                        CoverageKey(cov.System, Classifier.SafeName(cov.Client)),
                        out existing) &&
                    existing.Count > 0)
                {
                    alreadyPresent++;
                    continue;
                }

                // A client switched off by skipFolderNames must STAY off. The per-file check below
                // rebuilds path segments from the client root downwards, so a marker sitting ABOVE
                // the client - which is exactly where the real one is
                // ("...\FCS\HRA_CUBS\_no longer loading\Mercy_New_Hampton\...") - would be invisible
                // to it. Caught by testing this pass rather than by reading it.
                //
                // Only when EVERY path to the client is excluded, though: a skipped SECOND copy of a
                // client (a _HRA_CUBS_TESTING or TEST tree) must not switch off the live one
                // (2026-09-01, notes/Issues_Encountered.md - this blocked 39 clients).
                if (cov.SkippedByFolderName != null && cov.UnskippedFolders == 0)
                {
                    _log.Log(
                        "MINYEAR FALLBACK : skipping '" + cov.Client
                        + "' - excluded by skipFolderNames entry \"" + cov.SkippedByFolderName + "\".");

                    continue;
                }

                empty.Add(cov);
            }

            if (alreadyPresent > 0)
            {
                _log.Log("MINYEAR FALLBACK : " + alreadyPresent
                         + " client(s) did no work this run but already have files in the "
                         + "normalized tree - left alone.");
            }

            if (empty.Count == 0)
                return;

            _log.Log("MINYEAR FALLBACK : " + empty.Count
                     + " client(s) have nothing in the normalized tree - looking for their latest "
                     + "available file.");

            int placed = 0;

            foreach (ClientCoverage cov in empty)
            {
                try
                {
                    // enable -> best candidate so far
                    Dictionary<string, FallbackCandidate> bestByEnable =
                        new Dictionary<string, FallbackCandidate>(StringComparer.OrdinalIgnoreCase);

                    CollectFallbackCandidates(cov, cov.ClientRoot, bestByEnable, 0);

                    foreach (FallbackCandidate best in bestByEnable.Values)
                    {
                        if (CopyFallbackCandidate(cov, best, inv, c))
                            placed++;
                    }
                }
                catch (Exception ex)
                {
                    _log.Log("MINYEAR FALLBACK : " + cov.Client + " : " + ex.Message);
                }
            }

            _log.Log("MINYEAR FALLBACK : placed " + placed + " file(s).");
        }

        /// <summary>
        /// The minYear fallback for an ENABLE whose in-window files only match by condition
        /// (2026-11-19, Config.MinYearFallbackForWeakEnables).
        ///
        /// Reported: AHPortland's ADVPORRC (pattern "ahpl_cmre_withdrawal_yyyymmdd.txt") held only
        /// "AH PORT 050226 WD.TXT", placed at 33% because its name contains "WD", while the share
        /// has "ahpl_cmre_withdrawal_20240129.txt" - an exact match - under PROCESSED\2024. MBMS's
        /// MBMSNB (pattern "IHS-MMYY-COLLECT.txt") held only SDI files (32-50%), while the share has
        /// "IHS-0625-COLLECT.csv" (100%) under PROCESSED\2025. "If you can only match with
        /// condition basis within minYear, but outside minYear you can find it approximately or
        /// accurately, normalize that one file like we currently do."
        ///
        /// For each enable that holds condition-only in-window files and NO accurate file at all
        /// (in-window or older, normalized tree or quarantine), the client's share is searched for
        /// the latest file from before minYear that matches the enable ACCURATELY - exact, or at/above
        /// fileEnableMatchThresholdPercent - and that one file is placed in its own real year_month,
        /// exactly like the minYear fallback. The enable is recorded in weak-enable-fallback.txt, so:
        /// the reconciler removes the condition-only files (only while nobody has acted on their rows)
        /// - Program runs it for these clients at the end of this same run - and the scan stops placing
        /// new condition-only files into the enable.
        ///
        /// An enable with no accurate older file on the share is left exactly as it is.
        /// </summary>
        private void PlaceOlderMatchesForWeakEnables(InventoryWriter inv, Counts c)
        {
            if (_weakEnables == null)
                return;

            Dictionary<string, string[]> targets =
                new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

            foreach (KeyValuePair<string, string[]> kv in PlacementReconciler.WeakEnableCandidates)
                targets[kv.Key] = kv.Value;

            foreach (KeyValuePair<string, string[]> kv in _weakPlacedEnables)
                targets[kv.Key] = kv.Value;

            // The share folder of each client, from this scan's walk (keyed by the client's FOLDER name).
            Dictionary<string, ClientCoverage> covByFolder =
                new Dictionary<string, ClientCoverage>(StringComparer.OrdinalIgnoreCase);

            foreach (ClientCoverage cov in _coverage.Values)
            {
                if (string.IsNullOrEmpty(cov.ClientRoot))
                    continue;

                string key = PlacementConfidence.ClientKey(cov.System, Classifier.SafeName(cov.Client));

                if (!covByFolder.ContainsKey(key))
                    covByFolder[key] = cov;
            }

            // Fresh: this scan has changed the tree since anything else looked at it.
            EnableTreeSurvey survey = new EnableTreeSurvey(_cfg, _catalog);

            double threshold = _cfg.FileEnableMatchThresholdPercent;

            int placed = 0, listed = 0, noOlder = 0, sameFeed = 0, notListed = 0, siblingFixed = 0;
            bool recorded = false;

            // One row per enable that holds ONLY condition-matched in-window files - whether or not
            // it is listed - so the team can review them (see Config.MinYearFallbackForWeakEnables).
            System.Text.StringBuilder report = new System.Text.StringBuilder();
            report.AppendLine("System,Client,Enable,ConditionOnlyFiles,BestScorePercent,ExampleFiles,Listed,Outcome,AccurateOlderFile");

            foreach (string[] t in targets.Values
                                          .OrderBy(x => x[0], StringComparer.OrdinalIgnoreCase)
                                          .ThenBy(x => x[1], StringComparer.OrdinalIgnoreCase)
                                          .ThenBy(x => x[2], StringComparer.OrdinalIgnoreCase))
            {
                string system = t[0], client = t[1], enable = t[2];

                // This pass places a file from BEFORE minYear. A client whose FILE_LIST patterns
                // changed forward-only keeps its earlier months as they are, so it is not given an
                // older file under the new patterns (2026-12-15, patternChangeForwardOnly).
                if (_catalog != null && _catalog.HasPatternChange(system, client))
                {
                    _log.Log("WEAK ENABLE : " + system + " / " + client + " / " + enable
                             + " - its FILE_LIST patterns changed forward-only; no older file is placed.");
                    continue;
                }

                try
                {
                    EnableTreeSurvey.Stats s = survey.Get(system, client, enable);

                    // The condition-only files are gone.
                    if (s.InWindowWeak.Count == 0)
                        continue;

                    // An accurate in-window file already holds the enable: the condition-only files
                    // of a different feed on its rows go in this run's closing reconcile
                    // (2026-11-24, Config.ConditionOnlyFileCleanup).
                    if (s.InWindowConfident)
                    {
                        if (_cfg.ConditionOnlyFileCleanup)
                        {
                            foreach (string w in s.InWindowWeak)
                            {
                                EnableResolution wr =
                                    PlacementReconciler.Resolve(_catalog, new[] { client }, system, w);

                                string sib;

                                if (WeakEnableRules.IsSupersededBySibling(
                                        _cfg, survey, system, client, enable, wr, w, out sib))
                                {
                                    QueueWeakFixClient(system, client);
                                    siblingFixed++;
                                    break;
                                }
                            }
                        }

                        continue;
                    }

                    bool inScope = _cfg.WeakEnableInScope(system, client, enable);

                    double bestScore = 0;

                    foreach (string w in s.InWindowWeak)
                    {
                        EnableResolution wr =
                            PlacementReconciler.Resolve(_catalog, new[] { client }, system, w);

                        if (wr != null && !wr.NoPatternMatch && wr.Score > bestScore)
                            bestScore = wr.Score;
                    }

                    string examples =
                        string.Join(" | ", s.InWindowWeak.Take(3).Select(Path.GetFileName))
                        + (s.InWindowWeak.Count > 3 ? " (+" + (s.InWindowWeak.Count - 3) + " more)" : "");

                    string outcome;
                    string reference = "";

                    WeakEnableRegistry.Entry existing;

                    if (!inScope)
                    {
                        notListed++;
                        outcome = "Not listed in minYearFallbackForWeakEnables - left as it is";
                    }
                    else if (_weakEnables.TryGetActive(system, client, enable, out existing))
                    {
                        listed++;
                        reference = existing.FileName;
                        outcome = "Already replaced earlier - files of a different feed are removed / not placed";
                    }
                    else
                    {
                        listed++;

                        // The reference: an accurate older file the tree already holds (an earlier
                        // fallback), else the latest one on the share.
                        string treeFile = s.OldConfidentFiles.FirstOrDefault();
                        FallbackCandidate pick = null;

                        if (treeFile == null)
                        {
                            ClientCoverage cov;

                            if (covByFolder.TryGetValue(PlacementConfidence.ClientKey(system, client), out cov) &&
                                !(cov.SkippedByFolderName != null && cov.UnskippedFolders == 0))
                            {
                                Dictionary<string, FallbackCandidate> bestByEnable =
                                    new Dictionary<string, FallbackCandidate>(StringComparer.OrdinalIgnoreCase);

                                CollectFallbackCandidates(
                                    cov, cov.ClientRoot, bestByEnable, 0,
                                    cand => cand.Year > 0 &&
                                            cand.Year < _cfg.MinYear &&
                                            (cand.ExactMatch || cand.Score >= threshold - 0.0001) &&
                                            PlacementConfidence.SameEnable(cand.Enable, enable) &&
                                            SameClientName(Classifier.SafeName(cand.ResolvedClient), client));

                                pick = bestByEnable.Values.FirstOrDefault();

                                if (pick == null)
                                {
                                    noOlder++;
                                    outcome = "Listed, but the share has no accurate file for this enable from before " + _cfg.MinYear + " - left as it is";
                                    goto Report;
                                }
                            }
                            else
                            {
                                noOlder++;
                                outcome = "Listed, but the client's folder on the share was not walked this run - left as it is";
                                goto Report;
                            }
                        }

                        reference = treeFile != null ? Path.GetFileName(treeFile) : pick.File.Name;

                        // Same feed with drifted naming: the enable is fed correctly, leave it.
                        string sameAs =
                            s.InWindowWeak.FirstOrDefault(w => WeakEnableRules.IsSameFeed(reference, w));

                        if (sameAs != null)
                        {
                            sameFeed++;
                            outcome = "Listed, but '" + Path.GetFileName(sameAs) + "' looks like the same feed as the accurate older file - left as it is";
                            goto Report;
                        }

                        if (_cfg.DryRun)
                        {
                            outcome = "DRY RUN - would place the accurate older file";
                            goto Report;
                        }

                        string placedPath = treeFile;

                        if (pick != null)
                        {
                            string ym =
                                string.Format(
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    "{0:D4}_{1:D2}", pick.Year, pick.Month);

                            placedPath =
                                Path.Combine(
                                    _organizedRoot, system, Classifier.SafeName(pick.ResolvedClient),
                                    Classifier.SafeName(pick.Enable), ym, pick.File.Name);

                            ClientCoverage cov = covByFolder[PlacementConfidence.ClientKey(system, client)];

                            bool copied = CopyFallbackCandidate(cov, pick, inv, c, true);

                            if (!copied && !File.Exists(LongPath.ToLongPathSafe(placedPath)))
                            {
                                outcome = "Listed, but copying the accurate older file failed (see the log) - retried next run";
                                goto Report;
                            }

                            placed++;
                        }

                        _weakEnables.Record(new WeakEnableRegistry.Entry
                        {
                            System = system,
                            Client = client,
                            Enable = enable,
                            FileName = reference,
                            SourcePath = pick != null ? pick.Path : "",
                            PlacedPath = placedPath
                        });

                        recorded = true;

                        QueueWeakFixClient(system, client);

                        outcome = pick != null
                            ? "Replaced - placed the accurate older file; the condition-only files are removed"
                            : "Replaced - the accurate older file was already in the tree; the condition-only files are removed";

                        _log.Log(
                            "WEAK MATCH FALLBACK : '" + client + "' / '" + enable + "' held only "
                            + "condition-matched files (" + examples + ") - "
                            + (pick != null
                                ? "placed the latest accurate older file '" + reference + "'"
                                : "kept its accurate older file '" + reference + "'")
                            + " instead. The condition-matched files are removed by the reconcile step.");
                    }

                Report:
                    report.Append(Csv(system)).Append(',')
                          .Append(Csv(client)).Append(',')
                          .Append(Csv(enable)).Append(',')
                          .Append(s.InWindowWeak.Count).Append(',')
                          .Append(bestScore.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                          .Append(Csv(examples)).Append(',')
                          .Append(inScope ? "Yes" : "No").Append(',')
                          .Append(Csv(outcome)).Append(',')
                          .Append(Csv(reference)).AppendLine();
                }
                catch (Exception ex)
                {
                    _log.Log("WEAK MATCH FALLBACK : " + client + " / " + enable + " : " + ex.Message);
                }
            }

            if (recorded)
                _weakEnables.Save();

            string reportPath =
                Path.Combine(PlacementReconciler.ReportFolder(_cfg), "weak_enable_candidates.csv");

            try
            {
                File.WriteAllText(reportPath, report.ToString(), new System.Text.UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                _log.Log("WARNING : could not write " + reportPath + " : " + ex.Message);
            }

            _log.Log("");
            _log.Log(
                "WEAK MATCH FALLBACK : " + (notListed + listed) + " enable(s) hold only condition-matched "
                + "in-window files (" + reportPath + "). Listed in minYearFallbackForWeakEnables: "
                + listed + " - replaced this run: " + placed + " placed, "
                + noOlder + " with no accurate older file, " + sameFeed
                + " left because the files are the same feed as the older file; " + siblingFixed
                + " enable(s) whose accurate 2026 file supersedes condition-only files.");
        }

        private void QueueWeakFixClient(string system, string client)
        {
            lock (_weakFixedClients)
            {
                string ck = PlacementConfidence.ClientKey(system, client);

                if (!_weakFixedClients.Contains(ck, StringComparer.OrdinalIgnoreCase))
                    _weakFixedClients.Add(ck);
            }
        }

        private static string Csv(string value)
        {
            value = value ?? "";

            return value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0
                ? value
                : "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        private void CollectFallbackCandidates(
            ClientCoverage cov,
            string dir,
            Dictionary<string, FallbackCandidate> bestByEnable,
            int depth,
            Func<FallbackCandidate, bool> accept = null)
        {
            if (depth > 12)
                return;

            List<string> subs = new List<string>();
            List<string> files = new List<string>();

            // Listed through the long-path form, but kept in the PLAIN form (2026-11-19): every path
            // below is cut by cov.ClientRoot.Length, and a "\\?\" (or "\\?\UNC\") prefix shifted
            // that cut by 4-6 characters - the tail of the client folder's own name ("land" of
            // AHPortland) became an extra folder segment, which a skipFolderNames entry such as
            // "HOLD" or "TEST" could match, and the prefixed path reached inventory.csv as the
            // source path, where nothing else could match it.
            try
            {
                subs.AddRange(
                    Directory.EnumerateDirectories(LongPath.ToLongPathSafe(dir))
                             .Select(LongPath.FromLongPath));
            }
            catch { }

            try
            {
                files.AddRange(
                    Directory.EnumerateFiles(LongPath.ToLongPathSafe(dir))
                             .Select(LongPath.FromLongPath));
            }
            catch { }

            foreach (string path in files)
            {
                try
                {
                    string name = Path.GetFileName(path);

                    string rel =
                        path.Length > cov.ClientRoot.Length
                            ? path.Substring(cov.ClientRoot.Length).TrimStart('\\', '/')
                            : name;

                    // dirSegs must be relative to the SOURCE ROOT for the classifier, so rebuild
                    // them from the client root's own segments plus whatever is below it.
                    string[] belowClient =
                        rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

                    // The client root's REAL path when the walk recorded it (2026-10-14), so a client
                    // resolved from its workbook processing path - and a folder shared by several
                    // clients - resolves here exactly as it does in the main scan. The canonical
                    // name alone is the pre-existing fallback.
                    List<string> segs =
                        cov.ClientRootSegs != null && cov.ClientRootSegs.Length > 0
                            ? new List<string>(cov.ClientRootSegs)
                            : new List<string> { cov.Client };

                    for (int i = 0; i + 1 < belowClient.Length; i++)
                        segs.Add(belowClient[i]);

                    string[] dirSegs = segs.ToArray();

                    // Every gate EXCEPT the recency window - this pass exists precisely because the
                    // recency window rejected everything.
                    if (_classifier.ShouldSkip(dirSegs)) continue;
                    if (!_classifier.IsIncluded(dirSegs)) continue;

                    // Same two workbook-wins-over-config overrides ProcessFile applies, so this
                    // pass cannot reject a file the main scan would have kept. Without the
                    // extension override here, CHILDRENS' HOSPITAL LOS ANGELES stayed unnormalized
                    // even after its "CMR1.XXX" wildcard row was fixed: its real file is
                    // "CMR1.102", and ".102" is not in dataExtensions (2026-09-01).
                    FileListCatalog fileCatalog =
                        CatalogForPath(dirSegs, path);

                    bool confident =
                        fileCatalog.HasConfidentPatternMatch(dirSegs, cov.System, name);

                    // excludeFilePatterns is absolute here too - see ProcessFile.
                    if (_classifier.IsExcludedByFilePattern(name)) continue;

                    if (!_classifier.IsAllowedExtension(name) && !confident) continue;
                    if (_classifier.IsExcluded(name) && !confident) continue;

                    EnableResolution r =
                        fileCatalog.PreviewEnable(dirSegs, cov.System, name);

                    // Nothing matched by NAME - so this file is not this client's to place, and this
                    // pass says nothing about it.
                    //
                    // There used to be an EXTENSION-ONLY rescue here (FindRowAcceptingExtension),
                    // added 2026-09-01 for ELECTRA HOSPITAL DISTRICT-MO0141. It has been REMOVED
                    // (2026-09-10, notes/Cleansing_Issue.md): matching on nothing but the extension
                    // means any .txt in a client's tree can represent any .txt row, and that is
                    // exactly what happened - "BANNER_NG_BD_RECON_20260203.txt", a Banner NextGen
                    // file sitting misfiled under "...\HRA_CUBS\AnMed_PB_AEN\Processed\020426 - INV\",
                    // was placed into AnMed's AMPBNB, whose row is
                    // "Avadyne_initialout_PB_AEN_YYYYMMDD.TXT" - not one shared token, reported as
                    // "not even a near close match".
                    //
                    // Electra does not need it: its row is "PC COLLECTION LIST MMDDYY.csv" and its
                    // file "PC Collections List 01.07.2026.xlsm" scores ~0.97 on the name alone
                    // (COLLECTION/COLLECTIONS is credited as a prefix since 2026-08-29), so it
                    // resolves normally. The rescue was written for a scoring gap that had already
                    // been closed elsewhere.
                    if (r == null || r.Entry == null || r.NoPatternMatch)
                        continue;

                    if (PatternMatcher.IsBlankOrNotApplicable(r.Entry.Enable))
                        continue;

                    // A folder shared by several clients is walked once per client (see
                    // TallySeenFolder). Each pass only fills its OWN client's gap - candidates are
                    // keyed by enable NAME, and Banner MS4 AZ/PA/WR all call their enable
                    // "BANMS4NB", so a PA file could otherwise win AZ's slot and be refused because
                    // PA already has data, leaving AZ with nothing.
                    if (!string.IsNullOrWhiteSpace(r.ResolvedClientFolder) &&
                        !SameClientName(r.ResolvedClientFolder, cov.Client))
                    {
                        continue;
                    }

                    FileInfo fi;
                    try { fi = new FileInfo(LongPath.ToLongPathSafe(path)); }
                    catch { continue; }

                    // Never fill a client's gap with an empty file (2026-11-05, Config.SkipEmptyFiles).
                    try
                    {
                        if (_cfg.SkipEmptyFiles && fi.Length == 0)
                            continue;
                    }
                    catch { continue; }

                    int year, month;
                    _classifier.ResolveEffectiveDate(dirSegs, name, fi.LastWriteTime,
                                                     out year, out month);

                    string enable = r.Entry.Enable.Trim();

                    FallbackCandidate candidate =
                        new FallbackCandidate
                        {
                            Path = path,
                            File = fi,
                            DirSegs = dirSegs,
                            Enable = enable,
                            ClientCode = r.Entry.ClientCode,
                            ResolvedClient =
                                string.IsNullOrWhiteSpace(r.ResolvedClientFolder)
                                    ? cov.Client
                                    : r.ResolvedClientFolder,
                            Year = year,
                            Month = month,

                            // The three signals the old "latest month, first one listed" tie-break
                            // ignored - see CompareFallbackCandidates.
                            RowExtension =
                                PatternMatcher.RowAcceptsExtensionFor(r.Entry, name) &&
                                !string.IsNullOrEmpty(r.Entry.LiteralExtension),
                            ExactMatch = r.IsExactMatch,
                            Score = r.Score
                        };

                    // Only the files the caller asked for (2026-11-19: the weak-enable pass wants
                    // accurate files from before minYear only).
                    if (accept != null && !accept(candidate))
                        continue;

                    FallbackCandidate existing;

                    if (bestByEnable.TryGetValue(enable, out existing) &&
                        CompareFallbackCandidates(candidate, existing) <= 0)
                    {
                        continue;
                    }

                    bestByEnable[enable] = candidate;
                }
                catch
                {
                    // one bad file must never abort the pass
                }
            }

            foreach (string sub in subs)
            {
                try
                {
                    string leaf = Path.GetFileName(sub.TrimEnd('\\', '/'));

                    if (_classifier.ShouldSkip(new[] { leaf }))
                        continue;

                    CollectFallbackCandidates(cov, sub, bestByEnable, depth + 1, accept);
                }
                catch { }
            }
        }

        // Case- and whitespace-insensitive, the same folding the catalog's client keys use - the
        // workbook spells one client more than one way (e.g. "Prime Meditech" / "PRIME MEDITECH").
        private static bool SameClientName(string a, string b)
        {
            return string.Equals(
                System.Text.RegularExpressions.Regex.Replace(a ?? "", "\\s+", " ").Trim(),
                System.Text.RegularExpressions.Regex.Replace(b ?? "", "\\s+", " ").Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        private bool CopyFallbackCandidate(
            ClientCoverage cov,
            FallbackCandidate best,
            InventoryWriter inv,
            Counts c,
            bool replacingWeakFiles = false)
        {
            string client =
                Classifier.SafeName(best.ResolvedClient);

            string ym =
                string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "{0:D4}_{1:D2}", best.Year, best.Month);

            string enableDir =
                Path.Combine(_organizedRoot, cov.System, client, Classifier.SafeName(best.Enable));

            string destDir =
                Path.Combine(enableDir, ym);

            string destPath =
                Path.Combine(destDir, best.File.Name);

            // Second, per-ENABLE guard on cumulative state. The client-level check in
            // PlaceLatestForEmptyClients uses the client folder NAME, and one source folder can
            // resolve to a DIFFERENT workbook client than the one being walked (see
            // EnableResolution.ResolvedClientFolder / MatchClientKeysAll), so the enable this file
            // is actually about may already be populated even when the walked client is not. This
            // pass exists to fill a hole; where there is no hole it must place nothing.
            //
            // Quarantine counts too (2026-11-19): a fallback file is usually from before the date
            // validation window, so Inventory quarantines it - and the enable is not a hole just
            // because its file now waits in quarantine for an SME rename. Without this, every run
            // copied the same file into organized again.
            //
            // Skipped for the weak-enable pass, which by definition replaces files that ARE there.
            if (!replacingWeakFiles)
            {
                if (Directory.Exists(LongPath.ToLongPathSafe(enableDir)) &&
                    HasAnyFileBelow(enableDir))
                {
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(_cfg.QuarantineRoot))
                {
                    string quarantineEnableDir =
                        Path.Combine(_cfg.QuarantineRoot, cov.System, client,
                                     Classifier.SafeName(best.Enable));

                    if (Directory.Exists(LongPath.ToLongPathSafe(quarantineEnableDir)) &&
                        HasAnyFileBelow(quarantineEnableDir))
                    {
                        return false;
                    }
                }
            }

            if (_cfg.DryRun)
            {
                _log.Log("MINYEAR FALLBACK : WOULD place '" + best.File.Name + "' -> " + destPath);
                return false;
            }

            // An archive: its files are placed, never the archive (2026-12-15).
            if (IsArchiveFile(best.File.Name))
            {
                ArchivePlacement ap = PlaceArchiveMembers(
                    best.Path, best.File, new string[0], cov.System, client, best.Enable, best.ClientCode,
                    "INPUT_MAYBE", ym, inv, "COPIED_MINYEAR_FALLBACK");

                if (ap.Status != ArchiveStatus.Ok || ap.Placed == 0)
                    return false;

                _log.Log("MINYEAR FALLBACK : placed " + ap.Placed + " file(s) from archive '" + best.File.Name + "' (" + ym + ") into enable '" + best.Enable + "'.");
                c.IncrementCopied();
                return true;
            }

            try
            {
                lock (GetDestinationLock(destPath))
                {
                    if (File.Exists(LongPath.ToLongPathSafe(destPath)))
                        return false;

                    Directory.CreateDirectory(LongPath.ToLongPathSafe(destDir));
                    CopyIntoTree(best.Path, destPath, cov.System, client, best.Enable, null);
                }
            }
            catch (Exception ex)
            {
                _log.Log("MINYEAR FALLBACK : could not place '" + best.Path + "' : " + ex.Message);
                return false;
            }

            if (!replacingWeakFiles)
            {
                _log.Log(
                    string.Format(
                        "MINYEAR FALLBACK : '{0}' has no data inside the {1} window - placed its latest "
                        + "file '{2}' ({3}) into enable '{4}'.",
                        cov.Client, _cfg.MinYear, best.File.Name, ym, best.Enable));
            }

            TallyFile(cov.System, client, "COPIED_MINYEAR_FALLBACK", best.Enable, best.Path);

            inv.WriteRow(cov.System, client, best.Enable, best.ClientCode, best.File, best.Path,
                         "INPUT_MAYBE", "COPIED_MINYEAR_FALLBACK", null, destPath);

            c.IncrementCopied();
            return true;
        }

        /// <summary>
        /// Why a client has NO folder in the normalized tree. Ordered most-specific first, and every
        /// branch reflects something the scan actually observed - never a guess.
        /// </summary>
        private string ClientReason(ClientCoverage cov)
        {
            if (cov == null || cov.SourceFolder == null)
            {
                return "Client folder not found under the source root "
                     + "(no exact match, and none within the fuzzy threshold).";
            }

            // Configuration deliberately excludes this client's tree - always the most specific and
            // most actionable answer, so it is checked first. Only counts when EVERY path to the
            // client is excluded; a skipped second copy of a live client is not a reason.
            if (cov.SkippedByFolderName != null && cov.UnskippedFolders == 0)
            {
                return "Client folder found, but its path contains the configured skipFolderNames "
                     + "entry \"" + cov.SkippedByFolderName + "\", so nothing under it is read. "
                     + "Remove that entry from skipFolderNames if this client should be processed.";
            }

            // The file is genuinely this client's - only its extension stops it.
            if (cov.ExtensionButMatched > 0)
            {
                return "File name matched this client's file pattern, but its extension is not "
                     + "listed in dataExtensions, so it was not picked up. Add the extension to "
                     + "dataExtensions if these files should be processed.";
            }

            if (cov.NotBestMatch > 0)
            {
                return "Files found, but each lost its file pattern to a better-matching file.";
            }

            if (cov.NoEnablePattern > 0)
            {
                return "Files found for this client, but none matched any of its enable file patterns.";
            }

            if (cov.Old > 0)
            {
                return "Files found, but all fall outside the " + _cfg.MinYear + " recency window.";
            }

            if (cov.Excluded > 0)
            {
                return "All files were excluded by the output-marker / exclude-pattern rules.";
            }

            if (cov.Extension > 0)
            {
                return "All files were excluded because their extension is not a configured data extension.";
            }

            // Only claim "ALL its dated folders are older than MinYear" when the walk found no
            // in-window folder for this client. PrunedOldFolders counts folders that WERE pruned,
            // which says nothing about whether an in-window one also exists - and because it is
            // usually the only counter that increments for a client whose files were all skipped
            // for some other reason, it won by default and gave a confidently wrong answer.
            //
            // Reported 2026-09-03 (notes/Missing_Client.md): PHYSICIANS CHOICE and GREAT LAKES
            // ENERGY were both reported this way while plainly having "PROCESSED\2026\" folders on
            // the share. That reason sent the investigation in the wrong direction, which is worse
            // than admitting the run cannot tell.
            if (cov.PrunedOldFolders > 0)
            {
                return "Client folder found on the source root. "
                       + cov.PrunedOldFolders + " dated folder(s) were pruned as older than "
                       + _cfg.MinYear
                       + ", and no in-window file was examined this run - which can ALSO mean its "
                       + "current folders were skipped as unchanged from the scan cache. Check the "
                       + "share before concluding it has no recent data.";
            }

            // Reached when the folder exists but this run recorded no per-file outcome for it -
            // normal on an incremental run, where unchanged folders are cache-skipped and their
            // files are never examined. Saying "contains no files" would overclaim: we did not
            // look. What IS certain is that nothing has ever normalized for this client, so state
            // exactly that.
            return "Client folder found on the source root, but no file has matched "
                 + "any of its enable file patterns.";
        }

        /// <summary>
        /// Why one enable of an otherwise-normalized client has no folder. The client itself
        /// matched, so the explanation is necessarily about this enable's own pattern.
        /// </summary>
        private string EnableReason(ClientCoverage cov)
        {
            if (cov != null && cov.NotBestMatch > 0)
            {
                return "No file matched this enable's file pattern "
                     + "(some files lost their pattern to a better-matching file).";
            }

            return "No file has matched this enable's file pattern.";
        }

        private static void Bump(Dictionary<string, int> tally, string key)
        {
            if (string.IsNullOrEmpty(key))
                return;

            int current;
            tally.TryGetValue(key, out current);
            tally[key] = current + 1;
        }

        /// <summary>
        /// The most accurate explanation this run supports for a client that normalized nothing,
        /// most specific first. Each branch corresponds to a decision the scan actually made.
        /// </summary>
        private string ClientReason(ClientCoverage cov, bool matched)
        {
            if (matched)
                return "";

            if (cov == null)
            {
                return "Client folder not found under the source root "
                     + "(no exact match, and none within the fuzzy threshold).";
            }

            if (cov.PrunedOldFolders > 0 &&
                cov.NoEnablePattern == 0 && cov.NotBestMatch == 0 &&
                cov.Excluded == 0 && cov.Extension == 0)
            {
                return "Client folder found, but all its dated folders are older than "
                     + _cfg.MinYear + " - no data within the recency window.";
            }

            if (cov.Old > 0 && cov.NoEnablePattern == 0 && cov.NotBestMatch == 0)
            {
                return "Files found, but all fall outside the " + _cfg.MinYear + " recency window.";
            }

            if (cov.NotBestMatch > 0)
            {
                return "Files matched, but a better-fitting file was selected for the same pattern row.";
            }

            if (cov.NoEnablePattern > 0)
            {
                return "Files found for this client, but none matched any of its enable file patterns.";
            }

            if (cov.Excluded > 0)
            {
                return "All files were excluded by the output-marker / exclude-pattern rules.";
            }

            if (cov.Extension > 0)
            {
                return "All files were excluded because their extension is not a configured data extension.";
            }

            if (cov.PrunedOldFolders > 0)
            {
                return "Client folder found, but all its dated folders are older than "
                     + _cfg.MinYear + " - no data within the recency window.";
            }

            return "Client folder found, but it contains no files to process.";
        }

        private static void AddSummarySheet(
            XlsxWriter book,
            string sheetName,
            string label,
            Dictionary<string, int[]> stats)
        {
            XlsxWriter.Sheet sheet = book.AddSheet(sheetName);

            sheet.Headers.AddRange(new[]
            {
                "Source System", "Total " + label, "Matched", "Not Matched", "Match %"
            });

            List<string> systems = new List<string>(stats.Keys);
            systems.Sort(StringComparer.OrdinalIgnoreCase);

            int totalOk = 0, totalBad = 0;

            foreach (string system in systems)
            {
                int ok = stats[system][0];
                int bad = stats[system][1];
                int total = ok + bad;

                totalOk += ok;
                totalBad += bad;

                sheet.AddRow(system, total, ok, bad,
                             total == 0 ? 0.0 : Math.Round(100.0 * ok / total, 1));
            }

            int grand = totalOk + totalBad;

            sheet.AddRow("TOTAL", grand, totalOk, totalBad,
                         grand == 0 ? 0.0 : Math.Round(100.0 * totalOk / grand, 1));
        }

        private sealed class Counts
{
    public int scanned;

    public int copied;

    public int dup;

    public int existed;

    public int inflight;

    public int notIncluded;

    public int noClient;

    public int old;

    public int excluded;

    public int nonInput;

    public int errors;

    public int cacheSkippedFolders;

    public int noEnablePattern;

    public int empty;

    public void IncrementEmpty()
    {
        System.Threading.Interlocked.Increment(ref empty);
    }

    public void IncrementCacheSkippedFolder()
    {
        System.Threading.Interlocked.Increment(ref cacheSkippedFolders);
    }

    public void IncrementScanned()
    {
        System.Threading.Interlocked.Increment(ref scanned);
    }

    public void IncrementCopied()
    {
        System.Threading.Interlocked.Increment(ref copied);
    }

    public void IncrementDuplicate()
    {
        System.Threading.Interlocked.Increment(ref dup);
    }

    public void IncrementExists()
    {
        System.Threading.Interlocked.Increment(ref existed);
    }

    public void IncrementInflight()
    {
        System.Threading.Interlocked.Increment(ref inflight);
    }

    public void IncrementNotIncluded()
    {
        System.Threading.Interlocked.Increment(ref notIncluded);
    }

    public void IncrementNoClient()
    {
        System.Threading.Interlocked.Increment(ref noClient);
    }

    public void IncrementOld()
    {
        System.Threading.Interlocked.Increment(ref old);
    }

    public void IncrementExcluded()
    {
        System.Threading.Interlocked.Increment(ref excluded);
    }

    public void IncrementNonInput()
    {
        System.Threading.Interlocked.Increment(ref nonInput);
    }

    public void IncrementErrors()
    {
        System.Threading.Interlocked.Increment(ref errors);
    }

    public void IncrementNoEnablePattern()
    {
        System.Threading.Interlocked.Increment(ref noEnablePattern);
    }
}

        // Tracks how many directories are still pending (queued + currently being processed) for ONE
        // source root's walk, so the last worker to finish knows to close the shared queue.
        private sealed class OutstandingCounter
        {
            private int _count;

            public void Increment()
            {
                System.Threading.Interlocked.Increment(ref _count);
            }

            // Returns the count AFTER decrementing.
            public int Decrement()
            {
                return System.Threading.Interlocked.Decrement(ref _count);
            }
        }

        private readonly Config _cfg;
        private readonly Classifier _classifier;
        private readonly FileListCatalog _catalog;   // may be null (no FILE_LIST.xlsx loaded)
        private readonly Logger _log;
        private readonly string _organizedRoot;
        private readonly string _inventoryPath;
        private readonly string _seenPath;
        private readonly ScanCheckpoint _checkpoint;
        private readonly ScanFolderCache _folderCache;
        //private readonly HashSet<string> _seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private readonly ConcurrentDictionary<string, byte> _seen =
    new ConcurrentDictionary<string, byte>(
        StringComparer.OrdinalIgnoreCase);

        // Async, background-thread-backed appender (see AsyncFileAppender) - a stalled write to
        // this UNC path can never block a copy worker thread waiting on it.
        private readonly AsyncFileAppender _seenWriter;

        // "Which SOURCE files have already been taken in" - keyed on the source file itself rather
        // than on its content hash + destination, so a rename/re-classification downstream cannot
        // make an already-normalized file look new. See NormalizedSourceRegistry (2026-09-03).
        private readonly NormalizedSourceRegistry _sourceRegistry;

        // Fixed-size striped locks (not one lock per destination path - that would grow forever on
        // a multi-million-file share) so two files that both resolve to the SAME normalized
        // destination path (e.g. a "relisted" file re-sent under a different source subfolder but
        // the same yyyy-MM bucket + filename) cannot both pass the File.Exists(normalized) check and
        // race on the same File.Move - which is exactly what was happening: two ScannerFileThreads
        // workers hitting the same destination concurrently throw "Cannot create a file when that
        // file already exists" (IOException) or, on a UNC share, sometimes UnauthorizedAccessException
        // instead - and since that exception is caught OUTSIDE ProcessFile, the losing file got no
        // inventory row at all (silently dropped from tracking) instead of a clean SKIPPED_EXISTS.
        // Collisions on one exact path are rare, so a small fixed stripe count keeps contention
        // between UNRELATED paths negligible while still serializing the rare real collision.
        private static readonly object[] _destinationLocks = CreateLockStripes(256);

        private static object[] CreateLockStripes(int count)
        {
            object[] locks = new object[count];

            for (int i = 0; i < count; i++)
            {
                locks[i] = new object();
            }

            return locks;
        }

        /// <summary>
        /// Places a copy of the same file into every additional enable that declares a
        /// BYTE-IDENTICAL file pattern (2026-08-24, notes/Client_Enable_Skip.md). The primary copy
        /// is handled by the normal path; this mirrors it sideways.
        ///
        /// Deliberately best-effort and non-fatal: the primary placement is what the run is judged
        /// on, and a failure to mirror must never cost the file its real destination.
        /// </summary>
        private void CopyToTwinEnables(
            List<string> twinEnables,
            string destDir,
            string feedName,
            string sourcePath,
            FileInfo file,
            Counts c,
            string[] dirSegs,
            string sha,
            InventoryWriter inv,
            string system,
            string client,
            string clientCode,
            string kind)
        {
            if (twinEnables == null || twinEnables.Count == 0)
                return;

            if (_cfg.DryRun || string.IsNullOrWhiteSpace(feedName))
                return;

            string parent =
                Path.GetDirectoryName(destDir);          // <client>\<enable> -> <client>

            if (string.IsNullOrEmpty(parent))
                return;

            string yearMonth =
                Path.GetFileName(destDir);               // destDir is <client>\<enable>\<yyyy_MM>?

            // destDir is "<client>\<enable>\<yyyy_MM>", so step up twice to reach the client.
            string enableDir = Path.GetDirectoryName(destDir);
            string clientDir = enableDir == null ? null : Path.GetDirectoryName(enableDir);

            if (string.IsNullOrEmpty(clientDir))
                return;

            foreach (string twin in twinEnables)
            {
                try
                {
                    string safeTwin = Classifier.SafeName(twin);

                    string twinDir =
                        Path.Combine(clientDir, safeTwin, yearMonth);

                    string twinFile =
                        Path.Combine(twinDir, file.Name);

                    lock (GetDestinationLock(twinFile))
                    {
                        // Same duplicate-name rules as the primary copy, so a twin enable does not
                        // silently lose a file the primary enable keeps (2026-08-29).
                        string resolvedTwin =
                            ResolveNameCollision(
                                twinFile, twinDir, sourcePath, dirSegs, file, sha);

                        if (resolvedTwin == null ||
                            File.Exists(LongPath.ToLongPathSafe(resolvedTwin)))
                        {
                            continue;
                        }

                        Directory.CreateDirectory(LongPath.ToLongPathSafe(twinDir));
                        CopyIntoTree(sourcePath, resolvedTwin, system, client, safeTwin, sha);

                        _destOccupants[resolvedTwin.ToLowerInvariant()] =
                            new DestOccupant
                            {
                                Sha = sha,
                                MarkerClass = _classifier.ResolveDuplicateMarkerClass(dirSegs)
                            };

                        // A twin copy gets its OWN inventory row. Without one it has no recorded
                        // source path, so Normalized_Files_Inventory.xlsx could not say where it
                        // came from - and a twin copy is exactly the kind of legitimate duplicate
                        // that needs explaining (2026-08-30, notes/Dedup_Issue.md).
                        if (inv != null)
                        {
                            inv.WriteRow(system, client, safeTwin, clientCode, file, sourcePath,
                                         kind, "COPIED_TWIN_ENABLE", sha, resolvedTwin);
                        }
                    }

                    _log.Log(
                        string.Format(
                            "[PATTERN] Also placed '{0}' into enable '{1}' - its file pattern is "
                            + "identical to '{2}'.",
                            file.Name,
                            safeTwin,
                            feedName));
                }
                catch (Exception ex)
                {
                    c.IncrementErrors();

                    _log.Log(
                        "WARNING : could not mirror '" + file.Name + "' into enable '"
                        + twin + "' : " + ex.Message);
                }
            }
        }

        private static object GetDestinationLock(string destinationPath)
        {
            int hash =
                StringComparer.OrdinalIgnoreCase.GetHashCode(destinationPath);

            int index =
                (hash & int.MaxValue) % _destinationLocks.Length;

            return _destinationLocks[index];
        }

        public Scanner(Config cfg, Logger log, FileListCatalog catalog)
        {
            _cfg = cfg;
            _log = log;
            _catalog = catalog;
            _classifier = new Classifier(cfg, catalog);

            _organizedRoot = Path.Combine(cfg.OutputRoot, "organized");

            _inventoryPath =
                string.IsNullOrWhiteSpace(cfg.InventoryCsvPath)
                    ? Path.Combine(cfg.OutputRoot, "inventory.csv")
                    : cfg.InventoryCsvPath;

            _seenPath =
                string.IsNullOrWhiteSpace(cfg.CopiedHashesPath)
                    ? Path.Combine(cfg.OutputRoot, "copied-hashes.txt")
                    : cfg.CopiedHashesPath;

            foreach (string p in new[] { _inventoryPath, _seenPath })
            {
                string folder = Path.GetDirectoryName(p);

                if (!string.IsNullOrWhiteSpace(folder))
                    Directory.CreateDirectory(LongPath.ToLongPathSafe(folder));
            }

            Directory.CreateDirectory(LongPath.ToLongPathSafe(_organizedRoot));
            // Read in order: a "-<key>" line FORGETS a key recorded earlier (2026-12-16, see
            // ForgetSourcesOfNormalizedFiles), and a later plain line records it again.
            if (File.Exists(LongPath.ToLongPathSafe(_seenPath)))
                foreach (string h in File.ReadAllLines(LongPath.ToLongPathSafe(_seenPath)))
{
    if (string.IsNullOrWhiteSpace(h))
        continue;

    string key = h.Trim();
    byte ignored;

    if (key.StartsWith("-", StringComparison.Ordinal))
        _seen.TryRemove(key.Substring(1), out ignored);
    else
        _seen.TryAdd(key, 0);
}

            _seenWriter =
                new AsyncFileAppender(_seenPath, true);

            string sourceRegistryPath =
                string.IsNullOrWhiteSpace(cfg.NormalizedSourcesPath)
                    ? Path.Combine(cfg.OutputRoot, "normalized-sources.txt")
                    : cfg.NormalizedSourcesPath.Trim();

            // _inventoryPath is passed so a brand-new registry can be seeded from inventory.csv -
            // otherwise the first run with this build would take every already-normalized file in
            // one more time before the registry knew about any of them, reproducing the very
            // duplication it exists to prevent. See NormalizedSourceRegistry.SeedFromInventory.
            _sourceRegistry =
                new NormalizedSourceRegistry(
                    sourceRegistryPath,
                    cfg.NormalizedSourceRegistryEnabled,
                    _inventoryPath,
                    _log);

            if (_sourceRegistry.KnownFileCount > 0)
            {
                _log.Log(
                    string.Format(
                        "NORMALIZED SOURCE REGISTRY loaded : {0:N0} source file(s) already taken in "
                        + "(path='{1}'). These are skipped unless modified at the source.",
                        _sourceRegistry.KnownFileCount,
                        sourceRegistryPath));
            }

            string checkpointPath =
                string.IsNullOrWhiteSpace(cfg.CheckpointPath)
                    ? Path.Combine(cfg.OutputRoot, "checkpoint.txt")
                    : cfg.CheckpointPath;

            _checkpoint =
                new ScanCheckpoint(
                    checkpointPath,
                    cfg.CheckpointEnabled);

            if (_checkpoint.IsResuming)
            {
                _log.Log(
                    string.Format(
                        "CHECKPOINT resume detected : {0:N0} folder(s) already marked complete from a previous run (path='{1}').",
                        _checkpoint.ResumedFolderCount,
                        checkpointPath));
            }

            string folderCachePath =
                string.IsNullOrWhiteSpace(cfg.ScanFolderCachePath)
                    ? Path.Combine(cfg.OutputRoot, "scan-folder-cache.txt")
                    : cfg.ScanFolderCachePath;

            _folderCache =
                new ScanFolderCache(
                    folderCachePath,
                    cfg.ScanFolderCacheEnabled,
                    ScanFolderCache.ComputeFingerprint(cfg));

            if (_folderCache.KnownFolderCount > 0)
            {
                _log.Log(
                    string.Format(
                        "SCAN FOLDER CACHE loaded : {0:N0} folder(s) already known unchanged from a previous run (path='{1}').",
                        _folderCache.KnownFolderCount,
                        folderCachePath));
            }

            // Enables whose condition-only files were replaced by an accurate older file
            // (2026-11-19, Config.MinYearFallbackForWeakEnables). Loaded whenever minYear is set,
            // because the end-of-scan candidates report runs even when no enable is listed.
            if (catalog != null && cfg.MinYear > 0)
            {
                _weakEnables = new WeakEnableRegistry(cfg, catalog, log);
                _guardSurvey = new EnableTreeSurvey(cfg, catalog);

                if (cfg.WeakEnableFallbackConfigured)
                {
                    _log.Log(
                        "WEAK MATCH FALLBACK : minYearFallbackForWeakEnables="
                        + cfg.MinYearFallbackForWeakEnables + " ; " + _weakEnables.Count
                        + " enable(s) already recorded in " + WeakEnableRegistry.PathFor(cfg) + ".");
                }
            }
        }

        // See Config.MinYearFallbackForWeakEnables (2026-11-19). Both null when minYear is not set.
        private readonly WeakEnableRegistry _weakEnables;
        private readonly EnableTreeSurvey _guardSurvey;

        // Enables that received a condition-only file during THIS scan: system|client|enable.
        private readonly ConcurrentDictionary<string, string[]> _weakPlacedEnables =
            new ConcurrentDictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        private readonly List<string> _weakFixedClients = new List<string>();

        /// <summary>
        /// "SYSTEM|CLIENT" of every client whose enable got an accurate older file in place of its
        /// condition-only files during this run - Program re-runs the reconciler for exactly these
        /// once the final ingestion pass is done, so the condition-only files go in the same run.
        /// </summary>
        public IList<string> ClientsWithWeakEnablesReplaced
        {
            get { lock (_weakFixedClients) { return _weakFixedClients.ToList(); } }
        }

        /// <summary>
        /// Makes the next scan re-decide the SOURCE files behind normalized files that
        /// PlacementReconciler has just removed (2026-10-14, notes/enableless.md).
        ///
        /// The reconciler removes a file because the current rules say it does not belong where an
        /// older build put it. But the source file was recorded as "already taken in"
        /// (NormalizedSourceRegistry) and its source folder as "unchanged" (ScanFolderCache), so it
        /// was never looked at again - if today's rules would place it somewhere ELSE (another
        /// client sharing the folder, another enable the reconciler cannot move it to), it was lost
        /// on that server for good, while a server without that history placed it correctly. That
        /// is a real reason two servers running the same exe ended up with different files.
        ///
        /// Sources are found through inventory.csv (source path -> normalized path), the
        /// append-only record of every copy. A removed file inventory.csv cannot account for is
        /// simply left as before.
        /// </summary>
        public void ForgetSourcesOfNormalizedFiles(IList<string> removedNormalizedPaths)
        {
            if (removedNormalizedPaths == null || removedNormalizedPaths.Count == 0)
                return;

            HashSet<string> wanted =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string p in removedNormalizedPaths)
            {
                if (string.IsNullOrWhiteSpace(p))
                    continue;

                wanted.Add(p.Trim());

                // A file removed from QUARANTINE was recorded under its organized path - the
                // quarantine tree mirrors the organized one exactly.
                string mapped = MapAcrossRoots(p.Trim(), _cfg.QuarantineRoot, _organizedRoot);

                if (mapped != null)
                    wanted.Add(mapped);
            }

            HashSet<string> sources =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // The copied-hashes.txt keys ("<sha>|<destination>") of the removed copies.
            HashSet<string> seenKeys =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                if (File.Exists(_inventoryPath))
                {
                    using (FileStream fs = new FileStream(
                               _inventoryPath, FileMode.Open, FileAccess.Read,
                               FileShare.ReadWrite | FileShare.Delete))
                    using (StreamReader reader = new StreamReader(fs))
                    {
                        reader.ReadLine();   // header

                        string line;

                        while ((line = reader.ReadLine()) != null)
                        {
                            string[] cells = NormalizedSourceRegistry.SplitCsvLine(line);

                            // ...,Action,Sha256,SourceFullPath,NormalizedPath
                            if (cells.Length < 14)
                                continue;

                            if (wanted.Contains((cells[13] ?? "").Trim()) &&
                                !string.IsNullOrWhiteSpace(cells[12]))
                            {
                                sources.Add(cells[12].Trim());

                                if (!string.IsNullOrWhiteSpace(cells[11]))
                                    seenKeys.Add(cells[11].Trim() + "|" + cells[13].Trim().ToLowerInvariant());
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Log("WARNING : could not read inventory.csv to re-queue removed files' sources : "
                         + ex.Message);
                return;
            }

            int folders = 0;

            foreach (string source in sources)
            {
                _sourceRegistry.Forget(source);

                string folder = null;

                try { folder = Path.GetDirectoryName(source); }
                catch { }

                if (!string.IsNullOrEmpty(folder))
                {
                    _folderCache.Invalidate(folder);
                    folders++;
                }
            }

            // ...and copied-hashes.txt (2026-12-16, notes/pass_run). Without this the forgotten
            // source was re-evaluated but then skipped as SKIPPED_DUPLICATE, because its
            // "<sha>|<destination>" key still said the content was at a destination the reconciler
            // had just emptied - so a file removed by one rule could never come back when a later
            // rule (or a corrected pattern) said it belongs there. Seen with Tulane: its 2026 files,
            // removed as condition-only matches, stayed out after confirmedFilePatterns named them.
            int keysForgotten = 0;

            foreach (string key in seenKeys)
            {
                byte ignored;

                if (_seen.TryRemove(key, out ignored))
                {
                    _seenWriter.WriteLine("-" + key);
                    keysForgotten++;
                }
            }

            _log.Log(string.Format(
                "RECONCILE : {0} removed file(s) traced to {1} source file(s); those sources (and {2} "
                + "source folder(s)) will be re-evaluated by this run's scan under the current rules "
                + "({3} copied-hashes.txt key(s) forgotten).",
                removedNormalizedPaths.Count, sources.Count, folders, keysForgotten));
        }

        private static string MapAcrossRoots(string fullPath, string fromRoot, string toRoot)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(fromRoot) ||
                string.IsNullOrWhiteSpace(toRoot))
            {
                return null;
            }

            string prefix =
                fromRoot.TrimEnd('\\', '/') + "\\";

            if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;

            return Path.Combine(toRoot.TrimEnd('\\', '/'), fullPath.Substring(prefix.Length));
        }

        /// <summary>
        /// Runs one full scan across every configured source. <paramref name="onSourceCompleted"/>,
        /// when given, fires once per source root as soon as THAT root's walk finishes (success or
        /// per-root-caught error) - independent of the other sources, which may still be scanning -
        /// so a caller can kick off downstream work (e.g. the Snowflake ingestion workflow)
        /// incrementally instead of waiting for every configured source to finish.
        /// </summary>
        public void RunOnce(Action<SourceSpec> onSourceCompleted = null)
{
    _log.Log(
        string.Format(
            "SCAN start roots={0} dryRun={1} inputOnly={2} minYear={3} yearSource={4} skipFolderNames=[{5}] includeFolderNames=[{6}] checkpointEnabled={7} traversalThreads={8}",
            _cfg.Sources.Count,
            _cfg.DryRun,
            _cfg.InputCandidatesOnly,
            _cfg.MinYear > 0
                ? _cfg.MinYear.ToString()
                : "(off)",
            _cfg.YearFromModified ? "modified" : "filename",
            string.Join(",", _cfg.SkipFolderNames),
            string.Join(",", _cfg.IncludeFolderNames),
            _cfg.CheckpointEnabled,
            _cfg.ScannerTraversalThreads));

    Counts counts =
        new Counts();

            //
            // Create all enable folders before scanning
            //
            //if (_catalog != null)
            //{
            //    CreateEnableFolders();
            //}

            using (InventoryWriter inventory =
        new InventoryWriter(_inventoryPath))
    {

        Parallel.ForEach(
            _cfg.Sources,

            new ParallelOptions
            {
                MaxDegreeOfParallelism =
                    _cfg.ScannerFolderThreads
            },

            source =>
            {
                // A whole root failing (disconnected share, ScanSource throwing before it even
                // reaches the per-file catch below) must not take out the other roots in the same run.
                try
                {
                    ScanSource(
                        source,
                        inventory,
                        counts);
                }
                catch (Exception ex)
                {
                    counts.IncrementErrors();
                    _log.Log("SCAN ERROR root='" + source.Path + "' : " + ex);
                }
                finally
                {
                    if (onSourceCompleted != null)
                    {
                        try
                        {
                            onSourceCompleted(source);
                        }
                        catch (Exception ex)
                        {
                            _log.Log(
                                "WARNING : onSourceCompleted callback failed for root='"
                                + source.Path + "' : " + ex);
                        }
                    }
                }
            });

        // Inside the using block, so the fallback's inventory rows are written by the same, still
        // open InventoryWriter. Runs after every source has finished, because "this client
        // normalized nothing" is only knowable once the whole scan is done.
        PlaceLatestForEmptyClients(inventory, counts);

        // Same reasoning, per ENABLE, for enables that only hold condition-matched files
        // (2026-11-19, Config.MinYearFallbackForWeakEnables).
        PlaceOlderMatchesForWeakEnables(inventory, counts);
    }

    _log.Log(
        string.Format(
        "SCAN done scanned={0} copied={1} dup={2} existed={3} skippedInflight={4} skippedNotIncluded={5} skippedNoClient={6} skippedOld={7} skippedExcluded={8} skippedNonInput={9} errors={10} cacheSkippedFolders={11} skippedNoEnablePattern={12} skippedEmpty={13}",
        counts.scanned,
        counts.copied,
        counts.dup,
        counts.existed,
        counts.inflight,
        counts.notIncluded,
        counts.noClient,
        counts.old,
        counts.excluded,
        counts.nonInput,
        counts.errors,
        counts.cacheSkippedFolders,
        counts.noEnablePattern,
        counts.empty));

    _log.Log(
        string.Format(
            "SCAN archives extracted={0} filesFromArchives={1} passwordsRemoved={2} passwordsNotRemoved={3}",
            _archivesExtracted, _archiveMembersPlaced, _passwordsRemoved, _passwordsNotRemoved));

    LogFullySkippedClients();

    WriteClientEnableMatchReport();

    // AFTER the InventoryWriter's using block above, so inventory.csv has been drained and closed -
    // the report reads it back, and its own AsyncFileAppender writes on a background thread, so
    // building the report any earlier would miss this run's newest rows.
    string reportPath = NormalizedFilesReportPath();

    if (reportPath != null)
    {
        NormalizedFilesReport.Generate(
            _cfg, _log, _organizedRoot, _inventoryPath, reportPath, _cfg.InventoryFolderThreads);
    }

    // Get the bookkeeping files' tails onto disk before this pass is declared finished. Both are
    // read by the NEXT run to decide what has already been handled, so a lost tail means redundant
    // re-work - see AsyncFileAppender.Flush (2026-09-03). Not Dispose(): with loopSeconds set this
    // Scanner instance is reused for the following pass.
    _seenWriter.Flush();
    _sourceRegistry.Flush();

    // Reaching here means RunOnce completed normally (per-file/per-root failures above are caught,
    // counted and logged - they do not abort the run). That is exactly the "clean full run" signal -
    // clear the checkpoint so the NEXT startup does not think this run was left unfinished.
    _checkpoint.CompleteRun();
}

        private void ScanSource(SourceSpec source, InventoryWriter inv, Counts c)
        {
            string src = Path.GetFullPath(source.Path).TrimEnd('\\', '/');
            _log.Log(string.Format("SCAN root   system={0,-7} '{1}'", source.System ?? "(auto)", src));

            WalkSource(src, source, inv, c);
        }

        // Parallel replacement for the old single-threaded stack-based DFS: a shared pending-directory
        // queue drained by ScannerTraversalThreads workers. Each worker enumerates one directory's
        // subfolders + own files, processes the files (checkpoint permitting), marks the folder
        // complete, and pushes discovered subfolders back onto the queue for any worker to pick up.
        private void WalkSource(string src, SourceSpec source, InventoryWriter inv, Counts c)
        {
            using (BlockingCollection<string> pending =
                new BlockingCollection<string>(new ConcurrentQueue<string>()))
            {
                OutstandingCounter outstanding =
                    new OutstandingCounter();

                outstanding.Increment();
                pending.Add(src);

                int workerCount =
                    Math.Max(1, _cfg.ScannerTraversalThreads);

                Task[] workers =
                    new Task[workerCount];

                for (int i = 0; i < workerCount; i++)
                {
                    workers[i] = Task.Run(() =>
                    {
                        foreach (string dir in pending.GetConsumingEnumerable())
                        {
                            try
                            {
                                ProcessDirectory(
                                    dir,
                                    src,
                                    source,
                                    inv,
                                    c,
                                    pending,
                                    outstanding);
                            }
                            catch (Exception ex)
                            {
                                c.IncrementErrors();
                                _log.Log("SCAN ERROR folder='" + dir + "' : " + ex);
                            }
                            finally
                            {
                                if (outstanding.Decrement() == 0)
                                {
                                    pending.CompleteAdding();
                                }
                            }
                        }
                    });
                }

                Task.WaitAll(workers);
            }
        }

        // Handles exactly one directory: enumerate its subfolders + own files, process its own files
        // (checkpoint permitting), mark it complete, and enqueue subfolders (pruning old-year ones,
        // same rule as before). Never throws past its own try/catches for enumeration - a single
        // locked/denied/disconnected folder must not abort the walk.
        private void ProcessDirectory(
            string dir,
            string src,
            SourceSpec source,
            InventoryWriter inv,
            Counts c,
            BlockingCollection<string> pending,
            OutstandingCounter outstanding)
        {
            _log.Log("Scanning Folder : " + dir);

            // Record that this client's folder exists on the SOURCE share. Done here, during the
            // walk, because it must be true even when the folder's files are cache-skipped below -
            // otherwise an incremental run cannot tell "folder is not on the share" apart from
            // "folder was already processed on an earlier run" (2026-09-03).
            TallySeenFolder(dir, src, source);

            bool alreadyComplete =
                _checkpoint.IsFolderComplete(dir);

            List<string> subs =
                new List<string>();

            List<string> files =
                new List<string>();

            try
            {
                if (_cfg.VerboseScanLogging)
                {
                    _log.Log("Enumerating directories : " + dir);
                }

                // .ToList() forces enumeration to happen right here, inside the try - EnumerateDirectories
                // itself is lazy, so without this a failure mid-listing (locked folder, path-too-long,
                // access denied, a network hiccup on the share) would throw later from the foreach below,
                // outside this catch, aborting the whole worker instead of just this one folder.
                subs =
                    Directory.EnumerateDirectories(dir).ToList();

                if (_cfg.VerboseScanLogging)
                {
                    _log.Log("Directories enumeration completed : " + dir);
                }
            }
            catch (Exception ex)
            {
                _log.Log("WARNING : could not enumerate subfolders of '" + dir + "' : " + ex.Message);
            }

            // A folder already marked complete in the checkpoint had every one of its own files fully
            // processed in an earlier (crashed/killed) run - skip listing and processing them again
            // entirely. Its subfolders are still enumerated above and walked below, to reach anything
            // not yet completed.
            bool filesEnumerated = false;

            // Files in THIS folder that failed to read/copy - see the ScanFolderCache note below.
            int folderErrors = 0;

            if (!alreadyComplete)
            {
                try
                {
                    if (_cfg.VerboseScanLogging)
                    {
                        _log.Log("Enumerating files : " + dir);
                    }

                    files =
                        Directory.EnumerateFiles(dir).ToList();

                    filesEnumerated = true;

                    if (_cfg.VerboseScanLogging)
                    {
                        _log.Log("Files enumeration completed : " + dir);
                    }
                }
                catch (Exception ex)
                {
                    _log.Log("WARNING : could not enumerate files in '" + dir + "' : " + ex.Message);
                }

                // Cross-run skip-ahead: this folder's own files were already fully processed at
                // exactly this file count on a previous run (see ScanFolderCache) - nothing in it
                // has changed, so there is nothing to gain by re-hashing/re-copying it again. Any
                // real change (a new file arriving) changes the count and takes this folder out of
                // the cache automatically.
                bool unchanged =
                    filesEnumerated &&
                    _folderCache.IsFolderUnchanged(dir, files.Count);

                if (unchanged)
                {
                    c.IncrementCacheSkippedFolder();
                }
                else if (files.Count > 0)
                {
                    // Decide, for this folder as a whole, which files actually win their FILE_LIST
                    // pattern row - BEFORE copying any of them (2026-08-29, notes/File_Pattern_Fix.md).
                    HashSet<string> losers =
                        SelectLosersByPatternRow(files, src, source);

                    int dop =
                        Math.Max(1, Math.Min(_cfg.ScannerFileThreads, files.Count));

                    Parallel.ForEach(
                        files,
                        new ParallelOptions { MaxDegreeOfParallelism = dop },
                        path =>
                        {
                            // A single bad file must never abort the whole scan: an unhandled exception
                            // from anywhere below (PathTooLongException on a deeply-nested UNC path, a
                            // locked file during copy, a permission error, ...) used to propagate out of
                            // Parallel.ForEach and crash the process before Scanner even finished one
                            // source root - silently, since Program.Main's top-level catch only writes to
                            // Console.Error, never to normalize.log. Catch here, count it, log it with the
                            // offending path, and move on.
                            try
                            {
                                if (!ProcessFile(path, src, source, inv, c, losers))
                                    System.Threading.Interlocked.Increment(ref folderErrors);
                            }
                            catch (Exception ex)
                            {
                                c.IncrementErrors();
                                System.Threading.Interlocked.Increment(ref folderErrors);
                                _log.Log("SCAN ERROR file='" + path + "' : " + ex);
                            }
                        });
                }

                // Only checkpoint the folder if its files were actually listed - a transient
                // enumeration failure (share hiccup, permission blip) must stay retryable on the next
                // run, not become a permanent false "done" that silently hides those files forever.
                if (filesEnumerated)
                {
                    _checkpoint.MarkFolderComplete(dir);

                    // Only re-record the permanent cache when this folder was actually (re)processed -
                    // if it was already unchanged, it's already correctly recorded from an earlier run.
                    //
                    // ...and never while one of its files FAILED (2026-10-14, notes/enableless.md). A
                    // read or copy error is usually a share hiccup, but recording the folder as done
                    // made that one-off failure permanent: on every later run the unchanged file count
                    // matched and the folder was skipped wholesale, so the file was never retried on
                    // that server - while a server that happened not to hit the hiccup had it. That is
                    // one concrete way two servers running the same exe drift apart.
                    // ...and never while FILE_LIST.xlsx is not loaded (2026-12-15): every file is then
                    // SKIPPED_NO_CLIENT for want of a workbook, not because of anything in the folder.
                    // Recording that as "done" would keep the folder skipped after the workbook is
                    // back whenever the workbook file itself is unchanged (e.g. a reader that could not
                    // open it, fixed by a newer exe).
                    if (!unchanged && folderErrors == 0 && _catalog != null)
                    {
                        _folderCache.MarkFolderDone(dir, files.Count);
                    }
                    else if (folderErrors > 0)
                    {
                        _log.Log("SCAN : '" + dir + "' had " + folderErrors + " file error(s) - not "
                                 + "recorded in the scan-folder cache, so its files are retried next run.");
                    }
                }
            }

            foreach (string sub in subs)
            {
                //
                // Prune old folders before descending, in both modes. This matters for BOTH
                // correctness and performance - on a multi-terabyte, hundreds-of-thousands-of-files
                // share, the huge majority of the tree is old, already-processed history, and
                // descending into it just to hash and then discard every file as SKIPPED_OLD is the
                // single biggest cost in a full scan. Two shapes both carry a reliable year, and are
                // pruned as soon as either one is seen - a folder does not need to be examined again
                // once its year is known, since every file beneath it can only be that year or later:
                //   - a bare 4-digit year folder, e.g. "2025"
                //   - an MMDDYY date-stamp folder with no year-folder wrapper above it, e.g.
                //     "PROCESSED\010325\<files>" or "PROCESSED\042126 - RELIST FROM 041726\<files>"
                //
                // The Increment()/Add() pair below MUST NOT be allowed to leak a credit if anything
                // in this block throws (2026-08-16, see notes/Table_Insert_Missing.md) - a leaked
                // increment means `outstanding` can never reach 0 again for this source root, so
                // pending.CompleteAdding() never fires again, so EVERY traversal worker thread ends
                // up permanently parked inside GetConsumingEnumerable() waiting for either a new item
                // or a completion signal that will never come - a silent, total, unrecoverable hang
                // with no exception anywhere in the log, since the exception that triggered it is
                // caught right here. `incremented` tracks whether Increment() actually ran, so the
                // catch below only decrements when there is a real credit to undo - never for a
                // failure that happened before Increment() (e.g. a malformed path from
                // Path.GetFileName), which would otherwise under-count and complete the walk too
                // early instead of too late.
                bool incremented = false;

                try
                {
                    if (_cfg.MinYear > 0)
                    {
                        string leaf =
                            Path.GetFileName(
                                sub.TrimEnd('\\', '/'));

                        int year;
                        if (Classifier.TryYearFolder(leaf, out year) && year < _cfg.MinYear)
                        {
                            TallyPrunedOldFolder(sub, src, source);
                            continue;
                        }

                        int dateStampYear, dateStampMonth;
                        if (Classifier.TryDateStampFolder(leaf, out dateStampYear, out dateStampMonth) &&
                            dateStampYear < _cfg.MinYear)
                        {
                            // ...unless the 6 digits are a CLIENT CODE in a folder the workbook
                            // names (2026-10-14, notes/enableless.md). "ANESTHESIA MEDICAL
                            // CONSULTANTS- AMC (011019)" reads as 10 Jan 2019, so the whole client -
                            // and five other MCD2 clients with the same shape - was pruned here
                            // before a single file was looked at, with nothing in the log to say so.
                            if (_classifier.IsWorkbookNamedFolder(leaf))
                            {
                                _log.Log("Not pruned as a date folder : '" + sub + "' - '" + leaf
                                         + "' is a FILE_LIST folder name, its digits are not a date.");
                            }
                            // ...or when it sits inside a LATER year / date-stamp folder
                            // (2026-12-16, notes/pass_run): "...\2026\012726\101625" names the period
                            // of files processed on 27 Jan 2026, so the files are dated by the
                            // enclosing folders (Classifier.TryResolveDateFolder) and the recency
                            // filter judges them on that - Tulane's 2026 files were pruned here.
                            else if (dateStampYear < EnclosingDateYearOf(sub, src))
                            {
                                _log.Log("Not pruned as a date folder : '" + sub + "' - '" + leaf
                                         + "' is older than the year/date folder it sits in, so its files are dated by that folder.");
                            }
                            else
                            {
                                TallyPrunedOldFolder(sub, src, source);
                                continue;
                            }
                        }
                    }

                    outstanding.Increment();
                    incremented = true;
                    pending.Add(sub);
                }
                catch (Exception ex)
                {
                    if (incremented)
                    {
                        outstanding.Decrement();
                    }

                    c.IncrementErrors();
                    _log.Log("SCAN ERROR : could not queue subfolder '" + sub + "' for traversal : " + ex);
                }
            }
        }

        /// <summary>
        /// For every file in ONE folder, works out which FILE_LIST pattern row it would land on and
        /// how well it fits, then returns the paths that LOSE their row to a better-fitting sibling.
        ///
        /// WHY THIS EXISTS (2026-08-29, notes/File_Pattern_Fix.md): the "one file shape, one
        /// extension per pattern row" rule was previously enforced only by PatternRowLockRegistry,
        /// which learns as files stream past it. That made the outcome ORDER-DEPENDENT - documented
        /// at the time as an accepted limitation, and it is exactly what the user then hit at scale.
        /// If the weaker file happened to be scanned first it was copied, and the better file merely
        /// upgraded the lock afterwards, so BOTH ended up placed (Arrow Ambulance, Banner Air,
        /// Banner TIMS, Cass EPIC, Christie Clinic, Liberty Hospital were all this same defect).
        ///
        /// Deciding across the whole folder first makes the result deterministic: the same folder
        /// always produces the same winners, whatever order the threads happen to run in. The
        /// registry is still updated by the real pass afterwards, where it now acts as the
        /// cross-FOLDER backstop it is actually suited to being.
        ///
        /// Ranking within a row: exact structural match first, then higher fuzzy score, then the
        /// extension the row itself names, then Config.DuplicateExtensionPriorityOrder (.txt first)
        /// - which is what settles Banner Air, whose row names no extension and whose two files are
        /// the same name as .txt and .xlsx.
        /// </summary>
        private HashSet<string> SelectLosersByPatternRow(
            List<string> files,
            string src,
            SourceSpec source)
        {
            HashSet<string> losers =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (_catalog == null || files.Count < 2)
            {
                return losers;
            }

            // rowKey -> best tier seen, plus the files sitting at that tier.
            Dictionary<string, RowBest> best =
                new Dictionary<string, RowBest>(StringComparer.OrdinalIgnoreCase);

            // Rows for which at least one file in THIS folder satisfies the declared extension, and
            // each file's own fit - the two halves of the sibling-conditional extension rule.
            HashSet<string> rowsWithAnAcceptingFile =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Every file attributable to a row, in folder order - judged in a second pass, once
            // it is known which rows have a file of the row's own extension.
            List<RowCandidate> candidates = new List<RowCandidate>();

            foreach (string path in files)
            {
                string name;
                string[] dirSegs;

                try
                {
                    name = Path.GetFileName(path);

                    string rel =
                        path.Length > src.Length
                            ? path.Substring(src.Length).TrimStart('\\', '/')
                            : name;

                    string[] segs =
                        rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

                    dirSegs =
                        segs.Length > 1
                            ? segs.Take(segs.Length - 1).ToArray()
                            : new string[0];
                }
                catch
                {
                    continue;
                }

                // Same cheap gates ProcessFile applies, so a file it would never copy anyway cannot
                // influence which sibling wins a row.
                if (_classifier.ShouldSkip(dirSegs)) continue;
                if (!_classifier.IsIncluded(dirSegs)) continue;

                // ...including the non-negotiable exclusions. Without this a ".msg" could win a row
                // and mark the real data file for that row as a loser - which is exactly what
                // happened to Von Maur's ".txt" (2026-09-10, notes/Cleansing_Issue.md). The
                // extension gate below is deliberately NOT applied here in its raw form, because
                // ProcessFile lets the workbook override it.
                if (_classifier.IsExcludedByFilePattern(name)) continue;

                if (!_classifier.IsAllowedExtension(name)) continue;

                string system = source.System ?? _classifier.ResolveSystem(dirSegs);

                string clientRaw = _classifier.ResolveClient(dirSegs, system);
                if (clientRaw == null) continue;

                EnableResolution resolution;

                try
                {
                    resolution = CatalogForPath(dirSegs, path).PreviewEnable(dirSegs, system, name);
                }
                catch
                {
                    continue;
                }

                if (resolution == null ||
                    resolution.Entry == null ||
                    resolution.NoPatternMatch)
                {
                    // Not attributable to a row - ProcessFile decides its fate on its own.
                    continue;
                }

                string rowKey =
                    (system ?? "") + "|" + clientRaw + "|" +
                    (resolution.Entry.Enable ?? "") + "|" +
                    (resolution.Entry.FilePattern ?? "");

                // SIBLING-CONDITIONAL extension rule (2026-09-03, notes/Missing_Client.md - see
                // PatternMatcher.ResolveGated for why this decision belongs here and not there).
                // Record, per row, whether ANY file in this folder actually satisfies the row's
                // declared extension. Only if one does may the mismatched files be dropped; if none
                // does, the workbook's extension is simply stale and the name match stands.
                bool accepts = PatternMatcher.RowAcceptsExtensionFor(resolution.Entry, name);

                if (accepts)
                    rowsWithAnAcceptingFile.Add(rowKey);

                candidates.Add(
                    new RowCandidate
                    {
                        Path = path,
                        RowKey = rowKey,
                        Accepts = accepts,
                        Tier =
                            new RowBest
                            {
                                IsExact = resolution.IsExactMatch,
                                Score = resolution.Score,
                                ExtensionRank =
                                    RankExtension(
                                        Path.GetExtension(name),
                                        // See FileEntry.EffectiveExtension (2026-09-02) - inherits a
                                        // sibling row's extension when this row declares none, so the
                                        // per-folder winner agrees with PatternRowLockRegistry's ranking.
                                        resolution.Entry.EffectiveExtension
                                            ?? resolution.Entry.LiteralExtension),
                            }
                    });
            }

            // Second pass: the extension rule FIRST, then the contest among what is left
            // (2026-12-16, notes/pass_run). The two used to run the other way round - the score
            // contest over every file, then the extension rule over the result - and they could
            // cancel each other out: Tulane's row is "TULANEplacement_MMDDYYYY.XLSX", and in every
            // 2026 folder "TULANE 042926.csv" (40%) beat the client's real
            // "TULANE-PROFILE-...AllocatedChargeDetail_4292026.xlsx" (10%) on score, then lost
            // itself because the row names .xlsx. Both lost, so nothing of the folder was placed -
            // for every client where a by-product in the wrong format outscores the real file.
            // A file the row does not accept, while a sibling does, is out of the contest; it can
            // no longer eliminate the file the row does accept.
            foreach (RowCandidate cand in candidates)
            {
                if (!cand.Accepts && rowsWithAnAcceptingFile.Contains(cand.RowKey))
                {
                    losers.Add(cand.Path);
                    continue;
                }

                string path = cand.Path;
                string rowKey = cand.RowKey;
                RowBest current = cand.Tier;

                RowBest existing;

                if (!best.TryGetValue(rowKey, out existing))
                {
                    current.Paths.Add(path);
                    best[rowKey] = current;
                    continue;
                }

                // A file that qualifies ON ITS OWN is never eliminated by a sibling - only files
                // that would not have been placed anyway are (2026-08-25,
                // notes/Client_Fuzzy_Match.md).
                //
                // The rule exists for Aspen Dental: an exact match must win its row and a WEAK
                // fuzzy match for the same row must be dropped. It was eliminating far too much:
                // 865EPC_SELF REGIONAL HARMONY has several genuinely different dated files on one
                // pattern, and the decorated ones ("..._20260811 C.txt", "..._20260805 (2).txt")
                // score a shade lower than the plain ones, so they were discarded as
                // SKIPPED_NOT_BEST_MATCH even though each is a real, wanted file that comfortably
                // matches the pattern.
                //
                // Files that differ only by EXTENSION are still resolved to one winner below -
                // that is the "one extension per pattern row" rule, and it is about the SAME
                // logical file appearing twice, not about different files.
                bool sameLogicalFile =
                    string.Equals(
                        Path.GetFileNameWithoutExtension(path),
                        Path.GetFileNameWithoutExtension(existing.Paths[0]),
                        StringComparison.OrdinalIgnoreCase);

                bool currentQualifies =
                    current.IsExact || current.Score >= _cfg.FileEnableMatchThresholdPercent;

                bool existingQualifies =
                    existing.IsExact || existing.Score >= _cfg.FileEnableMatchThresholdPercent;

                if (!sameLogicalFile && currentQualifies && existingQualifies)
                {
                    existing.Paths.Add(path);
                    continue;
                }

                int comparison = CompareTier(current, existing);

                if (comparison > 0)
                {
                    // Strictly better - everything recorded so far for this row loses.
                    foreach (string beaten in existing.Paths)
                    {
                        losers.Add(beaten);
                    }

                    current.Paths.Add(path);
                    best[rowKey] = current;
                }
                else if (comparison == 0)
                {
                    existing.Paths.Add(path);
                }
                else
                {
                    losers.Add(path);
                }
            }

            return losers;
        }

        /// <summary>
        /// The latest year named by the year / date-stamp folders ENCLOSING <paramref name="folder"/>
        /// (between the source root and it) - see Classifier.EnclosingDateYear. 0 when none.
        /// </summary>
        private int EnclosingDateYearOf(string folder, string src)
        {
            string trimmed = folder.TrimEnd('\\', '/');
            string rel = trimmed.Length > src.Length ? trimmed.Substring(src.Length).TrimStart('\\', '/') : "";
            string[] segs = rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            return segs.Length == 0 ? 0 : _classifier.EnclosingDateYear(segs, segs.Length - 1);
        }

        /// <summary>One file attributable to a pattern row - see SelectLosersByPatternRow.</summary>
        private sealed class RowCandidate
        {
            public string Path;
            public string RowKey;
            public bool Accepts;
            public RowBest Tier;
        }

        private sealed class RowBest
        {
            public bool IsExact;

            public double Score;

            public int ExtensionRank;

            public readonly List<string> Paths = new List<string>();
        }

        /// <summary>&gt;0 when a is better than b, 0 when they are the same tier, &lt;0 when worse.</summary>
        private static int CompareTier(RowBest a, RowBest b)
        {
            if (a.IsExact != b.IsExact)
                return a.IsExact ? 1 : -1;

            if (Math.Abs(a.Score - b.Score) > 0.0001)
                return a.Score > b.Score ? 1 : -1;

            if (a.ExtensionRank != b.ExtensionRank)
                return a.ExtensionRank < b.ExtensionRank ? 1 : -1;

            return 0;
        }

        /// <summary>
        /// Lower is better. The extension the pattern row itself names always wins; otherwise the
        /// configured global order decides, which is the user's ".txt first when the row says
        /// nothing" rule. An unlisted extension sorts last.
        /// </summary>
        private int RankExtension(
            string extension,
            string rowExtension)
        {
            // EQUIVALENT counts as the row's own (2026-09-10, notes/Cleansing_Issue.md). Exact
            // string equality made Crawford County's real ".xlsm" rank BELOW an unrelated ".txt"
            // against its "BD Month YYYY for H&R.XLSX" row - .xlsm is not the string ".xlsx", so it
            // fell through to the global order where .txt is first - and the ".txt" won the row.
            // PlacementReconciler.ExtensionRank has always compared by equivalence, so the two
            // disagreed about which file owns the row: one kept the .txt, the other the .xlsm.
            if (!string.IsNullOrEmpty(rowExtension) &&
                PatternMatcher.ExtensionsEquivalentPublic(rowExtension, extension))
            {
                return -1;
            }

            List<string> order = _cfg.DuplicateExtensionPriorityOrder;

            if (order != null)
            {
                for (int i = 0; i < order.Count; i++)
                {
                    if (string.Equals(order[i], extension, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }

            return int.MaxValue;
        }

        /// <summary>
        /// Processes one file; returns false when it could not be read or copied (so its folder is
        /// kept out of the scan-folder cache and retried next run - see ProcessDirectory).
        /// </summary>
        private bool ProcessFile(string path, string src, SourceSpec source, InventoryWriter inv, Counts c, HashSet<string> losers)
        {
            bool failed = false;
            ProcessFileCore(path, src, source, inv, c, losers, ref failed);
            return !failed;
        }

        /// <summary>
        /// The catalog for a source file's year_month bucket (see FileListCatalog.ForMonth). Reads the
        /// file's Date Modified only when some client's patterns changed forward-only.
        /// </summary>
        private FileListCatalog CatalogForPath(string[] dirSegs, string path)
        {
            if (_catalog == null || _catalog.ForwardOnlyClientCount == 0)
                return _catalog;

            try
            {
                return _catalog.ForMonth(SafeYearMonth(dirSegs, new FileInfo(LongPath.ToLongPathSafe(path))));
            }
            catch
            {
                return _catalog;
            }
        }

        /// <summary>The year_month bucket of a source file, or null when it cannot be worked out.</summary>
        private string SafeYearMonth(string[] dirSegs, FileInfo file)
        {
            try { return _classifier.ResolveYearMonth(dirSegs, file.Name, file.LastWriteTime); }
            catch { return null; }
        }

        private void ProcessFileCore(string path, string src, SourceSpec source, InventoryWriter inv, Counts c, HashSet<string> losers, ref bool failed)
        {
            int scanned =
    System.Threading.Interlocked.Increment(
        ref c.scanned);

            if (scanned % 1000 == 0)
            {
                _log.Log(
                    string.Format(
                        "SCAN progress : {0:N0} files",
                        scanned));
            }


            // Long-path-safe, like HashUtil.Sha256File's File.OpenRead and CopyFileAtomically's
            // File.Copy/Move below - without this, file.Length/file.LastWriteTime throw
            // FileNotFoundException for any source path >= 260 chars (confirmed in
            // normalize_run.log: the file already hashes and copies fine via those other two
            // long-path-safe calls, but building this file's inventory row here used to crash on
            // file.Length in InventoryWriter.WriteRow AFTER the copy already succeeded - silently
            // dropping its inventory.csv row while mis-logging it as a SCAN ERROR). file.FullName
            // must never be logged/stored though - see WriteRow's sourcePath parameter below.
            FileInfo file;
                try { file = new FileInfo(LongPath.ToLongPathSafe(path)); } catch { c.IncrementErrors(); failed = true; return; }

                string rel = path.Length > src.Length ? path.Substring(src.Length).TrimStart('\\', '/') : file.Name;
                string[] segs = rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
                string[] dirSegs = segs.Length > 1 ? segs.Take(segs.Length - 1).ToArray() : new string[0];

                if (_classifier.ShouldSkip(dirSegs)) { c.IncrementInflight(); return; }

                if (!_classifier.IsIncluded(dirSegs)) { c.IncrementNotIncluded(); return; }

                //c.IncrementScanned();

                string system = source.System ?? _classifier.ResolveSystem(dirSegs);
                string kind = _classifier.ResolveKind(file.Name);

                // No segment of the path is an EXACT match to a "folder name" row on this system's
                // FILE_LIST.xlsx sheet: this file does not sit in any recognizable client's tree (e.g.
                // a report dropped straight into an administrative/region-level folder like
                // "...\_NO LONGER LISTING\", or a client folder that only exists under a DIFFERENT
                // system's sheet). Skip it rather than fabricating a client folder out of whatever
                // top-level folder happens to be in the path.
                string clientRaw = _classifier.ResolveClient(dirSegs, system);
                if (clientRaw == null)
                {
                    c.IncrementNoClient();
                    inv.WriteRow(system, "", "", "", file, path, kind, "SKIPPED_NO_CLIENT", null, "");
                    return;
                }
                string client = Classifier.SafeName(clientRaw);

                // The file's year_month bucket, and the catalog for it: a client whose FILE_LIST
                // patterns changed is judged by the patterns that applied to that month
                // (2026-12-15, patternChangeForwardOnly - see FilePatternControl.cs).
                string fileYm = SafeYearMonth(dirSegs, file);

                FileListCatalog fileCatalog =
                    _catalog == null ? null : _catalog.ForMonth(fileYm);

                // A 0-byte file has no data to load (2026-11-05, Config.SkipEmptyFiles): it is never
                // copied into the normalized tree, so Inventory never registers it and nothing
                // downstream ever sees it. Recorded in inventory.csv like every other skip. Before the
                // hash and the copy, so an empty file costs nothing.
                long length;
                try { length = file.Length; } catch { length = -1; }

                if (_cfg.SkipEmptyFiles && length == 0)
                {
                    c.IncrementEmpty();
                    TallyFile(system, client, "SKIPPED_EMPTY", null, path);
                    inv.WriteRow(system, client, "", "", file, path, kind, "SKIPPED_EMPTY", null, "");
                    return;
                }

                // Lost its FILE_LIST pattern row to a better-fitting file in this same folder
                // (2026-08-29, see SelectLosersByPatternRow). Recorded in inventory.csv rather than
                // silently dropped, so a skipped file is always discoverable for SME review - the
                // same treatment SKIPPED_NO_ENABLE_PATTERN already gets.
                if (losers != null && losers.Contains(path))
                {
                    c.IncrementNoEnablePattern();

                    _log.Log(
                        string.Format(
                            "[PATTERN] SKIPPED - a better-matching file in the same folder owns this "
                            + "pattern row. File='{0}', Client='{1}', System='{2}'",
                            file.Name,
                            client,
                            system));

                    TallyFile(system, client, "SKIPPED_NOT_BEST_MATCH", null, path);

                    inv.WriteRow(system, client, "", "", file, path, kind, "SKIPPED_NOT_BEST_MATCH", null, "");

                    return;
                }

                //
                // NON-NEGOTIABLE exclusions (excludeFilePatterns: .msg / .zip / .gz / *.ack.txt).
                //
                // Checked FIRST, and with no workbook override, because both gates below can
                // otherwise resurrect one of these files: the extension gate keeps anything that
                // confidently matches a pattern (a .msg is not in dataExtensions, so it took that
                // route), and the outputFileMarkers block's override was written to fire on ANY
                // confident match rather than only on a marker hit. Reported 2026-09-10
                // (notes/Cleansing_Issue.md): "Von Maur Placements July 2026.msg" EXACTLY matches
                // that client's row "Von Maur Placements Month YYYY" - which names no extension -
                // so it was copied, and then out-ranked the genuine ".txt" for the same pattern row
                // and got it deleted. These patterns describe file FORMATS that can never be data,
                // so no pattern match can make one wanted (see Classifier.IsExcludedByFilePattern).
                if (_classifier.IsExcludedByFilePattern(file.Name))
                {
                    c.IncrementExcluded();
                    TallyFile(system, client, "SKIPPED_EXCLUDED", null, path);
                    inv.WriteRow(system, client, "", "", file, path, kind, "SKIPPED_EXCLUDED", null, "");
                    return;
                }

//
// Allow only configured data extensions
//
if (!_classifier.IsAllowedExtension(file.Name))
{
    // A file with NO extension at all is not necessarily junk: some clients genuinely send
    // extensionless files, and their FILE_LIST pattern names no extension either (real case,
    // 2026-08-24: RIVERSIDE SBO's RMCSBONB row is "rmppbdYYYYMMDD"). The blanket extension
    // gate rejected those before the catalog was ever consulted, so that enable's folder was
    // never created even though the files were sitting right there. Let the workbook decide:
    // if this file confidently matches one of its client's patterns, keep it.
    // Widened 2026-09-01 (notes/Issues_Encountered.md) from "no extension at all" to "any
    // extension", on the same principle the outputFileMarkers override already uses: when
    // the workbook and a generic config list disagree about a file, the WORKBOOK wins,
    // because it is the authority on what this client actually sends.
    //
    // Real case: CHILDRENS' HOSPITAL LOS ANGELES's only row is "CMR1.XXX" - the extension is
    // explicitly a wildcard, and the real file is "CMR1.102". ".102" is not (and could never
    // sensibly be) in dataExtensions, so the file was dropped here and that client was never
    // created at all.
    //
    // A CONFIDENT match is required (see FileListCatalog.HasConfidentPatternMatch), so the
    // same folder's genuine by-products still fail the check and are still skipped, and
    // excludeFilePatterns (.msg/.zip/.gz) is checked separately below and stays absolute.
    bool extensionNotConfiguredButExpected =
        _catalog != null &&
        fileCatalog.HasConfidentPatternMatch(dirSegs, system, file.Name);

    if (extensionNotConfiguredButExpected)
    {
        _log.Log(
            string.Format(
                "[PATTERN] KEEPING '{0}' despite its extension not being in dataExtensions - it "
                + "confidently matches a FILE_LIST pattern for client '{1}' (system {2}).",
                file.Name,
                client,
                system));
    }
    else
    {
    c.IncrementExcluded();

    // Did its NAME actually match one of this client's patterns? If so the file is a real,
    // wanted file whose extension simply is not in dataExtensions - a completely different
    // situation from "nothing here matches this client", and the coverage report must say
    // so. Real case: ELECTRA HOSPITAL DISTRICT-MO0141's "PC Collections List
    // 01.07.2026.xlsm" matches its only pattern exactly, but .xlsm is not configured, and
    // the report blamed the pattern instead of the extension (2026-08-29).
    if (_catalog != null &&
        fileCatalog.HasConfidentPatternMatch(dirSegs, system, file.Name))
    {
        System.Threading.Interlocked.Increment(
            ref Coverage(system, client).ExtensionButMatched);
    }

    TallyFile(system, client, "SKIPPED_EXTENSION", null, path);

    inv.WriteRow(
        system,
        client,
        "",
        "",
        file,
        path,
        kind,
        "SKIPPED_EXTENSION",
        null,
        "");

    return;
    }
}

//
// Skip output files
//

                // Exclusion: acknowledgment / message / output files we never copy (e.g. *.ack.txt, *.msg).
                //
                // A CONFIDENT FILE_LIST.xlsx pattern match overrules this - added 2026-08-26, see
                // notes/Stage_Upload_Error.md. outputFileMarkers is a HEURISTIC ("a name containing
                // 'output'/'ack'/'result' is probably a by-product, not a data file"), while the
                // workbook is the AUTHORITY for what a client actually sends. When they disagree,
                // the workbook wins. Real reported case: MCD1 client AHS, whose two enables' own
                // patterns are literally
                // "LOMB_(CLIENT ID)_RC510P_Patient History_OUTPUT D_######_YYYYMMDD_RC510PRT_######.xlsx"
                // - the required filename CONTAINS "OUTPUT", so the marker list silently discarded
                // every real data file that client sends, and with nothing left to copy the client
                // folder was never created at all ("not normalized at all", exactly as reported).
                // Only a confident match qualifies (see FileListCatalog.HasConfidentPatternMatch):
                // the same folder's genuine "AHS 012926 L142 ACK.txt"/"...IMPORT.txt" by-products
                // score ~0 against those patterns and are still correctly excluded.
                if (_classifier.IsExcluded(file.Name))
                {
                    // Which marker caused this? If that same text is part of THIS client's own
                    // FILE_LIST patterns, the marker is not evidence of a by-product for this
                    // client and must not exclude the file (2026-08-24). Only that one marker is
                    // disabled, and only for this client - every other marker still applies, and
                    // excludeFilePatterns (.msg/.zip/.gz) is never overridable.
                    string marker =
                        _classifier.MatchedOutputMarker(file.Name);

                    bool markerIsPartOfClientPattern =
                        marker != null &&
                        _catalog != null &&
                        fileCatalog.PatternsContainMarker(dirSegs, system, marker);

                    // The override only ever applies to an outputFileMarkers hit. An
                    // excludeFilePatterns hit has already returned above, unconditionally, so a
                    // null marker here means IsExcluded fired for something this override has no
                    // business reversing (2026-09-10, notes/Cleansing_Issue.md).
                    bool patternOverridesExclusion =
                        marker != null &&
                        (markerIsPartOfClientPattern ||
                         (_catalog != null &&
                          fileCatalog.HasConfidentPatternMatch(dirSegs, system, file.Name)));

                    if (!patternOverridesExclusion)
                    {
                        c.IncrementExcluded();
                        TallyFile(system, client, "SKIPPED_EXCLUDED", null, path);
                        inv.WriteRow(system, client, "", "", file, path, kind, "SKIPPED_EXCLUDED", null, "");
                        return;
                    }

                    _log.Log(
                        string.Format(
                            "[PATTERN] KEEPING '{0}' despite an outputFileMarkers match - it confidently "
                            + "matches a FILE_LIST pattern for client '{1}' (system {2}).",
                            file.Name,
                            client,
                            system));
                }

                // Recency filter: keep only files whose effective year is >= MinYear - a STRICT
                // cutoff, deliberately with NO "prior year" slack (see notes/
                // Normalized_Year_Reissue.md - a per-file "MinYear-1" allowance was tried and
                // reverted: it let real August-2025 files, with no folder-based year signal at all,
                // get INCLUDED and land in a clamped "2026_08" bucket, when the correct behavior is
                // to exclude them entirely). A year FOLDER on the source share below MinYear is
                // already pruned during the walk (Scanner's own minYear pruning, unrelated to this
                // check) - by the time a file reaches this point, a folder-derived effective year is
                // already >= MinYear in the normal case; this check mainly matters for the fallback
                // path (no year/date-stamp/month-name folder found at all - see
                // Classifier.ResolveEffectiveDate), where the file's own Date Modified is the only
                // remaining signal and must independently meet the same bar.
                if (_cfg.MinYear > 0 && _classifier.ResolveYear(dirSegs, file.Name, file.LastWriteTime) < _cfg.MinYear)
                {
                    c.IncrementOld();
                    TallyFile(system, client, "SKIPPED_OLD", null, path);
                    inv.WriteRow(system, client, "", "", file, path, kind, "SKIPPED_OLD", null, "");
                    return;
                }

        string enable = "";
        string clientCode = "";
        string feedName = "";
        List<string> twinEnables = null;

        EnableResolution resolution = null;

        if (_catalog != null)
        {
            resolution =
                fileCatalog.ResolveEnable(
                    dirSegs,
                    system,
                    file.Name);

            if (resolution != null &&
                resolution.Entry != null)
            {
                // A confident regex/fuzzy match can still legitimately land on an "N/A"-enable row
                // (e.g. a management-only payment/transaction file whose pattern genuinely matches) -
                // that placeholder must never leak into a folder name (Classifier.SafeName would turn
                // "N/A" into a literal "N_A" folder - see notes/Normalization_Enable_Issue.md).
                // Treat it exactly like "no enable resolved": client-level folder, no Enable subfolder.
                string rawEnable = resolution.Entry.Enable;

                if (!PatternMatcher.IsBlankOrNotApplicable(rawEnable))
                {
                    enable = rawEnable;
                    feedName = rawEnable;
                }

                clientCode =
                    resolution.Entry.ClientCode;

                // One source folder can serve several workbook clients (real case: Mercy_NextGen
                // feeds "Mercy NextGen - SC", "- MC" and "- CL", all scoring identically against the
                // folder name). The pattern that actually matched is the only evidence of WHICH of
                // them this file belongs to, so re-point the client at the winning entry's own
                // client rather than the arbitrary best-scoring folder-name match (2026-08-25).
                if (!string.IsNullOrWhiteSpace(resolution.ResolvedClientFolder))
                {
                    string resolvedClient =
                        Classifier.SafeName(resolution.ResolvedClientFolder);

                    if (!string.Equals(resolvedClient, client, StringComparison.OrdinalIgnoreCase))
                    {
                        _log.Log(
                            string.Format(
                                "[PATTERN] '{0}' filed under client '{1}' (its matched pattern "
                                + "belongs to that client, not '{2}').",
                                file.Name,
                                resolvedClient,
                                client));

                        client = resolvedClient;
                    }
                }

                // Enables declaring a BYTE-IDENTICAL pattern each get their own copy of this file
                // (2026-08-24, see PatternMatcher.TwinEnables) - nothing distinguishes them, so
                // placing it in only one would arbitrarily starve the other.
                twinEnables = resolution.AdditionalEnables;
            }

            // fileEnableMatch gating (see Config.FileEnableMatchEnabled remarks and
            // PatternMatcher.ResolveGated) - this file matched no enable's pattern closely enough to
            // be placed anywhere; skip it entirely rather than falling back to a client-level folder
            // or a New Business guess. Logged AND recorded in inventory.csv (per explicit request) so
            // a skipped file is always discoverable for SME review, never silently dropped.
            if (resolution != null && resolution.NoPatternMatch)
            {
                c.IncrementNoEnablePattern();

                // A wrong-extension file is no longer reported here: since 2026-09-03 that is a
                // per-FOLDER decision (SelectLosersByPatternRow), so such a file arrives as a
                // SKIPPED_NOT_BEST_MATCH loser instead - which is accurate, a sibling really does
                // own the row. What reaches this branch genuinely matched no pattern closely enough.
                string skipAction = "SKIPPED_NO_ENABLE_PATTERN";

                _log.Log(
                    string.Format(
                        "[PATTERN] SKIPPED - no enable pattern matched closely enough (fileEnableMatch). File='{0}', Client='{1}', System='{2}'",
                        file.Name,
                        client,
                        system));

                TallyFile(system, client, skipAction, null, path);

                inv.WriteRow(system, client, "", "", file, path, kind, skipAction, null, "");
                return;
            }

            // An archive is never placed itself - its files are (2026-12-15, see ScannerArchive.cs).
            if (IsArchiveFile(file.Name))
            {
                ProcessArchive(path, file, dirSegs, system, client, enable, feedName, clientCode, kind, fileYm, resolution, inv, c, ref failed);
                return;
            }

            // A CONDITION-ONLY match (2026-11-19, Config.MinYearFallbackForWeakEnables): placed
            // without a real pattern match - the filename keyword guess, the single-enable
            // permissive placement, or a best score below the threshold.
            if (_weakEnables != null &&
                resolution != null &&
                resolution.Entry != null &&
                !string.IsNullOrEmpty(feedName) &&
                !PlacementConfidence.IsConfident(resolution, _cfg.FileEnableMatchThresholdPercent))
            {
                string enableFolder = Classifier.SafeName(feedName);

                // This enable's accurate older file already replaced its condition-only files, so a
                // new condition-only file from a different feed does not go back in (unless the
                // enable has since received an accurate in-window file, which puts it back to normal).
                string accurateSibling = null;

                bool supersededByOlder =
                    WeakEnableRules.IsSuperseded(
                        _cfg, _weakEnables, _guardSurvey, system, client, enableFolder, file.Name);

                // ...or an accurate in-window file of the same pattern row is already there
                // (2026-11-24, Config.ConditionOnlyFileCleanup).
                bool supersededBySibling =
                    !supersededByOlder &&
                    WeakEnableRules.IsSupersededBySibling(
                        _cfg, _guardSurvey, system, client, enableFolder, resolution, file.Name,
                        out accurateSibling);

                if (supersededByOlder || supersededBySibling)
                {
                    c.IncrementNoEnablePattern();

                    _log.Log(
                        string.Format(
                            System.Globalization.CultureInfo.InvariantCulture,
                            "[PATTERN] SKIPPED - '{0}' only matches enable '{1}' by condition ({2:F0}%, "
                            + "below the {3:F0}% threshold) and that enable already holds {6}. "
                            + "Client='{4}', System='{5}'",
                            file.Name, enableFolder, resolution.Score,
                            _cfg.FileEnableMatchThresholdPercent, client, system,
                            supersededByOlder
                                ? "an accurate older file (see weak-enable-fallback.txt)"
                                : "the accurate file '" + accurateSibling + "' for the same pattern"));

                    TallyFile(system, client, "SKIPPED_WEAK_MATCH", null, path);

                    inv.WriteRow(system, client, "", "", file, path, kind, "SKIPPED_WEAK_MATCH", null, "");
                    return;
                }

                // Placed as before; the end-of-scan pass looks for an accurate older file for it.
                _weakPlacedEnables.TryAdd(
                    PlacementConfidence.Key(system, client, enableFolder),
                    new[] { system, client, enableFolder });
            }
        }

        if (IsArchiveFile(file.Name))
        {
            ProcessArchive(path, file, dirSegs, system, client, enable, feedName, clientCode, kind, fileYm, resolution, inv, c, ref failed);
            return;
        }

        string sha = null, normalized = "", action;

                // Where this file is headed, worked out BEFORE the content-dedup check below so that
                // check can be scoped to the destination rather than being share-wide (see there).
                string plannedYm =
                    fileYm ?? _classifier.ResolveYearMonth(dirSegs, file.Name, file.LastWriteTime);

                string plannedDestDir =
                    string.IsNullOrWhiteSpace(feedName)
                        ? Path.Combine(_organizedRoot, system, client, plannedYm)
                        : Path.Combine(_organizedRoot, system, client,
                                       Classifier.SafeName(feedName), plannedYm);

                string destKey =
                    Path.Combine(plannedDestDir, file.Name);

                // Has this exact SOURCE file already been taken in on some earlier run? If so it is
                // done with, whatever has happened to its normalized copy since - it may have been
                // quarantined, renamed by an SME and moved back under a different name, or moved to
                // a different enable by PlacementReconciler. None of that makes the source file new.
                //
                // Checked BEFORE the SHA-256 below, so an unchanged file costs no content read at
                // all. See NormalizedSourceRegistry for why the existing hash+destination dedup key
                // could not answer this (in short: the destination is derived from classification,
                // so every matching-logic fix made already-normalized files look brand new).
                if (_sourceRegistry != null &&
                    _sourceRegistry.IsAlreadyNormalized(path, file.LastWriteTimeUtc, file.Length))
                {
                    c.IncrementExists();

                    TallyFile(system, client, "SKIPPED_ALREADY_NORMALIZED", enable, path);

                    inv.WriteRow(system, client, enable, clientCode, file, path, kind,
                                 "SKIPPED_ALREADY_NORMALIZED", null, "");

                    return;
                }

                try { sha = HashUtil.Sha256File(path); }
                catch { c.IncrementErrors(); failed = true; inv.WriteRow(system, client, enable, clientCode, file, path, kind, "ERROR_READ", null, ""); return; }

                // Duplicate content (same SHA-256 seen this run or a prior run). The file is not
                // copied - the identical content is already in the normalized tree under whichever
                // path won the race - but it IS now recorded in inventory.csv (2026-09-01).
                //
                // It previously returned without writing any row, which made inventory.csv an
                // incomplete record of the scan: 11,555 files in one real run left no trace at all.
                // That matters for auditing - a client whose files were ALL duplicates looked
                // identical to a client that was never matched, and coverage reporting built on
                // inventory.csv would under-count it. Every scanned file now produces exactly one
                // row.
                // EMPTY files are exempt from content-dedup. Every zero-byte file on the share has
                // the identical SHA-256, so the first one seen would claim that hash and EVERY other
                // empty file - different client, different enable, different name - would be
                // discarded as a "duplicate". Confirmed 2026-08-24 (notes/Client_Enable_Skip.md) as
                // the reason MHCEP_Morehouse_Healthcare produced only one of its three enables: its
                // MH_Meduit_Placement_* and MH_Meduit_Recall_* files are both 0 KB and resolve to
                // the correct enables (verified), but were dropped here before ever being copied.
                // Dedup exists to avoid re-copying identical CONTENT; for an empty file there is no
                // content to duplicate, so the concept simply does not apply.
                //
                // The dedup key is the CONTENT HASH **plus the destination it is headed for**,
                // corrected 2026-08-29 (notes/Dup_File_Handling.md). Keying on the hash alone made
                // this a share-wide "one copy of these bytes, anywhere, ever" rule, which silently
                // discarded genuinely different files that merely happen to be byte-identical.
                //
                // That is not a rare edge case. 865EPC_SELF REGIONAL HARMONY sends five 1 KB
                // SRH_PMAB_Delete_Harmony_2026MMDD.txt files - one per day, each a real file the
                // client expects to be processed - and identical content between two quiet days is
                // completely normal. The first was copied and the rest recorded SKIPPED_DUPLICATE,
                // which is exactly the reported "many files in the root folder, only the top 2
                // processed".
                //
                // Including the destination keeps the behaviour dedup actually exists for - the SAME
                // file re-scanned on a later run still lands on the same destination and is still
                // skipped - while two files that would occupy DIFFERENT normalized paths are both
                // kept.
                //
                bool emptyFile = file.Length == 0;

                string dedupKey =
                    sha + "|" + (destKey ?? "").ToLowerInvariant();

                if (!emptyFile && !_seen.TryAdd(dedupKey, 0))
                {
                    c.IncrementDuplicate();

                    TallyFile(system, client, "SKIPPED_DUPLICATE", enable, path);

                    // The destination is recorded rather than left blank: this content IS in the
                    // normalized tree at that path, and knowing WHERE is the whole reason the row
                    // is useful (2026-08-29, notes/Dedup_Issue.md).
                    inv.WriteRow(system, client, enable, clientCode, file, path, kind,
                                 "SKIPPED_DUPLICATE", sha, destKey);

                    // This branch returns early, so record here too - the content IS in the tree,
                    // which is what the registry tracks.
                    RecordSourceIfTakenIn("SKIPPED_DUPLICATE", path, file);

                    return;
                }

                if (_cfg.InputCandidatesOnly && kind != "INPUT_CANDIDATE") { action = "SKIPPED_NONINPUT"; c.IncrementNonInput(); }
                else
                {
                    string destDir = plannedDestDir;

            if (resolution != null)
            {
                if (resolution.MultipleMatches)
                {
                    _log.Log(
                        string.Format(
                            "[PATTERN] Multiple fuzzy matches detected. File='{0}', Selected Enable='{1}'",
                            file.Name,
                            feedName));
                }

                if (resolution.UsedNewBusinessFallback)
                {
                    _log.Log(
                        string.Format(
                            "[PATTERN] NEW BUSINESS rule applied. File='{0}', Selected Enable='{1}'",
                            file.Name,
                            feedName));
                }

                if (resolution.LowConfidenceMatch)
                {
                    _log.Log(
                        string.Format(
                            "[PATTERN] LOW CONFIDENCE fuzzy match - no pattern scored above threshold, best match used anyway. File='{0}', Selected Enable='{1}'",
                            file.Name,
                            feedName));
                }
            }

            normalized = Path.Combine(destDir, file.Name);
                    CopyToTwinEnables(twinEnables, destDir, feedName, path, file, c, dirSegs, sha,
                                      inv, system, client, clientCode, kind);
                    if (_cfg.DryRun) { action = "WOULD_COPY"; c.IncrementCopied(); }
                    else
                    {
                        // Two files that resolve to the same destination path (e.g. a client
                        // re-sends a same-named file under a different source subfolder) must not
                        // both pass File.Exists(normalized) and race on the copy/move below - see
                        // the comment on _destinationLocks. Holding this lock across the check AND
                        // the copy/move makes the whole sequence atomic per destination path.
                        lock (GetDestinationLock(normalized))
                        {
                            string resolvedPath =
                                ResolveNameCollision(
                                    normalized, destDir, path, dirSegs, file, sha);

                            if (resolvedPath == null)
                            {
                                // An ORIGINALS/ORIG-class copy that lost to the real one.
                                action = "SKIPPED_DUPLICATE_ARCHIVE_COPY";
                                c.IncrementExists();
                            }
                            else if (File.Exists(LongPath.ToLongPathSafe(resolvedPath)))
                            {
                                // Report the name it is actually stored under, which may carry a
                                // Relist_/timestamp prefix from an earlier run - that is precisely
                                // what has to be checkable in Normalized_Files_Inventory.xlsx.
                                normalized = resolvedPath;
                                action = "SKIPPED_EXISTS"; c.IncrementExists();
                            }
                            else
                            {
                                Directory.CreateDirectory(LongPath.ToLongPathSafe(destDir));
                                CopyIntoTree(path, resolvedPath, system, client, feedName, sha);
                                AppendSeenHash(dedupKey);
                                normalized = resolvedPath;
                                action = "COPIED"; c.IncrementCopied();

                                _destOccupants[resolvedPath.ToLowerInvariant()] =
                                    new DestOccupant
                                    {
                                        Sha = sha,
                                        MarkerClass = _classifier.ResolveDuplicateMarkerClass(dirSegs)
                                    };
                            }
                        }
                    }
                }

                // Anything that actually produced (or would produce) a normalized file counts as this
                // client having output; SKIPPED_* outcomes reaching here do not. See
                // LogFullySkippedClients.
                TallyFile(system, client, action, enable, path);

                inv.WriteRow(system, client, enable, clientCode, file, path, kind, action, sha, normalized);

                RecordSourceIfTakenIn(action, path, file);
        }

        /// <summary>
        /// Records a source file in <see cref="NormalizedSourceRegistry"/> once it has genuinely
        /// entered the normalized tree, so it is never taken in a second time (see that class for
        /// the reported renamed-file loop this closes).
        ///
        /// The distinction that matters here is between "this file is IN the tree" and "this file
        /// was rejected". Only the former is recorded:
        ///
        ///   COPIED                          - copied by this run
        ///   SKIPPED_EXISTS                  - identical content already at the destination
        ///   SKIPPED_DUPLICATE               - this content is already in the tree elsewhere
        ///   SKIPPED_DUPLICATE_ARCHIVE_COPY  - deliberately dropped for the real copy; reconsidering
        ///                                     it later would just re-run the same decision
        ///
        /// Every other outcome is deliberately NOT recorded. A file skipped for having no client, an
        /// unconfigured extension, no matching enable pattern, or for being outside the recency
        /// window must stay re-evaluable - those are exactly the files a future config or pattern
        /// fix is supposed to let in, and recording them would freeze today's rejection permanently.
        /// WOULD_COPY (dry run) is excluded for the obvious reason that nothing was copied.
        /// </summary>
        private void RecordSourceIfTakenIn(string action, string sourcePath, FileInfo file)
        {
            if (_sourceRegistry == null || _cfg.DryRun)
                return;

            if (action != "COPIED" &&
                action != "SKIPPED_EXISTS" &&
                action != "SKIPPED_DUPLICATE" &&
                action != "SKIPPED_DUPLICATE_ARCHIVE_COPY")
            {
                return;
            }

            try
            {
                _sourceRegistry.Record(sourcePath, file.LastWriteTimeUtc, file.Length);
            }
            catch
            {
                // Bookkeeping only - a failure here costs a redundant re-normalization next run,
                // which is the pre-2026-09-03 behaviour, not a correctness problem.
            }
        }

        /// <summary>
        /// Where Normalized_Files_Inventory.xlsx goes, or null when it is switched off ("off").
        /// </summary>
        private string NormalizedFilesReportPath()
        {
            string configured = _cfg.NormalizedFilesInventoryPath;

            if (!string.IsNullOrWhiteSpace(configured) &&
                string.Equals(configured.Trim(), "off", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(_cfg.OutputRoot, "Normalized_Files_Inventory.xlsx")
                : configured.Trim();
        }

        private sealed class DestOccupant
        {
            public string Sha;
            public string MarkerClass;
        }

        /// <summary>
        /// What is already sitting at each normalized destination path THIS run, so a second file
        /// arriving on the same path can be judged against it rather than silently dropped.
        /// </summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DestOccupant>
            _destOccupants =
                new System.Collections.Concurrent.ConcurrentDictionary<string, DestOccupant>(
                    StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Decides the final destination path for a file whose name already exists at the
        /// destination, or returns null when this copy is the one that should be dropped. Added
        /// 2026-08-29 (notes/Dup_File_Handling.md).
        ///
        /// The normalized tree is bucketed by year_month, so two source files a few days apart with
        /// the same name routinely collide - and the old code recorded the second one SKIPPED_EXISTS
        /// and lost it. The share distinguishes these cases by FOLDER, so that is what decides:
        ///
        ///   RELIST folder    -> keep as "Relist_&lt;name&gt;" (a genuine re-send of an earlier file)
        ///   ORIG/ORIGINALS/  -> drop THIS copy; the copy outside the archive folder is the real one
        ///   ORG FILES/...       (and if the archive copy got here first, it is replaced instead, so
        ///                        the outcome is the same whichever order the threads ran in)
        ///   anything else    -> keep as "&lt;MMddyyyyHHmm&gt;_&lt;name&gt;" from its own Date Modified
        ///
        /// Identical CONTENT at the same path is not a collision at all - it is the same file seen
        /// twice, and is left alone.
        /// </summary>
        private string ResolveNameCollision(
            string plannedPath,
            string destDir,
            string sourcePath,
            string[] dirSegs,
            FileInfo file,
            string sha)
        {
            if (!File.Exists(LongPath.ToLongPathSafe(plannedPath)))
                return plannedPath;

            if (!_cfg.DuplicateFileNameHandlingEnabled)
                return plannedPath;                 // caller reports SKIPPED_EXISTS, as before

            DestOccupant occupant;
            _destOccupants.TryGetValue(plannedPath.ToLowerInvariant(), out occupant);

            // Same bytes already there - the same file, not a second one.
            if (occupant != null &&
                string.Equals(occupant.Sha, sha, StringComparison.OrdinalIgnoreCase))
            {
                return plannedPath;
            }

            if (occupant == null)
            {
                // Nothing in memory means the file at this path was written by an EARLIER RUN, so
                // the only way to know whether this is a second file or the same one again is to
                // look at what is actually on disk.
                //
                // Skipping this check is what produced 61,867 bogus duplicates on the first
                // production run of the 2026-08-29 build (notes/Dedup_Issue.md): every previously
                // normalized file was re-copied - the dedup key format had just changed, so
                // copied-hashes.txt no longer suppressed it - hit its own existing destination, and
                // was declared a collision purely because no in-memory record existed. Confirmed by
                // the reported "ArrowBD 20260112 455047.xls" and "011320261055_ArrowBD 20260112
                // 455047.xls" sitting side by side at the identical size and Date Modified.
                //
                // Length is checked first because it settles the overwhelming majority without
                // reading the file at all; the hash is only computed when the lengths agree.
                if (SameContentOnDisk(plannedPath, file, sha))
                    return plannedPath;               // caller records SKIPPED_EXISTS, as it should
            }

            string incomingClass =
                _classifier.ResolveDuplicateMarkerClass(dirSegs);

            string occupantClass =
                occupant != null ? occupant.MarkerClass : null;

            // An archive copy never displaces the real one.
            if (incomingClass == "SKIP" && occupantClass != "SKIP")
            {
                _log.Log(
                    string.Format(
                        "[DUPLICATE] SKIPPED archive copy '{0}' - the same name is already "
                        + "normalized from a non-archive folder. Source='{1}'",
                        file.Name,
                        sourcePath));

                return null;
            }

            // ...and the real one displaces an archive copy that happened to arrive first.
            if (occupantClass == "SKIP" && incomingClass != "SKIP")
            {
                _log.Log(
                    string.Format(
                        "[DUPLICATE] REPLACING archive copy of '{0}' with the real file. Source='{1}'",
                        file.Name,
                        sourcePath));

                try { File.Delete(LongPath.ToLongPathSafe(plannedPath)); }
                catch (Exception ex)
                {
                    _log.Log("[DUPLICATE] could not replace '" + plannedPath + "' : " + ex.Message);
                    return null;
                }

                return plannedPath;
            }

            string prefix;

            if (incomingClass == "RELIST")
            {
                prefix = "Relist_";
            }
            else if (occupantClass == "RELIST")
            {
                // The re-send got here first and took the plain name. Move it aside so the original
                // keeps the plain name, which is what the SME expects to see.
                string relistPath =
                    Path.Combine(destDir, "Relist_" + file.Name);

                try
                {
                    if (!File.Exists(LongPath.ToLongPathSafe(relistPath)))
                    {
                        File.Move(
                            LongPath.ToLongPathSafe(plannedPath),
                            LongPath.ToLongPathSafe(relistPath));

                        _destOccupants[relistPath.ToLowerInvariant()] = occupant;
                        _destOccupants.TryRemove(plannedPath.ToLowerInvariant(), out occupant);

                        _log.Log(
                            string.Format(
                                "[DUPLICATE] moved earlier relist copy to '{0}' so '{1}' keeps its "
                                + "own name.", Path.GetFileName(relistPath), file.Name));

                        return plannedPath;
                    }
                }
                catch (Exception ex)
                {
                    _log.Log("[DUPLICATE] could not move relist copy aside : " + ex.Message);
                }

                prefix = BuildTimestampPrefix(file);
            }
            else
            {
                prefix = BuildTimestampPrefix(file);
            }

            string candidate =
                Path.Combine(destDir, prefix + file.Name);

            // The PREFIXED target needs the same already-present check as the plain one. Without
            // it, a re-run duplicated every file that had been renamed on a previous run: the
            // prefixed name exists, holding this exact file, and blindly advancing to "_2" made a
            // third copy. Caught by re-running the fixture twice rather than by reading the code.
            for (int attempt = 2; attempt < 100; attempt++)
            {
                if (!File.Exists(LongPath.ToLongPathSafe(candidate)))
                    break;

                if (SameContentOnDisk(candidate, file, sha))
                    return candidate;      // already normalized under this name - nothing to do

                candidate =
                    Path.Combine(
                        destDir,
                        prefix +
                        Path.GetFileNameWithoutExtension(file.Name) +
                        "_" + attempt +
                        Path.GetExtension(file.Name));
            }

            _log.Log(
                string.Format(
                    "[DUPLICATE] '{0}' already exists at this destination with different content - "
                    + "keeping this copy as '{1}'. Source='{2}'",
                    file.Name,
                    Path.GetFileName(candidate),
                    sourcePath));

            return candidate;
        }

        /// <summary>
        /// True when the file already at <paramref name="destPath"/> is byte-for-byte the incoming
        /// file - i.e. this run is re-copying something a previous run already normalized, not
        /// finding a genuine second file with the same name.
        ///
        /// Errs towards "same": if the existing file cannot be read, treating it as a collision
        /// would create exactly the spurious duplicate this method exists to prevent, whereas
        /// treating it as the same file leaves the destination untouched.
        /// </summary>
        private bool SameContentOnDisk(string destPath, FileInfo incoming, string incomingSha)
        {
            try
            {
                FileInfo existing =
                    new FileInfo(LongPath.ToLongPathSafe(destPath));

                if (!existing.Exists)
                    return false;

                // A file whose password was removed on the way in differs from its source byte for
                // byte, but it IS the same file (2026-12-15, see ArchiveMemberRegistry's U lines).
                ArchiveMemberRegistry reg = ArchiveMemberRegistry.Current;
                bool mayBeUnlocked = reg != null && reg.HasUnlockedFormOf(incomingSha);

                if (existing.Length != incoming.Length && !mayBeUnlocked)
                    return false;

                string existingSha =
                    HashUtil.Sha256File(destPath);

                return string.Equals(existingSha, incomingSha, StringComparison.OrdinalIgnoreCase)
                    || (mayBeUnlocked && reg.IsUnlockedFormOf(existingSha, incomingSha));
            }
            catch (Exception ex)
            {
                _log.Log(
                    "[DUPLICATE] could not compare '" + destPath
                    + "' with the incoming file, treating it as already present : " + ex.Message);

                return true;
            }
        }

        private string BuildTimestampPrefix(FileInfo file)
        {
            string format =
                string.IsNullOrWhiteSpace(_cfg.DuplicateTimestampPrefixFormat)
                    ? "MMddyyyyHHmm"
                    : _cfg.DuplicateTimestampPrefixFormat;

            try
            {
                return file.LastWriteTime.ToString(
                    format, System.Globalization.CultureInfo.InvariantCulture) + "_";
            }
            catch
            {
                return file.LastWriteTime.ToString(
                    "MMddyyyyHHmm", System.Globalization.CultureInfo.InvariantCulture) + "_";
            }
        }

        /// <summary>
        /// Appends a copied file's dedup key to copied-hashes.txt via the shared async
        /// background-writer (see AsyncFileAppender) instead of File.AppendAllText's
        /// open+write+close per call - a stalled write to this UNC output path can never block a
        /// copy worker thread.
        ///
        /// The line is now "&lt;sha&gt;|&lt;destination path&gt;" rather than a bare SHA (2026-08-29,
        /// see the dedup block in ProcessFile for why the destination is part of the key). Lines
        /// written by an older build are bare SHAs, which simply never match the new key form, so
        /// the first run on this build re-copies files it already has - each one then lands on an
        /// existing destination with identical content and is recorded SKIPPED_EXISTS, so nothing is
        /// duplicated or lost, and the cache is fully repopulated in the new form by the end of that
        /// run.
        /// </summary>
        private void AppendSeenHash(string dedupKey)
        {
            _seenWriter.WriteLine(dedupKey);
        }

        /// <summary>
        /// Copies <paramref name="sourcePath"/> to <paramref name="finalDestPath"/> so that a failure
        /// partway through (process killed, share disconnected, disk full) can never leave a partial
        /// file sitting at the final destination - either the whole file lands, or nothing does. Copies
        /// into a hidden temp file NEXT TO the final destination first (same folder = same volume, so
        /// the follow-up rename is a single atomic filesystem metadata operation, not a second data
        /// copy), then renames it into place only once the copy has fully succeeded. On any failure the
        /// temp file is deleted and the exception re-thrown for the caller's existing per-file catch to
        /// log and count - the destination is left exactly as it was before the call.
        /// </summary>
        private static void CopyFileAtomically(string sourcePath, string finalDestPath)
        {
            string tempPath = Path.Combine(
                Path.GetDirectoryName(finalDestPath),
                "." + Path.GetFileName(finalDestPath) + ".partial_" + Guid.NewGuid().ToString("N"));

            // The ".partial_<guid>" suffix adds ~41 characters on top of an already-deep normalized
            // path - confirmed in production to push otherwise-fine paths past Windows' 260-character
            // MAX_PATH limit. LongPath.ToLongPathSafe is applied only to these actual OS calls, never
            // stored - tempPath/finalDestPath themselves stay in their normal, loggable form.
            string longSource = LongPath.ToLongPathSafe(sourcePath);
            string longTemp = LongPath.ToLongPathSafe(tempPath);
            string longFinal = LongPath.ToLongPathSafe(finalDestPath);

            try
            {
                File.Copy(longSource, longTemp, overwrite: true);
                File.Move(longTemp, longFinal);
            }
            catch
            {
                try { if (File.Exists(longTemp)) File.Delete(longTemp); } catch { /* best-effort cleanup */ }
                throw;
            }
        }


        //private void CreateEnableFolders()
        //{
        //    foreach (var client in _catalog.GetAllClients())
        //    {
        //        List<FileEntry> entries =
        //            client.Value;

        //        if (entries.Count == 0)
        //            continue;

        //        string system =
        //            entries[0].System;

        //        string clientName =
        //            Classifier.SafeName(
        //                entries[0].ClientFolder);

        //        foreach (string enable in
        //            entries
        //                .Select(e => e.Enable)
        //                .Where(e => !string.IsNullOrWhiteSpace(e))
        //                .Distinct(StringComparer.OrdinalIgnoreCase))
        //        {
        //            string folder =
        //                Path.Combine(
        //                    _organizedRoot,
        //                    system,
        //                    clientName,
        //                    Classifier.SafeName(enable));

        //            Directory.CreateDirectory(folder);
        //        }
        //    }
        //}

    }
}
