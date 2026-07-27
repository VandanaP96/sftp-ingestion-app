using Meduit.ShareNormalizer.Snowflake.Constants;
using Meduit.ShareNormalizer.Snowflake.Helpers;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Repository;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    internal sealed class FileInventoryProcessor
    {
        private readonly InventoryExecutionContext _context;

        public FileInventoryProcessor(
    InventoryExecutionContext context)
        {
            _context = context;
        }


        private List<string> GetHashes(
    List<FileInfo> files)
        {
            ConcurrentBag<string> hashes =
                new ConcurrentBag<string>();

            Parallel.ForEach(
                files,
                file =>
                {
                    hashes.Add(
                        HashUtil.Sha256File(
                            file.FullName));
                });

            return new List<string>(hashes);
        }


        private DetailRecord BuildDetailRecord(
YearMonthInventoryContext context,
FileInfo file,
ValidationResult validation)
        {
            DetailRecord detail =
                new DetailRecord();

            detail.FolderId =
                context.FolderId;

            detail.OriginalFileName =
                file.Name;

            detail.CurrentFileName =
                file.Name;

            detail.FileExtension =
                file.Extension;

            detail.FileType =
                file.Extension
                    .TrimStart('.')
                    .ToUpperInvariant();

            detail.OriginalPath =
                file.FullName;

            detail.CurrentPath =
                file.FullName;

            detail.QuarantinePath = "";

            detail.StagePath = "";

            detail.ArchivePath = "";

            detail.FileSizeKb =
            Math.Round(
                (decimal)file.Length / 1024M,
                2);

            detail.LastModified =
                file.LastWriteTime;

            detail.FileHash = "";

            detail.DatePattern =
                validation.DatePattern;

            detail.ValidDateFlag =
                validation.IsValid ? "Y" : "N";

            detail.ValidationMessage =
                validation.Message;

            detail.FileStatus =
                StatusConstants.FileStatus.New;

            detail.AutoRejectFlag = "N";

            detail.RenameRequiredFlag = "N";

            detail.RenameStatus =
                StatusConstants.RenameStatus.NotRequired;

            detail.ApprovalStatus =
                StatusConstants.ApprovalStatus.Pending;

            detail.IngestionStatus =
                StatusConstants.IngestionStatus.NotStarted;

            detail.RowCount = 0;

            detail.ErrorMessage = "";

            return detail;
        }

        private void HandleValidFile(
    YearMonthInventoryContext context,
    InventoryWorkItem work,
    ConcurrentDetailBuffer folderBuffer)
        {
            work.Detail.FileStatus =
                StatusConstants.FileStatus.New;

            work.Detail.ApprovalStatus =
                StatusConstants.ApprovalStatus.Pending;

            work.Detail.AutoRejectFlag =
                "N";

            work.Detail.RenameRequiredFlag =
                "N";

            work.Detail.RenameStatus =
                StatusConstants.RenameStatus.NotRequired;

            folderBuffer.Add(work);

            _context.DuplicateCache.TryAdd(
                work.FileHash,
                true);

            lock (_context.ActivityLock)
            {
                context.SuccessfulFiles++;
            }
        }

        private string MoveToQuarantine(
            YearMonthInventoryContext context,
            FileInfo file)
        {
            string destination =
                PathHelper.BuildQuarantinePath(
                    _context.Config.QuarantineRoot,
                    _context.Config.NormalizedRoot,
                    file.FullName);

            PathHelper.EnsureParentFolder(
                destination);

            if (File.Exists(destination))
            {
                File.Delete(destination);
            }

            File.Move(
                file.FullName,
                destination);


            return destination;
        }

        private ActivityRecord CreateActivity(
            YearMonthInventoryContext context,
            long detailId,
            string activityType,
            string status,
            string message,
            string error)
        {
            ActivityRecord activity =
                new ActivityRecord();

            activity.HeaderId =
                context.HeaderId;

            activity.FolderId =
                context.FolderId;

            activity.DetailId =
                detailId;

            activity.ActivityType =
                activityType;

            activity.ActivityStatus =
                status;

            activity.ActivityMessage =
                message;

            activity.ExecutedBy =
                context.CurrentUser;

            activity.DurationSeconds = 0;

            activity.ErrorCode = "";

            activity.ErrorMessage =
                error;

            return activity;
        }

        private void HandleAutoRejectedFile(
ISnowflakeRepository repository,
YearMonthInventoryContext context,
InventoryWorkItem work)
        {
            string quarantinePath =
                MoveToQuarantine(
                    context,
                    work.File);

            work.Detail.CurrentPath =
                quarantinePath;

            work.Detail.QuarantinePath =
                quarantinePath;

            work.Detail.FileStatus =
                StatusConstants.FileStatus.AutoRejected;

            work.Detail.AutoRejectFlag =
                "Y";

            work.Detail.RenameRequiredFlag =
                "Y";

            work.Detail.RenameStatus =
                StatusConstants.RenameStatus.NotRequired;

            work.Detail.ApprovalStatus =
                StatusConstants.ApprovalStatus.RenameRequired;

            work.Detail.ValidationMessage =
                work.Validation.Message;

            repository.Detail.Insert(
        work.Detail);

            //if (!detail.ValidDateFlag)
            //{
            //    MoveRejectedFile(detail);
            //}

            lock (_context.ActivityLock)
            {
                context.QuarantinedFiles++;

                context.AutoRejectedFiles++;
            }

            ActivityRecord activity =
                CreateActivity(
                    context,
                    0,
                    StatusConstants.ActivityType.AutoReject,
                    "SUCCESS",
                    work.File.Name,
                    work.Validation.Message);

            _context.ActivityLogger.Log(
                activity);
        }

        private void ProcessSingleFile(
ISnowflakeRepository repository,
YearMonthInventoryContext context,
FileInfo file,
ConcurrentDetailBuffer folderBuffer)
        {
            InventoryWorkItem work =
                new InventoryWorkItem();

            work.File =
                file;

            work.FileHash =
                HashUtil.Sha256File(
                    file.FullName);

            work.Validation =
                _context.Validator.Validate(
                    file.FullName);

            work.Detail =
                BuildDetailRecord(
                    context,
                    file,
                    work.Validation);

            work.Detail.FileHash =
                work.FileHash;

            bool exists;

            if (!_context.DuplicateCache.TryGetValue(
                    work.FileHash,
                    out exists))
            {
                exists = false;
            }

            work.AlreadyExists =
                exists;

            if (work.AlreadyExists)
            {
                _context.Logger.Log(
                    "Duplicate skipped : "
                    + file.Name);

                return;
            }

            if (!work.Validation.IsValid)
            {
                HandleAutoRejectedFile(
            repository,
            context,
            work);

                return;
            }

            HandleValidFile(
            context,
            work,
            folderBuffer);
        }

        private void FlushDetailBuffer(
ISnowflakeRepository repository,
ConcurrentDetailBuffer folderBuffer)
        {
            List<InventoryWorkItem> workItems =
                folderBuffer.Drain();

            if (workItems.Count == 0)
                return;

            List<DetailRecord> details =
                new List<DetailRecord>(workItems.Count);

            foreach (InventoryWorkItem item in workItems)
            {
                details.Add(item.Detail);
            }

            repository.Detail.InsertBatch(details);

            foreach (InventoryWorkItem item in workItems)
            {
                _context.DuplicateCache[item.FileHash] = true;
            }

            _context.Logger.Log(
                "DETAIL BATCH INSERT SUCCESS : "
                + details.Count
                + " rows.");
        }

        public void RegisterFiles(
    ISnowflakeRepository repository,
    YearMonthInventoryContext context)
        {
            _context.Logger.Log("");
            _context.Logger.Log("Starting File Inventory...");

            ConcurrentDetailBuffer folderBuffer =
    new ConcurrentDetailBuffer();

            Dictionary<string, bool> duplicateLookup =
                repository.Detail.ExistsBatch(
                    context.FolderId,
                    GetHashes(context.Files));

            foreach (KeyValuePair<string, bool> item in duplicateLookup)
            {
                _context.DuplicateCache[item.Key] =
                    item.Value;
            }

            Parallel.ForEach(
                context.Files,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism =
                        Math.Max(
                            2,
                            _context.Config.InventoryFileThreads)
                },
                file =>
                {
                    try
                    {
                        ProcessSingleFile(
    repository,
    context,
    file,
    folderBuffer);
                    }
                    catch (Exception ex)
                    {
                        lock (_context.ActivityLock)
                        {
                            context.FailedFiles++;
                        }

                        _context.Logger.Log(ex.ToString());
                    }
                });

            FlushDetailBuffer(
    repository,
    folderBuffer);
        }
    }
}