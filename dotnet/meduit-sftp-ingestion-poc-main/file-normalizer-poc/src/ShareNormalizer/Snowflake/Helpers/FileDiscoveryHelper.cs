using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Meduit.ShareNormalizer.Snowflake.Infrastructure;

namespace Meduit.ShareNormalizer.Snowflake.Helpers
{
    /// <summary>
    /// Discovers folders from the normalized directory.
    ///
    /// Structure (the common case, with an Enable resolved from FILE_LIST.xlsx):
    ///
    /// NormalizedRoot
    ///     ├── MCD1
    ///     │      ├── ClientA
    ///     │      │      ├── EnableX
    ///     │      │      │      ├──2026_01
    ///     │      │      │      └──2026_02
    ///     │
    ///     ├── MCD2
    ///     └── MCD3
    ///
    /// <b>A client folder can ALSO legitimately be one level SHALLOWER - <c>Client\2026_01\</c>
    /// directly, no Enable folder at all - see Classifier.cs/Scanner.cs and CLAUDE.md's "Enable is
    /// only populated when FILE_LIST.xlsx resolves one": a file whose enable never confidently
    /// resolves lands in this legacy layout by design, not by mistake. Discover() below MUST
    /// recognize both shapes at each client's first level of subfolders (2026-08-17, see
    /// notes/Table_Insert_Missing.md) - it previously assumed every subfolder of a client was an
    /// Enable folder unconditionally, so a year-month folder sitting directly under a client was
    /// misread AS an Enable folder, its own (nonexistent, since a year-month folder holds files, not
    /// further subfolders) year-month children were searched for and found none, and the whole
    /// year-month's worth of files was silently discovered as nothing - not once, but on EVERY future
    /// run, since nothing about that folder ever looks different on a later pass. This was root-caused
    /// as the explanation for 3 real clients (IUHHC - IU Health HOME CARE PRODUCTS, ALLEGAN PRO HEALTH
    /// SERV, USC CARE) that kept showing a HEADER row but no FOLDER/DETAIL rows underneath no matter
    /// how many times the exe was rerun to full, successful completion - a "keeps re-running but never
    /// fixes itself" symptom that a mid-run-crash theory could never actually explain, since (per the
    /// investigation in the same round) the runs were not actually crashing at all.
    /// </summary>
    internal sealed class FileDiscoveryHelper
    {
        private readonly Config _config;
        private readonly Logger _logger;
        private readonly InventoryFolderCheckpoint _checkpoint;

        // Matches this codebase's year-month bucket naming exactly (see Classifier.cs, "yyyy_MM").
        private static readonly Regex YearMonthFolderName =
            new Regex(@"^\d{4}_\d{2}$", RegexOptions.Compiled);

        public FileDiscoveryHelper(
    Config config,
    Logger logger,
    InventoryFolderCheckpoint checkpoint)
        {
            _config = config;
            _logger = logger;
            _checkpoint = checkpoint;
        }

