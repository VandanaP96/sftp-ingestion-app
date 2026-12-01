using System;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Windows' classic file APIs cap a path at MAX_PATH (260 characters) unless it is prefixed
    /// with the Win32 extended-length form - "\\?\" for a local drive path, "\\?\UNC\" for a UNC
    /// share path - which .NET Framework's File/Directory methods pass straight through to the
    /// underlying Win32 call, bypassing that limit (up to ~32,767 characters). A normalized client
    /// tree (system\client\enable\yyyy-MM\filename), combined with the atomic-copy ".partial_&lt;guid&gt;"
    /// suffix (see Scanner.CopyFileAtomically), routinely produces paths past 260 characters on a
    /// share with long client/file names - confirmed in production (2026-07-28): several copies
    /// failed with DirectoryNotFoundException/FileNotFoundException on paths measured at
    /// 259-288 characters, all on the temp/destination side.
    ///
    /// REQUIRES app.config's AppContextSwitchOverrides ("Switch.System.IO.UseLegacyPathHandling=false;
    /// Switch.System.IO.BlockLongPaths=false") to actually work - confirmed empirically (2026-07-28):
    /// on plain .NET Framework, the "\\?\" prefix ALONE is not enough. Without that switch, .NET's own
    /// legacy path validation (Path.LegacyNormalizePath) still rejects a path over 260 characters with
    /// PathTooLongException before the Win32 call is ever reached, even when prefixed. Whoever deploys
    /// this exe MUST ship ShareNormalizer.exe.config alongside it - the fix silently does nothing
    /// without it.
    ///
    /// Apply <see cref="ToLongPathSafe"/> immediately before any Win32 file I/O call (File.Copy,
    /// File.Move, File.Exists, File.Delete, File.OpenRead, Directory.CreateDirectory,
    /// Directory.Exists, Directory.EnumerateFiles/Directories, new FileInfo/DirectoryInfo, ...) -
    /// never store or compare the prefixed form itself: it must never reach a hash, an inventory
    /// row, a log line, or a database column - only the OS call needs it. Deliberately does NOT
    /// call Path.GetFullPath first - for an already-over-260-character input, GetFullPath performs
    /// its own legacy length check and throws PathTooLongException before this method would even
    /// get a chance to add the prefix that fixes that. Every path this is applied to in this
    /// codebase is already absolute and already built via Path.Combine from an absolute root, so
    /// plain string prefixing is safe without renormalizing.
    /// </summary>
    internal static class LongPath
    {
        private const string LocalPrefix = @"\\?\";
        private const string UncPrefix = @"\\?\UNC\";

        public static string ToLongPathSafe(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return path;
            }

            if (path.StartsWith(LocalPrefix, StringComparison.Ordinal))
            {
                return path;
            }

            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return UncPrefix + path.Substring(2);
            }

            return LocalPrefix + path;
        }

        /// <summary>
        /// The plain form of a path that came back from an enumeration of a prefixed folder - so the
        /// "\\?\" prefix never reaches a log line, a comparison or a database column (see above).
        /// </summary>
        public static string FromLongPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return path;
            }

            if (path.StartsWith(UncPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return @"\\" + path.Substring(UncPrefix.Length);
            }

            if (path.StartsWith(LocalPrefix, StringComparison.Ordinal))
            {
                return path.Substring(LocalPrefix.Length);
            }

            return path;
        }
    }
}
