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
    /// Output layout:
    ///   &lt;out&gt;\organized\&lt;System&gt;\&lt;Client&gt;\&lt;yyyy-MM&gt;\&lt;original-filename&gt;
    ///   &lt;out&gt;\inventory.csv        (one row per file seen, append-only)
    ///   &lt;out&gt;\copied-hashes.txt    (SHA-256 of every copied file, cross-run dedup record)
    /// </summary>
    internal sealed class Scanner
    {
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
}

        private readonly Config _cfg;
        private readonly Classifier _classifier;
        private readonly FileListCatalog _catalog;   // may be null (no FILE_LIST.xlsx loaded)
        private readonly Logger _log;
        private readonly string _organizedRoot;
        private readonly string _inventoryPath;
        private readonly string _seenPath;
        //private readonly HashSet<string> _seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private readonly ConcurrentDictionary<string, byte> _seen =
    new ConcurrentDictionary<string, byte>(
        StringComparer.OrdinalIgnoreCase);

        private readonly object _seenFileLock =
    new object();

        public Scanner(Config cfg, Logger log, FileListCatalog catalog)
        {
            _cfg = cfg;
            _log = log;
            _catalog = catalog;
            _classifier = new Classifier(cfg, catalog);

            _organizedRoot = Path.Combine(cfg.OutputRoot, "organized");
            _inventoryPath = Path.Combine(cfg.OutputRoot, "inventory.csv");
            _seenPath = Path.Combine(cfg.OutputRoot, "copied-hashes.txt");

            Directory.CreateDirectory(_organizedRoot);
            if (File.Exists(_seenPath))
                foreach (string h in File.ReadAllLines(_seenPath))
{
    if (!string.IsNullOrWhiteSpace(h))
    {
        _seen.TryAdd(h.Trim(), 0);
    }
}
        }

        public void RunOnce()
{
    _log.Log(
        string.Format(
            "SCAN start roots={0} dryRun={1} inputOnly={2} minYear={3} yearSource={4} skipFolderNames=[{5}] includeFolderNames=[{6}]",
            _cfg.Sources.Count,
            _cfg.DryRun,
            _cfg.InputCandidatesOnly,
            _cfg.MinYear > 0
                ? _cfg.MinYear.ToString()
                : "(off)",
            _cfg.YearFromModified ? "modified" : "filename",
            string.Join(",", _cfg.SkipFolderNames),
            string.Join(",", _cfg.IncludeFolderNames)));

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
            });
    }

    _log.Log(
        string.Format(
        "SCAN done scanned={0} copied={1} dup={2} existed={3} skippedInflight={4} skippedNotIncluded={5} skippedNoClient={6} skippedOld={7} skippedExcluded={8} skippedNonInput={9} errors={10}",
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
        counts.errors));
}

        private void ScanSource(SourceSpec source, InventoryWriter inv, Counts c)
        {
            string src = Path.GetFullPath(source.Path).TrimEnd('\\', '/');
            _log.Log(string.Format("SCAN root   system={0,-7} '{1}'", source.System ?? "(auto)", src));

            //ConcurrentBag<string> files = new ConcurrentBag<string>();

            //    foreach (string file in SafeEnumerateFiles(src))
            //    {   files.Add(file); }

            Parallel.ForEach(

                SafeEnumerateFiles(src),

                new ParallelOptions
                {
                    MaxDegreeOfParallelism =
                        _cfg.ScannerFileThreads
                },

                path =>
                {
                    // A single bad file must never abort the whole scan: an unhandled exception from
                    // anywhere below (PathTooLongException on a deeply-nested UNC path, a locked file
                    // during copy, a permission error, ...) used to propagate out of Parallel.ForEach
                    // and crash the process before Scanner even finished one source root - silently,
                    // since Program.Main's top-level catch only writes to Console.Error, never to
                    // normalize.log. Catch here, count it, log it with the offending path, and move on.
                    try
                    {
                        ProcessFile(path, src, source, inv, c);
                    }
                    catch (Exception ex)
                    {
                        c.IncrementErrors();
                        _log.Log("SCAN ERROR file='" + path + "' : " + ex);
                    }
                });
        }

        private void ProcessFile(string path, string src, SourceSpec source, InventoryWriter inv, Counts c)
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


            FileInfo file;
                try { file = new FileInfo(path); } catch { c.IncrementErrors(); return; }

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
                    inv.WriteRow(system, "", "", "", file, kind, "SKIPPED_NO_CLIENT", null, "");
                    return;
                }
                string client = Classifier.SafeName(clientRaw);

                //
// Allow only configured data extensions
//
if (!_classifier.IsAllowedExtension(file.Name))
{
    c.IncrementExcluded();

    inv.WriteRow(
        system,
        client,
        "",
        "",
        file,
        kind,
        "SKIPPED_EXTENSION",
        null,
        "");

    return;
}

