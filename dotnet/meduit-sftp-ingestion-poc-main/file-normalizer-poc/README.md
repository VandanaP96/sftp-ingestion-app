# Share File Normalizer (POC)

A small **.NET console application** for the first step of the Meduit MDM SFTP/share ingestion:
crawl the customer's share, surface the **input files**, and copy them into one clean, normalized
folder layout plus an inventory CSV the team can use to **load files manually** today. It does not
touch enables, Snowflake, or the legacy output files yet - that is the later, full solution.

Grounded in the 2026-06-19 customer call and `docs/SFTP_INGESTION/` (the analysis doc + FILE_LIST).

## Scope of this POC (intentionally small)

- **Get the input files organized.** No Snowflake load - just a normalized copy + an inventory so
  the current team can load manually.
- **Scan only the three MCD roots.** We point straight at the per-system top folders and pin each
  to its system (BOPC and everything else are out of scope):
  `MCD1 = \\...\NewBusinessProcessing\FCS`, `MCD2 = \\...\IMC\IMC`, `MCD3 = \\...\ABS`.
- **Only recent files (`minYear`, default off; set to 2026).** Keep files whose bucketed year (see
  below) is `minYear` or later; year folders below `minYear` are pruned during the crawl for speed.
- **The MMDDYY date-stamp folder drives the bucket (`yearSource=modified`, default).** The source
  share nests files under a folder named for their business date, one level under the year folder
  (e.g. `...\PROCESSED\2026\041026\<file>`, or embedded alongside other text, e.g.
  `042126 - RELIST FROM 041726`). The closest such folder to the file sets the `yyyy-MM` bucket
  (`041026` -> `2026_04`) - **not** the file's filesystem Date Modified, which copy/extract/zip tools
  do not reliably preserve across machines (this used to make the same share normalize differently on
  different boxes: see `notes/year_month_creation.md`). A month-name folder (e.g. `01. JANUARY`,
  `01-JAN`, `JAN`) combined with the nearest ancestor bare-year folder works too. A client with no
  year folder, or files sitting directly under a year/`PROCESSED` folder with neither a date-stamp
  nor a month-name subfolder, has no authoritative business date, so those files land in the
  **current run's** `yyyy-MM` bucket instead. (`yearSource=filename` restores the legacy "filename
  date wins, else Date Modified" behavior.)
- **Client from `FILE_LIST.xlsx`, system-scoped and exact-match only.** A folder segment (at any
  depth under the source root) is a client folder only when it EXACTLY matches
  (case/whitespace-insensitive) a "folder name" row on the sheet **for that file's own system** (the
  `MCD1` sheet for a file under an `MCD1`-pinned root, etc.) - never another system's sheet, and never
  a substring/"contains" match. A folder that doesn't match is not a client folder; the file is
  skipped (`SKIPPED_NO_CLIENT`), never filed under a fabricated or wrong-system folder (see
  `notes/Normalization_Folder_Creation_Rule.md`). `EnableName`/`ClientCode` are filled in only when
  exactly one of that client's file patterns matches the file name.
- **Skip in-flight folders.** Any path segment that CONTAINS a configured `skipFolderNames` value
  (substring match, not exact) is ignored - e.g. `to process` also matches a real segment like
  `CLIENT TO PROCESS BATCH 2`. Those folders hold files mid-flight (per David on the call); the
  settled tree (e.g. `Processed`) is read.
- **Optionally read only specific folders (`includeFolderNames`).** The inverse of the skip list,
  same substring/"contains" matching: when set (e.g. `PROCESSED`), only paths where a segment
  contains one of those names are read at all - everything else is ignored, same as an in-flight
  skip. Blank (default) = no restriction.
- **Never copy acknowledgment / message files.** Filenames matching `excludeFilePatterns` (e.g.
  `.ack.txt`, `_ack.txt`, `.msg`) are skipped before they're even hashed, recorded as
  `SKIPPED_EXCLUDED`. A plain pattern is a case-insensitive suffix; a `*` makes it a wildcard.
- **Input vs output is a hint, not a filter.** Each row gets a `Kind` flag
  (`INPUT_CANDIDATE` / `INPUT_MAYBE` / `OUTPUT_CANDIDATE` / `UNKNOWN`) from simple filename
  signals. Nothing is dropped - everything is inventoried, and by default everything is copied.
  The SME confirms input-vs-output later.
- **Read-only on the source.** Files are copied, never moved or deleted.

