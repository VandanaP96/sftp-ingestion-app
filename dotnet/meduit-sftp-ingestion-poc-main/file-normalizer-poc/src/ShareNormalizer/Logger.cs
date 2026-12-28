using System;
using System.Globalization;
using System.IO;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Thread-safe logger. Writes to Console immediately and to ONE log file for the entire process
    /// lifetime (<c>normalize_ddMMyyyy.log</c>, named after the date the process STARTED, e.g.
    /// "normalize_04082026.log") inside <c>logFolder</c> - even if the run is still going when the
    /// calendar date changes underneath it, per notes/Date_Pattern_Fail_Issue_Auto_Close.md: a
    /// >12-hour run rolling over to a second file (with the FIRST file also mislabeled - see below)
    /// mid-run made it much harder to read one run's log as a single, continuous timeline. Prior to
    /// 2026-08-06 this rolled to a NEW file once <c>DateTime.Now.Date</c> moved past the file's own
    /// date - deliberately reverted per explicit request; a long-running process is now expected to
    /// accumulate one (potentially large) file for its whole run instead.
    ///
    /// <b>Now backed by the shared <see cref="AsyncFileAppender"/> (2026-08-17, see
    /// notes/Table_Insert_Missing.md) instead of its own hand-rolled queue/writer-thread pair.</b>
    /// This class used to duplicate that exact pattern independently, which meant it never received
    /// AsyncFileAppender's later watchdog-based hung-write protection (see that class's remarks) -
    /// Logger was still vulnerable to the original "one stuck synchronous write freezes everything"
    /// failure mode this whole design exists to prevent, it just hadn't been caught yet. Delegating
    /// to the shared class fixes that gap and means any future improvement to write handling only
    /// needs to happen in one place.
    ///
    /// This delegation is also what fixed a real, previously-misdiagnosed bug: AsyncFileAppender's
    /// own Dispose() used to give up waiting for the writer thread after a fixed 10 seconds,
    /// regardless of whether it actually finished - since the writer thread is a background thread,
    /// .NET kills it instantly the moment the process exits, silently dropping anything still queued.
    /// A run's own final summary/"Application completed successfully" lines are added to the queue
    /// LAST, so a busy run with a large final burst of log volume could lose exactly those lines
    /// while being otherwise completely successful - the console (written synchronously below, never
    /// queued) would show the whole thing, but the log file would look like it stopped mid-run. See
    /// AsyncFileAppender.Dispose() remarks for the fix (a generous, polled drain timeout instead of a
    /// single short one).
    /// </summary>
    internal sealed class Logger : IDisposable
    {
        public const string DefaultFilePrefix = "normalize";

        private const string DateFormat = "ddMMyyyy";

        private readonly string _logFolder;

        private readonly string _prefix;

        private readonly object _rolloverLock = new object();

        private AsyncFileAppender _appender;

        private DateTime _currentFileDate;

        // Explanation of a fallback, written as the first line of the log the run actually uses.
        private string _openNotice;

        /// <summary>
        /// The file this run is really logging to - normally the dated file in logFolder, or a
        /// fallback when that cannot be opened (see <see cref="OpenAppender"/>). Program logs it in
        /// the start banner so nobody has to guess where a run's log went.
        /// </summary>
        public string CurrentLogPath { get; private set; }

        /// <summary>
        /// True = lines go to the log file only, not the console (BulkLoader's per-file naming detail log, which
        /// would otherwise flood the console with one line per file). Default false: ShareNormalizer is unchanged.
        /// </summary>
        public bool FileOnly { get; set; }

        /// <summary>
        /// <paramref name="filePrefix"/> defaults to <see cref="DefaultFilePrefix"/> ("normalize",
        /// producing the original "normalize_ddMMyyyy.log") when null/blank - added 2026-08-22 (see
        /// notes/Config_Driven_Process.txt) so two ShareNormalizer.exe processes can run against the
        /// SAME outputRoot at the same time (e.g. one with runProcess=Inventory, another with
        /// runProcess=RenameAndStageUpload, run as two separate scheduled processes specifically so
        /// they don't have to wait for each other) without both trying to open/write the identical
        /// log file - confirmed this is exactly what was happening: two processes racing to hold an
        /// exclusive file handle on one "normalize_ddMMyyyy.log" throws. Each process now gets its
        /// own file (e.g. "normalize_inventory_ddMMyyyy.log" / "normalize_stage_upload_ddMMyyyy.log")
        /// via Config.LogFileName - see that field's remarks for the exact config key.
        /// </summary>
        public Logger(string logFolder, string filePrefix = null)
        {
            _logFolder = logFolder;

            _prefix =
                string.IsNullOrWhiteSpace(filePrefix)
                    ? DefaultFilePrefix
                    : filePrefix.Trim();

            _currentFileDate =
                DateTime.Now.Date;

            _appender =
                OpenAppender(_currentFileDate);
        }

        private string BuildPath(DateTime date)
        {
            return BuildPath(date, "");
        }

        private string BuildPath(DateTime date, string suffix)
        {
            return Path.Combine(
                _logFolder,
                _prefix
                    + "_"
                    + date.ToString(DateFormat, CultureInfo.InvariantCulture)
                    + suffix
                    + ".log");
        }

        /// <summary>
        /// Opens the day's log, or a fallback when it cannot be opened - added 2026-10-15
        /// (stage-upload process "runs in the console but never writes its log").
        ///
        /// The writer opens the file for exclusive writing, and a failure to open it used to be
        /// swallowed silently on the writer thread. Two real ways that happens: another copy of the
        /// same process is still running and holds today's file (a looping scheduled instance plus a
        /// manual run), or the account running the exe may not write to the file. Either way the run
        /// printed everything to the console and wrote nothing to disk, with no indication why.
        ///
        /// Now the file is probed here, on the calling thread. If it cannot be opened, the run logs
        /// to "&lt;prefix&gt;_&lt;date&gt;_pid&lt;n&gt;.log" in the same folder (or under %TEMP% if
        /// even that fails), a WARNING with the real reason goes to the console, and the same
        /// explanation is the first line of the file actually used.
        /// </summary>
        private AsyncFileAppender OpenAppender(DateTime date)
        {
            string preferred =
                BuildPath(date);

            string reason;

            string chosen = preferred;

            if (!CanAppend(preferred, out reason))
            {
                string suffix =
                    "_pid" + System.Diagnostics.Process.GetCurrentProcess().Id;

                string fallback =
                    BuildPath(date, suffix);

                string fallbackReason;

                if (!CanAppend(fallback, out fallbackReason))
                {
                    fallback =
                        Path.Combine(
                            Path.GetTempPath(),
                            "ShareNormalizer",
                            Path.GetFileName(fallback));
                }

                chosen = fallback;

                _openNotice =
                    "WARNING : the log file '" + preferred + "' could not be opened (" + reason
                    + "). This run logs to '" + chosen + "' instead. Usual causes: another copy of "
                    + "this exe with the same runProcess/logFileName is still running and holds the "
                    + "file, or this Windows account (" + Environment.UserDomainName + "\\"
                    + Environment.UserName + ") may not write to it.";

                Console.Error.WriteLine(_openNotice);
            }

            CurrentLogPath = chosen;

            AsyncFileAppender appender =
                new AsyncFileAppender(chosen, true, ReportLogWriteFailure);

            if (_openNotice != null)
            {
                appender.WriteLine(Stamp(_openNotice));
                _openNotice = null;
            }

            return appender;
        }

        private static bool CanAppend(string path, out string reason)
        {
            try
            {
                string folder =
                    Path.GetDirectoryName(path);

                if (!string.IsNullOrWhiteSpace(folder))
                {
                    Directory.CreateDirectory(LongPath.ToLongPathSafe(folder));
                }

                // Same access and sharing the real writer uses (StreamWriter append = write access,
                // others may only read), so this fails exactly when the real open would.
                using (new FileStream(
                           LongPath.ToLongPathSafe(path),
                           FileMode.Append,
                           FileAccess.Write,
                           FileShare.Read))
                {
                }

                reason = null;
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        private static void ReportLogWriteFailure(string message)
        {
            Console.Error.WriteLine(Stamp("WARNING : LOG FILE WRITE FAILED - " + message));
        }

        private static string Stamp(string msg)
        {
            return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                   + "  " + msg;
        }

        /// <summary>
        /// Formats the line, writes it to Console immediately (never blocked by file/network I/O),
        /// and hands it to the shared background writer.
        /// </summary>
        public void Log(string msg)
        {
            string line =
                DateTime.Now.ToString(
                    "yyyy-MM-dd HH:mm:ss",
                    CultureInfo.InvariantCulture)
                + "  "
                + msg;

            if (!FileOnly)
            {
                Console.WriteLine(line);
            }

            // Local copy so a concurrent RolloverIfDateChanged() swap can't hand this call a
            // half-updated field - worst case this line lands in the file that was current at the
            // moment Log() was called, the same "might land just before/after a boundary" tolerance
            // every other write in this class already accepts.
            AsyncFileAppender appender =
                _appender;

            appender.WriteLine(line);
        }

        /// <summary>
        /// Rolls over to a fresh log file named for TODAY if the calendar date has moved on since
        /// the current file was opened - added 2026-08-23 (see notes/Fuzzy_Match_Enhance.md) for
        /// loopSeconds: a single Logger instance lives for the WHOLE process (constructed once in
        /// Program.Main, held by reference by Scanner/WorkflowService/every sub-service they
        /// construct), so a multi-day loopSeconds run kept writing into the file named after the day
        /// the PROCESS first started, even long after that date had passed and a fresh pass had
        /// started days later.
        ///
        /// Deliberately NOT a per-line/mid-pass check - that was the pre-2026-08-06 behavior and was
        /// explicitly reverted (see class remarks above): a single long-running PASS must stay in one
        /// continuous file even if it happens to cross midnight while still executing, since a
        /// >12-hour run rolling over mid-pass made the log much harder to read as one timeline.
        /// Program.Main calls this ONLY at the loopSeconds boundary between iterations - after one
        /// full pass has already finished and the configured pause has elapsed, immediately before
        /// the next pass starts fresh - which is exactly the "kind of fresh start" moment requested:
        /// if the date has changed by then, the NEXT pass gets its own file; a pass already in
        /// progress is never interrupted.
        ///
        /// Swaps the underlying AsyncFileAppender in place rather than replacing the Logger instance
        /// itself - Scanner/WorkflowService and everything they constructed hold a reference to THIS
        /// Logger object for the whole process lifetime, so they automatically start writing to the
        /// new file with no changes needed on their side; there would be no way to redirect them if a
        /// brand new Logger object were created instead.
        /// </summary>
        public void RolloverIfDateChanged()
        {
            DateTime today =
                DateTime.Now.Date;

            if (today == _currentFileDate)
            {
                return;
            }

            lock (_rolloverLock)
            {
                if (today == _currentFileDate)
                {
                    return;
                }

                AsyncFileAppender oldAppender =
                    _appender;

                DateTime oldDate =
                    _currentFileDate;

                AsyncFileAppender newAppender =
                    OpenAppender(today);

                _appender = newAppender;
                _currentFileDate = today;

                // Marker line in the OLD file so it doesn't just silently stop with no explanation,
                // written directly via the old appender since Log() would now go to the new one.
                oldAppender.WriteLine(
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + "  Log continues in " + Path.GetFileName(CurrentLogPath)
                    + " (new day, loopSeconds fresh-start boundary).");

                try { oldAppender.Dispose(); } catch { /* best-effort */ }

                Log(
                    "Log file rolled over from " + Path.GetFileName(BuildPath(oldDate))
                    + " at the loopSeconds fresh-start boundary (new day).");
            }
        }

        /// <summary>
        /// Signals the writer to drain and stop, then waits for it to finish flushing before
        /// returning - see class remarks and AsyncFileAppender.Dispose() for why this must not give
        /// up early. Safe to call more than once.
        /// </summary>
        public void Dispose()
        {
            _appender.Dispose();
        }
    }
}
