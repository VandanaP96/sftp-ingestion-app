using System;
using System.Collections.Generic;
using System.Linq;

namespace Meduit.ShareNormalizer
{

    /// <summary>One root to crawl, optionally pinned to a system (e.g. MCD1) instead of auto-detecting.</summary>
    internal sealed class SourceSpec
    {
        public string Path;
        public string System;   // explicit system override (MCD1/MCD2/...), or null to auto-detect

        public SourceSpec(string path, string system)
        {
            Path = path;
            System = system;
        }
    }

    /// <summary>
    /// All runtime settings for a scan. Every value has a baked-in default; an optional
    /// <c>normalizer.conf</c> file and then command-line args layer on top (see <see cref="ConfigLoader"/>).
    /// </summary>
    internal sealed class Config
    {



        #region Existing Configuration
        /// <summary>
        /// Roots to crawl. Each may be pinned to a system - on the real share the system is the top
        /// folder (FCS=MCD1, IMC\IMC=MCD2, ABS=MCD3), so we point straight at those and tag them.
        /// </summary>
        public List<SourceSpec> Sources = new List<SourceSpec>();

        /// <summary>Where the normalized tree, inventory and log are written. Required.</summary>
        public string OutputRoot = "";

        /// <summary>
        /// Path to FILE_LIST.xlsx - the authority for system (MCD1/MCD2/MCD3/BOPC) bucketing and the
        /// source of client + enable enrichment. Blank = look for FILE_LIST.xlsx beside the exe.
        /// Ignored as the PRIMARY source (used only as the pre-SharePoint fallback location) when
        /// <see cref="SharePointEnabled"/> is true - see the SharePoint settings below.
        /// </summary>
        public string FileListPath = "";

        /// <summary>
        /// The full path of the local FILE_LIST.xlsx: <see cref="FileListPath"/> when absolute; a
        /// RELATIVE value (the shipped conf says "FILE_LIST.xlsx") is taken relative to the EXE's
        /// folder; blank = FILE_LIST.xlsx beside the exe.
        ///
        /// Fixed 2026-11-24: a relative value used to resolve against the process's CURRENT
        /// directory, which for a scheduled task is wherever "Start in" points (often not the exe
        /// folder) - so replacing the workbook beside the exe could leave the run reading another,
        /// older copy, with nothing in the log to say which file was used. The load now logs the
        /// full path and its last-modified time.
        /// </summary>
        public string ResolveLocalFileListPath()
        {
            string path = (FileListPath ?? "").Trim();

            if (path.Length == 0)
                return System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FILE_LIST.xlsx");

            if (System.IO.Path.IsPathRooted(path))
                return path;

            return System.IO.Path.GetFullPath(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path));
        }

        /// <summary>
        /// When true, FILE_LIST.xlsx is downloaded from SharePoint (Microsoft Graph, app-only
        /// client-credentials auth) into a local cache instead of being read directly from
        /// <see cref="FileListPath"/> - see SharePoint\SharePointFileListDownloader.cs. A failed
        /// download (SharePoint unreachable, or the workbook locked/open for editing) retries with
        /// backoff and then falls back to the last successfully cached copy rather than failing the
        /// run - see <see cref="SharePointLocalCachePath"/>.
        /// </summary>
        public bool SharePointEnabled = false;

        /// <summary>Azure AD tenant ID (or verified domain, e.g. "meduit.onmicrosoft.com") that owns the app registration used for Graph auth.</summary>
        public string SharePointTenantId = "";

        /// <summary>Azure AD app registration (client) ID - must be granted Sites.Read.All (or Sites.Selected) application permission on the target site.</summary>
        public string SharePointClientId = "";

        /// <summary>
        /// Azure AD app registration client secret. SENSITIVE - treat exactly like
        /// SnowflakePrivateKeyFile below: never log it, never widen its exposure (echo into
        /// logs/PRs), even though it sits in a plain-text conf file on disk.
        /// </summary>
        public string SharePointClientSecret = "";

        /// <summary>The SharePoint site FILE_LIST.xlsx lives on, e.g. "https://meduit.sharepoint.com/sites/MDM".</summary>
        public string SharePointSiteUrl = "";

        /// <summary>FILE_LIST.xlsx's path within the site's default document library, e.g. "Shared Documents/FILE_LIST.xlsx".</summary>
        public string SharePointFilePath = "FILE_LIST.xlsx";

        /// <summary>
        /// Local cache of the last successfully downloaded FILE_LIST.xlsx. Blank (default) =
        /// "&lt;OutputRoot&gt;\FILE_LIST_sharepoint_cache.xlsx". Written atomically (temp file +
        /// rename) on every successful download, and served as-is (with a warning logged) whenever
        /// every download attempt in a run fails.
        /// </summary>
        public string SharePointLocalCachePath = "";

        /// <summary>Timeout, in seconds, for each SharePoint/Graph HTTP call (token acquisition + file download).</summary>
        public int SharePointTimeoutSeconds = 60;

        /// <summary>Download attempts before falling back to the local cache (see SharePointLocalCachePath).</summary>
        public int SharePointMaxRetries = 5;

        /// <summary>Base delay, in seconds, between SharePoint download retries (doubles after each attempt).</summary>
        public int SharePointRetryDelaySeconds = 10;

        /// <summary>
        /// Client-folder fuzzy-matching fallback (see FileListCatalog class remarks and
        /// notes/Sharepoint_Fuzzy_Requirement.md): when true, a path segment with no EXACT match to
        /// any "folder name" row on the file's own system sheet falls back to the closest catalog
        /// client name (edit-distance similarity, same system only, deepest segment first - same
        /// scoping rules as the exact match), PROVIDED its similarity is &gt;=
        /// <see cref="ClientFuzzyMatchThresholdPercent"/>. Off by default; exact match remains the
        /// primary, safest rule.
        /// </summary>
        public bool ClientFuzzyMatchEnabled = false;

        /// <summary>Minimum similarity percent (0-100) for the fuzzy client-folder fallback above. Default 95.</summary>
        public double ClientFuzzyMatchThresholdPercent = 95.0;

        /// <summary>
        /// Only keep files from this year or later (0 = no filter). The year is taken from a year
        /// folder in the path, else a date in the filename, else last-modified. Older year folders
        /// are pruned during the crawl so we never descend into them.
        /// </summary>
        public int MinYear = 0;

        /// <summary>
        /// How the yyyy-MM bucket and the recency year are decided (see <see cref="Classifier.ResolveEffectiveDate"/>):
        ///   true  (yearSource=modified) - Default. Prefers the SHARE'S OWN FOLDER STRUCTURE over
        ///         filesystem metadata: an MMDDYY date-stamp folder closest to the file (e.g. "041026",
        ///         or embedded in "042126 - RELIST FROM 041726"), else a month-name folder (e.g.
        ///         "01. JANUARY") combined with the nearest ancestor bare-year folder, else a plausible
        ///         date found in the FILENAME itself, else (as a LAST resort, only when none of the
        ///         first three signals found anything at all) the file's own Date Modified, else
        ///         finally the current run's date. Folder structure is preferred over Date Modified as
        ///         the PRIMARY signal because copy/extract/zip tools do not reliably preserve
        ///         timestamps across machines, which used to make the exact same share normalize
        ///         differently on different boxes (see notes/year_month_creation.md) - but falling all
        ///         the way back to "today" when literally nothing else is available let a file with no
        ///         date anywhere in its path or name (and a genuinely old Date Modified) masquerade as
        ///         current, silently bypassing MinYear entirely (see notes/Normalized_Date_Issue.md).
        ///   false (yearSource=filename) - legacy: a date in the filename wins, else last-modified.
        /// </summary>
        public bool YearFromModified = true;

