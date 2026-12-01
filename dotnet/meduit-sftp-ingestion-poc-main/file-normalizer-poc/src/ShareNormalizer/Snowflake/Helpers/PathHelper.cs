using System;
using System.IO;

using Meduit.ShareNormalizer;

namespace Meduit.ShareNormalizer.Snowflake.Helpers
{
    /// <summary>
    /// Helper methods for building folder paths used by the
    /// Snowflake ingestion process.
    /// </summary>
    internal static class PathHelper
    {
        /// <summary>
        /// Returns the relative path starting from the source system.
        ///
        /// Example:
        /// E:\Normalized\organized\MCD1\ClientA\2026-01\File1.txt
        ///
        /// becomes
        ///
        /// MCD1\ClientA\2026-01\File1.txt
        /// </summary>
        public static string GetRelativePath(
            string rootPath,
            string fullPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath))
                throw new ArgumentNullException("rootPath");

            if (string.IsNullOrWhiteSpace(fullPath))
                throw new ArgumentNullException("fullPath");

            if (!fullPath.StartsWith(
                    rootPath,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "File does not belong to configured root.");
            }

            string relative =
                fullPath.Substring(rootPath.Length);

            return relative.TrimStart(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
        }

        /// <summary>
        /// The path RELATIVE to whichever of this server's own folder trees it lives under -
        /// normalizedRoot, quarantineRoot, archiveRoot or archiveRejectRoot - or null when it is
        /// under none of them. Added 2026-10-15 (notes/enableless_issue.md).
        ///
        /// Why this exists: every service that turned a stored path back into
        /// System\Client\Enable\yyyy_MM did it by cutting a fixed number of characters off the
        /// front (Substring(root.Length)) or by a plain string-prefix match, assuming the path was
        /// under ONE particular root. Two real cases broke that assumption:
        ///
        ///   - A row registered by a DIFFERENT server (a dev exe pointed at the prod database):
        ///     CURRENT_PATH was \\Newbusiness.rmp.local\NewBusinessProcessing\Meduit_Normalized\...
        ///     and cutting E:\Meduit_Normalized\Normalized\organized's 40 characters off it produced
        ///     the Landing stage path SING/SING_MEDUIT_NORMALIZED/NORMALIZED/ORGANIZED/MCD2/... -
        ///     "SING" being the tail of "NewBusinessProces-sing".
        ///   - A prod row whose file had already been archived (CURRENT_PATH under archiveRoot) and
        ///     was re-approved: the same cut produced DRICKS LEGACY/..., PLEY DAILY (RCM20)/... .
        ///
        /// The match must land on a FOLDER BOUNDARY - production's archiveRoot is
        /// E:\Meduit_Normalized\Archive and its archiveRejectRoot E:\Meduit_Normalized\ArchiveReject,
        /// and a plain prefix test says the second is under the first. When roots are nested the
        /// LONGEST match wins.
        /// </summary>
        public static string RelativeToServerRoot(
            Config config,
            string path,
            out string matchedRoot)
        {
            matchedRoot = null;

            if (config == null || string.IsNullOrWhiteSpace(path))
                return null;

            string candidate = NormalizeForRootMatch(path);

            string best = null;

            foreach (string configured in new[]
                     {
                         config.NormalizedRoot,
                         config.QuarantineRoot,
                         config.ArchiveRoot,
                         config.ArchiveRejectRoot
                     })
            {
                if (string.IsNullOrWhiteSpace(configured))
                    continue;

                string root = NormalizeForRootMatch(configured);

                if (root.Length == 0)
                    continue;

                // The root folder itself counts (relative path ""), e.g. a file sitting directly in
                // quarantineRoot.
                bool under =
                    string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase) ||
                    (candidate.Length > root.Length + 1 &&
                     candidate.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase));

