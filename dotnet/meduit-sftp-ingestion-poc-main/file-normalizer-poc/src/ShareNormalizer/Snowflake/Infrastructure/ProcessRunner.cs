using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    /// <summary>
    /// Executes external processes (SnowCLI) and captures
    /// ExitCode, Standard Output, Standard Error and Duration.
    /// Thread-safe with configurable concurrent process limit.
    /// </summary>
    internal sealed class ProcessRunner
    {
        internal sealed class ProcessResult
        {
            public int ExitCode;

            public string StandardOutput;

            public string StandardError;

            public TimeSpan Duration;

            public bool Success
            {
                get
                {
                    return ExitCode == 0;
                }
            }
        }

        private readonly Logger _logger;

        private readonly int _timeoutSeconds;

        // Deliberately STATIC (process-wide, not per-instance): a new ProcessRunner is constructed
        // per-service (InventoryService, RenameService, StageUploadService each make their own), but
        // the concurrent-snow.exe-process cap (SnowCliThreads) needs to apply across ALL of them
        // combined, not once per service - otherwise three services each running SnowCliThreads
        // processes could launch 3x as many snow.exe instances as intended. Initialized once, from
        // whichever service constructs the first ProcessRunner; double-checked locking avoids a lock
        // on every call once it's set.
        private static SemaphoreSlim _processLimiter;

        private static readonly object _lock =
            new object();

        // One-time, process-wide serialization of the FIRST snow.exe invocation - added 2026-08-26
        // (see notes/Stage_Upload_Error.md). Both are STATIC for the same reason _processLimiter is:
        // the warm-up must happen once per PROCESS, not once per ProcessRunner instance.
        private static bool _snowCliWarmedUp;

        private static readonly object _warmUpLock =
            new object();

        public ProcessRunner(
            Config config,
            Logger logger)
        {
            _logger = logger;

            _timeoutSeconds =
                config.SnowCliTimeoutSeconds;

            if (_processLimiter == null)
            {
                lock (_lock)
                {
                    if (_processLimiter == null)
                    {
                        _processLimiter =
                            new SemaphoreSlim(
                                config.SnowCliThreads,
                                config.SnowCliThreads);
                    }
                }
            }
        }

        /// <summary>
        /// Runs the one-time, SERIALIZED first-touch of the snow CLI before any concurrent
        /// invocation is allowed to start - added 2026-08-26 (see notes/Stage_Upload_Error.md).
        ///
        /// The `snow` command ships as a PyApp-packaged binary that BOOTSTRAPS ITSELF on first use:
        /// it extracts/installs its embedded Python distribution into
        /// %LOCALAPPDATA%\pyapp\cache\..., guarded by a lock file, and creates
        /// %LOCALAPPDATA%\snowflake\logs. Both are one-time, first-run-only steps - and both are
        /// races when N processes start at once, which is exactly what this app does
        /// (SnowCliThreads concurrent stage uploads). On a machine where the CLI has already been
        /// used once the window doesn't exist, which is why this only ever showed up as a
        /// "new server" problem. Confirmed against the reported log, which contains both halves:
        ///
        ///   Error: unable to release lock file ...\pyapp\cache\locks\installation-snowflake-cli-...
        ///     Caused by: The segment is already unlocked. (os error 158)
        ///   [WinError 183] Cannot create a file when that file already exists:
        ///     'C:\Users\...\AppData\Local\snowflake\logs'
        ///
        /// Doing one plain `snow --version` under a lock collapses that race: by the time any real
        /// PUT runs, the install is extracted and the log directory exists, so every subsequent
        /// concurrent invocation takes the already-warm path. Deliberately best-effort - a failed
        /// warm-up is logged and does NOT throw, since the real command that follows will report a
        /// far more useful error than the probe would, and a probe failure must never be the reason
        /// an otherwise-healthy run stops.
        /// </summary>
        private void EnsureSnowCliWarmedUp(
            string executable)
        {
            if (_snowCliWarmedUp)
            {
                return;
            }

            lock (_warmUpLock)
            {
                if (_snowCliWarmedUp)
                {
                    return;
                }

                try
                {
                    // Pre-create the directory whose concurrent creation produced WinError 183.
                    // CreateDirectory is idempotent and does not race with itself the way the CLI's
                    // own exists-then-create sequence does.
                    string localAppData =
                        Environment.GetFolderPath(
                            Environment.SpecialFolder.LocalApplicationData);

                    if (!string.IsNullOrEmpty(localAppData))
                    {
                        System.IO.Directory.CreateDirectory(
                            System.IO.Path.Combine(localAppData, "snowflake", "logs"));
                    }
                }
                catch (Exception ex)
                {
                    _logger.Log(
                        "SNOWCLI WARMUP : could not pre-create %LOCALAPPDATA%\\snowflake\\logs : "
                        + ex.Message);
                }

                try
                {
                    _logger.Log(
                        "SNOWCLI WARMUP : first-run initialization (serialized) - "
                        + "extracting the CLI and creating its cache/log folders once before "
                        + "any parallel upload starts.");

                    // Generous, independent timeout: a genuinely cold PyApp bootstrap has to unpack
                    // an embedded Python distribution, which is far slower than any normal command.
                    //
                    // `stage --help`, not `--version` (2026-10-15): --version never initializes the
                    // CLI's own file logging, so it reported "CLI ready" while every real command was
                    // failing with "Unable to configure handler 'file'". `stage --help` goes through
                    // the same startup as `stage copy` - including creating the CLI's log folder,
                    // which also makes that one-time step happen here, serialized - and still prints
                    // only help text without connecting to Snowflake.
                    ProcessResult warm =
                        ExecuteCore(
                            executable,
                            "stage --help",
                            Math.Max(_timeoutSeconds, 600));

                    _logger.Log(
                        "SNOWCLI WARMUP : exit code " + warm.ExitCode
                        + " in " + (int)warm.Duration.TotalSeconds + "s"
                        + (warm.Success
                            ? " - CLI ready."
                            : " - probe did not succeed; continuing anyway (the real command will "
                              + "report the actual error) : "
                              + ((warm.StandardError ?? "") + " " + (warm.StandardOutput ?? "")).Trim()));
                }
                catch (Exception ex)
                {
                    _logger.Log(
                        "SNOWCLI WARMUP : probe failed (" + ex.Message
                        + ") - continuing anyway.");
                }

                _snowCliWarmedUp = true;
            }
        }

        /// <summary>
        /// Executes SnowCLI process.
        /// </summary>
        public ProcessResult Execute(
            string executable,
            string arguments)
        {
            // Deliberately BEFORE the concurrency limiter is acquired: the whole point is that the
            // very first invocation completes alone. Every other thread blocks on _warmUpLock here
            // rather than racing the same first-run bootstrap.
            EnsureSnowCliWarmedUp(executable);

            _processLimiter.Wait();

            try
            {
                return ExecuteCore(
                    executable,
                    arguments,
                    _timeoutSeconds);
            }
            finally
            {
                _processLimiter.Release();
            }
        }

        /// <summary>
        /// Launches one process and captures its output. Does NOT take the concurrency limiter -
        /// callers do (see <see cref="Execute"/>), so the one-time warm-up can run outside it.
        /// </summary>
        private ProcessResult ExecuteCore(
            string executable,
            string arguments,
            int timeoutSeconds)
        {
            Process process = null;

            try
            {
                ProcessResult result =
                    new ProcessResult();

                Stopwatch watch =
                    Stopwatch.StartNew();

                StringBuilder stdout =
                    new StringBuilder();

                StringBuilder stderr =
                    new StringBuilder();

                process =
                    new Process();

                process.StartInfo.FileName =
                    executable;

                process.StartInfo.Arguments =
                    arguments;

                process.StartInfo.CreateNoWindow =
                    true;

                process.StartInfo.UseShellExecute =
                    false;

                process.StartInfo.RedirectStandardOutput =
                    true;

                process.StartInfo.RedirectStandardError =
                    true;

                // Redirect (and immediately close) stdin - added 2026-08-26, see
                // notes/Stage_Upload_Error.md. Without this the child INHERITS this process's
                // console: a snow.exe that decides to prompt for anything (first-run consent, an
                // auth prompt, an overwrite confirmation) blocks forever on a console nobody is
                // watching on an unattended server run, holding a SnowCliThreads slot the whole
                // time. With stdin closed it gets EOF instead and fails fast with a real error,
                // which RetryPolicy can act on.
                process.StartInfo.RedirectStandardInput =
                    true;

                process.OutputDataReceived +=
                    (s, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data))
                        {
                            stdout.AppendLine(e.Data);
                        }
                    };

                process.ErrorDataReceived +=
                    (s, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data))
                        {
                            stderr.AppendLine(e.Data);
                        }
                    };

                _logger.Log(
    "SNOWCLI EXECUTE");

                process.Start();

                // Close the child's stdin immediately - it never has input to read, and an open
                // handle is what would let it sit waiting on a prompt (see RedirectStandardInput
                // above).
                try { process.StandardInput.Close(); }
                catch { /* best-effort: child may already have exited */ }

                process.BeginOutputReadLine();

                process.BeginErrorReadLine();

                bool exited =
                    timeoutSeconds <= 0
                        ? process.WaitForExit(Timeout.Infinite)
                        : process.WaitForExit(timeoutSeconds * 1000);

                if (!exited)
                {
                    // A hung snow.exe used to block here forever while still holding this call's
                    // _processLimiter slot - given enough hangs over a long-running process, that
                    // would eventually starve every future stage upload of a slot to run in. Kill it
                    // and fail this call instead; RetryPolicy handles the retry like any other PUT
                    // failure.
                    _logger.Log(
                        string.Format(
                            "SNOWCLI TIMEOUT after {0}s - killing process.",
                            timeoutSeconds));

                    try
                    {
                        process.Kill();
                        process.WaitForExit(5000);
                    }
                    catch
                    {
                        // Best-effort - process may have exited on its own between the timeout
                        // check and here.
                    }

                    throw new TimeoutException(
                        string.Format(
                            "SnowCLI process '{0}' did not exit within {1} second(s).",
                            executable,
                            timeoutSeconds));
                }

                watch.Stop();

                result.ExitCode =
                    process.ExitCode;

                result.StandardOutput =
                    stdout.ToString();

                result.StandardError =
                    stderr.ToString();

                result.Duration =
                    watch.Elapsed;

                if (result.Success)
                {
                    // Remove this success log.
                    // We'll log service summaries instead.
                }
                else
                {
                    _logger.Log(
                        string.Format(
                            "PROCESS     FAILED ({0})",
                            result.ExitCode));

                    if (!string.IsNullOrWhiteSpace(
                            result.StandardError))
                    {
                        _logger.Log(
                            result.StandardError);
                    }
                }

                return result;
            }
            finally
            {
                if (process != null)
                {
                    process.Dispose();
                }

                // NOTE: the concurrency permit is released by Execute(), which is what acquired it -
                // deliberately NOT here. Releasing in both places was a real regression introduced
                // when this method was split out of Execute on 2026-08-26 (notes/Stage_Upload_Error.md):
                // the original Release() stayed here while a second one was added to the new
                // wrapper, so every call released twice. SemaphoreSlim throws
                // "Adding the specified count to the semaphore would cause it to exceed its maximum
                // count" on the surplus release, and because that throw happens AFTER the PUT has
                // already succeeded, StageUploadService saw a successful upload as a failure: the
                // file landed in the stage, was never archived, and its row was marked
                // FILE_STATUS='FAILED'. It was worse still for the warm-up probe, which calls this
                // method WITHOUT taking a permit at all and so released one it never held.
            }
        }
    }
}