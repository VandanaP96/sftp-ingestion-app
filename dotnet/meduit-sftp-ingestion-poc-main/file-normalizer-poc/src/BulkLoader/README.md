# BulkLoader

Loads every File Intake file into MDM through the pipeline's own steps, in parallel lanes, in business-date order per
client and feed. Design and decisions: `docs/specs/BULK_HISTORICAL_LOAD.md` in the pipeline repo (approved 2026-12-09,
D1-D8). Runs on the SFTP server beside ShareNormalizer, whose naming and routing code it uses (project reference).

## 2026-12-28: runs by itself twice a day, DQ-cleared clients first, nothing stuck (build EE28BF49, with ShareNormalizer FE9492B5)

**Why the DQ-free files were not loaded.** The read-only plan of 28 Dec found 10,911 loadable files of 96 DQ-free
clients that the running load never took. A load planned again only once EVERY file of its pass was done, so one slow
client (MCD1_PRIME_HB_EPIC: files that need the one-at-a-time step, 8-16 an hour) kept the next plan from ever starting.

| What | How |
|---|---|
| **Task Scheduler** | `BulkLoader.exe scheduled` (twice a day, `install_schedule.ps1`). Continues the last unfinished load or starts a new one; never waits for a key. If a load is still running it writes one line to `runs\scheduled.log` and ends. |
| **DQ-cleared clients first** | `bulkAllMeans=cleared-first`: every client is in scope; the clients that are closed and DQ-clean (same rule as `cleared`, `eligibility.csv`) AND every feed whose own newest run is DQ-clean (enable level) are started before anything else (PROD 28 Dec, read only: 10,972 files of 96 clients first). The plan log shows `PRIORITY :` lines, incl. why the cleared clients' other files cannot load now. |
| **Plans again while loading** | `bulkReplanMinutes=60`: every hour a plan is built in the background and the files that became loadable are added (a client cleared, a mapping confirmed, new or renamed files). A waiting file of a client cleared since moves to the front. Log: `REPLAN :`. |
| **Watchdog** | `bulkCallBaseMinutes=45`, `bulkCallMinutesPerMb=2`, `bulkCallMaxMinutes=600`: a pipeline call may run 45 min + 2 min per MB of its files. Over that it is cancelled (checked on DEV: a cancelled call ends within seconds), its files are backed out to File Intake (SP_ROLLBACK_RUN, stage copy to quarantine) and the next run tries them again; a second cut lists the file for a person. A 2 GB file gets its ~11 h; a 50 KB file cannot hold a lane for hours. Log: `WATCHDOG :`. |
| **Failed files** | `bulkFailedRetryHours=72`: a file whose earlier load failed is approved again only when its client's setup changed since (mapping, enable, a resolved review ticket) or after 72 h; a failure in the file's own content (its shape, dropped rows, an Excel that does not convert) waits for a person. Plan decision `SKIP_FAILED_RECENTLY`. |
| Rename-required files | unchanged: renamed to their folder's date (`bulkIncludeRenameRequired=true`) and loaded. |
| Stranded runs | unchanged: runs left 24 h with nothing merged are backed out by the recovery sweep. |

**Install (server, once).** 1. Stop the running load safely: create an empty file `STOP` in its run folder
(`E:\BulkLoader\runs\<newest>_load`) and wait until BulkLoader.exe has closed. 2. Copy `BulkLoader.exe`, `BulkLoader.pdb`
and `bulkloader.conf` from this package over `E:\BulkLoader` (keep the server's own `bulkloader.conf` if it was edited
there, and add the 2026-12-28 block at its end). 3. In an Administrator PowerShell in `E:\BulkLoader`:
`powershell -ExecutionPolicy Bypass -File .\install_schedule.ps1` (asks for the Windows account the task runs as).
4. `Start-ScheduledTask -TaskName "Meduit BulkLoader"` once - it continues the stopped load with the new rules.

What still needs a person (BulkLoader cannot do it): a client is held while any of its mappings is not confirmed, a
review ticket on a waiting run is open, or a multi-record catalog is not signed off - the pipeline itself holds those
runs (MDM_MERGE gate). The plan's `PRIORITY : ... SKIP_NOT_READY` line and `plan.csv` name them.

This package also carries ShareNormalizer.exe of 2026-12-28 (the same build as deploy\2026-12-28 of the SFTP service): stage names read MMDD.YY dates (MCD3_APSMED 'FOOH0112.26' -> APSMED_FOOH0112_20260112.26). Copy it together with BulkLoader.exe.

Previous build (BulkLoader 4793bbcf with ShareNormalizer d73e4891): `previous_2026-12-28_4793bbcf`.