## Project layout

```
ShareNormalizer.sln                  Visual Studio solution
src\ShareNormalizer\
  ShareNormalizer.csproj             .NET Framework 4.8 console project
  Program.cs                         entry point + arg validation + loop
  Config.cs                          settings POCO (defaults live here)
  ConfigLoader.cs                    defaults <- normalizer.conf <- command-line args
  Classifier.cs                      system / client / yyyy-MM / Kind heuristics
  FileListCatalog.cs                 reads FILE_LIST.xlsx -> system + client + enable lookups
  XlsxReader.cs                      minimal in-box .xlsx reader (zip + XML, no NuGet)
  Scanner.cs                         one scan pass: parallel crawl -> hash -> dedup -> copy -> inventory
  ScanCheckpoint.cs                  fault-tolerance checkpoint (resume after a crash/restart)
  InventoryWriter.cs                 append-only inventory.csv writer
  HashUtil.cs                        SHA-256 content hash
  Logger.cs                          console + normalize.log
  normalizer.conf                    optional config (copied next to the exe on build)
build.bat                            no-Visual-Studio fallback build (in-box csc.exe)
sample\source\                       sample with literal MCD* folders (token fallback)
sample\realistic-source\             sample with real FCS/IMC/ABS/BOPC layout (workbook mapping)
sample\multi\                        multi-root sample with 2025/2026 year folders (minYear demo)
```

## Build

Zero downloadable dependencies: it targets **.NET Framework 4.8**, which is in-box on Windows
Server, and uses only the core BCL (no NuGet, no non-default references) - so the result is a
single, self-contained `.exe`.

**Option A - Visual Studio (recommended for development).** Open `ShareNormalizer.sln`, pick the
`Release` configuration, and Build. Output: `src\ShareNormalizer\bin\Release\ShareNormalizer.exe`
(with `normalizer.conf` copied beside it). MSBuild on the command line works too:

```
msbuild ShareNormalizer.sln /p:Configuration=Release
```

**Option B - no Visual Studio / no SDK.** On a locked-down build box, compile with the **in-box
`csc.exe`** (no SDK, no NuGet, no internet):

```
build.bat
```

Output: `bin\ShareNormalizer.exe` - a single, self-contained executable.

## Deploy (to the server)

Copy `bin\ShareNormalizer.exe`, **`FILE_LIST.xlsx`**, and a **`normalizer.conf`** (with the three
roots + `minYear`) to the Windows Server. The exe references only in-box .NET Framework assemblies.

## Run

The intended setup defines the three roots once in `normalizer.conf` (see below) and runs with no
flags - the exe reads `normalizer.conf` from beside itself automatically:

```
ShareNormalizer.exe
```

Everything is also available on the command line (args override the conf). `--source` is repeatable
and each value may pin a system as `SYSTEM=path`:

```
ShareNormalizer.exe ^
  --source "MCD1=\\Newbusiness.rmp.local\NewBusinessProcessing\FCS" ^
  --source "MCD2=\\Newbusiness.rmp.local\NewBusinessProcessing\IMC\IMC" ^
  --source "MCD3=\\Newbusiness.rmp.local\NewBusinessProcessing\ABS" ^
  --out "D:\meduit\normalized" --filelist ".\FILE_LIST.xlsx" --min-year 2026
```

Options:

| Flag | Meaning |
|---|---|
| `--source <[SYS=]path>` | Root to crawl; optionally pin a system (`MCD1=...`). Repeatable. Required (or set `sources` in conf). |
| `--out <path>`     | Where the normalized tree, inventory and log are written. Required. |
| `--filelist <path>`| `FILE_LIST.xlsx` - client + enable authority. Default: `FILE_LIST.xlsx` beside the exe. |
| `--min-year <yyyy>`| Keep only files from this year or later; prune older year folders. `0`/omitted = no filter. |
| `--year-source <m>`| `modified` (Date Modified sets the year; default) or `filename` (filename date wins). |
| `--dry-run`        | Scan + inventory only; copy nothing. |
| `--input-only`     | Copy only files flagged `INPUT_CANDIDATE` (still inventories everything). |
| `--loop <seconds>` | Re-scan every N seconds (0 / omitted = run once and exit). |
| `--config <path>`  | Path to an optional `normalizer.conf`. |

Try it with no real share using the bundled samples:

