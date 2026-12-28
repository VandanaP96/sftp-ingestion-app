using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Password removal for files ALREADY in the normalized tree (organized and quarantine), every run
    /// (2026-12-24; replaces the first part of ContentSweep from 2026-12-15).
    ///
    /// What it does with each file, remembered in password-sweep-state.txt so a file is opened once,
    /// not on every run:
    ///   * client on Password_Encrypt_Clients.csv - the password is removed in place (same name, same
    ///     Date Modified) and FILE_BATCH_DETAIL gets the new FILE_HASH / FILE_SIZE_KB;
    ///   * client NOT on the list - an Office file that is password-protected is reported, so the
    ///     missing row can be added (password_protected_files.csv); nothing is changed.
    ///
    /// A file is checked again when its size or Date Modified changes, and a file that is still locked
    /// is retried whenever the password list is saved (any edit: a new row, a corrected password, a
    /// note) or a newer build can open more kinds of encryption. A row added to the list later
    /// therefore also unlocks the files of that client that were normalized before the row existed.
    /// </summary>
    internal static class PasswordSweep
    {
        /// <summary>Bump when OfficeDecryptor learns a new encryption type: every still-locked file is retried.</summary>
        private const string DecryptorVersion = "2026-12-24";

        private static readonly Regex YearMonth = new Regex(@"^\d{4}_\d{2}$");

        /// <summary>Extensions checked for clients that are not on the list (formats that can carry a password).</summary>
        private static readonly HashSet<string> OfficeExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".xls", ".xlsx", ".xlsm", ".xlsb", ".xlt", ".xltx", ".xltm",
            ".doc", ".docx", ".docm", ".ppt", ".pptx", ".pptm"
        };

        internal sealed class Result
        {
            public int Removed, StillLocked, NoPasswordRow, CheckedNow, FromState;
        }

        private sealed class Locked
        {
            public string Location, System, Client, Enable, YearMonth, FileName, Reason, Detail, Path;
        }

        public static Result Run(Config cfg, Logger log, StringBuilder sql, string detailTable)
        {
            Result result = new Result();
            string organized = Path.Combine(cfg.OutputRoot, "organized");
            PasswordClients pc = PasswordClients.Current ?? PasswordClients.Empty();

            // Listed clients, by folder name as they appear in the tree.
            Dictionary<string, KeyValuePair<string, string>> listed =
                new Dictionary<string, KeyValuePair<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> c in pc.Clients)
                listed[PlacementConfidence.ClientKey(c.Key, Classifier.SafeName(c.Value))] = c;

            string retryKey = "list=" + (pc.Stamp ?? "none") + ";decryptor=" + DecryptorVersion;
            string statePath = cfg.ResolvePasswordSweepStatePath();
            Dictionary<string, PasswordSweepState.Entry> previous = PasswordSweepState.Load(statePath, log);
            ConcurrentDictionary<string, PasswordSweepState.Entry> next =
                new ConcurrentDictionary<string, PasswordSweepState.Entry>(StringComparer.OrdinalIgnoreCase);

            // Work items: every client folder of every system, in organized and quarantine.
            List<string[]> work = new List<string[]>();   // location, root, system, clientFolder
            foreach (string[] root in new[] { new[] { "Organized", organized }, new[] { "Quarantine", cfg.QuarantineRoot } })
            {
                if (string.IsNullOrWhiteSpace(root[1])) continue;
                foreach (string sysDir in SafeDirs(root[1]))
                    foreach (string clientDir in SafeDirs(sysDir))
                        work.Add(new[] { root[0], root[1], Path.GetFileName(sysDir), Path.GetFileName(clientDir) });
            }

            bool reportOthers = cfg.PasswordLockedReportEnabled;
            ConcurrentBag<Locked> locked = new ConcurrentBag<Locked>();
            ConcurrentDictionary<string, int[]> perClient = new ConcurrentDictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
            object sqlLock = new object();

            Parallel.ForEach(
                work,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(4, cfg.InventoryFolderThreads) },
                item =>
                {
                    string location = item[0], system = item[2], clientFolder = item[3];
                    string clientDir = Path.Combine(item[1], system, clientFolder);

                    KeyValuePair<string, string> listedClient;
                    bool isListed = listed.TryGetValue(PlacementConfidence.ClientKey(system, clientFolder), out listedClient);
                    if (!isListed && !reportOthers) return;

                    // [checked, removed now, still locked, already plain]
                    int[] counts = isListed ? perClient.GetOrAdd(system + " | " + listedClient.Value, _ => new int[4]) : null;

                    foreach (FileInfo fi in SafeFiles(clientDir))
                    {
                        string file = LongPath.FromLongPath(fi.FullName);
                        if (Path.GetFileName(file).StartsWith(".")) continue;   // in-flight temp copies
                        if (!isListed && !OfficeExtensions.Contains(Path.GetExtension(file))) continue;

                        string enable, ym;
                        Position(clientDir, file, out enable, out ym);

                        PasswordSweepState.Entry before;
                        if (previous.TryGetValue(file, out before) && before.Length == fi.Length &&
                            before.Ticks == fi.LastWriteTimeUtc.Ticks &&
                            (before.Status == PasswordSweepState.Plain || before.RetryKey == retryKey))
                        {
                            next[file] = before;
                            Interlocked.Increment(ref result.FromState);
                            if (before.Status == PasswordSweepState.Plain)
                            {
                                if (counts != null) Interlocked.Increment(ref counts[3]);
                            }
                            else
                            {
                                AddLocked(locked, location, system, clientFolder, enable, ym, file, before.Reason, before.Detail);
                                if (before.Status == PasswordSweepState.NoPassword) Interlocked.Increment(ref result.NoPasswordRow);
                                else Interlocked.Increment(ref result.StillLocked);
                                if (counts != null) Interlocked.Increment(ref counts[2]);
                            }
                            continue;
                        }

                        Interlocked.Increment(ref result.CheckedNow);
                        if (counts != null) Interlocked.Increment(ref counts[0]);

                        PasswordSweepState.Entry e = Check(cfg, log, pc, isListed, listedClient, enable, file, fi, retryKey,
                                                           sql, sqlLock, detailTable, result, counts);
                        next[file] = e;

                        if (e.Status != PasswordSweepState.Plain)
                            AddLocked(locked, location, system, clientFolder, enable, ym, file, e.Reason, e.Detail);
                    }
                });

            PasswordSweepState.Save(statePath, next, log);

            foreach (KeyValuePair<string, int[]> kv in perClient.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                log.Log(string.Format(
                    "PASSWORD SWEEP : {0} - password removed now {1}, still password-protected {2}, already readable {3} (checked this run {4}).",
                    kv.Key, kv.Value[1], kv.Value[2], kv.Value[3], kv.Value[0]));
            }

            foreach (KeyValuePair<string, string> c in pc.Clients)
            {
                if (!perClient.ContainsKey(c.Key + " | " + c.Value))
                    log.Log("PASSWORD SWEEP : " + c.Key + " | " + c.Value + " - no folder of this client in organized or quarantine yet.");
            }

            WriteReport(cfg, log, locked.ToList(), pc);

            log.Log(string.Format(
                "PASSWORD SWEEP : removed {0}; still password-protected {1} (client on the list) + {2} (client NOT on the list); "
                + "files opened this run {3}, known from {4} {5}.",
                result.Removed, result.StillLocked, result.NoPasswordRow, result.CheckedNow, Path.GetFileName(statePath), result.FromState));

            return result;
        }

        private static PasswordSweepState.Entry Check(
            Config cfg, Logger log, PasswordClients pc, bool isListed, KeyValuePair<string, string> client,
            string enable, string file, FileInfo fi, string retryKey,
            StringBuilder sql, object sqlLock, string detailTable, Result result, int[] counts)
        {
            PasswordSweepState.Entry e = new PasswordSweepState.Entry
            {
                Path = file, Length = fi.Length, Ticks = fi.LastWriteTimeUtc.Ticks,
                Status = PasswordSweepState.Plain, RetryKey = retryKey, Reason = "", Detail = ""
            };

            if (!ContentUnlock.LooksEncryptable(file))
            {
                if (counts != null) Interlocked.Increment(ref counts[3]);
                return e;
            }

            if (!isListed)
            {
                // Report only: is it locked? (Nothing is written.)
                byte[] data, plain;
                string detail;
                try { data = File.ReadAllBytes(LongPath.ToLongPathSafe(file)); }
                catch (Exception ex) { e.Status = PasswordSweepState.Locked; e.Reason = "UNREADABLE"; e.Detail = ex.Message; return e; }

                UnlockStatus st = OfficeDecryptor.TryDecrypt(data, new List<string>(), out plain, out detail);
                if (st == UnlockStatus.NotProtected || st == UnlockStatus.Removed) return e;

                e.Status = PasswordSweepState.NoPassword;
                e.Reason = st == UnlockStatus.Unsupported ? "NO PASSWORD ROW (and encryption not supported)" : "NO PASSWORD ROW";
                e.Detail = detail ?? "";
                Interlocked.Increment(ref result.NoPasswordRow);
                return e;
            }

            string oldSha;
            try { oldSha = HashUtil.Sha256File(file); }
            catch (Exception ex) { e.Status = PasswordSweepState.Locked; e.Reason = "UNREADABLE"; e.Detail = ex.Message; Interlocked.Increment(ref result.StillLocked); return e; }

            string detailText, newSha;
            long newLength;
            UnlockStatus status = ContentUnlock.TryUnlockTo(
                file, file, pc.PasswordsFor(client.Key, client.Value, enable), out detailText, out newSha, out newLength);

            if (status == UnlockStatus.NotProtected)
            {
                if (counts != null) Interlocked.Increment(ref counts[3]);
                return e;
            }

            if (status == UnlockStatus.Removed)
            {
                Interlocked.Increment(ref result.Removed);
                if (counts != null) Interlocked.Increment(ref counts[1]);

                ArchiveMemberRegistry reg = ArchiveMemberRegistry.Current;
                if (reg != null) reg.RecordUnlocked(newSha, oldSha);

                FileInfo after = new FileInfo(LongPath.ToLongPathSafe(file));
                e.Length = after.Length;
                e.Ticks = after.LastWriteTimeUtc.Ticks;

                // STARTSWITH, not LIKE: a Windows path holds '\' (an escape in LIKE) and '_' (a LIKE
                // wildcard, e.g. "2026_01"). The trailing '\' keeps "2026_01X" from matching.
                string folder = (Path.GetDirectoryName(file) ?? "").TrimEnd('\\') + "\\";
                string prefix = Sql(folder.ToUpperInvariant());
                lock (sqlLock)
                {
                    sql.Append("UPDATE ").Append(detailTable)
                       .Append(" SET FILE_HASH = ").Append(Sql(newSha))
                       .Append(", FILE_SIZE_KB = ").Append(Math.Round(newLength / 1024m, 2).ToString(CultureInfo.InvariantCulture))
                       .Append(" WHERE FILE_HASH = ").Append(Sql(oldSha))
                       .Append(" AND (STARTSWITH(UPPER(COALESCE(CURRENT_PATH,'')), ").Append(prefix).Append(")")
                       .Append(" OR STARTSWITH(UPPER(COALESCE(QUARANTINE_PATH,'')), ").Append(prefix).AppendLine("));");
                }

                log.Log("PASSWORD SWEEP : removed the password (" + detailText + ") from " + file);
                return e;
            }

            e.Status = PasswordSweepState.Locked;
            e.Reason = status == UnlockStatus.WrongPassword ? "WRONG PASSWORD"
                     : status == UnlockStatus.Unsupported ? "ENCRYPTION NOT SUPPORTED"
                     : "FAILED";
            e.Detail = detailText ?? "";
            Interlocked.Increment(ref result.StillLocked);
            if (counts != null) Interlocked.Increment(ref counts[2]);

            log.Log("WARNING : PASSWORD SWEEP could not remove the password from " + file + " (" + e.Reason
                    + (e.Detail.Length == 0 ? "" : ": " + e.Detail) + ") - left as it is; retried when the password list is saved again.");
            return e;
        }

        private static void AddLocked(ConcurrentBag<Locked> bag, string location, string system, string client,
                                      string enable, string ym, string file, string reason, string detail)
        {
            bag.Add(new Locked
            {
                Location = location, System = system, Client = client, Enable = enable, YearMonth = ym,
                FileName = Path.GetFileName(file), Reason = reason ?? "", Detail = detail ?? "", Path = file
            });
        }

        private static void WriteReport(Config cfg, Logger log, List<Locked> locked, PasswordClients pc)
        {
            string path = Path.Combine(PlacementReconciler.ReportFolder(cfg), "password_protected_files.csv");

            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("Location,System,Client,Enable,YearMonth,FileName,Reason,Detail,FullPath");
                foreach (Locked l in locked.OrderBy(x => x.System).ThenBy(x => x.Client).ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase))
                {
                    sb.Append(Csv(l.Location)).Append(',').Append(Csv(l.System)).Append(',').Append(Csv(l.Client)).Append(',')
                      .Append(Csv(l.Enable)).Append(',').Append(Csv(l.YearMonth)).Append(',').Append(Csv(l.FileName)).Append(',')
                      .Append(Csv(l.Reason)).Append(',').Append(Csv(l.Detail)).Append(',').AppendLine(Csv(l.Path));
                }
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                log.Log("WARNING : PASSWORD SWEEP could not write " + path + " : " + ex.Message);
                return;
            }

            if (locked.Count == 0)
            {
                log.Log("PASSWORD SWEEP : no password-protected file left in organized / quarantine (" + path + ").");
                return;
            }

            foreach (IGrouping<string, Locked> g in locked
                .Where(l => l.Reason.StartsWith("NO PASSWORD ROW", StringComparison.Ordinal))
                .GroupBy(l => l.System + " | " + l.Client, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                log.Log("PASSWORD SWEEP : " + g.Key + " has " + g.Count() + " password-protected file(s) but no row in "
                        + Path.GetFileName(pc.Path ?? "Password_Encrypt_Clients.csv") + " - add one and rerun.");
            }

            log.Log("PASSWORD SWEEP : " + locked.Count + " password-protected file(s) are listed in " + path + ".");
        }

        private static void Position(string clientDir, string file, out string enable, out string ym)
        {
            string rel = file.Length > clientDir.Length ? file.Substring(clientDir.Length).TrimStart('\\') : "";
            string[] segs = rel.Split('\\');
            enable = segs.Length >= 2 && !YearMonth.IsMatch(segs[0]) ? segs[0] : "";
            ym = segs.Length >= 2 ? segs[segs.Length - 2] : "";
            if (!YearMonth.IsMatch(ym)) ym = "";
        }

        private static IEnumerable<string> SafeDirs(string dir)
        {
            try
            {
                if (!Directory.Exists(LongPath.ToLongPathSafe(dir))) return new string[0];
                return Directory.GetDirectories(LongPath.ToLongPathSafe(dir)).Select(LongPath.FromLongPath).ToArray();
            }
            catch { return new string[0]; }
        }

        private static IEnumerable<FileInfo> SafeFiles(string dir)
        {
            List<FileInfo> files = new List<FileInfo>();
            try
            {
                DirectoryInfo di = new DirectoryInfo(LongPath.ToLongPathSafe(dir));
                if (!di.Exists) return files;
                files.AddRange(di.EnumerateFiles("*", SearchOption.AllDirectories));
            }
            catch { }
            return files;
        }

        private static string Csv(string s)
        {
            s = s ?? "";
            return s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }

        private static string Sql(string value)
        {
            return "'" + (value ?? "").Replace("\\", "\\\\").Replace("'", "''") + "'";
        }
    }

    /// <summary>
    /// password-sweep-state.txt: what the password sweep found for each file, keyed by full path and
    /// valid while the file's size and Date Modified are unchanged. Holds no password and no part of
    /// one. Deleting the file only makes the next run open every file once again.
    /// </summary>
    internal static class PasswordSweepState
    {
        public const string Plain = "READABLE";
        public const string Locked = "LOCKED";
        public const string NoPassword = "NO_PASSWORD_ROW";

        internal sealed class Entry
        {
            public string Path, Status, RetryKey, Reason, Detail;
            public long Length, Ticks;
        }

        public static Dictionary<string, Entry> Load(string path, Logger log)
        {
            Dictionary<string, Entry> map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(LongPath.ToLongPathSafe(path))) return map;
                foreach (string line in File.ReadAllLines(LongPath.ToLongPathSafe(path), Encoding.UTF8))
                {
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] p = line.Split('\t');
                    long len, ticks;
                    if (p.Length < 5 || !long.TryParse(p[1], out len) || !long.TryParse(p[2], out ticks)) continue;
                    map[p[0]] = new Entry
                    {
                        Path = p[0], Length = len, Ticks = ticks, Status = p[3], RetryKey = p[4],
                        Reason = p.Length > 5 ? p[5] : "", Detail = p.Length > 6 ? p[6] : ""
                    };
                }
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not read " + path + " (" + ex.Message + ") - every file is checked again this run.");
                map.Clear();
            }
            return map;
        }

        public static void Save(string path, IDictionary<string, Entry> entries, Logger log)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# ShareNormalizer password sweep state (no passwords in here). path, size, Date Modified (UTC ticks),");
                sb.AppendLine("# status, retry key, reason, detail. Delete this file to have every file checked again.");
                foreach (Entry e in entries.Values.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase))
                {
                    sb.Append(e.Path).Append('\t').Append(e.Length).Append('\t').Append(e.Ticks).Append('\t')
                      .Append(e.Status).Append('\t').Append(e.RetryKey).Append('\t')
                      .Append(Flat(e.Reason)).Append('\t').AppendLine(Flat(e.Detail));
                }

                string folder = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(LongPath.ToLongPathSafe(folder));

                string temp = path + ".tmp";
                File.WriteAllText(LongPath.ToLongPathSafe(temp), sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(LongPath.ToLongPathSafe(path))) File.Delete(LongPath.ToLongPathSafe(path));
                File.Move(LongPath.ToLongPathSafe(temp), LongPath.ToLongPathSafe(path));
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not write " + path + " : " + ex.Message + " (the next run opens the files again).");
            }
        }

        private static string Flat(string s)
        {
            return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }
    }
}