## The lanes engine (2026-12-13)

The 2026-12-12 run loaded 187 of 2,514 files in a day: the pipeline's batch call works one client's files one after
another (about 3.5 minutes each), so BVHS alone (1,096 files) would take days. The lanes engine (`bulkEngine=lanes`,
default) runs the same pipeline steps through a new procedure, `DEX.SP_BULK_PROCESS`, one step per call, so a client's
files overlap:

| Step | Lanes | What it does |
|---|---|---|
| PREPARE | 2-4 | claim in File Intake, register the run HELD (`BULK_QUEUED`), upload (as before) |
| LAND | up to `bulkLandLanes` per client | detect, resolve, config, reuse the column map of the feed's first file with the same columns (checked still confirmed), land: copy + run stamp in one transaction |
| FULL | the client's serial lane | the real column map and its gate (first file of each column layout), FACS / copy-over feeds, runs taken over from cut-off calls; no other file of the client lands meanwhile |
| STAGE | the client's serial lane | landing table -> STG2 |
| MERGE | the client's serial lane | a feed's staged files together, OLDEST FIRST, keep every row, each closed; a newer file never merges before an older one |
| DQ | `bulkDqLanes` | the four DQ gates (LANDING, STAGING, MDM1, RUN) of loaded files |

`DEX.SP_BULK_PROCESS` imports its OWN package (`@DEX.DEPLOY_STAGE/sp_bulk_process/v19/`), so the team's `snowpark.zip`
and every other procedure are untouched and a team deploy does not remove it. Its stages.py hooks are no-ops outside it.
At start the loader calls it with `PROBE` (reads nothing): the load refuses to start if it does not run.

The loader fixes of the same day:

1. One odd file never pauses a client: a file the fast path cannot load is backed out cleanly (SP_ROLLBACK_RUN, stage
   copy to quarantine, File Intake back with the reason) and listed **FOR_A_PERSON**; `bulkFeedPauseAfter` (3) such
   files IN A ROW pause only that feed.
2. Recovery runs on its own thread and session (at once, then every 15 minutes); it never holds up the start.
3. Every file is re-checked against the database at start and every 15 minutes: a STUCK file whose run finished is LOADED.
   Failures count IN A ROW (`bulkStopAfterFailures`, `bulkStopClientAfterFailures`); a loaded file resets them.
4. A run an older call was cut off in (IN_PROGRESS, nothing merged, 120 minutes quiet) is taken over by the load and
   finished with the serial step (landed again with FORCE=TRUE, which replaces only its own landing rows).
5. Files in the pipeline's own hands are looked at every `bulkPollSeconds` while files move, every `bulkIdlePollSeconds`
   (300) while nothing moves.

A step that fails for a passing reason is tried again (`bulkMaxRetries`, a minute apart, then two...); a file issue
(rows the landing would skip, quoted fields the dialect missed) goes to a person at once. The report has a
**For a person** sheet: each file with what to do.

Offline rehearsal of the schedule (no database): `BulkLoader.exe simulate-lanes --state <run folder>\load_state.csv`
(options `--t-STAGE 30` etc. for step seconds). On the 2,514-file plan with 20 s staging it gives about 7.4 h (BVHS is
the critical path; the other clients finish in about 2.3 h); with 30 s staging about 10.5 h.

## 2026-12-24: a due merge is no longer starved by serial steps (build d75bb731)

What happened on PROD (23-24 Dec, MCD3_ATHENA_ATHENANB):

- New-layout ATHENA files needed the serial step one after another. Each held the client's serial lane for 20-40 minutes
  before it was sent to a person.
- The scheduler always started a new serial step before a merge that was due.
- So the staged files of the same feed waited for hours. 105 were staged; none merged between 21:09 PT on 23 Dec and
  03:4x PT on 24 Dec, and again none after 04:01 PT.

The fix: a merge whose oldest staged file has waited `bulkMergeWaitSeconds` (default 120 s) now runs before a new serial
step. A merge that is due but not yet overdue keeps its old place. While the serial step is still owed, no new file of the
client lands, as before.

The offline `simulate-lanes` run on a 1,801-file checkpoint gives the same result as build 82104dac: every file in MDM,
the same hours, and no overlap errors.

The previous exe is kept in `previous_2026-12-24_82104dac`.

To use it: close the running BulkLoader window on the server, copy `BulkLoader.exe` and `BulkLoader.pdb` to
`E:\BulkLoader`, then double-click. Files already in the pipeline are picked up again, and resuming continues the same load.

## What changed on 2026-12-12 (the 92-file PROD run)

Measured on PROD: only 14 of 92 files reached MDM in an hour. Causes and fixes:

