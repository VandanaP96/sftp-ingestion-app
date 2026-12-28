using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// The files already in the normalized tree (2026-12-15): runs once per run, before the reconcile.
    ///
    ///   1. Password removal - see PasswordSweep (2026-12-24): files of the clients on the password list
    ///      (organized and quarantine) are decrypted IN PLACE and their FILE_BATCH_DETAIL row gets the
    ///      new FILE_HASH / FILE_SIZE_KB; remembered per file in password-sweep-state.txt.
    ///   2. Archives sitting in the tree (organized or quarantine) of clients whose FILE_LIST patterns
    ///      name an archive are extracted into ORGANIZED (same client / enable / year_month), and the
    ///      archive is removed with its FILE_BATCH_DETAIL row - only while nobody has acted on that row.
    ///
    /// Archives still on the SOURCE share in month folders already scanned are picked up by the scan
    /// itself: removing .zip/.gz from excludeFilePatterns changes the scan cache's fingerprint, so
    /// every folder is looked at again.
    /// </summary>
    internal static class ContentSweep
    {
        private static readonly Regex YearMonth = new Regex(@"^\d{4}_\d{2}$");

        private const string UntouchedOrganized =
            "(FILE_STATUS = 'NEW' AND APPROVAL_STATUS <> 'APPROVED' AND STAGE_FILE_NAME IS NULL"
            + " AND COALESCE(INGESTION_STATUS,'NOT_STARTED') = 'NOT_STARTED')";

        private const string UntouchedQuarantine =
            "(FILE_STATUS = 'AUTO_REJECTED' AND APPROVAL_STATUS = 'RENAME_REQUIRED'"
            + " AND COALESCE(RENAME_STATUS,'NOT_REQUIRED') IN ('NOT_REQUIRED','PENDING')"
            + " AND STAGE_FILE_NAME IS NULL"
            + " AND COALESCE(INGESTION_STATUS,'NOT_STARTED') = 'NOT_STARTED')";

        public static void Run(Config cfg, Logger log, FileListCatalog catalog)
        {
            if (catalog == null || cfg.DryRun) return;

            string organized = Path.Combine(cfg.OutputRoot, "organized");
            StringBuilder sql = new StringBuilder();
            string detail = DetailTable(cfg);

            int decrypted = 0, notDecrypted = 0, archivesDone = 0, archivesKept = 0, membersPlaced = 0;

            // ---- 1. passwords (2026-12-24: PasswordSweep - cached per file, retried when the list changes) ----
            if (cfg.PasswordRemovalEnabled)
            {
                PasswordSweep.Result pr = PasswordSweep.Run(cfg, log, sql, detail);
                decrypted = pr.Removed;
                notDecrypted = pr.StillLocked;
            }

            // ---- 2. archives already in the tree ---------------------------------------------
            if (cfg.ArchiveExtractionEnabled)
            {
                List<string[]> archives = new List<string[]>();   // path, system, client, isQuarantine

                foreach (FileListCatalog.CatalogClient c in catalog.EnumerateClients())
                {
                    if (!catalog.ClientHasArchivePattern(c.System, c.Client, cfg.ArchiveExtensions)) continue;

                    foreach (string root in Roots(cfg, organized))
                    {
                        string clientDir = Path.Combine(root, c.System, Classifier.SafeName(c.Client));
                        foreach (string file in FilesBelow(clientDir))
                        {
                            if (ArchiveExtractor.HasArchiveExtension(Path.GetFileName(file), cfg.ArchiveExtensions))
                                archives.Add(new[] { file, c.System, c.Client, root == organized ? "0" : "1" });
                        }
                    }
                }

                if (archives.Count > 0)
                {
                    HashSet<string> actedOn = ActedOnNames(cfg, log, detail, archives.Select(a => Path.GetFileName(a[0])));

                    foreach (string[] a in archives)
                    {
                        string file = a[0], system = a[1], client = a[2];
                        bool fromQuarantine = a[3] == "1";
                        string name = Path.GetFileName(file);

                        if (actedOn == null || actedOn.Contains(name))
                        {
                            archivesKept++;
                            log.Log("ARCHIVE SWEEP : left '" + file + "' in place - "
                                    + (actedOn == null ? "its FILE_BATCH_DETAIL row could not be checked." : "someone has already acted on its FILE_BATCH_DETAIL row."));
                            continue;
                        }

                        int placed;
                        string archiveSha;
                        if (!ExtractInTree(cfg, log, catalog, file, system, client, organized, fromQuarantine, out placed, out archiveSha))
                        {
                            archivesKept++;
                            continue;
                        }

                        try { File.Delete(LongPath.ToLongPathSafe(file)); }
                        catch (Exception ex)
                        {
                            log.Log("WARNING : ARCHIVE SWEEP extracted but could not remove '" + file + "' : " + ex.Message);
                            archivesKept++;
                            continue;
                        }

                        archivesDone++;
                        membersPlaced += placed;
                        sql.Append("DELETE FROM ").Append(detail)
                           .Append(" WHERE ORIGINAL_FILE_NAME = ").Append(Sql(name))
                           .Append(" AND FILE_HASH = ").Append(Sql(archiveSha))
                           .Append(" AND (").Append(UntouchedOrganized).Append(" OR ").Append(UntouchedQuarantine).AppendLine(");");
                    }
                }
            }

            log.Log(string.Format(
                "CONTENT SWEEP : passwords removed {0}, could not remove {1}; archives extracted {2} ({3} file(s) placed), left in place {4}.",
                decrypted, notDecrypted, archivesDone, membersPlaced, archivesKept));

            if (sql.Length == 0) return;

            string sqlPath = Path.Combine(
                PlacementReconciler.ReportFolder(cfg),
                "content_sweep_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".sql");

            try
            {
                File.WriteAllText(sqlPath,
                    "-- Written by ShareNormalizer (password removal / archive extraction of files already in the tree).\r\n" + sql,
                    new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                log.Log("WARNING : CONTENT SWEEP could not write " + sqlPath + " : " + ex.Message);
                return;
            }

            if (cfg.SnowflakeEnabled && !string.IsNullOrWhiteSpace(cfg.SnowflakeDatabase) && !string.IsNullOrWhiteSpace(cfg.SnowflakeSchema))
                SqlFileRunner.Run(cfg, log, sqlPath);
            else
                log.Log("CONTENT SWEEP : FILE_BATCH_DETAIL changes written to " + sqlPath + " (not run - Snowflake is off or database/schema not set).");
        }

        private static bool ExtractInTree(
            Config cfg, Logger log, FileListCatalog catalog, string archivePath, string system, string client,
            string organized, bool fromQuarantine, out int placed, out string archiveSha)
        {
            placed = 0;
            archiveSha = null;

            string root = fromQuarantine ? cfg.QuarantineRoot : organized;
            string clientDir = Path.Combine(root, system, Classifier.SafeName(client));
            string rel = archivePath.Length > clientDir.Length ? archivePath.Substring(clientDir.Length).TrimStart('\\') : "";
            string[] segs = rel.Split('\\');
            string enable = segs.Length >= 3 ? segs[0] : "";
            string ym = segs.Length >= 2 ? segs[segs.Length - 2] : "";
            if (!YearMonth.IsMatch(ym))
            {
                log.Log("ARCHIVE SWEEP : left '" + archivePath + "' - it is not in a year_month folder.");
                return false;
            }

            try { archiveSha = HashUtil.Sha256File(archivePath); } catch { return false; }

            PasswordClients pc = cfg.PasswordRemovalEnabled ? PasswordClients.Current : null;
            List<string> passwords = pc != null ? pc.PasswordsFor(system, client, enable) : new List<string>();
            List<FileListCatalog.MemberRoute> routes = catalog.ArchiveMemberRoutes(system, client, Path.GetFileName(archivePath));
            Classifier classifier = new Classifier(cfg, catalog);

            using (ArchiveResult ar = ArchiveExtractor.Extract(archivePath, passwords, cfg.ArchiveExtensions, cfg.ArchiveTempFolder))
            {
                if (ar.Status != ArchiveStatus.Ok)
                {
                    log.Log("WARNING : ARCHIVE SWEEP could not open '" + archivePath + "' (" + ar.Status + ": " + ar.Error + ") - left in place.");
                    return false;
                }

                foreach (ExtractedMember m in ar.Members)
                {
                    if (classifier.IsExcludedByFilePattern(m.FileName) || (cfg.SkipEmptyFiles && m.Length == 0)) continue;

                    string memberEnable = enable;
                    FileListCatalog.MemberRoute route = routes.FirstOrDefault(r => FileListCatalog.PatternTextMatches(r.MemberPattern, m.FileName));
                    if (route != null) memberEnable = Classifier.SafeName(route.Enable);

                    // Same member rule as the scan (ScannerArchive.PlaceArchiveMembers).
                    if (route == null && !classifier.IsAllowedExtension(m.FileName) &&
                        !catalog.MemberMatchesClientPattern(system, client, m.FileName))
                    {
                        log.Log("ARCHIVE SWEEP : not placed '" + m.InnerPath + "' (inside '" + Path.GetFileName(archivePath)
                                + "') - its extension is not in dataExtensions and it matches none of client '" + client + "''s patterns.");
                        continue;
                    }

                    string destDir = memberEnable.Length > 0
                        ? Path.Combine(organized, system, Classifier.SafeName(client), memberEnable, ym)
                        : Path.Combine(organized, system, Classifier.SafeName(client), ym);
                    string dest = Path.Combine(destDir, m.FileName);

                    try
                    {
                        string memberSha = HashUtil.Sha256File(m.TempPath);
                        if (File.Exists(LongPath.ToLongPathSafe(dest)))
                        {
                            string existing = HashUtil.Sha256File(dest);
                            ArchiveMemberRegistry r0 = ArchiveMemberRegistry.Current;
                            if (!string.Equals(existing, memberSha, StringComparison.OrdinalIgnoreCase) &&
                                !(r0 != null && r0.IsUnlockedFormOf(existing, memberSha)))
                            {
                                string prefix = File.GetLastWriteTime(LongPath.ToLongPathSafe(m.TempPath)).ToString("MMddyyyyHHmm", CultureInfo.InvariantCulture) + "_";
                                dest = Path.Combine(destDir, prefix + m.FileName);
                            }
                        }

                        if (!File.Exists(LongPath.ToLongPathSafe(dest)))
                        {
                            Directory.CreateDirectory(LongPath.ToLongPathSafe(destDir));
                            string detailText, plainSha = null;
                            long plainLength;
                            UnlockStatus st = UnlockStatus.NotProtected;
                            if (passwords.Count > 0 && ContentUnlock.LooksEncryptable(m.TempPath))
                                st = ContentUnlock.TryUnlockTo(m.TempPath, dest, passwords, out detailText, out plainSha, out plainLength);
                            if (st == UnlockStatus.Removed)
                            {
                                ArchiveMemberRegistry r1 = ArchiveMemberRegistry.Current;
                                if (r1 != null) r1.RecordUnlocked(plainSha, memberSha);
                            }
                            else
                            {
                                File.Copy(LongPath.ToLongPathSafe(m.TempPath), LongPath.ToLongPathSafe(dest), false);
                            }
                            placed++;
                        }

                        FileInfo fi = new FileInfo(LongPath.ToLongPathSafe(dest));
                        string placedSha = fi.Length == m.Length ? memberSha : HashUtil.Sha256File(dest);
                        ArchiveMemberRegistry reg = ArchiveMemberRegistry.Current;
                        if (reg != null)
                            reg.RecordMember(system, Classifier.SafeName(client), memberEnable, Path.GetFileName(dest), fi.Length, placedSha, Path.GetFileName(archivePath), archiveSha);

                        log.Log("ARCHIVE SWEEP : '" + m.FileName + "' from '" + Path.GetFileName(archivePath) + "' -> " + dest);
                    }
                    catch (Exception ex)
                    {
                        log.Log("WARNING : ARCHIVE SWEEP could not place '" + m.FileName + "' from '" + archivePath + "' : " + ex.Message + " - archive left in place.");
                        return false;
                    }
                }
            }

            return true;
        }

        private static HashSet<string> ActedOnNames(Config cfg, Logger log, string detail, IEnumerable<string> names)
        {
            if (!cfg.SnowflakeEnabled)
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // no table, nothing anyone could have acted on

            List<string> list = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            HashSet<string> result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < list.Count; i += 200)
            {
                string inList = string.Join(",", list.Skip(i).Take(200).Select(Sql));
                HashSet<string> part = SqlFileRunner.QueryStrings(cfg, log,
                    "SELECT ORIGINAL_FILE_NAME FROM " + detail + " WHERE ORIGINAL_FILE_NAME IN (" + inList + ")"
                    + " AND NOT (" + UntouchedOrganized + " OR " + UntouchedQuarantine + ")");
                if (part == null) return null;
                result.UnionWith(part);
            }
            return result;
        }

        private static IEnumerable<string> Roots(Config cfg, string organized)
        {
            yield return organized;
            if (!string.IsNullOrWhiteSpace(cfg.QuarantineRoot)) yield return cfg.QuarantineRoot;
        }

        private static string EnableOf(string clientDir, string file)
        {
            string rel = file.Length > clientDir.Length ? file.Substring(clientDir.Length).TrimStart('\\') : "";
            string first = rel.Split('\\')[0];
            return YearMonth.IsMatch(first) ? "" : first;
        }

        private static IEnumerable<string> FilesBelow(string dir)
        {
            List<string> files = new List<string>();
            try
            {
                if (!Directory.Exists(LongPath.ToLongPathSafe(dir))) return files;
                foreach (string f in Directory.EnumerateFiles(LongPath.ToLongPathSafe(dir), "*", SearchOption.AllDirectories))
                {
                    string plain = LongPath.FromLongPath(f);
                    if (Path.GetFileName(plain).StartsWith(".")) continue;   // in-flight temp copies
                    files.Add(plain);
                }
            }
            catch { }
            return files;
        }

        private static string DetailTable(Config cfg)
        {
            string db = string.IsNullOrWhiteSpace(cfg.SnowflakeDatabase) ? "<DATABASE>" : cfg.SnowflakeDatabase;
            string schema = string.IsNullOrWhiteSpace(cfg.SnowflakeSchema) ? "<SCHEMA>" : cfg.SnowflakeSchema;
            return db + "." + schema + "." + cfg.DetailTable;
        }

        private static string Sql(string value)
        {
            return "'" + (value ?? "").Replace("\\", "\\\\").Replace("'", "''") + "'";
        }
    }
}