        /// <summary>In-flight working folders to skip entirely (they hold files mid-write).</summary>
        public List<string> SkipFolderNames = new List<string>
            { "to process", "2 process", "in process", "in-process", "inflight", "working", "temp" };

        /// <summary>
        /// The inverse of <see cref="SkipFolderNames"/>: when non-empty, only paths that contain at
        /// least one of these folder names are read at all (e.g. "PROCESSED" - only the settled tree,
        /// never a client's other top-level folders). Empty (default) = no restriction.
        /// </summary>
        public List<string> IncludeFolderNames = new List<string>();

        /// <summary>Filename markers that hint a legacy OUTPUT/ack file (Kind=OUTPUT_CANDIDATE).</summary>
        public List<string> OutputFileMarkers = new List<string>
            { "ack", "acknowledg", "_out", "output", "reject", "error", "_err", "response", "confirm", "receipt", "result" };

        /// <summary>
        /// Filename patterns to NOT copy at all (acknowledgment / message / output files). A plain
        /// pattern matches as a case-insensitive suffix (e.g. ".ack.txt", ".msg"); a pattern with '*'
        /// is a wildcard over the whole name. Empty = exclude nothing. Configured in normalizer.conf.
        /// </summary>
        public List<string> ExcludeFilePatterns = new List<string>();

        /// <summary>Extensions treated as data files when flagging input candidates.</summary>
        public List<string> DataExtensions = new List<string>
            { ".txt", ".csv", ".dat", ".pde", ".prn", ".xlsx", ".xls", ".zip", ".fixed", ".asc" };

        /// <summary>Tokens used to detect the system from the folder path (fallback when no FILE_LIST).</summary>
        public List<string> SystemTokens = new List<string> { "MCD1", "MCD2", "MCD3", "BOPC" };

        /// <summary>true = scan + inventory only, copy nothing.</summary>
        public bool DryRun = false;

        /// <summary>true = copy only files flagged INPUT_CANDIDATE (everything is still inventoried).</summary>
        public bool InputCandidatesOnly = false;

        /// <summary>0 = run once and exit; &gt;0 = re-scan every N seconds.</summary>
        public int LoopSeconds = 0;

        /// <summary>
        /// Controls which phase(s) of the process run this invocation (2026-08-22, see
        /// notes/Config_Driven_Process.txt) - one of "ALL" (default: scan+normalize, Inventory,
        /// Rename, StageUpload, ArchiveCleanup - unchanged, full existing behavior), "Inventory"
        /// (scan+normalize and Inventory table inserts only - skips Rename/StageUpload/
        /// ArchiveCleanup entirely, not even a no-op pass), or "RenameAndStageUpload" (skips scanning
        /// AND Inventory entirely - goes straight to Rename+StageUpload+ArchiveCleanup against
        /// whatever is already registered in Snowflake, so a rename/upload-only run does not have to
        /// wait for a fresh multi-hour scan/inventory pass first). Case-insensitive; spaces are
        /// ignored (so "Rename And Stage Upload" also matches) - see
        /// Config.NormalizeAndValidateRunProcess. ArchiveCleanup travels with RenameAndStageUpload
        /// (not Inventory) since it only ever acts on rows StageUploadService already marked
        /// ARCHIVED, independent of any fresh Inventory pass.
        /// </summary>
        public string RunProcess = "ALL";

        /// <summary>
        /// Log file NAME PREFIX (2026-08-22, see notes/Config_Driven_Process.txt) - blank (default)
        /// keeps the original file name, <see cref="Logger.DefaultFilePrefix"/> ("normalize"),
        /// producing "normalize_ddMMyyyy.log" exactly as before this setting existed. Set this to a
        /// distinct value per process when running two ShareNormalizer.exe instances against the SAME
        /// outputRoot at the same time (e.g. one with runProcess=Inventory using
        /// logFileName=normalize_inventory, another with runProcess=RenameAndStageUpload using
        /// logFileName=normalize_stage_upload) - each then writes its own
        /// "&lt;logFileName&gt;_ddMMyyyy.log", so the two processes never contend for the same file
        /// handle. Also settable via --log-file-name on the command line.
        /// </summary>
        public string LogFileName = "";

        public const string RunProcessAll = "ALL";
        public const string RunProcessInventory = "INVENTORY";
        public const string RunProcessRenameAndStageUpload = "RENAMEANDSTAGEUPLOAD";

        /// <summary>
        /// Normalizes a raw RunProcess config value (case/space-insensitive) to one of the three
        /// canonical RunProcess* constants above, or returns null if it doesn't match any recognized
        /// value - callers should treat null as a hard configuration error (see
        /// Program.ValidateConfiguration) rather than silently defaulting to ALL or to nothing, since
        /// either silent fallback could cause a run to skip work the user actually needed.
        /// </summary>
        public static string NormalizeAndValidateRunProcess(string rawValue)
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                return RunProcessAll;
            }

            string compact =
                rawValue.Replace(" ", "").Replace("-", "").Replace("_", "").ToUpperInvariant();

            if (compact == RunProcessAll)
            {
                return RunProcessAll;
            }

            if (compact == RunProcessInventory)
            {
                return RunProcessInventory;
            }

            if (compact == RunProcessRenameAndStageUpload ||
                compact == "RENAMINGANDSTAGEUPLOAD")
            {
                return RunProcessRenameAndStageUpload;
            }

            return null;
        }

        public bool RunProcessIncludesScanAndInventory()
        {
            return RunProcess == RunProcessAll || RunProcess == RunProcessInventory;
        }

        public bool RunProcessIncludesRenameAndStageUpload()
        {
            return RunProcess == RunProcessAll || RunProcess == RunProcessRenameAndStageUpload;
        }

        /// <summary>
/// Parallelism across entries in `sources` (MCD1/MCD2/MCD3/BOPC) during the scan - there is no
/// benefit setting this higher than the number of `sources` actually configured.
/// </summary>
public int ScannerFolderThreads = 4;

/// <summary>
/// Only checked at startup as a sanity value (must be &gt;= 1, see WorkflowService's health checks) -
/// does NOT itself control any parallelism. The settings that actually do are
/// InventoryFolderThreads / InventoryFileThreads below.
/// </summary>
public int InventoryThreads = 8;

/// <summary>
/// Parallelism across files+folders within ONE source root's crawl - the main scan-speed knob.
/// See the "Parallel Processing" comments in normalizer.conf for tuning guidance (network-share
/// contention vs. CPU-bound hashing).
/// </summary>
public int ScannerFileThreads = 8;

/// <summary>
/// Inventory parallel folder processing.
/// </summary>
public int InventoryFolderThreads = 4;

/// <summary>
/// Inventory parallel file processing.
/// </summary>
public int InventoryFileThreads = 8;

/// <summary>
/// Rename jobs running simultaneously.
/// </summary>
public int RenameThreads = 4;

/// <summary>
/// Parallelism of the directory-TREE WALK itself within one source root (distinct from
/// <see cref="ScannerFolderThreads"/>, which is parallelism ACROSS source roots, and
/// <see cref="ScannerFileThreads"/>, which is parallelism across files once discovered). On a share
/// with many small folders (a handful of files each), folder-enumeration round-trip latency - not
/// file hashing - is the dominant cost, so this can safely be set higher than a CPU-bound thread
/// count would suggest.
/// </summary>
public int ScannerTraversalThreads = 16;

/// <summary>
/// true = log every "Enumerating directories/files" / "...completed" pair during the folder walk
/// (very high volume - one pair per folder). false (default) = log only "Scanning Folder" plus
/// warnings/errors. Turn on only for deep diagnosis of a stuck/slow share.
/// </summary>
public bool VerboseScanLogging = false;

