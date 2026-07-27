using Meduit.ShareNormalizer.Snowflake.Constants;
using Meduit.ShareNormalizer.Snowflake.Repository;
using Meduit.ShareNormalizer.Snowflake.Models;
using System;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    internal sealed class FolderInventoryProcessor
    {
        private readonly InventoryExecutionContext _context;

        public FolderInventoryProcessor(
    InventoryExecutionContext context)
        {
            _context = context;
        }



        public void RegisterYearMonthFolder(
    ISnowflakeRepository repository,
    YearMonthInventoryContext context)
        {
            FolderRecord folder =
                new FolderRecord();

            folder.HeaderId =
                context.HeaderId;

            folder.ParentFolderId =
                context.EnableFolderId;

            folder.FolderLevel =
                FolderLevels.YearMonth;

            folder.FeedName =
                context.EnableName;

            folder.YearMonth =
                context.YearMonth;

            folder.FolderName =
                context.YearMonth;

            folder.FolderPath =
                context.FolderPath;

            folder.FolderHash =
                context.FolderHash;

            folder.FolderStatus =
                StatusConstants.FileStatus.New;

            folder.ActiveFlag =
                "Y";

            folder.CreatedBy =
                Environment.UserName;

            long folderId =
                repository.Folder.GetOrCreate(
                    folder);

            if (folderId <= 0)
            {
                throw new ApplicationException(
                    "Unable to retrieve YearMonth Folder ID.");
            }

            context.FolderId =
                folderId;

            _context.ActivityLogger.Log(
    CreateFolderActivity(
        context.HeaderId,
        folderId,
        "YearMonth Folder Registered"));

            _context.Logger.Log(
                "YEAR MONTH FOLDER ID : "
                + folderId);
        }


        public void RegisterEnableFolder(
    ISnowflakeRepository repository,
    ClientInventoryContext client,
    EnableInventoryContext enable)
        {
            FolderRecord folder =
                new FolderRecord();

            folder.HeaderId =
                enable.HeaderId;

            folder.ParentFolderId =
                null;

            folder.FolderLevel =
                FolderLevels.Enable;

            folder.FeedName =
                enable.EnableName;

            folder.YearMonth =
                null;

            folder.FolderName =
                enable.EnableName;

            folder.FolderPath =
                enable.FolderPath;

            folder.FolderHash =
                enable.FolderHash;

            folder.FolderStatus =
                StatusConstants.FileStatus.New;

            folder.ActiveFlag =
                "Y";

            folder.CreatedBy =
                Environment.UserName;

            long folderId =
                repository.Folder.GetOrCreate(
                    folder);

            if (folderId <= 0)
            {
                throw new ApplicationException(
                    "Unable to retrieve Enable Folder ID.");
            }

            enable.EnableFolderId =
                folderId;

            foreach (YearMonthInventoryContext yearMonth
                in enable.YearMonths)
            {
                yearMonth.EnableFolderId =
                    folderId;
            }

            _context.ActivityLogger.Log(
    CreateFolderActivity(
        enable.HeaderId,
        folderId,
        "Enable Folder Registered"));

            _context.Logger.Log(
                "ENABLE FOLDER ID : "
                + folderId);
        }


        private ActivityRecord CreateFolderActivity(
    long headerId,
    long folderId,
    string message)
        {
            ActivityRecord activity =
                new ActivityRecord();

            activity.HeaderId =
                headerId;

            activity.FolderId =
                folderId;

            activity.ActivityType =
                StatusConstants.ActivityType.Folder;

            activity.ActivityStatus =
                "SUCCESS";

            activity.ActivityMessage =
                message;

            activity.ExecutedBy =
                Environment.UserName;

            activity.DurationSeconds = 0;

            return activity;
        }


        public void RegisterHeader(
    ISnowflakeRepository repository,
    ClientInventoryContext client)
        {
            HeaderRecord header =
                new HeaderRecord();

            header.ClientCode =
                client.ClientCode;

            header.ClientName =
                client.ClientName;

            header.SourceSystem =
                client.SourceSystem;

            header.RootFolder =
                client.ClientRootFolder;

            header.ActiveFlag = "Y";

            _context.Logger.Log(
                "Getting Header for : "
                + client.ClientName);

            long headerId =
                repository.Header.GetOrCreate(
                    header);

            if (headerId <= 0)
            {
                throw new ApplicationException(
                    "Unable to retrieve HEADER_ID.");
            }

            foreach (EnableInventoryContext enable
                in client.Enables)
            {
                enable.HeaderId = headerId;

                foreach (YearMonthInventoryContext yearMonth
                    in enable.YearMonths)
                {
                    yearMonth.HeaderId =
                        headerId;
                }
            }

            ActivityRecord activity =
                new ActivityRecord();

            activity.HeaderId =
                headerId;

            activity.ActivityType =
                StatusConstants.ActivityType.Header;

            activity.ActivityStatus =
                "SUCCESS";

            activity.ActivityMessage =
                "Header Registered";

            activity.ExecutedBy =
                Environment.UserName;

            activity.DurationSeconds = 0;

            _context.ActivityLogger.Log(activity);

            _context.Logger.Log(
                "HEADER ID : "
                + headerId);
        }


    }
}