```
:: literal MCD* folders (system from a folder token, no workbook needed)
ShareNormalizer.exe --source ".\sample\source" --out ".\sample\out"

:: realistic multi-root layout with year folders, pinned systems + 2026 filter
ShareNormalizer.exe --source "MCD1=.\sample\multi\FCS" --source "MCD2=.\sample\multi\IMC\IMC" ^
  --source "MCD3=.\sample\multi\ABS" --out ".\sample\multi-out" ^
  --filelist "..\docs\FILE_LIST.xlsx" --min-year 2026
```

## Optional config (`normalizer.conf`)

A plain `key=value` file (lists are comma-separated). Everything has a baked-in default and
command-line args override it. The shipped `normalizer.conf` already defines the three MCD roots,
`outputRoot`, `fileListPath`, and `minYear=2026`; edit it to retarget without a rebuild. Key
settings: `sources` (semicolon list of `SYSTEM=path`), `minYear`, `yearSource`,
`skipFolderNames`, `includeFolderNames` (the inverse of `skipFolderNames` - when set, only paths
passing through one of these folder names are read at all), and the acceptable/non-acceptable file
lists - `dataExtensions` (acceptable formats, a hint) and `excludeFilePatterns` (formats/suffixes to
never copy, e.g. `.ack.txt,_ack.txt,.msg`).

Fault tolerance / performance knobs (see `notes/Checkpoint_And_Performance_Upgrade.md` for the full
story):
- `checkpointEnabled` (default `false`) / `checkpointPath` (default `<outputRoot>\checkpoint.txt`) -
  when enabled, the scanner records each folder's own files as done as soon as they finish, so a
  crash/restart resumes instead of re-walking and re-hashing the whole share. The file is deleted
  automatically once a run completes cleanly; if it's present at startup, the previous run didn't
  finish.
- `scannerTraversalThreads` (default `16`) - how many folders the directory-tree walk itself
  processes concurrently within one source root (distinct from `scannerFolderThreads`, which is
  parallelism across `sources`, and `scannerFileThreads`, parallelism across files). Folder
  enumeration round-trip latency, not hashing, is the dominant cost on a share with many small
  folders, so this can be set higher than a CPU-bound count would suggest.
- `verboseScanLogging` (default `false`) - set `true` to restore the old per-folder
  "Enumerating directories/files" / "...completed" log line pairs for deep diagnosis; normally only
  "Scanning Folder" plus warnings/errors are logged.

## Output

```
<out>\organized\<System>\<Client>\<yyyy-MM>\<original-filename>   the normalized copy
<out>\inventory.csv        one row per file seen (append-only, human-readable, Excel-friendly)
<out>\copied-hashes.txt    SHA-256 of every copied file (cross-run dedup record)
<out>\checkpoint.txt       completed folders (only when checkpointEnabled=true; deleted on a clean full run)
<out>\normalize.log        run log
```

- **System** is the system pinned to the root the file came from (e.g. the `FCS` root is `MCD1`).
  For an un-pinned root it falls back to the workbook (top folder / client), then a literal
  `MCD*`/`BOPC` token, else `UNKNOWN`.
- **Client** is the canonical folder name from FILE_LIST.xlsx's sheet **for that system only** (the
  `MCD1` sheet for a file under an `MCD1` root, etc.) - an EXACT match (case/whitespace-insensitive)
  against that sheet's "folder name" column, at any depth under the root. No cross-system fallback,
  no substring/"contains" match, no structural guessing: a folder that doesn't exactly match a row on
  the correct system's sheet is not a client folder, and the file is skipped (`SKIPPED_NO_CLIENT`),
  not filed under whatever ancestor folder happens to be in its path.
- **EnableName / ClientCode** are filled from the workbook only when exactly one of that client's
  file patterns matches the file name (otherwise left blank - a best-effort hint, not authoritative).
- **yyyy-MM** (with `yearSource=modified`, the default): the bucket is the MMDDYY date-stamp folder
  closest to the file (e.g. `...\PROCESSED\2026\041026\<file>` -> `2026_04`), else a month-name
  folder closest to the file (e.g. `01. JANUARY`, `01-JAN`, `JAN`) combined with the nearest ancestor
  bare-year folder (e.g. `2026`) -> `2026_01` - **not** the file's Date Modified (unreliable across
  copy/extract tools; see `notes/year_month_creation.md`). A client with no year folder, or files
  directly under a year/`PROCESSED` folder with neither a date-stamp nor a month-name subfolder, has
  no authoritative business date, so those land in the **current run's** `yyyy-MM` bucket. With
  `yearSource=filename`, a filename date wins, else last-modified (legacy).