/// <summary>
/// true = write a checkpoint record (see <see cref="CheckpointPath"/>) each time a folder's own
/// files finish processing, so a crash/restart can skip already-completed folders instead of
/// re-walking and re-hashing the whole tree. The checkpoint file is deleted once <c>RunOnce</c>
/// completes normally - if it exists at startup, the previous run did not finish.
/// </summary>
public bool CheckpointEnabled = false;

/// <summary>
/// Where the checkpoint file lives. Blank (default) = "&lt;OutputRoot&gt;\checkpoint.txt". Plain
/// text, one completed folder's full path per line - same append-only style as copied-hashes.txt.
/// </summary>
public string CheckpointPath = "";

/// <summary>
/// true (default) = once every file in a normalized YEAR-MONTH folder has been registered in
/// Snowflake with zero failures, remember that folder's file count and skip re-discovering (and
/// therefore re-hashing) its files on every future Inventory pass, as long as the count still
/// matches. Without this, InventoryService re-hashes the ENTIRE normalized tree - not just what
/// changed - on every single pass (the incremental per-source pass, any coalesced re-run, AND the
/// final synchronous pass), so run time grows with the ALL-TIME cumulative size of the normalized
/// output, not with each run's new-file volume - unsustainable for a job scheduled daily against a
/// share that keeps accumulating. A folder whose file count changes (a new file arrives, or a file
/// is moved out to quarantine) is automatically reprocessed - see InventoryFolderCheckpoint.
/// </summary>
public bool InventoryCheckpointEnabled = true;

/// <summary>
/// Where the Inventory checkpoint file lives. Blank (default) =
/// "&lt;OutputRoot&gt;\inventory-checkpoint.txt". Plain text, "&lt;fileCount&gt;|&lt;folderPath&gt;"
/// per line - unlike CheckpointPath above, this file is NOT deleted at the end of a clean run; it is
/// a permanent skip-ahead cache meant to persist across every future scheduled run, not just to
/// survive one crash.
/// </summary>
public string InventoryCheckpointPath = "";

/// <summary>
/// true (default) = once a folder's own files are processed with a given file count, skip
/// re-walking/re-hashing/re-copying that folder on every future run - unless its file count
/// changes. Unlike CheckpointEnabled above (which only survives a crash mid-scan, deleted once
/// the scan finishes cleanly), this cache is permanent and is what keeps a re-run - or a
/// scheduled daily run - from redoing an already-clean multi-hour walk from scratch just because
/// the process was later killed during the Snowflake half. Scoped to a fingerprint of the
/// config/FILE_LIST.xlsx inputs that can change a file's classification - any change there
/// invalidates the whole cache automatically. See ScanFolderCache.
/// </summary>
public bool ScanFolderCacheEnabled = true;

/// <summary>
/// Where the scan folder cache file lives. Blank (default) = "&lt;OutputRoot&gt;\scan-folder-cache.txt".
/// </summary>
public string ScanFolderCachePath = "";

/// <summary>
/// true (default) = cache each file's SHA-256 hash against its (path, LastWriteTimeUtc, Length),
/// permanently, across every run - added 2026-08-23 (see notes/Fuzzy_Match_Enhance.md) after a real
/// 12h44m production run whose log showed 74,830 "Duplicate skipped" files, each one a full-content
/// re-hash over the UNC share purely to re-derive a hash that was already known from a prior pass.
/// A file whose mtime+length haven't changed since it was last hashed reuses the cached hash instead
/// of re-reading its content - a file that genuinely changed gets a different mtime/length and is
/// still hashed fresh, so this cannot mask a real change. See InventoryFileHashCache.
/// </summary>
public bool InventoryFileHashCacheEnabled = true;

/// <summary>
/// Where the Inventory file-hash cache lives. Blank (default) =
/// "&lt;OutputRoot&gt;\inventory-file-hash-cache.txt".
/// </summary>
public string InventoryFileHashCachePath = "";

/// <summary>
/// Gates whether a file that doesn't confidently match ANY enable's FilePattern for its client is
/// still placed somewhere (legacy behavior) or SKIPPED entirely (SKIPPED_NO_ENABLE_PATTERN, not
/// copied) - added 2026-08-23 (see notes/Fuzzy_Match_Enhance.md). Explicit user decision: default is
/// FALSE, and this is the behavior applied even when the key is absent from normalizer.conf (i.e.
/// upgrading the exe alone, with no conf change, changes production placement behavior - confirmed
/// with the user before shipping, deliberately NOT defaulting to "preserve old behavior" the way
/// every other new setting in this codebase has).
///
/// - true (permissive): a client with only ONE real enable still gets a non-matching file placed
///   into that one enable (there's nowhere else it could go, and no ambiguity risk with only one
///   choice). A client with MORE THAN ONE real enable only places a file into an enable whose
///   pattern scores &gt;= FileEnableMatchThresholdPercent (exact regex match always counts,
///   regardless of score); a file matching no enable's pattern is skipped.
/// - false (strict): the single-enable exception above does NOT apply - every client, regardless of
///   how many enables it has, requires a &gt;=threshold pattern match (or exact regex match) before a
///   file is placed; anything else is skipped. This is a real behavior change from the pre-2026-08-23
///   default (which always placed a file somewhere - New Business fallback, best-fuzzy-guess, etc.)
///   - see PatternMatcher.ResolveGated for the full decision tree.
///
/// Unrelated to, and does not affect, the Step 4 "this client has NO real enable at all" case
/// (every row's Enable is blank/N-A) - that already, correctly, returns null (client-level folder, no
/// Enable subfolder) and is untouched by this setting.
/// </summary>
public bool FileEnableMatchEnabled = false;

/// <summary>
/// Minimum fuzzy match score (0-100) for a file to be considered a real match to an enable's
/// FilePattern under FileEnableMatchEnabled's gating (see its remarks) - below this, the file is
/// skipped rather than placed. Default 80, per explicit user confirmation ("more than 80% or max").
/// An exact regex match (FileEntry.FileNameRegex) always counts as a match regardless of this value.
/// </summary>
public double FileEnableMatchThresholdPercent = 80.0;

/// <summary>
/// Extension priority order (highest priority first) for PatternMatcher.ResolveGated's per-row
/// extension rule - added 2026-08-24 (see notes/Fuzzy_Improvised.md). For a given FILE_LIST.xlsx
/// pattern row, a candidate file is only accepted if its own extension equals the row's own literal
/// extension, OR outranks it in this list (e.g. a pattern literally ending ".cmd" is still satisfied
/// by an otherwise-identical ".txt" file, since .txt ranks higher here) - a file whose extension
/// UNDERRANKS the row's own literal extension is never accepted for that row, even with no competing
/// file present (a static, per-row rule, not conditioned on detecting an actual duplicate). Default
/// mirrors this repo's own dataExtensions order (already .txt-first) plus ".cmd" appended last, per
/// the explicit example given (.txt should always beat .cmd). Note: ".cmd" is NOT itself in the
/// default dataExtensions list, so a real .cmd file cannot reach this logic at all unless dataExtensions
/// is separately updated to include it - this list only ever compares extensions that are otherwise
/// already reaching this matching logic.
/// </summary>
public System.Collections.Generic.List<string> DuplicateExtensionPriorityOrder =
    new System.Collections.Generic.List<string>
    {
        ".txt", ".csv", ".dat", ".pde", ".prn", ".xlsx", ".xls", ".fixed", ".asc", ".cnb", ".clm",
        ".xlsm", ".fore", ".hill", ".hl7", ".mtro", ".xml", ".r1", ".r3", ".r19", ".tsv", ".dlm",
        ".cmd"
    };

