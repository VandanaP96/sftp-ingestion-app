using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Archive and password helpers on the workbook (2026-12-15).
    /// </summary>
    internal sealed partial class FileListCatalog
    {
        // "####_YYYYMMDD######_CMREE_NPF.zip/ transactions.xls" - the part after the archive names
        // one file INSIDE the archive, and that file belongs to this row's enable.
        private static readonly Regex MemberRoutePattern =
            new Regex(@"^(?<archive>.+?\.(zip|gz|tgz))\s*[/\\]\s*(?<member>.+)$", RegexOptions.IgnoreCase);

        /// <summary>True when <paramref name="fileName"/> matches this FILE_LIST pattern text.</summary>
        public static bool PatternTextMatches(string patternText, string fileName)
        {
            try
            {
                Regex rx = BuildPatternRegex(patternText);
                return rx != null && rx.IsMatch(fileName ?? "");
            }
            catch { return false; }
        }

        internal sealed class MemberRoute
        {
            public string Enable;
            public string MemberPattern;
        }

        /// <summary>
        /// Rows of this client written as "archive/ member" whose archive part matches
        /// <paramref name="archiveName"/>: the named member goes to that row's enable.
        /// </summary>
        public List<MemberRoute> ArchiveMemberRoutes(string system, string client, string archiveName)
        {
            List<MemberRoute> routes = new List<MemberRoute>();
            if (string.IsNullOrEmpty(system) || !_bySystem.ContainsKey(system)) return routes;

            foreach (FileEntry e in GetEntriesForClient(new[] { client }, system))
            {
                if (string.IsNullOrWhiteSpace(e.FilePattern) || PatternMatcher.IsBlankOrNotApplicable(e.Enable)) continue;
                Match m = MemberRoutePattern.Match(e.FilePattern.Trim());
                if (!m.Success) continue;
                if (!PatternTextMatches(m.Groups["archive"].Value.Trim(), archiveName)) continue;
                routes.Add(new MemberRoute { Enable = e.Enable.Trim(), MemberPattern = m.Groups["member"].Value.Trim() });
            }
            return routes;
        }

        /// <summary>
        /// True when a file taken out of an archive confidently matches one of the client's own
        /// patterns (exact, or at least fileEnableMatchThresholdPercent). Client-scoped - unlike
        /// HasConfidentPatternMatch it needs no share path, so the minYear fallback and the sweep of
        /// archives already in the tree can use it too.
        /// </summary>
        public bool MemberMatchesClientPattern(string system, string client, string fileName)
        {
            if (string.IsNullOrEmpty(system) || !_bySystem.ContainsKey(system)) return false;
            List<FileEntry> entries = GetEntriesForClient(new[] { client }, system);
            return entries != null && entries.Count > 0 &&
                   PatternMatcher.HasConfidentMatch(entries, fileName, FileEnableMatchThresholdPercent);
        }

        /// <summary>True when any of the client's FILE_LIST patterns names an archive.</summary>
        public bool ClientHasArchivePattern(string system, string client, IList<string> archiveExtensions)
        {
            if (string.IsNullOrEmpty(system) || !_bySystem.ContainsKey(system)) return false;
            foreach (FileEntry e in GetEntriesForClient(new[] { client }, system))
            {
                string p = (e.FilePattern ?? "").ToLowerInvariant();
                if (archiveExtensions.Any(x => p.Contains(x + "/") || p.Contains(x + " /") || p.Contains(x + "\\") || Regex.IsMatch(p, Regex.Escape(x) + @"\s*$")))
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// What the normalizer took out of archives, and which files it decrypted (archive-members.txt).
    ///
    ///   M  system  client  enable  file name  length  sha  archive name  archive sha
    ///   U  sha of the decrypted file  sha of the encrypted original
    ///
    /// The reconcile and the placement check leave archive members alone (a member's name has nothing
    /// to do with the archive's FILE_LIST pattern, so judged on its own it would look misplaced), and
    /// the scan knows a decrypted copy in the tree is the same file as the encrypted one on the share.
    /// </summary>
    internal sealed class ArchiveMemberRegistry : IDisposable
    {
        public static ArchiveMemberRegistry Current;

        private readonly object _lock = new object();
        private readonly HashSet<string> _members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _memberShas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _plainToOriginal = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _originalsUnlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly AsyncFileAppender _appender;

        public string Path { get; private set; }
        public int MemberCount { get { lock (_lock) return _members.Count; } }

        private ArchiveMemberRegistry(string path, AsyncFileAppender appender)
        {
            Path = path;
            _appender = appender;
        }

        public static ArchiveMemberRegistry Open(string path, Logger log)
        {
            ArchiveMemberRegistry reg = null;

            try
            {
                string dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                List<string> lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();

                reg = new ArchiveMemberRegistry(path, new AsyncFileAppender(path, true));

                foreach (string line in lines)
                {
                    string[] f = line.Split('\t');
                    if (f.Length >= 7 && f[0] == "M")
                    {
                        long len;
                        long.TryParse(f[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out len);
                        reg._members.Add(MemberKey(f[1], f[2], f[4], len));
                        reg._memberShas.Add(f[6]);
                    }
                    else if (f.Length >= 3 && f[0] == "U")
                    {
                        reg.AddUnlocked(f[1], f[2]);
                    }
                }
            }
            catch (Exception ex)
            {
                log.Log("WARNING : archive-members registry could not be opened (" + path + ") : " + ex.Message
                        + " - extracted files are still placed, but the reconcile may judge them on their own names.");
                if (reg != null) reg.Dispose();
                return new ArchiveMemberRegistry(path, null);
            }

            log.Log("ARCHIVE REGISTRY : " + reg._members.Count + " extracted file(s), "
                    + reg._originalsUnlocked.Count + " decrypted file(s) recorded in " + path);
            return reg;
        }
        private static string MemberKey(string system, string client, string fileName, long length)
        {
            return (system ?? "").Trim() + "|" + (client ?? "").Trim() + "|" + (fileName ?? "").Trim() + "|" + length.ToString(CultureInfo.InvariantCulture);
        }

        private void AddUnlocked(string plainSha, string originalSha)
        {
            HashSet<string> set;
            if (!_plainToOriginal.TryGetValue(plainSha, out set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _plainToOriginal[plainSha] = set;
            }
            set.Add(originalSha);
            _originalsUnlocked.Add(originalSha);
        }

        private static string Clean(string s)
        {
            return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        public void RecordMember(string system, string client, string enable, string fileName, long length, string sha, string archiveName, string archiveSha)
        {
            lock (_lock)
            {
                bool isNew = _members.Add(MemberKey(system, client, fileName, length));
                _memberShas.Add(sha ?? "");
                if (!isNew || _appender == null) return;
            }
            _appender.WriteLine(string.Join("\t", "M", Clean(system), Clean(client), Clean(enable), Clean(fileName),
                length.ToString(CultureInfo.InvariantCulture), Clean(sha), Clean(archiveName), Clean(archiveSha)));
        }

        public void RecordUnlocked(string plainSha, string originalSha)
        {
            if (string.IsNullOrEmpty(plainSha) || string.IsNullOrEmpty(originalSha)) return;
            lock (_lock)
            {
                HashSet<string> set;
                if (_plainToOriginal.TryGetValue(plainSha, out set) && set.Contains(originalSha)) return;
                AddUnlocked(plainSha, originalSha);
                if (_appender == null) return;
            }
            _appender.WriteLine("U\t" + plainSha + "\t" + originalSha);
        }

        public bool IsMember(string system, string client, string fileName, long length)
        {
            lock (_lock) return _members.Count > 0 && _members.Contains(MemberKey(system, client, fileName, length));
        }

        public bool IsMemberSha(string sha)
        {
            lock (_lock) return !string.IsNullOrEmpty(sha) && _memberShas.Contains(sha);
        }

        public bool HasUnlockedFormOf(string originalSha)
        {
            lock (_lock) return !string.IsNullOrEmpty(originalSha) && _originalsUnlocked.Contains(originalSha);
        }

        public bool IsUnlockedFormOf(string plainSha, string originalSha)
        {
            lock (_lock)
            {
                HashSet<string> set;
                return plainSha != null && _plainToOriginal.TryGetValue(plainSha, out set) && set.Contains(originalSha ?? "");
            }
        }

        public void Dispose()
        {
            if (_appender != null) try { _appender.Dispose(); } catch { }
        }
    }

    /// <summary>Password removal for one file, shared by the scan and the tree sweep (2026-12-15).</summary>
    internal static class ContentUnlock
    {
        /// <summary>Files above this size are never read whole into memory for decryption.</summary>
        public const long MaxDecryptBytes = 512L * 1024 * 1024;

        public static bool LooksEncryptable(string path)
        {
            try
            {
                FileInfo fi = new FileInfo(LongPath.ToLongPathSafe(path));
                if (!fi.Exists || fi.Length < 512 || fi.Length > MaxDecryptBytes) return false;
                return CompoundFile.FileHasSignature(LongPath.ToLongPathSafe(path));
            }
            catch { return false; }
        }

        /// <summary>
        /// Decrypts <paramref name="sourcePath"/> into <paramref name="destPath"/> (atomically, keeping
        /// the source's Date Modified). Nothing is written unless the password is removed.
        /// </summary>
        public static UnlockStatus TryUnlockTo(string sourcePath, string destPath, IList<string> passwords, out string detail, out string plainSha, out long plainLength)
        {
            plainSha = null;
            plainLength = 0;
            detail = "";

            byte[] data;
            DateTime mtimeUtc;
            try
            {
                data = File.ReadAllBytes(LongPath.ToLongPathSafe(sourcePath));
                mtimeUtc = File.GetLastWriteTimeUtc(LongPath.ToLongPathSafe(sourcePath));
            }
            catch (Exception ex) { detail = ex.Message; return UnlockStatus.Failed; }

            byte[] plain;
            UnlockStatus st = OfficeDecryptor.TryDecrypt(data, passwords, out plain, out detail);
            if (st != UnlockStatus.Removed) return st;

            string dir = System.IO.Path.GetDirectoryName(destPath);
            string temp = System.IO.Path.Combine(dir, "." + System.IO.Path.GetFileName(destPath) + ".unlock_" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllBytes(LongPath.ToLongPathSafe(temp), plain);
                File.SetLastWriteTimeUtc(LongPath.ToLongPathSafe(temp), mtimeUtc);

                if (File.Exists(LongPath.ToLongPathSafe(destPath)))
                {
                    // In-place: replace keeps nothing of the old file except its name.
                    File.Delete(LongPath.ToLongPathSafe(destPath));
                }
                File.Move(LongPath.ToLongPathSafe(temp), LongPath.ToLongPathSafe(destPath));
            }
            catch (Exception ex)
            {
                try { if (File.Exists(LongPath.ToLongPathSafe(temp))) File.Delete(LongPath.ToLongPathSafe(temp)); } catch { }
                detail = "decrypted but could not be written: " + ex.Message;
                return UnlockStatus.Failed;
            }

            plainSha = Sha256(plain);
            plainLength = plain.LongLength;
            return UnlockStatus.Removed;
        }

        public static string Sha256(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(data);
                StringBuilder sb = new StringBuilder(64);
                foreach (byte b in h) sb.Append(b.ToString("X2"));
                return sb.ToString();
            }
        }
    }
}