| Cause | Fix |
|---|---|
| BulkLoader cancelled pipeline calls after 15 minutes; 45 files were left half-done | No client time limit on a pipeline call; `recover` finishes the 45 with the pipeline's own procedures |
| Clients were tied to a worker by hash; 5 of 16 workers had work | Any free worker takes the next client with files waiting, the biggest first; one client per call |
| A worker's call staged all its clients one after another (30+ min) | One client, 5 files per call (about 5-8 min) |
| Two status queries per file per round (~2,900/hour per worker) | One query per round for all files |
| 45 stuck files would have stopped every client | Only failed / rolled back files stop the load; exception-path and HITL files are never marked stuck |
| A mapping can be un-confirmed after the plan | Readiness re-checked at every start and resume |
| No cost figures | COST line every 15 min, `cost_log.csv`, Cost sheet (credits, per hour, per 1,000 files, $) |

Not fixed by BulkLoader (pipeline): files whose mapping is not cached go to the one-at-a-time exception path
(BVHS, CMNB, Associated Physicians, Alight). The pipeline change `batch_accept_confirmed_mapping` (per client,
default off) keeps them on the fast path; it needs a PROD deploy and the flag set per client.

## Never left half-way (2026-12-12, second build)

- Start / double-click / resume: half-prepared files are put right (Reconcile), then every run of a BulkLoader file that a
  cut-short pipeline call left half-done is finished with the pipeline's own procedures (automatic `recover`), and again
  every 15 minutes. A run is only touched after 120 minutes with no pipeline activity on it and when no worker holds its client.
- Closing the window is safe: what was in a pipeline call carries on in Snowflake; the next double-click follows it.
  To stop cleanly: create `STOP` in the run folder, or press Ctrl+C once.
- The file profiler runs on its own thread: workers go straight from upload to the pipeline call.
- `bulkSlowPathClients=pause`: a client sent to the one-at-a-time exception path gets no new files started.

## Recover

```
BulkLoader.exe recover                                   (read only: lists half-done runs and what it would do)
BulkLoader.exe recover --execute --confirm MEDUIT_MDM    (does it; refuses while a load runs)
```

## Commands

| Command | What it does |
|---|---|
| `plan` | Read only: every file in scope, LOAD or why not, its stage folder and name and business date |
| `load` | Dry run: every safety check, the client slice of each worker, the first files each worker would load |
| `load --execute --confirm <database>` | Loads every file in scope |
| `load --execute --confirm <database> --resume <run folder>` | Continues a stopped or interrupted load from its checkpoint |

Scope: `bulkScope=ALL` (clients with rows in MDM and every DQ error cleared; `bulkScopeFile` ignored) or
`bulkScope=FILE` (the clients in `bulkScopeFile`).

### What the load does with each file - the pipeline's own steps, called at once

1. **Claim**: File Intake approval with the app's statements (detail, folder and header counters, activity row) plus
   `INGESTION_STATUS = 'BULK_IN_PROGRESS'`, one transaction. The server's scheduled stage upload neither selects nor
   recovers that status, so it never uploads the file too.
2. **Register**: the pipeline run, as LANDING_REGISTER writes it (same columns, `DEX.UDF_BUSINESS_FILE_DATE`), with
   `FILE_TYPE` set and status `BULK_QUEUED`. LANDING_REGISTER skips a file that already has a run; nothing claims
   `BULK_QUEUED`. With `FILE_TYPE` set the pipeline's fast path can take the file (LANDING_REGISTER leaves it empty,
   which is why every file today falls to the one-at-a-time task graph).
3. **Upload**: ShareNormalizer's own code (same folder, name, temp copy, snow.exe PUT, File Intake write-back and
   UPLOAD activity row), refused if the target differs from the plan.
4. **Load**: released to PENDING; `DEX.SP_DQ_PROFILE_FILE()` (the file profile the task graph takes after
   FILE_RECEIVE); `DEX.SP_BATCH_PROCESS(batch, worker, workers)` - detect, resolve, config, map, land, stage, merge
   (keep every row), close, DQ gates - on the worker's slice of clients (the pipeline's own client hash).
5. **Finish**: `DEX.SP_DQ_GATE(..., 'STAGING')` (the layer the batch path skips), then `EXECUTE TASK ARCHIVE_SWEEP`
   (moves the stage file to the archive stage and writes COMPLETED to File Intake; ShareNormalizer's archive service
   then archives the server copy).

One file per client in flight (each file landed, staged and merged whole under its own run); `bulkWorkers` workers x
`bulkBatchSize` clients each at once.

### Failures