/// <summary>
/// Enables PatternRowLockRegistry - added 2026-08-25 (see notes/Fuzzy_Confirm.md). Explicit,
/// repeated user requirement: once a FILE_LIST.xlsx pattern row (scoped to
/// System+Client+Enable+the row's own pattern text) has a settled best-fitting candidate SHAPE
/// (an exact structural match always beats a fuzzy-only one; among the same match type, the
/// higher fuzzy score wins; only when both are tied does DuplicateExtensionPriorityOrder break
/// the tie), only files matching that SAME settled shape+extension are ever processed for that
/// row - a strictly weaker candidate for a row that already has a better one is skipped
/// (EnableResolution.NoPatternMatch), not silently placed alongside it. Applies globally
/// regardless of FileEnableMatchEnabled (true or false) - the user was explicit this is not tied
/// to that setting. Default true (this is a correctness fix for a real reported mis-file, not an
/// optional new feature - unlike FileEnableMatchEnabled, which changes production placement
/// behavior more broadly and was deliberately defaulted off).
/// </summary>
public bool PatternRowLockEnabled = true;

/// <summary>
/// Where PatternRowLockRegistry's permanent, cross-run lock file lives. Blank (default) =
/// "&lt;OutputRoot&gt;\pattern-row-lock.txt". Plain text, one settled lock entry per line
/// (last line for a given row key wins - same append-only convention as every other cache in
/// this codebase). Only ever read/written when PatternRowLockEnabled is true.
/// </summary>
public string PatternRowLockPath = "";

/// <summary>
/// Handling for two SOURCE files that share a file name and would land on the same normalized
/// path (2026-08-29, notes/Dup_File_Handling.md). Before this, the second one was silently
/// recorded SKIPPED_EXISTS and lost - and because the normalized tree is bucketed by year_month,
/// two genuinely different files a few days apart routinely collide.
///
/// true (default) resolves the collision instead of dropping a file:
///   - a copy under a RELIST folder is kept as "Relist_&lt;name&gt;"
///   - a copy under an ORIGINALS/ORIG/ORG FILES/"duplicates files not loaded"/1st Run/2nd Run
///     folder is the one that gets DROPPED, because the other copy is the real one
///   - anything else is kept as "&lt;MMddyyyyHHmm&gt;_&lt;name&gt;" from its own Date Modified
/// false reproduces the old skip-the-second-one behavior exactly.
/// </summary>
public bool DuplicateFileNameHandlingEnabled = true;

/// <summary>
/// Folder-name markers meaning "this copy is a re-send" - matched as whole tokens, case- and
/// punctuation-insensitive, against every folder segment below the client, so "RELIST",
/// "073126 - RELIST FROM 072926" and "BYPASS RELIST" all qualify.
/// </summary>
public List<string> DuplicateRelistMarkers =
    new List<string> { "relist", "relists" };

/// <summary>
/// Folder-name markers meaning "this copy is the ARCHIVE copy, prefer the other one". Matched
/// the same way as DuplicateRelistMarkers, plus a prefix rule for ORIG* so ORIGINAL/ORIGINALS -
/// and the "ORIGIANLS" typo that really exists on the share - are all covered by one entry.
/// </summary>
public List<string> DuplicateSkipMarkers =
    new List<string> { "orig", "org", "duplicates files not loaded", "not loaded",
                       "1st run", "2nd run" };

/// <summary>
/// Date-Modified format used to prefix a TRUE duplicate (same name, different content, no
/// distinguishing folder marker) so neither copy is lost.
/// </summary>
public string DuplicateTimestampPrefixFormat = "MMddyyyyHHmm";

/// <summary>
/// Last-resort placement for a client whose data is ALL older than <see cref="MinYear"/>
/// (2026-08-29, notes/Dup_File_Handling.md). When true (default), such a client gets exactly ONE
/// file per enable, taken from the latest year/month it actually has, so its client and enable
/// folders exist rather than the client vanishing from the normalized tree entirely.
///
/// The file keeps its OWN real year_month bucket - a November 2025 file lands in 2025_11, never
/// relabelled as current, which the 2026-08-09 round established must never happen. Only clients
/// that normalized NOTHING are eligible; a client with recent data is untouched, so this cannot
/// re-admit old files the strict recency cutoff excluded on purpose.
/// </summary>
public bool MinYearFallbackEnabled = true;

/// <summary>
/// The minYear fallback for an ENABLE whose in-window files only match by CONDITION (2026-11-19).
/// Default true.
///
/// A file is "condition-only" when it reached its enable without a real pattern match: below
/// fileEnableMatchThresholdPercent and not an exact match - e.g. picked because its name contains
/// "WD" (the withdrawal keyword), or as the client's only enable. Reported cases: AHPortland's
/// ADVPORRC (pattern ahpl_cmre_withdrawal_yyyymmdd.txt) held only "AH PORT 050226 WD.TXT" (33%),
/// and MBMS's MBMSNB (pattern IHS-MMYY-COLLECT.txt) held only SDI files (32-50%), while each
/// client's share has an exact match from before minYear.
///
/// For an enable this setting names, whose in-window files are ALL condition-only, and whose
/// client's share holds an accurate match (exact, or at/above the threshold) from before minYear:
/// that latest accurate file is placed instead - in its own real year_month, exactly like the
/// minYear fallback - and the condition-only files are removed with their FILE_BATCH_DETAIL rows
/// when nobody has acted on them yet. Later condition-only files for that enable are not placed.
///
/// WHY A LIST AND NOT EVERY ENABLE: run against production's own rows, 143 enables hold only
/// condition-matched in-window files, and most are genuine current feeds whose workbook pattern is
/// simply out of date (Guthrie GUTHWD 494 files, Zotec 707, RADY 575, Lane Regional, Baptist...).
/// Replacing those with one older file would drop real data, and only the data itself shows which
/// case an enable is - so an enable is changed only once someone has checked it and listed it here.
/// Even then a file that looks like the accurate older file (same feed, drifted naming:
/// <see cref="WeakEnableRules.SameFeedPercent"/>) is never removed. Every run writes
/// weak_enable_candidates.csv listing all such enables to review.
///
/// Value: "System|Client|Enable" entries separated by ';' (the client and enable FOLDER names, as
/// in the normalized tree), or ALL. Blank / OFF = off.
///
/// CHANGED 2026-11-24 to ALL by default (the key may be left out): asked again to fix this "for all
/// clients". The safety the list was standing in for is kept per enable - nothing changes unless an
/// ACCURATE older file is actually found on the share AND every condition-only file looks like a
/// different feed from that real file (a renamed but same feed, e.g. Guthrie's
/// "GUTHR_Withdraw_HB_file_..." against "GUTHR_WITHDRAW_HB_...", scores 100 and is left alone), and
/// only rows nobody has acted on are removed. weak_enable_candidates.csv lists every decision.
/// </summary>
public string MinYearFallbackForWeakEnables = "ALL";

/// <summary>
/// Removes a condition-only file from an enable that already holds an ACCURATE in-window file for
/// the same pattern row, when the two are different feeds (2026-11-24, see
/// WeakEnableRules.IsSupersededBySibling). Default true. Like every reconcile removal it touches
/// only rows nobody has acted on, in organized and quarantine. false = keep them.
/// </summary>
public bool ConditionOnlyFileCleanup = true;

/// <summary>
/// Pattern(s) to use for an enable INSTEAD of its FILE_LIST.xlsx pattern (2026-12-15, see
/// FilePatternControl.cs). Format: <c>System|Client|Enable=pattern[;pattern]</c>, entries separated by
/// ','. Such an enable takes only files matching the pattern exactly or scoring at/above
/// fileEnableMatchThresholdPercent, in every month; its other files are removed from organized and
/// quarantine with their FILE_BATCH_DETAIL rows (only rows nobody has acted on). Blank = none.
/// Reported case: <c>MCD3|MBMS|MBMSNB=SDI-MMYY.txt</c>.
/// </summary>
public string ConfirmedFilePatterns = "";

