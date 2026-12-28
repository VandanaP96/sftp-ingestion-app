using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Builds a <see cref="Config"/> by layering: baked-in defaults &lt;- optional normalizer.conf
    /// &lt;- command-line args. The exe is standalone and runs on args alone; normalizer.conf is a
    /// plain key=value file (lists comma-separated) for tweaking things without a rebuild.
    ///
    /// Source roots can be given as "SYSTEM=path" (pinned) or just "path" (auto-detect). In the conf
    /// the "sources" key is a semicolon-separated list; on the command line --source is repeatable.
    /// </summary>
    internal static class ConfigLoader
    {
        public static Config Load(string[] args)
        {
            var cfg = new Config();

            string confPath = GetArg(args, "--config") ??
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "normalizer.conf");
            if (File.Exists(confPath))
                ApplyConfFile(cfg, confPath);

            ApplyArgs(cfg, args);
            return cfg;
        }

        private static void ApplyConfFile(Config cfg, string confPath)
        {
            foreach (var rawLine in File.ReadAllLines(confPath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();
                switch (key)
                {
                    case "sources": foreach (var s in val.Split(';')) AddSource(cfg, s); break;
                    case "sourceRoot": AddSource(cfg, val); break;     // legacy single root
                    case "outputRoot": if (val.Length > 0) cfg.OutputRoot = val; break;
                    case "fileListPath": if (val.Length > 0) cfg.FileListPath = val; break;
                    case "sharePointEnabled": cfg.SharePointEnabled = ParseBool(val, cfg.SharePointEnabled); break;
                    case "sharePointTenantId": cfg.SharePointTenantId = val; break;
                    case "sharePointClientId": cfg.SharePointClientId = val; break;
                    case "sharePointClientSecret": cfg.SharePointClientSecret = val; break;
                    case "sharePointSiteUrl": cfg.SharePointSiteUrl = val; break;
                    case "sharePointFilePath": if (val.Length > 0) cfg.SharePointFilePath = val; break;
                    case "sharePointLocalCachePath": cfg.SharePointLocalCachePath = val; break;
                    case "sharePointTimeoutSeconds": int spTimeout; if (int.TryParse(val, out spTimeout)) cfg.SharePointTimeoutSeconds = spTimeout; break;
                    case "sharePointMaxRetries": int spRetries; if (int.TryParse(val, out spRetries)) cfg.SharePointMaxRetries = spRetries; break;
                    case "sharePointRetryDelaySeconds": int spDelay; if (int.TryParse(val, out spDelay)) cfg.SharePointRetryDelaySeconds = spDelay; break;
                    case "clientFuzzyMatchEnabled": cfg.ClientFuzzyMatchEnabled = ParseBool(val, cfg.ClientFuzzyMatchEnabled); break;
                    case "clientFuzzyMatchThresholdPercent": double fuzzyThreshold; if (ParseDouble(val, out fuzzyThreshold)) cfg.ClientFuzzyMatchThresholdPercent = fuzzyThreshold; break;
                    case "minYear": int my; if (int.TryParse(val, out my)) cfg.MinYear = my; break;
                    case "yearSource": cfg.YearFromModified = ParseYearSource(val, cfg.YearFromModified); break;
                    case "skipFolderNames": cfg.SkipFolderNames = SplitList(val, cfg.SkipFolderNames); break;
                    case "includeFolderNames": cfg.IncludeFolderNames = SplitList(val, cfg.IncludeFolderNames); break;
                    case "outputFileMarkers": cfg.OutputFileMarkers = SplitList(val, cfg.OutputFileMarkers); break;
                    case "excludeFilePatterns": cfg.ExcludeFilePatterns = val.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList(); break;
                    case "dataExtensions": cfg.DataExtensions = SplitList(val, cfg.DataExtensions); break;
                    case "systemTokens": cfg.SystemTokens = SplitList(val, cfg.SystemTokens); break;
                    case "dryRun": cfg.DryRun = ParseBool(val, cfg.DryRun); break;
                    case "inputCandidatesOnly": cfg.InputCandidatesOnly = ParseBool(val, cfg.InputCandidatesOnly); break;
                    case "loopSeconds": int li; if (int.TryParse(val, out li)) cfg.LoopSeconds = li; break;
                    case "previewPollSeconds": int pp; if (int.TryParse(val, out pp)) cfg.PreviewPollSeconds = pp; break;
                    case "previewStage": if (!string.IsNullOrWhiteSpace(val)) cfg.PreviewStage = val.Trim(); break;
                    case "previewMaxMb": int pm; if (int.TryParse(val, out pm)) cfg.PreviewMaxMb = pm; break;
                    case "previewKeepHours": int pk; if (int.TryParse(val, out pk)) cfg.PreviewKeepHours = pk; break;
                    // Left as the raw value here - normalized/validated centrally by
                    // Program.ValidateConfiguration (via Config.NormalizeAndValidateRunProcess) so an
                    // invalid value is caught with a clear startup error, the same way it would be
                    // whether set via normalizer.conf or --run-process.
                    case "runProcess": cfg.RunProcess = val; break;
                    case "logFileName": cfg.LogFileName = val; break;
                    // ---------------------------------------------------
                    // SnowCLI Configuration
                    // ---------------------------------------------------

                    case "snowflakeEnabled":
                        cfg.SnowflakeEnabled = ParseBool(val, cfg.SnowflakeEnabled);
                        break;

                    case "snowCliPath":
    cfg.SnowCliPath = val;
    break;

case "snowConnection":
    cfg.SnowConnection = val;
    break;

                    case "snowflakeHost":
                        cfg.snowflakeHost = val;
                        break;

                    case "snowflakeAccount":
    cfg.SnowflakeAccount = val;
    break;

case "snowflakeUser":
    cfg.SnowflakeUser = val;
    break;

case "snowflakeWarehouse":
    cfg.SnowflakeWarehouse = val;
    break;

case "snowflakeRole":
    cfg.SnowflakeRole = val;
    break;

case "snowflakeAuthenticator":
    cfg.SnowflakeAuthenticator = val;
    break;

case "snowflakePrivateKeyFile":
    cfg.SnowflakePrivateKeyFile = val;
    break;

case "stageUploadThreads":
    int stageThreads;
    if (int.TryParse(val, out stageThreads))
        cfg.StageUploadThreads = stageThreads;
    break;

case "maxSnowCliProcesses":
    int maxCli;
    if (int.TryParse(val, out maxCli))
        cfg.MaxSnowCliProcesses = maxCli;
    break;


                    case "RetryMaxAttempts":
                        int retryAttempts;
                        if (int.TryParse(val, out retryAttempts))
                        {
                            cfg.RetryMaxAttempts = retryAttempts;
                        }
                        break;

                    case "RetryDelayMilliseconds":
                        int retryDelay;
                        if (int.TryParse(val, out retryDelay))
                        {
                            cfg.RetryDelayMilliseconds = retryDelay;
                        }
                        break;

                    case "RetryUseExponentialBackoff":
                        cfg.RetryUseExponentialBackoff =
                            ParseBool(
                                val,
                                cfg.RetryUseExponentialBackoff);
                        break;

                    case "snowflakeCommandTimeoutSeconds":
                        int cmdTimeout;
                        if (int.TryParse(val, out cmdTimeout))
                        {
                            cfg.SnowflakeCommandTimeoutSeconds = cmdTimeout;
                        }
                        break;

                    case "snowCliTimeoutSeconds":
                        int cliTimeout;
                        if (int.TryParse(val, out cliTimeout))
                        {
                            cfg.SnowCliTimeoutSeconds = cliTimeout;
                        }
                        break;



                    case "snowflakeDatabase":
                        cfg.SnowflakeDatabase = val;
                        break;

                    case "snowflakeSchema":
                        cfg.SnowflakeSchema = val;
                        break;

                    case "snowflakeStage":
                        cfg.SnowflakeStage = val;
                        break;

                    case "normalizedRoot":
                        cfg.NormalizedRoot = val;
                        break;

                    case "archiveRoot":
                        cfg.ArchiveRoot = val;
                        break;

                    case "archivePeriodDays":
                        int archivePeriodDays;
                        if (int.TryParse(val, out archivePeriodDays))
                        {
                            cfg.ArchivePeriodDays = archivePeriodDays;
                        }
                        break;

                    case "placementMode":
                        cfg.PlacementMode = val;
                        break;

                    case "clientEnableMatchReportPath":
                        cfg.ClientEnableMatchReportPath = val;
                        break;

                    case "archiveRejectRoot":
                        cfg.ArchiveRejectRoot = val;
                        break;

                    case "archiveRejectPeriodDays":
                        int archiveRejectPeriodDays;
                        if (int.TryParse(val, out archiveRejectPeriodDays))
                        {
                            cfg.ArchiveRejectPeriodDays = archiveRejectPeriodDays;
                        }
                        break;

                    case "normalizedSourceRegistryEnabled":
                        cfg.NormalizedSourceRegistryEnabled =
                            ParseBool(val, cfg.NormalizedSourceRegistryEnabled);
                        break;

                    case "normalizedSourcesPath":
                        cfg.NormalizedSourcesPath = val;
                        break;

                    case "reconcilePlacementReportOnly":
                        cfg.ReconcilePlacementReportOnly =
                            ParseBool(val, cfg.ReconcilePlacementReportOnly);
                        break;

                    case "reconcilePlacementOnRun":
                        cfg.ReconcilePlacementOnRun = ParseBool(val, cfg.ReconcilePlacementOnRun);
                        break;

                    case "quarantineEmptyFiles":
                        cfg.QuarantineEmptyFiles = ParseBool(val, cfg.QuarantineEmptyFiles);
                        break;

                    case "skipEmptyFiles":
                        cfg.SkipEmptyFiles = ParseBool(val, cfg.SkipEmptyFiles);
                        break;

                    case "quarantineRoot":
                        cfg.QuarantineRoot = val;
                        break;

                    case "activityFlushThreshold":
                        int activityFlushThreshold;
                        if (int.TryParse(val, out activityFlushThreshold))
                        {
                            cfg.ActivityFlushThreshold = activityFlushThreshold;
                        }
                        break;

                    case "dateValidationYearSpan":
                        int dateSpan;
                        if (int.TryParse(val, out dateSpan))
                        {
                            cfg.DateValidationYearSpan = dateSpan;
                        }
                        break;

                    case "headerTable":
                        cfg.HeaderTable = val;
                        break;

                    case "folderTable":
                        cfg.FolderTable = val;
                        break;

                    case "detailTable":
                        cfg.DetailTable = val;
                        break;

                    case "activityTable":
                        cfg.ActivityTable = val;
                        break;

                

                    case "scannerFolderThreads":
    int sft;
    if (int.TryParse(val, out sft))
        cfg.ScannerFolderThreads = sft;
    break;

case "scannerFileThreads":
    int sfile;
    if (int.TryParse(val, out sfile))
        cfg.ScannerFileThreads = sfile;
    break;

case "inventoryFolderThreads":
    int inventoryThreads;
    if (int.TryParse(val, out inventoryThreads))
    {
        cfg.InventoryFolderThreads = inventoryThreads;
    }
    break;

case "snowCliThreads":
    int snowThreads;
    if (int.TryParse(val, out snowThreads))
    {
        cfg.SnowCliThreads = snowThreads;
    }
    break;    

case "inventoryFileThreads":
    int ifile;
    if (int.TryParse(val, out ifile))
        cfg.InventoryFileThreads = ifile;
    break;

case "renameThreads":
    int rt;
    if (int.TryParse(val, out rt))
        cfg.RenameThreads = rt;
    break;

case "scannerTraversalThreads":
    int stt;
    if (int.TryParse(val, out stt))
        cfg.ScannerTraversalThreads = stt;
    break;

case "verboseScanLogging":
    cfg.VerboseScanLogging = ParseBool(val, cfg.VerboseScanLogging);
    break;

case "checkpointEnabled":
    cfg.CheckpointEnabled = ParseBool(val, cfg.CheckpointEnabled);
    break;

case "checkpointPath":
    cfg.CheckpointPath = val;
    break;

case "inventoryCheckpointEnabled":
    cfg.InventoryCheckpointEnabled = ParseBool(val, cfg.InventoryCheckpointEnabled);
    break;

case "inventoryCheckpointPath":
    cfg.InventoryCheckpointPath = val;
    break;

case "scanFolderCacheEnabled":
    cfg.ScanFolderCacheEnabled = ParseBool(val, cfg.ScanFolderCacheEnabled);
    break;

case "scanFolderCachePath":
    cfg.ScanFolderCachePath = val;
    break;

case "inventoryFileHashCacheEnabled":
    cfg.InventoryFileHashCacheEnabled = ParseBool(val, cfg.InventoryFileHashCacheEnabled);
    break;

case "inventoryFileHashCachePath":
    cfg.InventoryFileHashCachePath = val;
    break;

case "fileEnableMatch":
    cfg.FileEnableMatchEnabled = ParseBool(val, cfg.FileEnableMatchEnabled);
    break;

case "fileEnableMatchThresholdPercent":
    double fileEnableMatchThreshold;
    if (ParseDouble(val, out fileEnableMatchThreshold))
        cfg.FileEnableMatchThresholdPercent = fileEnableMatchThreshold;
    break;

case "duplicateExtensionPriorityOrder":
    cfg.DuplicateExtensionPriorityOrder = SplitList(val, cfg.DuplicateExtensionPriorityOrder);
    break;

case "patternRowLockEnabled":
    cfg.PatternRowLockEnabled = ParseBool(val, cfg.PatternRowLockEnabled);
    break;

case "patternRowLockPath":
    cfg.PatternRowLockPath = val;
    break;

case "duplicateFileNameHandlingEnabled":
    cfg.DuplicateFileNameHandlingEnabled =
        ParseBool(val, cfg.DuplicateFileNameHandlingEnabled);
    break;

case "duplicateRelistMarkers":
    cfg.DuplicateRelistMarkers = SplitList(val, cfg.DuplicateRelistMarkers);
    break;

case "duplicateSkipMarkers":
    cfg.DuplicateSkipMarkers = SplitList(val, cfg.DuplicateSkipMarkers);
    break;

case "duplicateTimestampPrefixFormat":
    if (!string.IsNullOrWhiteSpace(val))
        cfg.DuplicateTimestampPrefixFormat = val.Trim();
    break;

case "minYearFallbackEnabled":
    cfg.MinYearFallbackEnabled = ParseBool(val, cfg.MinYearFallbackEnabled);
    break;

case "minYearFallbackForWeakEnables":
    cfg.SetWeakEnableScope(val);
    break;

case "conditionOnlyFileCleanup":
    cfg.ConditionOnlyFileCleanup = ParseBool(val, cfg.ConditionOnlyFileCleanup);
    break;

case "confirmedFilePatterns":
    cfg.ConfirmedFilePatterns = (val ?? "").Trim();
    break;

case "patternChangeForwardOnly":
    cfg.PatternChangeForwardOnly = ParseBool(val, cfg.PatternChangeForwardOnly);
    break;

case "patternHistoryPath":
    cfg.PatternHistoryPath = val;
    break;

case "archiveExtractionEnabled":
    cfg.ArchiveExtractionEnabled = ParseBool(val, cfg.ArchiveExtractionEnabled);
    break;

case "archiveExtensions":
    cfg.ArchiveExtensions = Config.ParseExtensionList(val, cfg.ArchiveExtensions);
    break;

case "archiveTempFolder":
    cfg.ArchiveTempFolder = (val ?? "").Trim();
    break;

case "archiveMemberRegistryPath":
    cfg.ArchiveMemberRegistryPath = (val ?? "").Trim();
    break;

case "passwordRemovalEnabled":
    cfg.PasswordRemovalEnabled = ParseBool(val, cfg.PasswordRemovalEnabled);
    break;

case "passwordClientsPath":
    cfg.PasswordClientsPath = (val ?? "").Trim();
    break;

case "passwordSweepStatePath":
    cfg.PasswordSweepStatePath = (val ?? "").Trim();
    break;

case "passwordLockedReportEnabled":
    cfg.PasswordLockedReportEnabled = ParseBool(val, cfg.PasswordLockedReportEnabled);
    break;

case "patternChangePrompt":
    cfg.PatternChangePrompt = ParseBool(val, cfg.PatternChangePrompt);
    break;

case "patternChangePromptTimeoutSeconds":
    {
        int secs;
        if (int.TryParse((val ?? "").Trim(), out secs) && secs > 0) cfg.PatternChangePromptTimeoutSeconds = secs;
    }
    break;

case "logFolder":
    cfg.LogFolder = val;
    break;

case "copiedHashesPath":
    cfg.CopiedHashesPath = val;
    break;

case "inventoryCsvPath":
    cfg.InventoryCsvPath = val;
    break;

case "misplacedFilesPath":
    cfg.MisplacedFilesPath = val;
    break;

case "normalizedFilesInventoryPath":
    cfg.NormalizedFilesInventoryPath = val;
    break;

case "normalizedFilesInventoryMaxRows":
    int nfimr;
    if (int.TryParse(val, out nfimr))
        cfg.NormalizedFilesInventoryMaxRows = nfimr;
    break;

case "uploadThreads":
    int ut;
    if (int.TryParse(val, out ut))
        cfg.UploadThreads = ut;
    break;

case "stageFolderMappingEnabled":
    cfg.StageFolderMappingEnabled = ParseBool(val, cfg.StageFolderMappingEnabled);
    break;

case "stageFolderMappingPath":
    cfg.StageFolderMappingPath = val;
    break;

case "stageFolderMappingRefreshHours":
    int sfmRefresh;
    if (int.TryParse(val, out sfmRefresh))
        cfg.StageFolderMappingRefreshHours = sfmRefresh;
    break;

case "stageFolderMappingMissingAction":
    if (!string.IsNullOrWhiteSpace(val))
        cfg.StageFolderMappingMissingAction = val.Trim();
    break;

case "cfgClientTable":
    if (!string.IsNullOrWhiteSpace(val))
        cfg.CfgClientTable = val.Trim();
    break;

case "cfgEnableTable":
    if (!string.IsNullOrWhiteSpace(val))
        cfg.CfgEnableTable = val.Trim();
    break;

case "orphanFolderRowCleanupOnRun":
    cfg.OrphanFolderRowCleanupOnRun = ParseBool(val, cfg.OrphanFolderRowCleanupOnRun);
    break;
                }
            }
        }

        private static void ApplyArgs(Config cfg, string[] args)
        {
            foreach (var s in GetAllArgs(args, "--source")) AddSource(cfg, s);
            string o = GetArg(args, "--out"); if (o != null) cfg.OutputRoot = o;
            string f = GetArg(args, "--filelist"); if (f != null) cfg.FileListPath = f;
            string y = GetArg(args, "--min-year"); if (y != null) cfg.MinYear = int.Parse(y);
            string ys = GetArg(args, "--year-source"); if (ys != null) cfg.YearFromModified = ParseYearSource(ys, cfg.YearFromModified);
            string l = GetArg(args, "--loop"); if (l != null) cfg.LoopSeconds = int.Parse(l);
            string rp = GetArg(args, "--run-process"); if (rp != null) cfg.RunProcess = rp;
            string lfn = GetArg(args, "--log-file-name"); if (lfn != null) cfg.LogFileName = lfn;
            if (HasFlag(args, "--dry-run")) cfg.DryRun = true;
            if (HasFlag(args, "--review-pattern-changes")) cfg.ReviewPatternChanges = true;
            if (HasFlag(args, "--input-only")) cfg.InputCandidatesOnly = true;
        }

        // A spec is "SYSTEM=path" when the part before '=' is a short token with no path separators
        // (e.g. MCD1); otherwise the whole value is the path (handles UNC/drive paths with no '=').
        private static void AddSource(Config cfg, string raw)
        {
            if (raw == null) return;
            raw = raw.Trim();
            if (raw.Length == 0) return;

            string system = null, path = raw;
            int eq = raw.IndexOf('=');
            if (eq > 0)
            {
                string left = raw.Substring(0, eq).Trim();
                string right = raw.Substring(eq + 1).Trim();
                if (right.Length > 0 && left.Length > 0 && left.IndexOfAny(new[] { '\\', '/', ':' }) < 0)
                {
                    system = left.ToUpperInvariant();
                    path = right;
                }
            }
            cfg.Sources.Add(new SourceSpec(path, system));
        }

        private static List<string> SplitList(string val, List<string> fallback)
        {
            var list = val.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            return list.Count > 0 ? list : fallback;
        }

        private static bool ParseBool(string val, bool fallback)
        {
            bool b;
            return bool.TryParse(val, out b) ? b : fallback;
        }

        private static bool ParseDouble(string val, out double result)
        {
            return double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out result);
        }

        // "modified" -> true, "filename" -> false, anything else keeps the current value.
        private static bool ParseYearSource(string val, bool fallback)
        {
            if (val.Equals("modified", StringComparison.OrdinalIgnoreCase)) return true;
            if (val.Equals("filename", StringComparison.OrdinalIgnoreCase)) return false;
            return fallback;
        }

        private static string GetArg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        private static List<string> GetAllArgs(string[] args, string name)
        {
            var list = new List<string>();
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) list.Add(args[i + 1]);
            return list;
        }

        private static bool HasFlag(string[] args, string name)
        {
            return args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
    }
}