- Before release (claim, registration, upload): exactly what was done is undone (stage copy removed, held run deleted)
  and the file returns to File Intake as NEW / PENDING / FAILED with the reason, as a failed stage upload does.
- After release: a file the pipeline routes to its exception path is followed to the end; a run that ends FAILED or
  QUARANTINED is rolled back (`SP_ROLLBACK_RUN`: its MDM, staging and landing rows), its stage copy moved to quarantine
  (`SP_STAGE_MOVE`) and the file returned to File Intake with the reason.
- A client with `bulkStopClientAfterFailures` failed files stops; after `bulkStopAfterFailures` nothing new starts.
- No progress for `bulkStuckMinutes`: STUCK, left for a person. STOP file or Ctrl+C: nothing new starts.
- Checkpoint `load_state.csv` every few seconds; `--resume` first puts right any half-prepared file from the database.
- Left for a person (in the report): rename-required files, files a name route copies to several clients.

## Config

`bulkloader.conf` is BulkLoader's own file, separate from ShareNormalizer's `normalizer.conf` (which BulkLoader never
reads). Copy `bulkloader.conf.sample` (shipped beside the exe) to `bulkloader.conf`; every key is explained in it.

| Section | Keys | Notes |
|---|---|---|
| Which clients | `bulkScope`, `bulkMaxFiles`, `bulkIncludeRenameRequired` | `bulkScope` = ALL or a .csv/.xlsx with a client column - `Client ID` or `CLIENT_ID` (the onboarded client, exact) - and an optional feed column - `Enable`, `FEED_NAME`, `Feed` or `FILE_TYPE` (the pipeline's FILE_TYPE; empty = every feed of the client). Header case, spaces and `_` are ignored |
| Output | `bulkOutputRoot` | Each run gets `<yyyyMMdd_HHmmss>_<command>` under it |
| Safety | `bulkExpectDatabase`, `bulkCheckFiles` | The run stops when the database differs |
| Lanes | `bulkLanes` | Used by the loading phases |
| Snowflake | `snowflakeAccount` ... `snowflakeSchema` | Same values as normalizer.conf; the key stays a file |
| Server folders (required) | `normalizedRoot`, `quarantineRoot`, `archiveRoot`, `archiveRejectRoot` | A file's client/feed is read from its path below these; the run stops when none is set |
| File naming | `snowflakeStage`, `systemTokens`, `stageFolderMapping*` | Same values as normalizer.conf; the mapping cache is read from a copy |

The log starts with every setting used and names any key in the file BulkLoader ignored.

## Output (one folder per run)

| File | What |
|---|---|
| `bulkloader_<ddMMyyyy>.log` | Settings used, scope read, one line per client (loads / skips and why), totals, the path of every output file |
| `naming_detail_<ddMMyyyy>.log` | ShareNormalizer's per-file naming lines (file only, not the console) |
| `plan.csv` | One line per file in scope (the stage phase reads it back) |
| `plan_report.xlsx` | Summary, Clients, Lanes, Files |
| `stage_folder_mapping.csv` | The copy of the mapping cache the plan used |

## Plan decisions

| Decision | Meaning |
|---|---|
| LOAD | Will be staged and loaded; LANE and SEQ give its lane and its place in its client-feed's date order |
| SKIP_NOT_READY | The client would stop at a gate: a mapping not confirmed, an open review ticket, a multi-record catalog not reviewed, or no first file reviewed yet |
| SKIP_UNRESOLVED / SKIP_NOT_ONBOARDED | No onboarded client and feed (CFG_ENABLE) matches the file's folder |
| SKIP_DUPLICATE | Same content as an earlier file of the same client and feed (the earliest copy is loaded) |
| SKIP_ALREADY_REGISTERED | A pipeline run already exists for its stage path |
| SKIP_IN_PIPELINE / SKIP_NO_FILE / SKIP_REJECTED / SKIP_EMPTY | Already loaded, purged, rejected, or 0 bytes |
| SKIP_NAME_COLLISION | Two files would get the same stage name; a person picks |
| SKIP_FILE_MISSING | Not at its CURRENT_PATH on this server |
| SKIP_CAP | Beyond bulkMaxFiles (whole client-feeds only) |

OLDER_THAN_LOADED = Y marks a file older than the newest file its feed already loaded (decision D6: its rows whose
merge key a newer file already holds are skipped by the merge, and reported).

## Build

`MSBuild src\BulkLoader\BulkLoader.csproj -p:Configuration=Release` (VS 18). The output folder carries ShareNormalizer.exe
and its dependency DLLs and binding redirects; deploy the whole `bin\Release\net48` folder.

## 2026-12-13 evening: every file staged side by side, merged in any order (SP_BULK_PROCESS v21)

- LAND now also stages the file, in the same call, into its OWN private copy of the STG2 table
  (`STAGING.<stg2>__BLK_<run>`). Many files of one client land and stage at once; nothing shared is
  altered meanwhile. The client's merge step first publishes each file into the real STG2 (one
  transaction per file: all its rows or none), then merges up to `bulkMergeBatch` (25) staged files.
