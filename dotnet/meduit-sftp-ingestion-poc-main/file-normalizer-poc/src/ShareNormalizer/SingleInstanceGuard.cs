using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Stops a second copy of the SAME pipeline process from running at the same time - added
    /// 2026-10-15 (stage-upload process "runs in the console but writes no log and uploads nothing").
    ///
    /// "The same process" means the same runProcess writing the same log (logFolder + logFileName).
    /// That is exactly the pair that conflicts:
    ///   - the log: the first copy holds today's log file open, so the second could not write it
    ///     (Logger now falls back to a per-process file, but the run is still a duplicate);
    ///   - the work: two RenameAndStageUpload copies select the same APPROVED rows and PUT the same
    ///     files twice; two Inventory copies fight over the same cache files.
    /// A scheduled task in loop mode plus a manual run of the same exe is the usual way this happens.
    ///
    /// The Inventory and RenameAndStageUpload processes have different runProcess/logFileName, so
    /// they are separate identities and still run side by side, as designed. The one-shot utility
    /// modes (--run-sql, --verify-placement, placementMode=Cleanup) are not guarded - Program checks
    /// this only on the normal pipeline path.
    ///
    /// A machine-wide named mutex: released by Windows when the owning process exits OR dies, so a
    /// crashed run never blocks the next one (an abandoned mutex is simply taken over).
    /// </summary>
    internal sealed class SingleInstanceGuard : IDisposable
    {
        private Mutex _mutex;
        private bool _owned;

        private SingleInstanceGuard()
        {
        }

        public bool Acquired
        {
            get { return _owned; }
        }

        /// <summary>Human-readable description of what is already running, when not acquired.</summary>
        public string Conflict { get; private set; }

        public static SingleInstanceGuard Acquire(
            Config cfg,
            string logFolder)
        {
            SingleInstanceGuard guard = new SingleInstanceGuard();

            string identity =
                (cfg.RunProcess ?? "").Trim().ToUpperInvariant() + "|"
                + System.IO.Path.GetFullPath(logFolder).TrimEnd('\\').ToUpperInvariant() + "|"
                + (string.IsNullOrWhiteSpace(cfg.LogFileName) ? Logger.DefaultFilePrefix : cfg.LogFileName.Trim())
                    .ToUpperInvariant();

            string name =
                @"Global\Meduit.ShareNormalizer." + Hash(identity);

            try
            {
                bool createdNew;

                guard._mutex = new Mutex(false, name, out createdNew);

                try
                {
                    guard._owned = guard._mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    // The previous owner died without releasing it - ours now.
                    guard._owned = true;
                }
            }
            catch (UnauthorizedAccessException)
            {
                // The mutex exists but was created by a process running under another Windows
                // account - i.e. that account's copy is running right now.
                guard._owned = false;
            }

            if (!guard._owned)
            {
                guard.Conflict =
                    "runProcess=" + cfg.RunProcess + ", log '" + identity.Split('|')[2].ToLowerInvariant()
                    + "' in '" + logFolder + "'" + DescribeOtherProcesses();
            }

            return guard;
        }

        /// <summary>Other processes running the same exe file name, for the message only.</summary>
        private static string DescribeOtherProcesses()
        {
            try
            {
                Process self = Process.GetCurrentProcess();

                List<string> others = new List<string>();

                foreach (Process p in Process.GetProcessesByName(self.ProcessName))
                {
                    if (p.Id == self.Id)
                        continue;

                    string started = "";

                    try
                    {
                        started = ", started " + p.StartTime.ToString("yyyy-MM-dd HH:mm:ss");
                    }
                    catch
                    {
                        // another account's process - start time not readable
                    }

                    others.Add("PID " + p.Id + started);
                }

                return others.Count == 0
                    ? " (held by a process under another exe name or Windows account)"
                    : " (" + self.ProcessName + ".exe: " + string.Join("; ", others) + ")";
            }
            catch
            {
                return "";
            }
        }

        private static string Hash(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));

                StringBuilder sb = new StringBuilder();

                for (int i = 0; i < 12; i++)
                    sb.Append(bytes[i].ToString("x2"));

                return sb.ToString();
            }
        }

        public void Dispose()
        {
            if (_mutex == null)
                return;

            if (_owned)
            {
                try { _mutex.ReleaseMutex(); } catch { /* not owned by this thread any more */ }
                _owned = false;
            }

            _mutex.Dispose();
            _mutex = null;
        }
    }
}