/// <summary>
/// When a client's patterns change in FILE_LIST.xlsx, apply the new patterns only from the month the
/// change is first seen (2026-12-15). Files in earlier year_month folders keep the patterns that
/// applied to them and are not removed. Default true. false = a changed pattern applies to every month.
/// </summary>
public bool PatternChangeForwardOnly = true;

/// <summary>Where the pattern history is kept. Blank (default) = <c>&lt;OutputRoot&gt;\pattern-history.txt</c>.</summary>
public string PatternHistoryPath = "";

/// <summary>The pattern history file actually used.</summary>
public string ResolvePatternHistoryPath()
{
    return string.IsNullOrWhiteSpace(PatternHistoryPath)
        ? System.IO.Path.Combine(OutputRoot ?? "", "pattern-history.txt")
        : PatternHistoryPath.Trim();
}

/// <summary>
/// Takes the files out of an archive (zip / gz / tgz, see <see cref="ArchiveExtensions"/>) and places
/// only those files in the year_month folder (2026-12-15, see ArchiveExtractor.cs / ArchiveIntake.cs).
/// An archive is opened only when it matches one of its client's FILE_LIST patterns exactly or at/above
/// fileEnableMatchThresholdPercent - archives of other clients are skipped as before. An archive still
/// listed in excludeFilePatterns is never opened. Default true.
/// </summary>
public bool ArchiveExtractionEnabled = true;

/// <summary>Archive extensions that are opened. Default <c>.zip,.gz,.tgz</c> (".tar.gz" counts as .gz).</summary>
public List<string> ArchiveExtensions = new List<string> { ".zip", ".gz", ".tgz" };

/// <summary>Where archives are unpacked while they are processed. Blank (default) = %TEMP%.</summary>
public string ArchiveTempFolder = "";

/// <summary>
/// Record of the files taken out of archives. Blank (default) = <c>&lt;OutputRoot&gt;\archive-members.txt</c>.
/// Also records files whose password was removed, so the scan knows the decrypted copy in the tree is
/// the same file as the encrypted original on the share.
/// </summary>
public string ArchiveMemberRegistryPath = "";

/// <summary>
/// Removes the "password to open" from Excel files (and opens password-protected zips) of the clients
/// listed in <see cref="PasswordClientsPath"/> when they are placed in the normalized tree, and from the
/// files of those clients already in organized/quarantine (2026-12-15, see OfficeDecryptor.cs). Default true.
/// </summary>
public bool PasswordRemovalEnabled = true;

/// <summary>
/// The client password list (Source System, Client Name, Enable, Password, Notes). Blank (default) =
/// <c>Password_Encrypt_Clients.csv</c> in the same folder as FILE_LIST.xlsx. A relative path is taken
/// from the exe folder. A missing file just means no passwords.
/// </summary>
public string PasswordClientsPath = "";

public string ResolveArchiveMemberRegistryPath()
{
    return string.IsNullOrWhiteSpace(ArchiveMemberRegistryPath)
        ? System.IO.Path.Combine(OutputRoot ?? "", "archive-members.txt")
        : ArchiveMemberRegistryPath.Trim();
}

public string ResolvePasswordClientsPath()
{
    string path = (PasswordClientsPath ?? "").Trim();

    if (path.Length == 0)
    {
        string dir = System.IO.Path.GetDirectoryName(ResolveLocalFileListPath());
        return System.IO.Path.Combine(dir ?? AppDomain.CurrentDomain.BaseDirectory, "Password_Encrypt_Clients.csv");
    }

    if (System.IO.Path.IsPathRooted(path))
        return path;

    return System.IO.Path.GetFullPath(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path));
}

/// <summary>
/// What the password sweep found for each file already in the tree (2026-12-24, see PasswordSweep).
/// Blank (default) = <c>&lt;OutputRoot&gt;\password-sweep-state.txt</c>. Lets a rerun skip files that
/// were already checked; a file still locked is retried whenever the password list is saved.
/// </summary>
public string PasswordSweepStatePath = "";

/// <summary>
/// Also reports password-protected Office files of clients that are NOT on the password list
/// (password_protected_files.csv, nothing is changed) - so a missing row can be added. Default true.
/// </summary>
public bool PasswordLockedReportEnabled = true;

/// <summary>
/// When FILE_LIST.xlsx patterns of a client changed since the last run and the exe is started by a
/// person (not a scheduled task / service), a window lists every changed client and asks, per client,
/// whether the new patterns apply to all files or only from this month on (2026-12-24, see
/// PatternChangeDialog). Unattended runs, and a window left unanswered, use the safe choice
/// "from this month on". Default true. Only used while patternChangeForwardOnly=true.
/// </summary>
public bool PatternChangePrompt = true;

/// <summary>Seconds the pattern-change window waits before it closes on its own. Default 600.</summary>
public int PatternChangePromptTimeoutSeconds = 600;

/// <summary>
/// --review-pattern-changes on the command line: the window also lists the clients that kept their
/// older patterns for earlier months, so an earlier "from this month on" can be changed to "all files".
/// </summary>
public bool ReviewPatternChanges = false;

public string ResolvePasswordSweepStatePath()
{
    return string.IsNullOrWhiteSpace(PasswordSweepStatePath)
        ? System.IO.Path.Combine(OutputRoot ?? "", "password-sweep-state.txt")
        : PasswordSweepStatePath.Trim();
}

/// <summary>Parses ".zip, .gz;tgz" into lower-case extensions with a leading dot.</summary>
public static List<string> ParseExtensionList(string value, List<string> fallback)
{
    List<string> list = (value ?? "")
        .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x.Trim().ToLowerInvariant())
        .Where(x => x.Length > 0)
        .Select(x => x.StartsWith(".") ? x : "." + x)
        .Distinct()
        .ToList();

    return list.Count > 0 ? list : fallback;
}

private bool _weakEnablesAll = true;

private HashSet<string> _weakEnableScope =
    new HashSet<string>(StringComparer.OrdinalIgnoreCase);

/// <summary>Parses <see cref="MinYearFallbackForWeakEnables"/> (called by ConfigLoader).</summary>
public void SetWeakEnableScope(string value)
{
    MinYearFallbackForWeakEnables = (value ?? "").Trim();

    _weakEnablesAll = false;
    _weakEnableScope = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    if (MinYearFallbackForWeakEnables.Equals("ALL", StringComparison.OrdinalIgnoreCase))
    {
        _weakEnablesAll = true;
        return;
    }

    foreach (string item in MinYearFallbackForWeakEnables.Split(';'))
    {
        string[] parts = item.Split('|');

        if (parts.Length == 3 &&
            parts[0].Trim().Length > 0 && parts[1].Trim().Length > 0 && parts[2].Trim().Length > 0)
        {
            _weakEnableScope.Add(PlacementConfidence.Key(parts[0], parts[1], parts[2]));
        }
    }
}

/// <summary>True when <see cref="MinYearFallbackForWeakEnables"/> names at least one enable, or ALL.</summary>
public bool WeakEnableFallbackConfigured
{
    get { return _weakEnablesAll || _weakEnableScope.Count > 0; }
}

/// <summary>True when the condition-only rule applies to this enable (folder names).</summary>
public bool WeakEnableInScope(string system, string clientFolder, string enableFolder)
{
    return _weakEnablesAll ||
           _weakEnableScope.Contains(PlacementConfidence.Key(system, clientFolder, enableFolder));
}