        /// <summary>
        /// Discovers every Year-Month folder. Parallel across CLIENT folders (mirrors
        /// Scanner.WalkSource's own fix for the exact same problem on the source-share side - see
        /// notes/Speed_Improvement.md): this previously walked every System/Client/Enable/YearMonth
        /// folder with a single, sequential, deeply-nested Directory.GetDirectories()/GetFiles() loop
        /// against a UNC path (NormalizedRoot), competing for the same network share's concurrent-
        /// request capacity as the Scanner's OWN already-parallelized (16-24 thread) traversal running
        /// at the same time. Confirmed in a real run's log: this single call took 2h11m to discover
        /// 3,059 folders across 363 clients while the Scanner was mid-run on the same share - the
        /// single largest identified bottleneck in that run, and one repeated on every future
        /// interleaved-per-source-completion Execute() call plus the final synchronous one (see
        /// Program.cs / WorkflowService), not just once per run. Reuses
        /// <see cref="Config.InventoryFolderThreads"/> (the same knob already used for per-client
        /// registration parallelism right after this) rather than adding a new setting - this is the
        /// same class of "how many folders to work on at once during Inventory" tuning.
        /// </summary>
        public List<DiscoveredFolder> Discover()
        {
            ConcurrentBag<DiscoveredFolder> folders =
                new ConcurrentBag<DiscoveredFolder>();

            int skippedUnchanged = 0;

            _logger.Log("");
            _logger.Log("============== DISCOVERY START ==============");
            _logger.Log("NormalizedRoot : " + _config.NormalizedRoot);
            _logger.Log("Exists         : " + Directory.Exists(_config.NormalizedRoot));

            if (!Directory.Exists(_config.NormalizedRoot))
            {
                _logger.Log("Normalized folder does not exist.");
                _logger.Log("=============================================");

                return folders.ToList();
            }

            foreach (string systemFolder in
                Directory.GetDirectories(_config.NormalizedRoot))
            {
                string system =
                    Path.GetFileName(systemFolder);

                _logger.Log("SYSTEM : " + system);

                string[] clientFolders =
                    Directory.GetDirectories(systemFolder);

                Parallel.ForEach(
                    clientFolders,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism =
                            Math.Max(2, _config.InventoryFolderThreads)
                    },
                    clientFolder =>
                    {
                        string client =
                            Path.GetFileName(clientFolder);

                        try
                        {
                            foreach (string subFolder in
                                Directory.GetDirectories(clientFolder))
                            {
                                string subName =
                                    Path.GetFileName(subFolder);

                                if (YearMonthFolderName.IsMatch(subName))
                                {
                                    // No Enable level for this year-month - see class remarks. Register
                                    // it directly under the client, with an empty enable name.
                                    RegisterYearMonthFolder(
                                        subFolder, system, client, "", folders, ref skippedUnchanged);
                                }
                                else
                                {
                                    // Normal case: subFolder IS an Enable folder - descend one more
                                    // level for its year-months.
                                    string enable = subName;

                                    foreach (string yearMonthFolder in
                                        Directory.GetDirectories(subFolder))
                                    {
                                        RegisterYearMonthFolder(
                                            yearMonthFolder, system, client, enable, folders, ref skippedUnchanged);
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            // Per-client isolation, same philosophy as the rest of this codebase -
                            // one client's enumeration failure (permission denied, share hiccup)
                            // must not abort discovery for every other client.
                            _logger.Log(
                                "WARNING : Discovery failed for client '" + client + "' - " + ex.Message);
                        }
                    });
            }

            _logger.Log("");
            _logger.Log("TOTAL DISCOVERED FOLDERS : " + folders.Count);
            _logger.Log("SKIPPED (unchanged, checkpoint) : " + skippedUnchanged);
            _logger.Log("=============================================");

            return folders.ToList();
        }

        /// <summary>
        /// Shared by both folder shapes Discover() recognizes (with or without an Enable level) -
        /// checkpoint-skip check, DiscoveredFolder creation, and logging, all in one place so the two
        /// call sites can't drift out of sync with each other.
        /// </summary>
        private void RegisterYearMonthFolder(
            string yearMonthFolder,
            string system,
            string client,
            string enable,
            ConcurrentBag<DiscoveredFolder> folders,
            ref int skippedUnchanged)
        {
            DirectoryInfo info =
                new DirectoryInfo(yearMonthFolder);

            FileInfo[] files =
                info.GetFiles(
                    "*",
                    SearchOption.TopDirectoryOnly);

            if (_checkpoint.IsFolderUnchanged(info.FullName, files.Length))
            {
                Interlocked.Increment(ref skippedUnchanged);
                return;
            }

            // An EMPTY year-month folder is not discovered at all (2026-09-03,
            // notes/Folder_Cleanup.md). There is nothing to register and nothing to validate, but
            // registering it anyway created a FILE_BATCH_FOLDER row with no detail rows beneath it -
            // exactly the "records created with incorrect records" the folder cleanup exists to
            // remove, and it would have recreated them on the very next pass.
            //
            // This also restores an invariant this codebase already documented for itself (see the
            // 2026-08-15 diagnose_missing_inserts.sql notes): a year-month folder only ever gets
            // created on disk, and therefore should only ever get registered, once at least one file
            // has actually landed in it - there is no legitimate zero-files/zero-details row.
            //
            // Empty folders arise routinely and legitimately: every file in the folder was
            // quarantined, or archived after a successful load, or moved to its correct enable by
            // PlacementReconciler. None of those is a reason to register the folder afresh.
            if (files.Length == 0)
            {
                Interlocked.Increment(ref skippedUnchanged);
                return;
            }

            folders.Add(
                new DiscoveredFolder
                {
                    SourceSystem = system,
                    ClientName = client,
                    EnableName = enable,
                    FolderName = info.Name,
                    FolderPath = info.FullName,
                    Files = files.ToList()
                });

            _logger.Log(
                "CLIENT=" + client +
                " ENABLE=" + enable +
                " YM=" + info.Name +
                " FILES=" + files.Length);
        }
    }

    internal sealed class DiscoveredFolder
    {
        public string SourceSystem;

        public string ClientName;

        public string EnableName;

        public string FolderName;

        public string FolderPath;

        public List<FileInfo> Files;
    }
}