- Date order is no longer required. Each file's rows still go in whole, by one statement, so rows of
  two files never interleave. With keep-every-row, a key already in MDM from an earlier-merged file
  keeps that row (MERGE_KEY_ALREADY_IN_MDM is logged for the later file); inside one merge the oldest
  file wins.
- Nothing is held for one file: an odd file goes to a person, a failed merge leaves only that file
  STAGED; after `bulkFeedPauseAfter` odd files in a row the feed's other files are moved to the end of
  the queue (still loaded). The per-client breaker is off in the lanes engine.
- A retry of a file whose staging hit a passing error re-opens its run (nothing merged yet) instead of
  rolling it back; file issues still go to a person at once.
- New keys: `bulkStagePrivate` (true), `bulkMergeWaitSeconds` (120). Defaults changed: `bulkLandLanes`
  8, `bulkMergeBatch` 25, `bulkDqLanes` 0 = a quarter of `bulkWorkers`.

## 2026-12-13 night: rename-required files are renamed and loaded

A file File Intake auto-rejected for having no date in its name (APPROVAL_STATUS `RENAME_REQUIRED`) is no longer left for
a person. The loader does what an SME does in the app's rename step: the new name carries the file's year_month folder
date, the 1st of the month, as MMddyyyy - `nodate_file.txt` in `2026_05` becomes `05012026_nodate_file.txt`.

Plan (read only): the date goes in front; if that does not work, before the extension (`nodate_file_05012026.txt`). A
name is taken only when ShareNormalizer's own date reading gets exactly the 1st of the month from it, the stage folder is
the one the original name resolved to (a file-name route is not thrown off), no file of that name is already in the
normalized folder, and the pipeline's `UDF_BUSINESS_FILE_DATE` reads the same date from the stage path. Otherwise the
file is SKIP_NO_DATE with both names tried. The plan's `RENAME_TO` column shows the new path.

Load (PREPARE, before the claim): the file is moved from Quarantine into its normalized folder (the folder of
ORIGINAL_PATH) under the new name, then File Intake is written in one transaction, guarded on the row the plan read:
CURRENT_FILE_NAME, CURRENT_PATH, RENAME_STATUS `COMPLETED`, RENAMED_BY/DATE, FILE_STATUS `NEW`, APPROVAL_STATUS
`PENDING`, and a `RENAME` activity row. It is never set `READY` or `APPROVED`, so ShareNormalizer's rename service and
stage upload never take it; the claim right after approves it as any other file. If the write does not apply, the file
is moved back to Quarantine and left as it was. A load cut off between the move and the write finishes the write on
resume (checkpoint column `RENAME_TO`). A file put back later is returned as a renamed file waiting for approval.
ShareNormalizer's inventory skips the moved file (same folder and content hash as its row).

Plan on PROD, 19 clients: 170 rename-required files, all got a name (57 date in front, 1 before the extension); 58 load
now, 104 wait on the AMCRTN mapping confirmation, 8 are duplicates of files loaded instead.

## 2026-12-14: a feed that keeps failing is halted, not retried for hours (BulkLoader 1e44c3ef, SP_BULK_PROCESS v23)

The 2026-12-13 load (1,023 files loaded) ended on the load-wide breaker after ten hours of two feeds failing every
file the same way: BVHNB (64 rolled back) and BTIMSCNL (60), plus three BANTIMS files merged and failed 16 times each
and one orphan claim revived 57 times. What changed:

- **Pipeline (v23)**: a run's rows are fitted to an existing STG2 before the append - extra columns with no value
  in the run are left out, filled ones are added to the table (logged STG2_COLUMNS_ADDED). This was the BVHNB
  `COL_122` and BTIMSCNL `FILLER_9` "invalid identifier".
- **Feed halt**: the same error (ids and numbers ignored) on 2 files of a feed in a row halts the feed for this
  load. No new file of it starts, its held uploads are put back, the client's other feeds go on, and the end
  of the log lists `HALTED : <client/feed>`. A double-click takes it up again.
- **Retries**: an error that is the same every time (SQL compilation error, invalid identifier, MERGE_KEY_MISSING)
  gets 1 retry instead of bulkMaxRetries.
