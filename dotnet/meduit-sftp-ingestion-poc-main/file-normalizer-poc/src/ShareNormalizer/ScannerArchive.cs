using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Archive extraction and password removal during the scan (2026-12-15).
    /// </summary>
    internal sealed partial class Scanner
    {
        private bool IsArchiveFile(string fileName)
        {
            return _cfg.ArchiveExtractionEnabled &&
                   ArchiveExtractor.HasArchiveExtension(fileName, _cfg.ArchiveExtensions);
        }

        private List<string> PasswordsFor(string system, string client, string enable)
        {
            PasswordClients pc = PasswordClients.Current;
            if (!_cfg.PasswordRemovalEnabled || pc == null) return new List<string>();
            return pc.PasswordsFor(system, client, enable);
        }

        /// <summary>
        /// Copies a file into the normalized tree like <see cref="CopyFileAtomically"/>, removing the
        /// "password to open" on the way when the client is on the password list. A file whose
        /// password cannot be removed is placed as it is, with a WARNING naming the reason.
        /// </summary>
        private void CopyIntoTree(string sourcePath, string destPath, string system, string client, string enable, string sourceSha)
        {
            PasswordClients pc = PasswordClients.Current;

            if (_cfg.PasswordRemovalEnabled && pc != null && pc.HasClient(system, client) &&
                ContentUnlock.LooksEncryptable(sourcePath))
            {
                string detail, plainSha;
                long plainLength;

                UnlockStatus st = ContentUnlock.TryUnlockTo(
                    sourcePath, destPath, pc.PasswordsFor(system, client, enable),
                    out detail, out plainSha, out plainLength);

                if (st == UnlockStatus.Removed)
                {
                    _log.Log(string.Format(
                        "[PASSWORD] removed the password ({0}) from '{1}' - placed without a password. Client='{2}', System='{3}'",
                        detail, Path.GetFileName(destPath), client, system));

                    ArchiveMemberRegistry reg = ArchiveMemberRegistry.Current;
                    if (reg != null)
                        reg.RecordUnlocked(plainSha, sourceSha ?? HashUtil.Sha256File(sourcePath));

                    System.Threading.Interlocked.Increment(ref _passwordsRemoved);
                    return;
                }

                if (st != UnlockStatus.NotProtected)
                {
                    System.Threading.Interlocked.Increment(ref _passwordsNotRemoved);
                    _log.Log(string.Format(
                        "WARNING : [PASSWORD] could not remove the password from '{0}' ({1}{2}) - placed as it is. "
                        + "Client='{3}', Enable='{4}', System='{5}'. Check Password_Encrypt_Clients.csv.",
                        Path.GetFileName(sourcePath), st, string.IsNullOrEmpty(detail) ? "" : ": " + detail,
                        client, enable, system));
                }
            }

            CopyFileAtomically(sourcePath, destPath);
        }

        private int _passwordsRemoved;
        private int _passwordsNotRemoved;
        private int _archivesExtracted;
        private int _archiveMembersPlaced;

        /// <summary>
        /// Handles an archive that reached the enable decision in ProcessFileCore. Only an archive
        /// that matches one of its client's FILE_LIST patterns confidently is opened; its files are
        /// placed in the archive's year_month folder, the archive itself never is.
        /// </summary>
        private void ProcessArchive(
            string path, FileInfo file, string[] dirSegs, string system, string client,
            string enable, string feedName, string clientCode, string kind, string fileYm,
            EnableResolution resolution, InventoryWriter inv, Counts c, ref bool failed)
        {
            if (!PlacementConfidence.IsConfident(resolution, _cfg.FileEnableMatchThresholdPercent) ||
                string.IsNullOrWhiteSpace(feedName))
            {
                c.IncrementNoEnablePattern();
                _log.Log(string.Format(
                    "[ARCHIVE] SKIPPED '{0}' - it does not match one of this client's FILE_LIST archive patterns closely enough "
                    + "(only archives the workbook names are opened). Client='{1}', System='{2}'",
                    file.Name, client, system));
                TallyFile(system, client, "SKIPPED_ARCHIVE_NO_PATTERN", null, path);
                inv.WriteRow(system, client, "", "", file, path, kind, "SKIPPED_ARCHIVE_NO_PATTERN", null, "");
                return;
            }

            string ym = fileYm ?? _classifier.ResolveYearMonth(dirSegs, file.Name, file.LastWriteTime);

            if (_sourceRegistry != null &&
                _sourceRegistry.IsAlreadyNormalized(path, file.LastWriteTimeUtc, file.Length))
            {
                c.IncrementExists();
                TallyFile(system, client, "SKIPPED_ALREADY_NORMALIZED", enable, path);
                inv.WriteRow(system, client, enable, clientCode, file, path, kind, "SKIPPED_ALREADY_NORMALIZED", null, "");
                return;
            }

            if (_cfg.DryRun)
            {
                c.IncrementCopied();
                TallyFile(system, client, "WOULD_COPY", enable, path);
                inv.WriteRow(system, client, enable, clientCode, file, path, kind, "WOULD_EXTRACT", null, "");
                return;
            }

            ArchivePlacement result =
                PlaceArchiveMembers(path, file, dirSegs, system, client, feedName, clientCode, kind, ym, inv, "COPIED_FROM_ARCHIVE");

            string action;

            if (result.Status != ArchiveStatus.Ok)
            {
                action = result.Status == ArchiveStatus.WrongPassword ? "SKIPPED_ARCHIVE_PASSWORD"
                       : result.Status == ArchiveStatus.Unsupported ? "SKIPPED_ARCHIVE_UNSUPPORTED"
                       : "ERROR_ARCHIVE";

                if (result.Status == ArchiveStatus.Failed) c.IncrementErrors();
                else c.IncrementExcluded();

                // Retried on the next run (folder not cached as done): a corrected password list or a
                // complete re-send then gets it in.
                if (result.Status != ArchiveStatus.Unsupported) failed = true;
            }
            else if (result.Failures > 0)
            {
                action = "ERROR_ARCHIVE";
                c.IncrementErrors();
                failed = true;
            }
            else if (result.Placed + result.Existing == 0)
            {
                action = "ARCHIVE_NOTHING_TO_PLACE";
                c.IncrementExcluded();
            }
            else
            {
                action = "ARCHIVE_EXTRACTED";
                if (result.Placed > 0) c.IncrementCopied(); else c.IncrementExists();
            }

            TallyFile(system, client, action == "ARCHIVE_EXTRACTED" ? "COPIED" : action, enable, path);
            inv.WriteRow(system, client, enable, clientCode, file, path, kind, action, result.ArchiveSha, result.FirstDestination ?? "");

            if (action == "ARCHIVE_EXTRACTED" || action == "ARCHIVE_NOTHING_TO_PLACE")
                RecordSourceIfTakenIn("COPIED", path, file);
        }

        private sealed class ArchivePlacement
        {
            public ArchiveStatus Status = ArchiveStatus.Ok;
            public string ArchiveSha;
            public int Placed, Existing, Ignored, Failures;
            public string FirstDestination;
        }

        /// <summary>
        /// Extracts one archive and places its files under
        /// <c>organized\System\Client\&lt;enable&gt;\&lt;yearMonth&gt;</c>. A member named by an
        /// "archive/ member" FILE_LIST row goes to that row's enable instead.
        /// </summary>
        private ArchivePlacement PlaceArchiveMembers(
            string archivePath, FileInfo archive, string[] dirSegs, string system, string client,
            string archiveEnable, string clientCode, string kind, string yearMonth,
            InventoryWriter inv, string memberAction)
        {
            ArchivePlacement p = new ArchivePlacement();

            try { p.ArchiveSha = HashUtil.Sha256File(archivePath); }
            catch (Exception ex)
            {
                _log.Log("[ARCHIVE] could not read '" + archivePath + "' : " + ex.Message);
                p.Status = ArchiveStatus.Failed;
                return p;
            }

            List<FileListCatalog.MemberRoute> routes =
                _catalog != null
                    ? _catalog.ArchiveMemberRoutes(system, client, archive.Name)
                    : new List<FileListCatalog.MemberRoute>();

            using (ArchiveResult ar = ArchiveExtractor.Extract(
                       archivePath, PasswordsFor(system, client, archiveEnable), _cfg.ArchiveExtensions, _cfg.ArchiveTempFolder))
            {
                if (ar.Status != ArchiveStatus.Ok)
                {
                    p.Status = ar.Status;
                    _log.Log(string.Format(
                        "WARNING : [ARCHIVE] could not open '{0}' ({1}: {2}) - nothing placed. Client='{3}', System='{4}'",
                        archive.Name, ar.Status, ar.Error, client, system));
                    return p;
                }

                System.Threading.Interlocked.Increment(ref _archivesExtracted);
                p.Ignored = ar.IgnoredEntries;

                foreach (ExtractedMember m in ar.Members)
                {
                    if (_classifier.IsExcludedByFilePattern(m.FileName) ||
                        (_cfg.SkipEmptyFiles && m.Length == 0) ||
                        ArchiveExtractor.IsJunkEntry(m.FileName))
                    {
                        p.Ignored++;
                        continue;
                    }

                    string enable = archiveEnable;
                    FileListCatalog.MemberRoute route =
                        routes.FirstOrDefault(r => FileListCatalog.PatternTextMatches(r.MemberPattern, m.FileName));
                    if (route != null) enable = route.Enable;

                    // Same rule as a file on the share: a member is placed when its extension is in
                    // dataExtensions, when an "archive/ member" row names it, or when it confidently
                    // matches one of this client's patterns (an extensionless or odd-extension feed).
                    // A .pdf / .docx read-me shipped inside a zip would otherwise only be quarantined.
                    if (route == null && !_classifier.IsAllowedExtension(m.FileName))
                    {
                        FileListCatalog monthCatalog = _catalog == null ? null : _catalog.ForMonth(yearMonth);
                        bool expected = monthCatalog != null &&
                                        monthCatalog.MemberMatchesClientPattern(system, client, m.FileName);
                        if (!expected)
                        {
                            p.Ignored++;
                            _log.Log(string.Format(
                                "[ARCHIVE] not placed '{0}' (inside '{1}') - its extension is not in dataExtensions "
                                + "and it matches none of client '{2}''s patterns.",
                                m.InnerPath, archive.Name, client));
                            continue;
                        }
                    }

                    string destDir = Path.Combine(_organizedRoot, system, client, Classifier.SafeName(enable), yearMonth);
                    string destKey = Path.Combine(destDir, m.FileName);

                    try
                    {
                        FileInfo mf = new FileInfo(LongPath.ToLongPathSafe(m.TempPath));
                        string memberSha = HashUtil.Sha256File(m.TempPath);
                        string dedupKey = memberSha + "|" + destKey.ToLowerInvariant();

                        string placedPath;
                        string placedSha = memberSha;
                        long placedLength = mf.Length;
                        string action;

                        if (mf.Length > 0 && !_seen.TryAdd(dedupKey, 0) && File.Exists(LongPath.ToLongPathSafe(destKey)))
                        {
                            placedPath = destKey;
                            action = "SKIPPED_DUPLICATE";
                            p.Existing++;
                        }
                        else
                        {
                            lock (GetDestinationLock(destKey))
                            {
                                string resolved = ResolveNameCollision(destKey, destDir, archivePath + " > " + m.InnerPath, dirSegs, mf, memberSha);

                                if (resolved == null)
                                {
                                    placedPath = destKey;
                                    action = "SKIPPED_DUPLICATE_ARCHIVE_COPY";
                                    p.Existing++;
                                }
                                else if (File.Exists(LongPath.ToLongPathSafe(resolved)))
                                {
                                    placedPath = resolved;
                                    action = "SKIPPED_EXISTS";
                                    p.Existing++;
                                    try { placedLength = new FileInfo(LongPath.ToLongPathSafe(resolved)).Length; } catch { }
                                }
                                else
                                {
                                    Directory.CreateDirectory(LongPath.ToLongPathSafe(destDir));
                                    CopyIntoTree(m.TempPath, resolved, system, client, enable, memberSha);
                                    AppendSeenHash(dedupKey);

                                    FileInfo placed = new FileInfo(LongPath.ToLongPathSafe(resolved));
                                    placedLength = placed.Length;
                                    if (placedLength != mf.Length) placedSha = HashUtil.Sha256File(resolved);

                                    _destOccupants[resolved.ToLowerInvariant()] =
                                        new DestOccupant { Sha = memberSha, MarkerClass = _classifier.ResolveDuplicateMarkerClass(dirSegs) };

                                    placedPath = resolved;
                                    action = memberAction;
                                    p.Placed++;
                                    System.Threading.Interlocked.Increment(ref _archiveMembersPlaced);
                                }
                            }
                        }

                        ArchiveMemberRegistry reg = ArchiveMemberRegistry.Current;
                        if (reg != null)
                            reg.RecordMember(system, client, Classifier.SafeName(enable), Path.GetFileName(placedPath),
                                             placedLength, placedSha, archive.Name, p.ArchiveSha);

                        if (p.FirstDestination == null) p.FirstDestination = placedPath;

                        if (action == memberAction)
                            TallyFile(system, client, "COPIED", enable, archivePath);

                        inv.WriteRow(system, client, Classifier.SafeName(enable), clientCode, mf,
                                     archivePath + " > " + m.InnerPath, kind, action, placedSha, placedPath);

                        _log.Log(string.Format(
                            "[ARCHIVE] '{0}' from '{1}' -> {2} ({3}){4}",
                            m.FileName, archive.Name, placedPath, action,
                            route != null ? " - routed to enable '" + route.Enable + "' by its FILE_LIST row" : ""));
                    }
                    catch (Exception ex)
                    {
                        p.Failures++;
                        _log.Log(string.Format(
                            "WARNING : [ARCHIVE] could not place '{0}' from '{1}' : {2}",
                            m.FileName, archive.Name, ex.Message));
                    }
                }
            }

            return p;
        }
    }
}