/// <summary>
/// Folder for the run log. Blank (default) = <see cref="OutputRoot"/>, exactly as before.
///
/// Added 2026-08-29 (notes/Dedup_Issue.md) because there was no way to move the log WITHOUT
/// moving everything: OutputRoot is also where <c>organized</c> is created, so pointing it at a
/// "logs" folder would have put the whole normalized tree inside it.
/// </summary>
public string LogFolder = "";

/// <summary>
/// Where copied-hashes.txt lives. Blank (default) = <c>&lt;OutputRoot&gt;\copied-hashes.txt</c>.
/// The other cache files already had their own settings; this one and the two below did not, so
/// they could not be moved into a cache folder with the rest.
/// </summary>
public string CopiedHashesPath = "";

/// <summary>
/// Re-decide, at the start of every run, whether the files already in the normalized and
/// quarantine trees still belong where they are - and remove the ones that do not, from disk and
/// from FILE_BATCH_DETAIL, so the same run re-places them. See PlacementReconciler for the full
/// rationale; added 2026-09-02 (notes/Quarantine_Issues.md) because normalization was
/// append-only, so every placement an older build got wrong stayed on disk and in the table
/// forever, making each subsequent fix look like it had not been applied.
///
/// Default TRUE - it is what makes a plain rerun self-correcting, which is what was asked for.
/// Set to false to get the pre-2026-09-02 behavior (leftovers kept, corrections only via the
/// explicit --verify-placement mode).
/// </summary>
public bool ReconcilePlacementOnRun = true;

/// <summary>
/// When true, reconciliation REPORTS what it would remove and deletes nothing (no file, no
/// FILE_BATCH_DETAIL row) - read <c>reconciled_files.csv</c>, then set this back to false and
/// run again to actually apply it. Default false, i.e. a plain rerun self-corrects, which is
/// what was asked for.
///
/// Worth one preview run on a tree that has accumulated for a while: reconciliation removes a
/// file on the understanding that the same run re-copies it from the source, which is true for
/// every file whose source still exists. If the client has since deleted or moved the source
/// file, the normalized copy is the only copy left, and for a file the current rules would no
/// longer place, removal is permanent.
/// </summary>
public bool ReconcilePlacementReportOnly = false;

/// <summary>
/// Track every SOURCE file already normalized, by its own (path, LastWriteTimeUtc, Length), and
/// never take the same file in twice unless it has actually been modified at the source. Default
/// true; see <see cref="NormalizedSourceRegistry"/> for the renamed-file loop this closes.
/// </summary>
public bool NormalizedSourceRegistryEnabled = true;

/// <summary>
/// Where that registry lives. Blank = <c>&lt;OutputRoot&gt;\normalized-sources.txt</c>. Delete the
/// file to force everything to be re-normalized from scratch.
/// </summary>
public string NormalizedSourcesPath = "";

/// <summary>Where inventory.csv is written. Blank = <c>&lt;OutputRoot&gt;\inventory.csv</c>.</summary>
public string InventoryCsvPath = "";

/// <summary>
/// Where the placement-verifier writes misplaced_files.csv (its .sql companion is written beside
/// it). Blank = <c>&lt;OutputRoot&gt;\misplaced_files.csv</c>.
/// </summary>
public string MisplacedFilesPath = "";

/// <summary>
/// The per-file audit workbook written at the end of every scan (see NormalizedFilesReport):
/// every file that landed in the normalized tree, with its ORIGINAL name beside the name it was
/// stored under and the SOURCE path it came from, plus a second sheet of files that passed the
/// folder/recency filters but were skipped anyway. Blank (default) =
/// <c>&lt;OutputRoot&gt;\Normalized_Files_Inventory.xlsx</c>; "off" disables it.
/// </summary>
public string NormalizedFilesInventoryPath = "";

/// <summary>
/// Row cap per sheet in that workbook. The rows are held in memory to build the .xlsx, so this
/// bounds the cost on a multi-million-file share; any truncation is logged loudly rather than
/// applied silently.
/// </summary>
public int NormalizedFilesInventoryMaxRows = 400000;

        /// <summary>Snowflake account hostname, e.g. "xy12345-ab98765.snowflakecomputing.com".</summary>
        public string snowflakeHost = "";

        /// <summary>Snowflake account identifier, e.g. "AB12345" (shown in the Snowflake URL/admin UI).</summary>
        public string SnowflakeAccount = "";

/// <summary>Snowflake login name used for both the .NET connector (SQL) and the CLI (stage PUT).</summary>
public string SnowflakeUser = "";

/// <summary>Snowflake role to assume for this connection (e.g. "ACCOUNTADMIN", "SYSADMIN").</summary>
public string SnowflakeRole = "";

/// <summary>Snowflake virtual warehouse that runs the SQL (header/folder/detail/activity queries).</summary>
public string SnowflakeWarehouse = "";

/// <summary>
/// Snowflake connector auth mode. "SNOWFLAKE_JWT" (key-pair auth, the default here) requires
/// SnowflakePrivateKeyFile below; change only if the account is configured for a different
/// authenticator (e.g. password-based - not recommended for an unattended service).
/// </summary>
public string SnowflakeAuthenticator = "SNOWFLAKE_JWT";

/// <summary>Path to the RSA private key (.p8) matching the public key registered on the Snowflake user, for key-pair (JWT) authentication.</summary>
public string SnowflakePrivateKeyFile = "";


        /// <summary>Maximum attempts for a retryable Snowflake operation (e.g. stage PUT) before giving up.</summary>
        public int RetryMaxAttempts
        {
            get;
            set;
        }

        /// <summary>true = each retry waits longer than the last (RetryDelayMilliseconds * 2^attempt); false = a fixed delay every time.</summary>
        public bool RetryUseExponentialBackoff
        {
            get;
            set;
        }

        /// <summary>Base delay between retry attempts, in milliseconds (see RetryUseExponentialBackoff).</summary>
        public int RetryDelayMilliseconds
        {
            get;
            set;
        }

        /// <summary>
        /// Per-command timeout (seconds) applied to every Snowflake SQL command (INSERT/UPDATE/
        /// SELECT) via SnowflakeConnectorConnection.CreateCommand(). Without this the driver's own
        /// default applies, which can leave a worker thread blocked indefinitely on a genuinely
        /// stuck query (warehouse suspended/resizing, network partition to the Snowflake endpoint)
        /// with no way to recover - see notes/Process_Freeze.md for the related (already-fixed)
        /// Logger freeze; this closes the analogous gap on the Snowflake-call side. 0 means driver
        /// default (no override).
        /// </summary>
        public int SnowflakeCommandTimeoutSeconds = 120;

        /// <summary>
        /// Timeout (seconds) for one external `snow.exe` CLI process (stage PUT/LIST/REMOVE - see
        /// SnowCliExecutor/ProcessRunner). A hung snow.exe used to block Process.WaitForExit()
        /// forever while still holding its SnowCliThreads concurrency slot, which - given enough
        /// hangs over time - could eventually starve every future stage upload. On timeout the
        /// process is killed and the call fails (retried like any other PUT failure via RetryPolicy).
        /// </summary>
        public int SnowCliTimeoutSeconds = 300;

        /// <summary>
        /// Parsed from `uploadThreads` in normalizer.conf but not currently read by any code path -
        /// the live setting for stage-upload parallelism is StageUploadThreads below. Kept for
        /// backward-compat with existing conf files; safe to ignore when tuning.
        /// </summary>
        public int UploadThreads = 4;

/// <summary>
/// Parallelism across pending stage-upload jobs in StageUploadService - each job still funnels
/// through at most SnowCliThreads/MaxSnowCliProcesses actual `snow.exe` processes (see below), so
/// raising this alone does not necessarily raise real upload throughput.
/// </summary>
public int StageUploadThreads = 4;