- **Year filter** (`minYear`): a file whose bucketed year (above) is below `minYear` is inventoried
  as `SKIPPED_OLD` and not copied; year folders below `minYear` are also pruned during the crawl for
  speed, in both modes.
- **Dedup** is by content hash (SHA-256) **scoped to the destination** (2026-08-29): re-scanning the
  same file does not re-copy it, but two genuinely different files that merely happen to be
  byte-identical are both kept, because they occupy different normalized paths. Duplicates are
  recorded as `SKIPPED_DUPLICATE` rows and counted in the run summary as `dup=N`.
- **Duplicate file NAMES** landing on the same normalized path are resolved rather than dropped
  (`duplicateFileNameHandlingEnabled`, default on): a copy from a `RELIST` folder is kept as
  `Relist_<name>`, a copy from an `ORIGINALS`/`ORIG`/`ORG FILES`/`1st Run`/`2nd Run`/`duplicates
  files not loaded` folder is dropped in favour of the real one, and anything else is kept as
  `<MMddyyyyHHmm>_<name>` from its own Date Modified.
- **minYear fallback** (`minYearFallbackEnabled`, default on): a client whose data is ALL older than
  `minYear` still gets ONE file per enable, from the latest year/month it has, in that file's own
  real bucket - so the client and enable folders exist instead of the client vanishing.

- **`Normalized_Files_Inventory.xlsx`** (`normalizedFilesInventoryPath`, default on) is written at
  the end of every scan. It is built by **walking the normalized and quarantine trees**, not from
  what the run happened to touch, so it lists every file that exists on every run - including
  incremental runs where most folders are cache-skipped. One sheet per file: ORIGINAL name beside
  the name it was STORED under (so a `Relist_`/timestamp prefix is visible), the source path it came
  from, size, Date Modified, action and SHA-256; a second sheet lists files that passed the
  folder/recency filters but were skipped anyway, with the reason; a third summarises. This is the
  file to open when a duplicate is suspected. Source paths come from `inventory.csv`, so a file
  normalized by an older build (or after that CSV was cleared) is still listed, just without its
  origin - the summary counts those.
- **Generated-file locations** are configurable: `logFolder`, `copiedHashesPath`, `inventoryCsvPath`,
  `misplacedFilesPath` (blank = the old `<outputRoot>\...` location). Note `outputRoot` also
  determines where `organized` is created, so it must NOT be repointed just to move the log.

`inventory.csv` columns: `ScanTimeUtc, System, Client, EnableName, ClientCode, FileName, Extension,
SizeBytes, LastWriteUtc, Kind, Action, Sha256, SourceFullPath, NormalizedPath`. `Action` is one of
`COPIED / COPIED_MINYEAR_FALLBACK / WOULD_COPY / SKIPPED_EXISTS / SKIPPED_DUPLICATE /
SKIPPED_DUPLICATE_ARCHIVE_COPY / SKIPPED_OLD / SKIPPED_EXCLUDED / SKIPPED_EXTENSION /
SKIPPED_NONINPUT / SKIPPED_NO_CLIENT / SKIPPED_NO_ENABLE_PATTERN / SKIPPED_NOT_BEST_MATCH /
ERROR_READ`.

- **`SKIPPED_NO_CLIENT`**: no path segment is an exact match to a "folder name" row on this file's
  system's FILE_LIST.xlsx sheet (a stray file sitting directly in an administrative/region-level
  folder, e.g. dropped straight into `...\_NO LONGER LISTING\`; or a client folder that only exists
  under a *different* system's sheet). The file is never copied and no client folder is fabricated
  for it. `Client` is blank on this row.

## Run as a scheduled job (optional)

Use Windows Task Scheduler to run the exe (single pass) on a schedule, or run it once with
`--loop 300` to keep it scanning every 5 minutes.

## What this is NOT (yet) - next steps for the full solution

- No canonical file renaming, and the `EnableName`/`ClientCode` from the workbook are a best-effort
  hint (matched only when unambiguous) - not a confirmed enable mapping. The SME confirms later.
- No Snowflake `PUT` / `CTL_LANDING_LOAD` registration - loading stays manual for now.
- The input-vs-output `Kind` is a heuristic for triage, not a confirmed classification.

These are the next phases in `docs/SFTP_INGESTION_CURATION_ANALYSIS.md`.
