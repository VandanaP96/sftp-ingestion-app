using System;
using System.Text;
using System.Threading.Tasks;
using System.Collections.Generic;

using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;

namespace Meduit.ShareNormalizer.Snowflake.Repository
{
    /// <summary>
    /// Repository responsible for FILE_ACTIVITY_LOG operations.
    /// </summary>
    internal sealed class ActivityRepository : RepositoryBase
    {

        public ActivityRepository(
    SnowflakeContext context,
    ISnowflakeExecutor executor,
    Logger logger)
    : base(
        context,
        executor,
        logger)
{
}

        /// <summary>
        /// Inserts a processing activity.
        /// </summary>
        public bool Insert(
            ActivityRecord record)
        {
            string sql =
    SnowflakeSqlBuilder.InsertActivity(
        Context.Config,
        record);

return Executor.ExecuteSql(sql);
        }

        /// <summary>
        /// Updates activity status.
        /// </summary>
        public bool UpdateStatus(
            long activityId,
            string status)
        {
            string sql =
                SnowflakeSqlBuilder.UpdateActivityStatus(
                    Context.Config,
                    activityId,
                    status);

            return Executor.ExecuteSql(sql);
        }

        public void InsertBatch(
    IEnumerable<ActivityRecord> activities)
{
    InsertBatchTransaction(activities);
}

/// <summary>
/// Inserts multiple activity records using one multi-row INSERT per chunk (250 rows) instead of
/// one INSERT per record - each Insert() call was its own network round trip, which dominated
/// FILE_ACTIVITY_LOG ingestion time on large batches (every service in the pipeline buffers its
/// activity log entries and flushes them here at the end of a pass).
/// </summary>
public void InsertBatchTransaction(
    IEnumerable<ActivityRecord> activities)
{
    List<ActivityRecord> activityList =
        new List<ActivityRecord>(activities);

    if (activityList.Count == 0)
        return;

    Logger.Log(
        "Writing "
        + activityList.Count
        + " activity records...");

    const int BatchSize = 250;

    foreach (List<ActivityRecord> batch
        in SplitBatch(activityList, BatchSize))
    {
        string sql =
            SnowflakeSqlBuilder.InsertActivityBatch(
                Context.Config,
                batch);

        Executor.BeginTransaction();

        try
        {
            Executor.ExecuteSql(sql);

            Executor.CommitTransaction();
        }
        catch
        {
            Executor.RollbackTransaction();

            throw;
        }
    }

    Logger.Log(
        "Activity batch committed.");
}

private static IEnumerable<List<ActivityRecord>> SplitBatch(
    IEnumerable<ActivityRecord> activities,
    int batchSize)
{
    List<ActivityRecord> batch =
        new List<ActivityRecord>(batchSize);

    foreach (ActivityRecord activity in activities)
    {
        batch.Add(activity);

        if (batch.Count >= batchSize)
        {
            yield return batch;

            batch = new List<ActivityRecord>(batchSize);
        }
    }

    if (batch.Count > 0)
    {
        yield return batch;
    }
}


public bool ExecuteBatchInsert(
    IEnumerable<ActivityRecord> records)
{
    StringBuilder builder =
        new StringBuilder();

    bool first = true;

    foreach (ActivityRecord activity in records)
    {
        if (!first)
        {
            builder.AppendLine(";");
        }

        builder.Append(
            SnowflakeSqlBuilder.InsertActivity(
                Context.Config,
                activity));

        first = false;
    }

    return
        Executor.ExecuteSql(
            builder.ToString());
}

        /// <summary>
        /// Updates activity failure.
        /// </summary>
        public bool UpdateError(
            long activityId,
            string errorCode,
            string errorMessage)
        {
            string sql =
                SnowflakeSqlBuilder.UpdateActivityError(
                    Context.Config,
                    activityId,
                    errorCode,
                    errorMessage);

            return Executor.ExecuteSql(sql);
        }


        private static List<ActivityRecord> ToList(
    IEnumerable<ActivityRecord> activities)
{
    if (activities is List<ActivityRecord>)
        return
            (List<ActivityRecord>)activities;

    return
        new List<ActivityRecord>(
            activities);
}

    }
}