/// <summary>
/// Maximum number of SnowCLI processes that may execute simultaneously.
/// </summary>
public int SnowCliThreads = 4;


        #endregion
        
        #region SnowCLI Configuration

        /// <summary>
        /// Enable / Disable Snowflake processing.
        /// </summary>
        public bool SnowflakeEnabled = true;

        /// <summary>
        /// Onboarding's file preview (2026-11-11, see Snowflake\Services\PreviewService.cs): how often, in seconds, the
        /// preview watcher looks for PREVIEW_REQUEST rows. 0 switches the watcher off. Default 5.
        /// </summary>
        public int PreviewPollSeconds = 5;

        /// <summary>The stage preview copies are PUT to, under INTAKE_PREVIEW/&lt;DETAIL_ID&gt;/. Default REVIEW_STAGE (no pipeline input).</summary>
        public string PreviewStage = "REVIEW_STAGE";

        /// <summary>The largest file a preview copy is made of, in MB. Default 200.</summary>
        public int PreviewMaxMb = 200;

        /// <summary>A preview copy is removed this many hours after it was made. Default 24.</summary>
        public int PreviewKeepHours = 24;

        /// <summary>
/// Full path to Snowflake CLI executable.
/// Example:
/// C:\Program Files\Snowflake CLI\snow.exe
/// </summary>
public string SnowCliPath = "";

/// <summary>
/// Snowflake CLI connection name.
/// This must exist in config.toml.
///
/// Example:
/// MEDUIT_DEV
/// MEDUIT_UAT
/// MEDUIT_PROD
/// </summary>
public string SnowConnection = "";

        /// <summary>Database that HeaderTable/FolderTable/DetailTable/ActivityTable (below) live in.</summary>
        public string SnowflakeDatabase = "";

        /// <summary>Schema (within SnowflakeDatabase) that the four tables live in.</summary>
        public string SnowflakeSchema = "";

        /// <summary>Named internal/external Snowflake stage that approved files are PUT to (see StageUploadService).</summary>
        public string SnowflakeStage = "";

        /// <summary>
        /// The `<see cref="Scanner"/>`-produced `&lt;outputRoot&gt;\organized` tree that the Snowflake
        /// half (InventoryService onward) reads from - should normally equal `outputRoot\organized`
        /// from the normalizer settings above, kept as a separate setting since the two halves can in
        /// principle point at different roots (e.g. re-running inventory against an older normalized
        /// tree without re-scanning the share).
        /// </summary>
        public string NormalizedRoot = "";

        /// <summary>
        /// Where a file is moved once its Snowflake stage upload succeeds (see StageUploadService) -
        /// the same relative folder structure as NormalizedRoot is preserved underneath this root.
        /// </summary>
        public string ArchiveRoot = "";

        /// <summary>
        /// Retention period, in days, an archived file sits under ArchiveRoot before
        /// ArchiveCleanupService deletes it - based on FILE_BATCH_DETAIL.ARCHIVED_DATE (the moment
        /// StageUploadService archived it), not filesystem timestamps, since a same-volume move
        /// preserves the original file's LastWriteTime/CreationTime rather than recording when it
        /// landed in the archive. After deleting a file, its now-possibly-empty year-month folder is
        /// deleted, then its enable folder if that has no year-month folders left, then its client
        /// folder if that has no enable folders left - never the system-level folder above it. 0 or
        /// negative disables cleanup entirely.
        /// </summary>
        public int ArchivePeriodDays = 14;

        /// <summary>
        /// Where an SME-REJECTED file is moved to (added 2026-08-28). Rejecting a file in the
        /// Streamlit approval app only updates FILE_BATCH_DETAIL - the physical file stays where it
        /// is, in the normalized tree (or in QuarantineRoot, if it was auto-quarantined first).
        /// RejectedFileArchiveService runs alongside Rename/StageUpload, picks those rows up, and
        /// moves the file here, preserving the same relative folder structure underneath this root
        /// that ArchiveRoot preserves for successfully-uploaded files.
        ///
        /// Blank (default) DISABLES the whole reject-archive step, so an existing deployment that
        /// does not set this behaves exactly as it did before the feature existed.
        /// </summary>
        /// <summary>
/// Where the client/enable coverage report is written at the end of every scan (2026-09-02).
/// Blank (default) = "&lt;OutputRoot&gt;\client_enable_match.xlsx"; set to "off" (or "none") to
/// disable it entirely.
///
/// The report lists EVERY distinct client and enable in FILE_LIST.xlsx per source system, whether
/// each was matched, and - for anything unmatched - the reason, taken from what the scan itself
/// actually did rather than reconstructed afterwards. It is regenerated on every run, so it always
/// describes the run that just finished.
/// </summary>
public string ClientEnableMatchReportPath = "";

/// <summary>
/// What this run should DO, so the misplaced-file correction no longer needs flags remembered and
/// typed in the right order on the command line (2026-08-25, notes/Fuzzy_Increase.md). Accepted
/// values, case/space-insensitive:
///
///   (blank) or "Inventory"                     - a normal run: scan, normalize, Snowflake workflow.
///   "--verify-placement"                       - REPORT ONLY. Finds files sitting in the wrong
///                                                enable folder and writes misplaced_files.csv plus
///                                                misplaced_files_cleanup.sql. Deletes nothing.
///   "--verify-placement --apply --delete"      - The whole correction, in order: report, delete the
///                                                misplaced copies, prune their hashes from
///                                                copied-hashes.txt, then execute the generated SQL
///                                                against Snowflake so the rows are cleared. After
///                                                this, set the key back to blank and run again to
///                                                re-place the files correctly.
///
/// "--verify-placement --apply" (without --delete) is also accepted: it deletes the files but
/// leaves the SQL for you to run yourself.
///
/// Command-line arguments still work and take precedence, so existing habits/scripts are unaffected.
/// </summary>
public string PlacementMode = "";