- **For a person at once**: LANDING_LAYOUT_CHANGED, the Snowflake column soft limit, a header too long for
  DETECTED_COLUMNS, LANDING_QUOTING_IGNORED; and a merge that fails on MERGE_KEY_MISSING (backed out cleanly).
- **Resync**: the 15-minute background check only notices a STUCK file that finished; it never sets one going again.
- **Orphan claim**: a run this load claimed that the pipeline never started (SP_ROLLBACK_RUN says RUN_NOT_FOUND)
  has its one control row removed (only BATCH_CLAIMED/BULK_QUEUED, BATCH_ID = RUN_ID, no rows written).
- **Session expiry**: a statement that fails because the Snowflake session or token expired reconnects and runs once more.
- **Layout template**: once a feed's first file has taken the serial step (and recorded its column layout), the
  feed's other files that were queued for the serial step only for want of that template (NO_TEMPLATE) land side by
  side again. On a double-click such files are landed normally; only the feed's first takes the serial step. (BVHNB:
  1,018 files were queued one by one behind its serial lane.)
- **Putting back**: a paused or halted feed's file whose run had already started is never "put back" (that looped);
  it finishes through the serial step.
- **Double-click**: also retries ROLLED_BACK files (they were backed out completely) and files of a paused or
  halted feed; FOR_A_PERSON and STUCK stay for a person.

## 2026-12-18: team first (BulkLoader febf20cc)

The team's own files never wait behind the bulk load. Every minute the load looks at the team's queue (read only):

- runs PENDING on the one-at-a-time FILE_RECEIVE path that are not this load's (files approved in File Intake and
  uploaded by the normal stage upload, files of newly onboarded clients), and
- files approved in File Intake in the last day that are not uploaded yet.

