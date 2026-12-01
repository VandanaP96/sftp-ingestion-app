using System;
using System.Collections.Generic;
using System.IO;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Fault-tolerance checkpoint for the folder walk (see <see cref="Scanner"/>). Plain-text,
    /// append-only file - one completed folder's full path per line, same style as the existing
    /// copied-hashes.txt - so it survives a crash/kill exactly like that file already does (each line
    /// is flushed to disk as soon as it's written).
    ///
    /// A folder is recorded once ALL of its own files (not descendants) have finished processing this
    /// run. On resume, a folder found in this set has its own file enumeration/hashing/copying skipped
    /// entirely; its subfolders are still walked, to reach anything not yet completed.
    ///
    /// The file is deleted once <c>Scanner.RunOnce()</c> completes normally - its presence at startup
    /// is the signal that a previous run did not finish (mirrors an SSIS package checkpoint).
    /// </summary>
    internal sealed class ScanCheckpoint
    {
        private readonly bool _enabled;
        private readonly string _path;
        private readonly HashSet<string> _completed;
        private readonly object _completedLock = new object();
        private AsyncFileAppender _appender;

        public ScanCheckpoint(string path, bool enabled)
        {
            _enabled = enabled;
            _path = path;
            _completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!_enabled)
            {
                return;
            }

            string folder =
                Path.GetDirectoryName(path);

            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
            }

            if (File.Exists(path))
            {
                foreach (string line in File.ReadAllLines(path))
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        _completed.Add(line.Trim());
                    }
                }
            }

            _appender =
                new AsyncFileAppender(path, true);
        }

        /// <summary>true when a checkpoint file with at least one completed folder existed at startup - i.e. this run is resuming a previously unfinished one.</summary>
        public bool IsResuming
        {
            get { return _completed.Count > 0; }
        }

        public int ResumedFolderCount
        {
            get { return _completed.Count; }
        }

        public bool IsFolderComplete(string fullFolderPath)
        {
            if (!_enabled)
            {
                return false;
            }

            lock (_completedLock)
            {
                return _completed.Contains(fullFolderPath);
            }
        }

        /// <summary>
        /// Records that every file directly inside <paramref name="fullFolderPath"/> has finished
        /// processing this run. Handed off to a background writer thread (see AsyncFileAppender) so
        /// a stalled write can never block a traversal worker - safe to call from many at once.
        /// </summary>
        public void MarkFolderComplete(string fullFolderPath)
        {
            if (!_enabled)
            {
                return;
            }

            _appender.WriteLine(fullFolderPath);

            lock (_completedLock)
            {
                _completed.Add(fullFolderPath);
            }
        }

        /// <summary>
        /// Call once the whole run (every configured source root) has completed normally - closes and
        /// deletes the checkpoint file so the next startup does not treat this run as unfinished.
        /// </summary>
        public void CompleteRun()
        {
            if (!_enabled)
            {
                return;
            }

            // Drain and close before deleting - the file must have no in-flight queued write or
            // open handle left when File.Delete below runs.
            _appender.Dispose();

            try
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }
            }
            catch
            {
                // Best-effort: a leftover checkpoint file just makes the NEXT run resume from it,
                // which is safe (only needlessly conservative), never incorrect.
            }
        }
    }
}
