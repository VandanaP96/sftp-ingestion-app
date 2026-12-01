using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Writes one block describing EVERYTHING that decides what a run produces - the exe, the
    /// normalization settings, FILE_LIST.xlsx, the reachable source roots, and the size of each
    /// persistent cache - to the log and to <c>run-fingerprint-&lt;logFileName&gt;.txt</c> beside it.
    ///
    /// WHY (2026-10-14, notes/enableless.md): the same exe is run on two servers against the same
    /// share, and they produced different folders and files. The output of a run is a function of
    /// (share contents, exe, FILE_LIST.xlsx, normalizer.conf, and the history each server's caches
    /// carry). The first four can differ silently - a conf edited on one server only, a workbook
    /// copied at a different time, an older exe, a source root that one server cannot reach and
    /// skips with a single WARNING line. Comparing two of these files answers "are the two servers
    /// even running the same thing?" in seconds, before anyone has to compare folders.
    ///
    /// No credentials or Snowflake identifiers are written - only the settings that change how
    /// files are classified and placed.
    /// </summary>
    internal static class RunFingerprint
    {
        /// <param name="configuredSources">
        /// The source roots as CONFIGURED, before unreachable ones were dropped - a root one server
        /// cannot reach is skipped with a single warning, which is exactly the kind of silent
        /// difference this block exists to expose.
        /// </param>
        public static void Write(
            Config cfg,
            Logger log,
            FileListCatalog catalog,
            string logFolder,
            string fileListPath,
            string configPath,
            IList<SourceSpec> configuredSources)
        {
            try
            {
                List<string> lines = new List<string>();

                lines.Add("RUN FINGERPRINT - compare this block between servers; any line that differs explains a difference in output");
                lines.Add("Written       : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                lines.Add("Machine       : " + Environment.MachineName + " (user " + Environment.UserName + ")");
                lines.Add("runProcess    : " + cfg.RunProcess);

                string exe = Assembly.GetExecutingAssembly().Location;

                lines.Add("Exe           : " + Describe(exe));
                lines.Add("Config file   : " + (File.Exists(configPath) ? configPath : "(none - built-in defaults)"));
                lines.Add("Settings hash : " + Sha256Text(NormalizationSettings(cfg)));
                lines.Add("FILE_LIST     : " + Describe(fileListPath)
                          + (catalog == null
                                ? "  (NOT LOADED)"
                                : string.Format(
                                    CultureInfo.InvariantCulture,
                                    "  rows={0} clients={1} processingRoots={2}",
                                    catalog.RowCount, catalog.ClientCount, catalog.ProcessingRootCount)));

                foreach (SourceSpec s in configuredSources ?? cfg.Sources)
                {
                    lines.Add("Source        : " + (s.System ?? "(auto)") + " = " + s.Path
                              + (Directory.Exists(s.Path) ? "  (reachable)" : "  (NOT REACHABLE - skipped)"));
                }

                lines.Add("Output root   : " + cfg.OutputRoot);

                foreach (string setting in NormalizationSettings(cfg).Split('\n'))
                {
                    if (setting.Length > 0)
                        lines.Add("  " + setting);
                }

                lines.Add("Persistent state (history this server carries - two servers with different histories place files differently):");
                lines.Add("  normalized-sources.txt : " + LineCount(Default(cfg.NormalizedSourcesPath, cfg.OutputRoot, "normalized-sources.txt")));
                lines.Add("  scan-folder-cache.txt  : " + LineCount(Default(cfg.ScanFolderCachePath, cfg.OutputRoot, "scan-folder-cache.txt")));
                lines.Add("  pattern-row-lock.txt   : " + LineCount(Default(cfg.PatternRowLockPath, cfg.OutputRoot, "pattern-row-lock.txt")));
                lines.Add("  copied-hashes.txt      : " + LineCount(Default(cfg.CopiedHashesPath, cfg.OutputRoot, "copied-hashes.txt")));
                lines.Add("  checkpoint.txt         : " + LineCount(Default(cfg.CheckpointPath, cfg.OutputRoot, "checkpoint.txt"))
                          + "  (present = the previous scan did not finish)");

                log.Log("");

                foreach (string line in lines)
                    log.Log(line);

                log.Log("");

                string name =
                    string.IsNullOrWhiteSpace(cfg.LogFileName) ? Logger.DefaultFilePrefix : cfg.LogFileName.Trim();

                File.WriteAllLines(
                    Path.Combine(logFolder, "run-fingerprint-" + name + ".txt"),
                    lines.ToArray(),
                    new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                // Diagnostics only - never block a run over it.
                log.Log("WARNING : could not write the run fingerprint : " + ex.Message);
            }
        }

        /// <summary>
        /// Every setting that changes which files are taken in and where they are placed, one per
        /// line, in a fixed order. Deliberately excludes credentials, Snowflake identifiers, thread
        /// counts and paths that do not affect placement.
        /// </summary>
        private static string NormalizationSettings(Config cfg)
        {
            StringBuilder sb = new StringBuilder();

            sb.Append("minYear=").Append(cfg.MinYear).Append('\n');
            sb.Append("yearSource=").Append(cfg.YearFromModified ? "modified" : "filename").Append('\n');
            sb.Append("skipFolderNames=").Append(string.Join(",", cfg.SkipFolderNames)).Append('\n');
            sb.Append("includeFolderNames=").Append(string.Join(",", cfg.IncludeFolderNames)).Append('\n');
            sb.Append("outputFileMarkers=").Append(string.Join(",", cfg.OutputFileMarkers)).Append('\n');
            sb.Append("dataExtensions=").Append(string.Join(",", cfg.DataExtensions)).Append('\n');
            sb.Append("excludeFilePatterns=").Append(string.Join(",", cfg.ExcludeFilePatterns)).Append('\n');
            sb.Append("clientFuzzyMatchEnabled=").Append(cfg.ClientFuzzyMatchEnabled)
              .Append(" threshold=").Append(cfg.ClientFuzzyMatchThresholdPercent.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("fileEnableMatch=").Append(cfg.FileEnableMatchEnabled)
              .Append(" threshold=").Append(cfg.FileEnableMatchThresholdPercent.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("duplicateExtensionPriorityOrder=").Append(string.Join(",", cfg.DuplicateExtensionPriorityOrder)).Append('\n');
            sb.Append("patternRowLockEnabled=").Append(cfg.PatternRowLockEnabled).Append('\n');
            sb.Append("duplicateFileNameHandlingEnabled=").Append(cfg.DuplicateFileNameHandlingEnabled).Append('\n');
            sb.Append("minYearFallbackEnabled=").Append(cfg.MinYearFallbackEnabled)
              .Append(" forWeakEnables=").Append(cfg.MinYearFallbackForWeakEnables).Append('\n');
            sb.Append("reconcilePlacementOnRun=").Append(cfg.ReconcilePlacementOnRun)
              .Append(" reportOnly=").Append(cfg.ReconcilePlacementReportOnly).Append('\n');
            sb.Append("normalizedSourceRegistryEnabled=").Append(cfg.NormalizedSourceRegistryEnabled).Append('\n');
            sb.Append("scanFolderCacheEnabled=").Append(cfg.ScanFolderCacheEnabled).Append('\n');
            sb.Append("dryRun=").Append(cfg.DryRun).Append(" inputCandidatesOnly=").Append(cfg.InputCandidatesOnly).Append('\n');
            sb.Append("systemTokens=").Append(string.Join(",", cfg.SystemTokens)).Append('\n');

            return sb.ToString();
        }

        private static string Describe(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return (path ?? "") + "  (MISSING)";

            FileInfo fi = new FileInfo(path);

            return string.Format(
                CultureInfo.InvariantCulture,
                "{0}  size={1}  modified={2:yyyy-MM-dd HH:mm:ss}  sha256={3}",
                path, fi.Length, fi.LastWriteTime, Sha256File(path));
        }

        private static string Sha256File(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").Substring(0, 16);
            }
        }

        private static string Sha256Text(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text)))
                                   .Replace("-", "").Substring(0, 16);
            }
        }

        private static string Default(string configured, string outputRoot, string fileName)
        {
            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(outputRoot ?? "", fileName)
                : configured.Trim();
        }

        private static string LineCount(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return "(none)  " + path;

                long n = 0;

                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader r = new StreamReader(fs))
                {
                    while (r.ReadLine() != null)
                        n++;
                }

                return n.ToString("N0", CultureInfo.InvariantCulture) + " line(s)  " + path;
            }
            catch (Exception ex)
            {
                return "(unreadable: " + ex.Message + ")  " + path;
            }
        }
    }
}