public string ArchiveRejectRoot = "";

        /// <summary>
        /// Retention period, in days, a rejected file sits under ArchiveRejectRoot before the
        /// cleanup pass deletes it - the reject-side equivalent of <see cref="ArchivePeriodDays"/>,
        /// with the same empty-folder cascade and the same reliance on
        /// FILE_BATCH_DETAIL.ARCHIVED_DATE (set when the file was moved here) rather than on
        /// filesystem timestamps, for the same reason. 0 or negative disables reject cleanup
        /// entirely, which keeps the files on disk indefinitely.
        /// </summary>
        public int ArchiveRejectPeriodDays = 14;

        /// <summary>
        /// How many pending activity-log rows InventoryService accumulates in memory
        /// (<see cref="Snowflake.Infrastructure.ActivityBuffer"/>) before flushing them to Snowflake,
        /// instead of holding every activity generated by the ENTIRE Inventory pass in memory and
        /// only flushing once at the very end. See notes/Date_Pattern_Fail_Issue_Auto_Close.md: a
        /// 12+ hour run generating an activity record per file across hundreds of thousands of files
        /// grew this buffer unbounded (confirmed climbing continuously, never once dropping, in the
        /// attached log) - a strong, plausible cause of the run eventually dying with no FATAL log
        /// entry (an OutOfMemoryException on a background thread terminates the process with nothing
        /// for Logger to catch). 0 or negative disables periodic flushing (old behavior - not
        /// recommended for a large share).
        /// </summary>
        public int ActivityFlushThreshold = 5000;

        /// <summary>
        /// How many years AFTER <see cref="MinYear"/> (or, when MinYear is 0/unset, after this year
        /// minus 1) DatePatternValidator still accepts a date it finds in a filename as plausible -
        /// e.g. MinYear=2026 with the default span of 2 accepts a filename date of 2026-2028, and
        /// rejects one reading 2030, 2056 or 1998. Per notes/Normalization_Enable_Issue.md: a fixed,
        /// multi-decade sane-year window (the old behavior) let a filename that merely LOOKED
        /// date-shaped near an implausible year get treated as a real date; keeping the window close
        /// to the run's real business year instead is what makes it safe to look for a date pattern
        /// ANYWHERE in the filename (see FileValidator) without also waving through random long
        /// numbers as if they were dates.
        /// </summary>
        public int DateValidationYearSpan = 2;

        /// <summary>
        /// The [minYear-1, minYear+span] window used ONLY by the auto-approve/auto-quarantine check
        /// (DatePatternValidator, via FileValidator) to judge whether a date found in a filename is
        /// plausible, close to the run's real target year rather than an unbounded range. The floor
        /// is MinYear MINUS ONE (not MinYear itself) to allow the common, legitimate case of a file
        /// dated in the final weeks of the PRIOR year (e.g. a December 2025 file still being
        /// processed in 2026 - period-end reports routinely lag a year behind the month they're
        /// actually filed in). Falls back to (thisYear-1 .. thisYear+span) when MinYear is unset (0).
        ///
        /// Deliberately NOT used by the normalizer's own recency filter/bucketing (Scanner.cs/
        /// Classifier.cs) - that check is a strict "effective year &gt;= MinYear" with no slack at
        /// either end. A per-file MinYear-1 allowance was tried there too and reverted (see notes/
        /// Normalized_Year_Reissue.md): it let files with no folder-based year signal at all get
        /// included and land in a wrongly-clamped "MinYear_MM" bucket instead of being excluded
        /// outright, which is what the customer's core requirement actually calls for.
        /// </summary>
        public void GetDateValidationYearWindow(out int minYear, out int maxYear)
        {
            int baseYear = MinYear > 0 ? MinYear : DateTime.Now.Year - 1;
            minYear = baseYear - 1;
            maxYear = baseYear + Math.Max(0, DateValidationYearSpan);
        }

        /// <summary>
        /// Where a file that fails validation (see FileValidator/DatePatternValidator) is moved to
        /// await SME review and an approved rename (see RenameService) - same relative structure as
        /// NormalizedRoot, preserved underneath this root.
        /// </summary>
        public string QuarantineRoot = "";

        /// <summary>
        /// Whether a 0-byte file is quarantined as invalid. Default FALSE (2026-09-02, see
        /// notes/Quarantine_Issues.md and FileValidator's remarks): an empty file is a normal
        /// "no data this period" placeholder on this share, and quarantine - which means "an SME must
        /// rename this" - can never resolve one, so it accumulated there permanently. Set to true to
        /// restore the previous behavior.
        /// </summary>
        public bool QuarantineEmptyFiles = false;

        /// <summary>
        /// Whether a 0-byte file is left out of normalization altogether. Default TRUE (2026-11-05,
        /// user request): an empty file carries no data to load, so the scanner no longer copies it
        /// (inventory.csv action SKIPPED_EMPTY), Inventory never registers one it finds in the
        /// normalized tree (the copy is removed), and EmptyFileCleanupService retires the ones already
        /// registered - their copies are deleted from the normalized tree and quarantine and their
        /// FILE_BATCH_DETAIL rows (with their FILE_ACTIVITY_LOG rows) are deleted (2026-11-19; the
        /// 2026-11-05 build only marked them EMPTY_FILE, and those rows are deleted too), so nothing
        /// processes them again. The source share is never touched. false = the 2026-09-02
        /// behaviour (empty files normalized and registered like any other; see QuarantineEmptyFiles).
        /// </summary>
        public bool SkipEmptyFiles = true;

        /// <summary>Ceiling on concurrent `snow.exe` CLI processes across the whole run (see SnowCliThreads above, which controls how many upload JOBS may try to use one).</summary>
        public int MaxSnowCliProcesses = 8;

        /// <summary>
        /// The four Snowflake tables the Snowflake half reads/writes, one row per discovered folder
        /// level and per file (see Repository/*Repository.cs) - override only if your schema uses
        /// different table names than the defaults below.
        /// </summary>
        public string HeaderTable = "FILE_BATCH_HEADER";

        /// <summary>One row per discovered client/enable/year-month FOLDER (see FolderRepository.cs).</summary>
        public string FolderTable = "FILE_BATCH_FOLDER";

        /// <summary>One row per discovered FILE, tracking its validation/approval/upload lifecycle (see DetailRepository.cs).</summary>
        public string DetailTable = "FILE_BATCH_DETAIL";

        /// <summary>Append-only audit log of every inventory/rename/upload attempt and its outcome (see ActivityRepository.cs).</summary>
        public string ActivityTable = "FILE_ACTIVITY_LOG";

        /// <summary>
        /// Builds the Landing-stage folder from the AI solution app's own client/feed registry
        /// (CFG_CLIENT / CFG_ENABLE) instead of from the normalized folder names alone - added
        /// 2026-10-14 (notes/enableless.md). The AI app identifies a staged file's client from the
        /// second folder segment (it must equal CFG_CLIENT.CLIENT_ID) and the feed from the enable
        /// segment and the file-name prefix, and both can now be EDITED by the user while
        /// onboarding (an enable-less client gets a user-typed feed name). See
        /// Snowflake.Services.StageFolderMapping for the lookup, its cache file and the fallback.
        /// </summary>
        public bool StageFolderMappingEnabled = true;

        /// <summary>
        /// The client/feed mapping file (CSV), read first and only falling back to Snowflake for
        /// combinations not in it yet. Editable by hand - set a row's Origin to MANUAL and it is
        /// never overwritten. Blank = <c>&lt;OutputRoot&gt;\stage-folder-mapping.csv</c>.
        /// </summary>
        public string StageFolderMappingPath = "";

        /// <summary>
        /// How old (hours) a mapping row learned from Snowflake may get before it is looked up
        /// again, so a client/feed renamed in the AI app reaches the stage path within this window.
        /// MANUAL rows are never refreshed. 0 = never refresh automatically.
        /// </summary>
        public int StageFolderMappingRefreshHours = 24;

        /// <summary>
        /// What to do when a file's client is NOT onboarded in CFG_CLIENT/CFG_ENABLE at all.
        /// <c>Fallback</c> (default) uploads it under the pre-2026-10-14 folder structure, exactly
        /// as before; <c>Fail</c> fails the upload so the file reappears in the approval grid with
        /// the reason. An enable-less file with no resolvable feed always fails - it has no feed
        /// name to fall back to.
        /// </summary>
        public string StageFolderMappingMissingAction = "Fallback";

        /// <summary>CFG_CLIENT table (database.schema prefixed automatically unless the value already contains a '.').</summary>
        public string CfgClientTable = "CFG_CLIENT";

        /// <summary>CFG_ENABLE table (database.schema prefixed automatically unless the value already contains a '.').</summary>
        public string CfgEnableTable = "CFG_ENABLE";

        /// <summary>
        /// Deletes FILE_BATCH_FOLDER rows that no FILE_BATCH_DETAIL row references and whose folder
        /// holds no file in either the normalized or the quarantine tree - at the end of every
        /// placement reconciliation, not only in placementMode=Cleanup. Added 2026-10-14
        /// (notes/enableless.md, ENT &amp; ALLERGY SPECIALISTS): the reconciler removes misplaced
        /// files and their detail rows on every run, which left their folder rows behind, so the
        /// approval app listed folders that contain nothing.
        /// </summary>
        public bool OrphanFolderRowCleanupOnRun = true;

        #endregion
    }
}