//
// Skip output files
//

                // Exclusion: acknowledgment / message / output files we never copy (e.g. *.ack.txt, *.msg).
                if (_classifier.IsExcluded(file.Name))
                {
                    c.IncrementExcluded();
                    inv.WriteRow(system, client, "", "", file, kind, "SKIPPED_EXCLUDED", null, "");
                    return;
                }

                // Recency filter: drop anything older than MinYear (inventoried, not copied or hashed).
                if (_cfg.MinYear > 0 && _classifier.ResolveYear(dirSegs, file.Name, file.LastWriteTime) < _cfg.MinYear)
                {
                    c.IncrementOld();
                    inv.WriteRow(system, client, "", "", file, kind, "SKIPPED_OLD", null, "");
                    return;
                }

        string enable = "";
        string clientCode = "";
        string feedName = "";

        EnableResolution resolution = null;

        if (_catalog != null)
        {
            resolution =
                _catalog.ResolveEnable(
                    dirSegs,
                    system,
                    file.Name);

            if (resolution != null &&
                resolution.Entry != null)
            {
                enable =
                    resolution.Entry.Enable;

                clientCode =
                    resolution.Entry.ClientCode;

                feedName =
            resolution.Entry.Enable;
            }
        }

        string sha = null, normalized = "", action;
                try { sha = HashUtil.Sha256File(path); }
                catch { c.IncrementErrors(); inv.WriteRow(system, client, enable, clientCode, file, kind, "ERROR_READ", null, ""); return; }

                // Duplicate content (same SHA-256 seen this run or a prior run): ignore entirely -
                // not copied, and not written to the inventory. Still counted in the run summary.
                if (!_seen.TryAdd(sha, 0)){ c.IncrementDuplicate(); return; }

                if (_cfg.InputCandidatesOnly && kind != "INPUT_CANDIDATE") { action = "SKIPPED_NONINPUT"; c.IncrementNonInput(); }
                else
                {
                    string ym = _classifier.ResolveYearMonth(dirSegs, file.Name, file.LastWriteTime);


            string destDir;

            if (string.IsNullOrWhiteSpace(feedName))
            {
                //
                // Legacy folder structure
                //
                destDir =
                    Path.Combine(
                        _organizedRoot,
                        system,
                        client,
                        ym);
            }
            else
            {
                //
                // New structure
                //
                destDir =
                    Path.Combine(
                        _organizedRoot,
                        system,
                        client,
                        Classifier.SafeName(feedName),
                        ym);
            }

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
            }

            normalized = Path.Combine(destDir, file.Name);
                    if (!_cfg.DryRun && File.Exists(normalized)) { action = "SKIPPED_EXISTS"; c.IncrementExists(); }
                    else if (_cfg.DryRun) { action = "WOULD_COPY"; c.IncrementCopied(); }
                    else
                    {
                        Directory.CreateDirectory(destDir);
                        CopyFileAtomically(path, normalized);
                        //_seen.TryAdd(sha, 0);
                        lock (_seenFileLock)
{
    File.AppendAllText(
        _seenPath,
        sha + Environment.NewLine);
}
                        action = "COPIED"; c.IncrementCopied();
                    }
                }

                inv.WriteRow(system, client, enable, clientCode, file, kind, action, sha, normalized);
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

            try
            {
                File.Copy(sourcePath, tempPath, overwrite: true);
                File.Move(tempPath, finalDestPath);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best-effort cleanup */ }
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

        // Manual recursion so a single unreadable folder (locked / denied) does not abort the scan.
        // Year folders older than MinYear are pruned here, so old trees are never even descended.
        private IEnumerable<string> SafeEnumerateFiles(string root)
        {
            Stack<string> stack = new Stack<string>();

            stack.Push(root);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();

                _log.Log("Scanning Folder : " + dir);

                IEnumerable<string> subs =
                    Enumerable.Empty<string>();

                IEnumerable<string> files =
                    Enumerable.Empty<string>();

                try
                {
                    _log.Log("Enumerating directories : " + dir);

                    // .ToList() forces enumeration to happen right here, inside the try - EnumerateDirectories
                    // itself is lazy, so without this a failure mid-listing (locked folder, path-too-long,
                    // access denied, a network hiccup on the share) would throw later from the foreach below,
                    // outside this catch, aborting the whole source root instead of just this one folder.
                    subs =
                        Directory.EnumerateDirectories(dir).ToList();

                    _log.Log("Directories enumeration completed : " + dir);

                }
                catch (Exception ex)
                {
                    _log.Log("WARNING : could not enumerate subfolders of '" + dir + "' : " + ex.Message);
                }

                try
                {
                    _log.Log("Enumerating files : " + dir);

                    files =
                        Directory.EnumerateFiles(dir).ToList();

                    _log.Log("Files enumeration completed : " + dir);
                }
                catch (Exception ex)
                {
                    _log.Log("WARNING : could not enumerate files in '" + dir + "' : " + ex.Message);
                }

                foreach (string file in files)
                {
                    yield return file;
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
                    if (_cfg.MinYear > 0)
                    {
                        string leaf =
                            Path.GetFileName(
                                sub.TrimEnd('\\', '/'));

                        int year;
                        if (Classifier.TryYearFolder(leaf, out year) && year < _cfg.MinYear)
                        {
                            continue;
                        }

                        int dateStampYear, dateStampMonth;
                        if (Classifier.TryDateStampFolder(leaf, out dateStampYear, out dateStampMonth) &&
                            dateStampYear < _cfg.MinYear)
                        {
                            continue;
                        }
                    }

                    stack.Push(sub);
                }
            }
        }



    }
}
