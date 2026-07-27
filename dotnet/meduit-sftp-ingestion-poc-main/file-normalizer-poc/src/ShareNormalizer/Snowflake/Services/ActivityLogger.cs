using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using System.Collections.Generic;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    internal sealed class ActivityLogger
    {
        private readonly ActivityBuffer _buffer;

        public ActivityLogger(
            ActivityBuffer buffer)
        {
            _buffer = buffer;
        }

        public void Log(
            ActivityRecord activity)
        {
            _buffer.Add(activity);
        }

        public void LogRange(
            IEnumerable<ActivityRecord> activities)
        {
            foreach (ActivityRecord activity in activities)
            {
                _buffer.Add(activity);
            }
        }

        public int Count
        {
            get
            {
                return _buffer.Count;
            }
        }
    }
}