using System.Collections.Generic;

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
        /// </summary>
        public string FileListPath = "";

        /// <summary>
        /// Only keep files from this year or later (0 = no filter). The year is taken from a year
        /// folder in the path, else a date in the filename, else last-modified. Older year folders
        /// are pruned during the crawl so we never descend into them.
        /// </summary>
        public int MinYear = 0;

        /// <summary>
        /// How the yyyy-MM bucket and the recency year are decided (see <see cref="Classifier.ResolveEffectiveDate"/>):
        ///   true  (yearSource=modified) - Default. Trusts the SHARE'S OWN FOLDER STRUCTURE, not
        ///         filesystem metadata: an MMDDYY date-stamp folder closest to the file (e.g. "041026",
        ///         or embedded in "042126 - RELIST FROM 041726"), else a month-name folder (e.g.
        ///         "01. JANUARY") combined with the nearest ancestor bare-year folder, else the current
        ///         run's date. Deliberately NOT the file's Date Modified timestamp - copy/extract/zip
        ///         tools do not reliably preserve that across machines, which used to make the exact
        ///         same share normalize differently on different boxes (see
        ///         notes/year_month_creation.md).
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
        /// Where a file that fails validation (see FileValidator/DatePatternValidator) is moved to
        /// await SME review and an approved rename (see RenameService) - same relative structure as
        /// NormalizedRoot, preserved underneath this root.
        /// </summary>
        public string QuarantineRoot = "";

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

        #endregion
    }
}
