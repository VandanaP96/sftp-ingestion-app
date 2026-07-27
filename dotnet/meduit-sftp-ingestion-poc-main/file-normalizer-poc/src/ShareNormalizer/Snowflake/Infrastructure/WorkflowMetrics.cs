using System;
using System.Collections.Generic;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class WorkflowMetrics
    {
        private readonly Dictionary<string, TimeSpan> _durations =
            new Dictionary<string, TimeSpan>();

        private readonly Dictionary<string, ProgressCounter>
    _progress =
        new Dictionary<string, ProgressCounter>();

        public void Add(
            string service,
            TimeSpan elapsed)
        {
            _durations[service] = elapsed;
        }

        public ProgressCounter GetProgress(
    string service)
        {
            ProgressCounter counter;

            if (!_progress.TryGetValue(
                service,
                out counter))
            {
                counter = new ProgressCounter();

                _progress.Add(
                    service,
                    counter);
            }

            return counter;
        }

        public IReadOnlyDictionary<string, TimeSpan> Durations
        {
            get
            {
                return _durations;
            }
        }
    }
}