While there are any, no new bulk file is started. The bulk files already under way go on. The log says
`TEAM FIRST : ... no new bulk file is started` and, once the team's files are through, `TEAM FIRST : ... bulk files
start again`. The status line shows `TEAM FIRST: no new file started (...)` while it holds.

If the team's queue does not move for `bulkTeamFirstStallMinutes` (same oldest run and same counts), the hold is released
and the log names the stuck run, so a run held for another reason never stops the bulk load for good. The hold comes back
when the queue moves.

Config (optional; the defaults apply when the keys are absent):

    bulkTeamFirst=true                # false = the old behaviour
    bulkTeamFirstCheckSeconds=60      # how often the team's queue is looked at
    bulkTeamFirstStallMinutes=90      # a queue not moving this long releases the hold

Only BulkLoader.exe (and its .pdb) changed; every DLL and bulkloader.conf stay as they are.

## 2026-12-18 (second build, febf20cc): Excel workbooks are no longer registered twice

Landing converts a workbook to a CSV and renames the run's SOURCE_FILE_NAME to it. When that happened before the
pipeline's LANDING_REGISTER had seen the upload, LANDING_REGISTER no longer found the workbook among the runs and
registered it AGAIN as a PENDING run (60 times between 15 and 17 Dec). That duplicate took the one-at-a-time path
(25-45 min each, ahead of the team's files), added no rows, was quarantined MDM_EMPTY and set the File Intake row back
to NEW/FAILED although the file was loaded. Now a workbook is landed only once its path is in the stage directory and no
longer waiting in DEX.LANDING_STAGE_STREAM (read only); after 15 minutes it lands anyway and the log says so
(`EXCEL : ...`). Team first also ignores such leftovers (a PENDING run whose file a bulk run already took).

## Build ef7963c9 (2026-12-23): a setup error no longer stops the whole load; a resume adds newly cleared clients

What went wrong on 2026-12-22: the resumed load stopped by itself inside two minutes, twice. 47 files of two clients
(MCD2_CATHOLIC_HEALTH_SYSTEM_CHS 25, MCD2_PULMONARY_ASSOC_OF_LANCASTER_MO0217 22) failed with DATE_FORMAT_UNDECLARED - a
date column with no declared format, a Column Mapping setting. Each counted as a load failure, so bulkStopAfterFailures (25)
stopped every client; the rest of the hour was only the calls already running finishing.

What changed:
- A feed SETUP error (DATE_FORMAT_UNDECLARED, DATE_HINT_UNREADABLE, MERGE_KEY_MISSING, RECORD_TYPE_SPLIT_INVALID,
  SPLIT_MARKER_MISSING, no mapping master, a transform with missing arguments, EXCEL_CONVERT_FAILED) goes FOR_A_PERSON at
  once - backed out exactly as before, File Intake back with the reason - and halts only that feed after 2 files. It is not
  retried and does not count toward bulkStopAfterFailures.
- A compile error / invalid identifier (a mapped column the staging table lacks, a staging table missing) gets its one
  retry, then goes FOR_A_PERSON the same way. If bulkSameErrorClients (default 8) DIFFERENT clients fail with the very same
  text, that is the pipeline itself (a broken deploy) and the load stops.
- bulkStopAfterFailures now counts FEEDS that failed since the last loaded file, not files: one feed's 10-file pipeline
  call failing together is one problem. Real failures (timeouts, clear failures, connection) still count and are still
  retried bulkMaxRetries times and again on the next double-click.
- A resume plans again (bulkResumeAddNew=true, default) with today's eligibility and adds every file in scope its
  checkpoint does not hold - clients cleared, and files arrived, since the load started. The new plan's files are in
  runs\<load>\replan_<time>\. Files already in the load (loaded, in flight, for a person) are never added twice.
- bulkResumeRetryPerson=false (default): FOR_A_PERSON files stay as they are on a resume. Set it to true once the team
  has fixed mappings/date formats: the setup ones are tried again; files whose own content does not fit (layout changed,
  quoting, too many columns, rows skipped, not on the stage) never are.

New conf keys (all optional; the defaults are right): bulkSameErrorClients=8, bulkResumeAddNew=true, bulkResumeRetryPerson=false.
Previous exe (febf20cc, team first) kept in previous_2026-12-23_febf20cc.

## Build 82104dac (2026-12-23, later): merge-step setup errors, reserved DQ lanes

- A setup error that shows only at the MERGE step (DATE_FORMAT_UNDECLARED and the other setup codes) is no longer merged
  again 8 times and then left STAGED out of the team's sight: the file is backed out and listed FOR_A_PERSON with the reason
  in File Intake, and the feed halts after 2 (as MERGE_KEY_MISSING already was). Files left STUCK by an earlier load are taken
  up on the next double-click and handled the same way.
- bulkDqReservedLanes (default 0 = as before): this many lanes run DQ on loaded files BEFORE new loading work. Without it DQ
  runs only on a lane with nothing else to do; on 2026-12-23 9,433 of the load's 9,532 loaded files had no DQ, so their clients
  no longer counted as DQ-cleared (bulkAllMeans=cleared) and a new plan left their new files out. DQ takes ~2 min per file
  (PROD median 114 s); one lane covers ~30 files an hour, and each reserved lane is one lane less for loading.
- The lock file runs\bulkloader.load.lock is held open while a load runs (so it cannot be copied) and released at the end;
  a left-over file after a crash does not block the next start. A double-click always continues the newest unfinished load
  (files in flight are held for it); with bulkResumeAddNew it also adds the newly eligible files.
Previous exe (ef7963c9) kept in previous_2026-12-23_ef7963c9.

## 2026-12-26: the 2,762 held Prime files are BulkLoader's now (scope file updated)

The 2,762 Prime Healthcare (Meditech) files that sat at HELD_PRIME_BACKFILL since 2026-11-18 (approved 11-18, parked before any run started)
were released for BulkLoader on PROD: their never-started placeholder runs were removed (backup DEX.BKP_20261226_HELD_PRIME_CTL), their staged
copies removed from LANDING_STAGE, and the files set back to NEW / PENDING in File Intake (backup DEX.BKP_20261226_HELD_PRIME_DETAIL). The files
are still in their folders on this server.

Test_BulkLoad_Clients.csv now also lists the 8 Prime RIRO feeds that were not on the DQ-free list (CVMCRIRO, DVHRIRO, EHMCRIRO, MHMCRIRO, PVHRIRO,
SDCHRIRO, SOHRIRO, SRMCRIRO); the other 10 Prime feeds were already on it. The previous list is in previous_2026-12-15_scope.

On the server: close the BulkLoader window, copy BulkLoader.exe, BulkLoader.pdb (build d75bb731, see 2026-12-24) and Test_BulkLoad_Clients.csv to
E:\BulkLoader, then double-click. The run resumes and plans the Prime files with everything else.

## 2026-12-26: all clients, one double-click loads everything, never sits idle (build 28674493)

What was wrong (found on PROD 2026-12-26):

1. **It sat "running" for two days doing nothing.** When every file it could move was done, it kept waiting - with no time
   limit - for a few files that were in the pipeline's hands (a HITL ticket, the exception path). The window printed a STATUS
   line every minute, but nothing could move until a person acted. Last real work: 2026-12-24 22:08 PT.
2. **It loaded only what it planned at start.** Files approved, renamed or arrived later were never taken without closing and
   double-clicking again.
3. **Half-done runs were left behind.** When a feed was halted (the same error on several files), its files already staged
   but not merged stayed STAGED in the pipeline for days (93 Catholic Health System, 22 Pulmonary Associates of Lancaster,
   7 others - 122 in all, since 2026-12-12..18), and the recovery sweep never looked at them.
4. **A failed back-out was left for a person.** When the pipeline's SP_ROLLBACK_RUN fails because a table named in a feed's
   config no longer exists, the file stayed "ROLLBACK INCOMPLETE" (31 runs on 2026-12-24 had to be cleaned by hand).
5. **Future dates.** A rename-required file in a year_month folder in the future (2027_03) was renamed with that date.

What the new build does:

- **All clients, no CSV.** bulkloader.conf now has `bulkScope=ALL` and `bulkAllMeans=every`; Test_BulkLoad_Clients.csv is
  not used any more (kept for reference).
- **Keeps going until done** (`bulkKeepPlanning=true`): when every planned file is done it plans again and loads what is new,
  until a plan finds nothing new; then it ends with its report. A file it already tried in this load is never retried in the
  same load (no loops).
- **Never waits forever** (`bulkPipelineWaitMinutes=60`): once nothing else can move, files waiting on a person are followed
  for up to 60 minutes without progress, then the load ends and lists them in the log ("WAITING : ..."). The pipeline finishes
  them by itself once someone acts; the next double-click follows them again.
- **Nothing left half-done**: a halted feed's staged-but-not-merged files are backed out to File Intake (pending again, with the
  reason); and the automatic recovery sweep (at start and every 15 minutes) backs out any BulkLoader run stranded for 24 hours
  with nothing merged and no open review ticket. On its first start it backs out the 122 stranded runs listed above.
- **Back-out fallback**: if SP_ROLLBACK_RUN fails on a table that does not exist and nothing of the run reached MDM, BulkLoader
  removes that run's rows from the client's landing/staging tables itself (every delete is limited to that one run) and the run
  is backed out cleanly.
- **No future dates**: a file whose business date would be after today - from a future year_month folder, or misread from its
  name (37 files today, dated 2028 to 2045) - goes to a person ("rename it with its real date in File Intake"); loaded, it would
  win every latest-date rule.

What still needs a person (BulkLoader lists them in the report; it never guesses):
files of clients that are not onboarded, feeds whose mapping is not confirmed or whose record-type catalog is not signed off,
open review tickets, and names with no business date.

Install: close the BulkLoader window, copy BulkLoader.exe, BulkLoader.pdb and bulkloader.conf from this folder to E:\BulkLoader
(the previous exe and conf are in previous_2026-12-26_d75bb731), then double-click BulkLoader.exe. It continues the current
load folder, backs out the stranded runs, plans again for every client and loads until nothing new is left.

To stop it safely at any time: create an empty file named STOP in its run folder (E:\BulkLoader\runs\<load folder>); a
double-click later continues from where it stopped.

### Build 467b8d74 (2026-12-26, later) - optional update

One reporting fix on top of 28674493: a file the pipeline quarantines before any step (an Excel workbook it cannot open,
EXCEL_CONVERT_FAILED) was listed "ROLLBACK INCOMPLETE" / stuck although nothing of it was written anywhere; it is now listed
for a person with its reason. Nothing else changed. Install it the next time the window is closed (no need to stop a running
load for it); 28674493 is kept in previous_2026-12-26_28674493.

### Build 4793bbcf (2026-12-27): stale review tickets no longer block a client

A client was left out ("not ready") for ANY open review ticket, even one whose run was long gone (rolled back or backed out,
the ticket never closed), already finished, or followed by later completed runs - none of which stops the pipeline. Now only
a ticket on a run that is still waiting (or a ticket with no run) holds the client back. On 2026-12-27 this frees 2,670 files
of DQ-clear clients (Collaborative Imaging Texas Radiology alone: 2,539, held by one orphan TRANSFORM ticket of 2026-12-15).

Install: create an empty STOP file in the current load folder (E:\BulkLoader\runs\<load folder>), wait for the window to say
Finished, copy BulkLoader.exe and BulkLoader.pdb from this folder to E:\BulkLoader, double-click. It continues where it stopped
and plans again at start, so the freed clients join at once. Previous build in previous_2026-12-27_467b8d74.

Still for a person (real pipeline gates, BulkLoader takes the files as soon as each is done): record-type catalogs not signed
off on multi-record enables (CommonSpirit CNTURADI / CNTURRI2, St Luke's Houston, TRI HEALTH TRIRTN, CHOMP CHPMUCRC, Carle CPGCNL,
Trinity EPIC, Pella), live review tickets (Guthrie ENABLE_RESOLUTION since 2026-10-04, Trinity EPIC, Pella), mappings not
confirmed (BANTIMS, NEXCARE, Trinity Waterbury, CMCNB).
