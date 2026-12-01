using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Appends lines to one text file via a single dedicated background thread, so a stalled write
    /// (e.g. to a UNC path during a share hiccup) never blocks the calling thread - only the
    /// in-memory queue backs up. Shared by every "one open StreamWriter, AutoFlush=true, written
    /// under a lock" writer in this codebase (checkpoint/cache files, inventory.csv,
    /// copied-hashes.txt) - see Logger.cs's remarks and notes/Process_Freeze.md for the incident
    /// this pattern fixes: a single stuck synchronous write, while holding a lock every caller
    /// needs, froze the entire process, not just the file being written.
    ///
    /// Every caller of this class already tolerates "a just-finished unit of work's bookkeeping line
    /// might not have made it to disk yet if the process is killed right now" - that was already
    /// true before (a crash before the synchronous write call looked identical), and each of these
    /// files' own worst case for a stale/missing entry is documented as "harmlessly redundant
    /// reprocessing", never incorrect data. Moving the actual write off the caller's thread does not
    /// change that contract, it only widens the window slightly.
    ///
    /// <b>The write itself is bounded by a timeout, enforced by a DEDICATED WATCHDOG THREAD, not
    /// Task.Run (2026-08-15, see notes/Table_Insert_Missing.md - superseding a 2026-08-13 attempt
    /// that used Task.Run per write).</b> The first attempt at this timeout wrapped every single
    /// write in `Task.Run(...).Wait(timeout)` - that queues onto the SHARED .NET ThreadPool, which
    /// this codebase already puts under heavy, sustained pressure elsewhere (Scanner's own traversal
    /// workers are ALSO Task.Run-based - see Scanner.cs's WalkSource - plus Parallel.ForEach used
    /// pervasively for file/folder parallelism throughout Scanner and Inventory). Confirmed against a
    /// real run: with scannerTraversalThreads raised to 32, the process froze within ~2 MINUTES of
    /// starting (down from multi-hour hangs before that Task.Run change existed) - the ThreadPool's
    /// throttled thread-injection rate under sustained contention meant a queued write-task could
    /// sit waiting for a free pool thread indefinitely while long-running traversal Task.Run workers
    /// held the pool saturated, so the writer thread's `Task.Wait()` call blocked just as completely
    /// as the ORIGINAL unbounded-write bug this class was built to fix - just reached in minutes
    /// instead of hours, and made WORSE by raising thread counts rather than better. A per-line
    /// Task.Run was fixing a rare-hang problem by creating a common-contention problem.
    ///
    /// The fix: the actual `StreamWriter.WriteLine()` call is now a PLAIN, direct, synchronous call
    /// on this class's own dedicated `_writerThread` (never the shared pool) - the common, fast-path
    /// case has zero ThreadPool involvement, exactly like this class's original (pre-2026-08-13)
    /// design. Timeout protection against a genuinely hung write comes from a SEPARATE dedicated
    /// `_watchdogThread` (also never the shared pool - a fixed, small number of these exist, one per
    /// AsyncFileAppender instance, so there is no equivalent contention risk) that polls roughly once
    /// a second and, if the writer thread has been inside a single write operation for longer than
    /// WriteTimeoutMilliseconds, force-disposes the stuck StreamWriter handle out from under it -
    /// unblocking/faulting the writer thread's blocked call, which its own catch block already
    /// treats as an ordinary write failure (drop the batch, reopen a fresh handle, keep going),
    /// mirroring how ProcessRunner kills a hung snow.exe rather than waiting on it forever.
    ///
    /// <b>Writes are now BATCHED, one flush per batch instead of one flush per line
    /// (2026-08-18, see notes/Missing_Run.md).</b> `AutoFlush=true` (the design up to this point)
    /// meant every single WriteLine() forced its own separate network round-trip to the UNC log
    /// path - fine for occasional lines, but under this app's real sustained load (30+ scanner
    /// traversal threads all logging concurrently) that made the writer thread's THROUGHPUT, not any
    /// single hang, the actual bottleneck: confirmed against a real production run where the log
    /// file lost an entire multi-thousand-line final section (Discovery through
    /// "Application completed successfully") that the console genuinely printed in full - not a
    /// shutdown-timing issue (the 2026-08-17 Dispose() fix directly above was necessary but not
    /// sufficient here), a case where the writer thread could structurally never catch up to a
    /// sustained producer rate exceeding one-network-round-trip-per-line. `WriterLoop` now drains up
    /// to `MaxBatchSize` queued lines at once (whatever's immediately available, non-blocking after
    /// the first) and writes/flushes them as ONE batch - under heavy sustained load this cuts network
    /// round-trips by up to a factor of `MaxBatchSize`, which is the actual fix for a throughput
    /// problem that no amount of extending timeouts could have solved. `AutoFlush` is now `false`;
    /// each batch is explicitly flushed once, and the watchdog now times the whole batch operation
    /// rather than a single line - a batch failing/hanging is treated exactly like a single line did
    /// before, at the cost of retrying up to `MaxBatchSize` lines instead of one (still far better
    /// than the multi-thousand-line loss this fixes).
    /// </summary>
    internal sealed class AsyncFileAppender : IDisposable
    {
        // Generous last-resort backpressure bound - only engages if the underlying write has been
        // stuck for roughly this many lines' worth of a run, not for a transient hiccup. WriteLine()
        // only blocks the caller once this many lines are backlogged.
        private const int QueueCapacity = 200000;

        // How long a single WriteLine() to disk is allowed to take before the watchdog thread treats
        // it as hung - generous (a real network write finishes in milliseconds even on a slow
        // share), so this only ever engages during a genuine dead-connection hang, not a normal slow
        // write.
        private const int WriteTimeoutMilliseconds = 30000;

        private const int WatchdogPollMilliseconds = 1000;

        // How many queued lines a single batch write will drain at once, when that many are
        // immediately available - see class remarks. Large enough to meaningfully cut network
        // round-trips under heavy sustained load; bounded so a stuck/failed batch never risks more
        // than this many lines, and so the watchdog's per-batch timing stays meaningful.
        private const int MaxBatchSize = 2000;

        // How often a persistent write failure is reported again through the failure callback -
        // the first failure is always reported at once (2026-10-15, see Logger remarks).
        private static readonly TimeSpan FailureReportInterval = TimeSpan.FromMinutes(5);

        private readonly string _path;
        private readonly bool _append;

        // Optional: told when lines could NOT be written (open or write failed twice). Before
        // 2026-10-15 a failure here was silent by design ("logging must never abort the run"), which
        // is right for the run but meant a log file that could not be opened - locked by another
        // instance, no write permission - produced a run that printed to the console and wrote
        // nothing, with no clue why. Never throws back into the writer thread.
        private readonly Action<string> _onWriteFailure;
        private DateTime _lastFailureReportUtc = DateTime.MinValue;
        private string _lastError;

        private readonly BlockingCollection<string> _queue =
            new BlockingCollection<string>(QueueCapacity);

        private readonly Thread _writerThread;
        private readonly Thread _watchdogThread;

        private volatile bool _disposed;

        // Ticks (UTC) at which the CURRENT WriteLine() call started, or 0 when no write is in
        // progress - written only by _writerThread, read only by _watchdogThread, both via
        // Interlocked so the watchdog always sees an up-to-date value instead of a torn/stale one.
        private long _writeStartedAtTicks;

        // Written by _writerThread; read (not written) by _watchdogThread purely to decide whether
        // to force-dispose it - volatile so the watchdog thread never sees a stale reference.
        private volatile StreamWriter _writer;

        public AsyncFileAppender(string path, bool append)
            : this(path, append, null)
        {
        }

        public AsyncFileAppender(string path, bool append, Action<string> onWriteFailure)
        {
            _path = path;
            _append = append;
            _onWriteFailure = onWriteFailure;

            _writerThread =
                new Thread(WriterLoop);

            _writerThread.IsBackground = true;
            _writerThread.Name = "AsyncFileAppender:" + Path.GetFileName(path);
            _writerThread.Start();

            _watchdogThread =
                new Thread(WatchdogLoop);

            _watchdogThread.IsBackground = true;
            _watchdogThread.Name = "AsyncFileAppenderWatchdog:" + Path.GetFileName(path);
            _watchdogThread.Start();
        }

        /// <summary>
        /// Enqueues a line to be appended, in order, by the background thread. Near-instant in the
        /// overwhelming common case; only blocks if QueueCapacity lines are already backlogged (see
        /// class remarks).
        /// </summary>
        public void WriteLine(string line)
        {
            try
            {
                _queue.Add(line);
            }
            catch (InvalidOperationException)
            {
                // Add() called after CompleteAdding() (Dispose already in progress) - drop the
                // line, same "logging must never abort the run" philosophy as the write-failure
                // handling below.
            }
        }

        private StreamWriter OpenWriter()
        {
            string folder =
                Path.GetDirectoryName(_path);

            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(LongPath.ToLongPathSafe(folder));
            }

            StreamWriter w =
                new StreamWriter(
                    LongPath.ToLongPathSafe(_path),
                    _append,
                    new UTF8Encoding(false));

            // Manually flushed once per BATCH instead - see class remarks for why AutoFlush=true
            // (one network round-trip per line) was the actual throughput bottleneck this fixes.
            w.AutoFlush = false;

            return w;
        }

        private void WriterLoop()
        {
            List<string> batch = new List<string>(MaxBatchSize);

            string line;
            while (_queue.TryTake(out line, Timeout.Infinite))
            {
                batch.Clear();
                batch.Add(line);

                // Drain whatever else is immediately available too (non-blocking), up to
                // MaxBatchSize, so a backlog gets written as ONE batch instead of one flush per line.
                string more;
                while (batch.Count < MaxBatchSize && _queue.TryTake(out more))
                {
                    batch.Add(more);
                }

                if (TryWriteBatch(batch))
                {
                    continue;
                }

                // First attempt failed OR was force-unblocked by the watchdog (TryWriteBatch already
                // disposed/nulled _writer in either case) - one reopen-and-retry attempt (transient
                // share hiccup), same as before this fix. If this also fails/hangs, drop the batch on
                // the floor rather than let the write take down the run. A line that DID physically
                // reach the share before the failure (StreamWriter's own internal buffer can flush
                // partway through a batch even before this batch's own explicit Flush()) may be
                // written twice on retry - an occasional duplicate log line is a far smaller problem
                // than the multi-thousand-line loss this class exists to prevent.
                if (!TryWriteBatch(batch))
                {
                    ReportWriteFailure(batch.Count);
                }
            }

            // _queue.TryTake returning false above means IsAddingCompleted && the queue is empty -
            // nothing more will ever arrive.
            if (_writer != null)
            {
                try { _writer.Flush(); } catch { }
                try { _writer.Dispose(); } catch { }
                _writer = null;
            }
        }

        /// <summary>
        /// Writes and flushes one batch as a PLAIN direct call - no Task.Run, no ThreadPool
        /// involvement (see class remarks for why that matters). Returns false on any failure, having
        /// already disposed/nulled _writer so the next attempt opens a fresh handle. If the call
        /// throws because the watchdog thread force-disposed this exact handle out from under it
        /// mid-write, that lands here too, indistinguishable from any other write failure - same
        /// fallback either way.
        /// </summary>
        private bool TryWriteBatch(List<string> lines)
        {
            try
            {
                if (_writer == null)
                {
                    _writer = OpenWriter();
                }

                StreamWriter writer = _writer;

                Interlocked.Exchange(ref _writeStartedAtTicks, DateTime.UtcNow.Ticks);
                try
                {
                    for (int i = 0; i < lines.Count; i++)
                    {
                        writer.WriteLine(lines[i]);
                    }

                    writer.Flush();
                }
                finally
                {
                    Interlocked.Exchange(ref _writeStartedAtTicks, 0);
                }

                return true;
            }
            catch (Exception ex)
            {
                _lastError = ex.GetType().Name + ": " + ex.Message;

                Interlocked.Exchange(ref _writeStartedAtTicks, 0);

                try
                {
                    if (_writer != null)
                    {
                        _writer.Dispose();
                    }
                }
                catch { /* already broken - nothing more to do */ }

                _writer = null;
                return false;
            }
        }

        /// <summary>
        /// Tells the owner (once, then at most every FailureReportInterval) that lines were dropped.
        /// Runs on the writer thread; anything the callback throws is swallowed.
        /// </summary>
        private void ReportWriteFailure(int droppedLines)
        {
            if (_onWriteFailure == null)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;

            if (now - _lastFailureReportUtc < FailureReportInterval)
            {
                return;
            }

            _lastFailureReportUtc = now;

            try
            {
                _onWriteFailure(
                    droppedLines + " line(s) could not be written to '" + _path + "' - "
                    + (_lastError ?? "unknown error"));
            }
            catch
            {
                // never let reporting take down the writer thread
            }
        }

        /// <summary>
        /// Runs on its OWN dedicated thread - never the shared .NET ThreadPool - specifically so it
        /// can never itself be starved by the same Task.Run/Parallel.ForEach-heavy scanning workload
        /// it exists to protect against (see class remarks). Polls roughly once a second; if the
        /// writer thread has been inside a single WriteLine() call longer than
        /// WriteTimeoutMilliseconds, force-disposes the stuck handle to unblock it.
        /// </summary>
        private void WatchdogLoop()
        {
            while (!_disposed)
            {
                Thread.Sleep(WatchdogPollMilliseconds);

                long startedAtTicks =
                    Interlocked.Read(ref _writeStartedAtTicks);

                if (startedAtTicks == 0)
                {
                    continue;
                }

                double elapsedMs =
                    (DateTime.UtcNow.Ticks - startedAtTicks) / (double)TimeSpan.TicksPerMillisecond;

                if (elapsedMs < WriteTimeoutMilliseconds)
                {
                    continue;
                }

                StreamWriter stuck = _writer;

                if (stuck != null)
                {
                    try { stuck.Dispose(); } catch { }
                }
            }
        }

        // How long Dispose() is willing to wait, TOTAL, for a healthy writer thread to drain
        // whatever backlog exists at shutdown time before giving up - see Dispose() remarks for why
        // this must be generous, not a quick fixed timeout.
        private const int ShutdownDrainTimeoutMilliseconds = 5 * 60 * 1000;

        /// <summary>
        /// Signals the writer thread to drain and stop, then waits for it to finish flushing and
        /// close the file before returning. Safe to call more than once.
        ///
        /// <b>Polls in short increments up to a generous overall deadline, rather than one fixed
        /// short Join() (2026-08-17, see notes/Table_Insert_Missing.md - this was THE actual
        /// explanation for a whole sequence of "the process closed mid-run" reports that turned out
        /// to be nothing of the sort).</b> The previous version called `_writerThread.Join(10s)` and
        /// returned regardless of whether that succeeded. `_writerThread` is a background thread
        /// (`IsBackground = true`), which .NET terminates INSTANTLY the moment the process's
        /// foreground work finishes - Join() timing out does not mean the thread stops, it means
        /// Dispose() stopped WAITING for it while it was still mid-drain, and everything still queued
        /// - on Logger specifically, that includes the run's own final summary counts and
        /// "Application completed successfully" line, since those are added to the queue LAST and
        /// therefore drained LAST - was silently lost the instant the process actually exited right
        /// after. On a run whose final moments produce a large burst of log volume (e.g. a big batch
        /// of Inventory registrations finishing up), 10 seconds is nowhere near enough for the writer
        /// thread to catch up even though nothing is actually wrong - the console (written
        /// synchronously, never queued) shows the complete, successful run; only the FILE's account
        /// of it was cut short. This is what made several genuinely-successful runs look identical to
        /// a mid-run crash from the log alone. Now polls the writer thread's exit in short increments
        /// up to ShutdownDrainTimeoutMilliseconds (5 minutes - comfortably more than enough to drain
        /// even a QueueCapacity-sized backlog at realistic write speeds) instead of giving up after a
        /// single short wait; a write that's genuinely hung (not just backlogged) is still bounded by
        /// the watchdog thread's own WriteTimeoutMilliseconds as before, so this can't hang shutdown
        /// forever either - it only waits as long as the writer thread is actually making progress.
        /// </summary>
        /// <summary>
        /// Waits (up to <see cref="ShutdownDrainTimeoutMilliseconds"/>) for everything queued so far
        /// to reach disk, WITHOUT closing the appender - so the instance stays usable afterwards.
        /// Added 2026-09-03 for the writers that outlive a single pass: with loopSeconds set,
        /// Scanner is constructed once and RunOnce() is called repeatedly, so those writers cannot
        /// simply be disposed at the end of a pass, yet their tail still needs to be on disk before
        /// the pass is declared finished.
        ///
        /// This matters most for the bookkeeping files whose whole purpose is to be read by the NEXT
        /// run (copied-hashes.txt, normalized-sources.txt): a lost tail there means files being
        /// re-processed that were already handled. Bounded like Dispose(), and a genuinely hung
        /// write is still capped by the watchdog, so this can never block a run indefinitely.
        /// </summary>
        public void Flush()
        {
            DateTime deadline =
                DateTime.UtcNow.AddMilliseconds(ShutdownDrainTimeoutMilliseconds);

            while (DateTime.UtcNow < deadline)
            {
                if (_queue.Count == 0)
                {
                    // One more short pause so the line the writer thread is mid-write on lands too:
                    // an empty queue means every line has been TAKEN, not necessarily flushed.
                    Thread.Sleep(50);

                    if (_queue.Count == 0)
                        return;
                }

                Thread.Sleep(100);
            }
        }

        public void Dispose()
        {
            if (!_queue.IsAddingCompleted)
            {
                _queue.CompleteAdding();
            }

            DateTime deadline =
                DateTime.UtcNow.AddMilliseconds(ShutdownDrainTimeoutMilliseconds);

            while (DateTime.UtcNow < deadline)
            {
                if (_writerThread.Join(TimeSpan.FromMilliseconds(200)))
                {
                    break;
                }
            }

            _disposed = true;

            _watchdogThread.Join(
                TimeSpan.FromSeconds(5));
        }
    }
}