                if (under && (best == null || root.Length > best.Length))
                    best = root;
            }

            if (best == null)
                return null;

            matchedRoot = best;

            return candidate.Length == best.Length ? "" : candidate.Substring(best.Length + 1);
        }

        /// <summary>True when <paramref name="path"/> lies inside one of this server's own trees.</summary>
        public static bool IsUnderServerRoot(
            Config config,
            string path)
        {
            string ignored;

            return RelativeToServerRoot(config, path, out ignored) != null;
        }

        /// <summary>
        /// The message every service uses when it refuses to act on a row whose file lives outside
        /// this server's trees, so the log and ERROR_MESSAGE read the same everywhere.
        /// </summary>
        public static string ForeignPathMessage(
            string path)
        {
            return "'" + path + "' is not under this server's normalizedRoot, quarantineRoot, "
                   + "archiveRoot or archiveRejectRoot - the row was registered by a different server "
                   + "or configuration (e.g. a dev run pointed at this database), so this server will "
                   + "not stage, move or archive it.";
        }

        private static string NormalizeForRootMatch(
            string path)
        {
            string s = path.Trim().Replace('/', '\\');

            if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                s = @"\\" + s.Substring(8);
            else if (s.StartsWith(@"\\?\", StringComparison.Ordinal))
                s = s.Substring(4);

            return s.TrimEnd('\\');
        }

        /// <summary>
        /// Returns archive file path while preserving
        /// the folder hierarchy.
        /// </summary>
        public static string BuildArchivePath(
            string archiveRoot,
            string rootPath,
            string fullPath)
        {
            string relative =
                GetRelativePath(rootPath, fullPath);

            return Path.Combine(
                archiveRoot,
                relative);
        }

        /// <summary>
        /// Returns quarantine file path while preserving
        /// the folder hierarchy.
        /// </summary>
        public static string BuildQuarantinePath(
            string quarantineRoot,
            string rootPath,
            string fullPath)
        {
            string relative =
                GetRelativePath(rootPath, fullPath);

            return Path.Combine(
                quarantineRoot,
                relative);
        }

        /// <summary>
        /// Returns Snowflake stage path.
        ///
        /// Example:
        ///
        /// MCD1\ClientA\2026-01\File.txt
        ///
        /// becomes
        ///
        /// MCD1/ClientA/2026-01
        /// </summary>
        public static string BuildStageFolder(
            string rootPath,
            string fullPath)
        {
            string relative =
                GetRelativePath(rootPath, fullPath);

            string directory =
                Path.GetDirectoryName(relative);

            if (string.IsNullOrWhiteSpace(directory))
                return "";

            return directory.Replace("\\", "/");
        }

        /// <summary>
        /// Ensures the parent directory exists.
        /// </summary>
        public static void EnsureParentFolder(
            string filePath)
        {
            string folder =
                Path.GetDirectoryName(filePath);

            if (string.IsNullOrWhiteSpace(folder))
                return;

            string longFolder =
                LongPath.ToLongPathSafe(folder);

            if (!Directory.Exists(longFolder))
            {
                Directory.CreateDirectory(longFolder);
            }
        }

        /// <summary>
        /// Returns file extension without dot.
        /// </summary>
        public static string GetExtension(
            string fileName)
        {
            string extension =
                Path.GetExtension(fileName);

            if (string.IsNullOrWhiteSpace(extension))
                return "";

            return extension.TrimStart('.')
                            .ToUpperInvariant();
        }

        /// <summary>
        /// Returns filename only.
        /// </summary>
        public static string GetFileName(
            string path)
        {
            return Path.GetFileName(path);
        }

        /// <summary>
        /// Returns folder name.
        /// </summary>
        public static string GetFolderName(
            string path)
        {
            return new DirectoryInfo(path).Name;
        }

        /// <summary>
        /// Returns parent folder.
        /// </summary>
        public static string GetParentFolder(
            string path)
        {
            DirectoryInfo info =
                Directory.GetParent(path);

            return info == null
                ? ""
                : info.FullName;
        }

        /// <summary>
        /// Deletes the folder a file has just been moved OUT of, if that folder is now completely
        /// empty. Added 2026-09-03 (notes/Folder_Cleanup.md): archiving the last file out of a
        /// year-month folder used to leave the empty folder behind indefinitely.
        ///
        /// Deliberately narrow, in two ways:
        ///
        ///   - It removes ONLY that one folder, never cascading up to the enable or client folder.
        ///     Removing those is part of the one-time <see cref="EmptyFolderCleanup"/>, which knows
        ///     to check the quarantine tree before deciding; a routine archive move does not.
        ///
        ///   - It touches nothing in the database. The FILE_BATCH_FOLDER row must stay, because
        ///     FILE_BATCH_DETAIL rows still reference its FOLDER_ID and those rows are the audit
        ///     trail for files that really did ship. This was called out explicitly in the
        ///     requirement: "delete the physical folder also don't delete it in the table because it
        ///     will have details record under the folder id".
        ///
        /// Best-effort throughout - a failure here is cosmetic and must never fail an archive
        /// operation that has already succeeded.
        /// </summary>
        public static void DeleteFolderIfEmpty(string formerFilePath, Logger logger)
        {
            try
            {
                string folder = Path.GetDirectoryName(formerFilePath);

                if (string.IsNullOrWhiteSpace(folder))
                    return;

                string longFolder = LongPath.ToLongPathSafe(folder);

                if (!Directory.Exists(longFolder))
                    return;

                // Any entry at all - file or subfolder - and it stays.
                if (Directory.EnumerateFileSystemEntries(longFolder).GetEnumerator().MoveNext())
                    return;

                Directory.Delete(longFolder);

                if (logger != null)
                    logger.Log("Removed the now-empty folder '" + folder + "'.");
            }
            catch (Exception ex)
            {
                if (logger != null)
                {
                    logger.Log(
                        "Could not remove the now-empty folder for '" + formerFilePath
                        + "' : " + ex.Message);
                }
            }
        }
    }
}