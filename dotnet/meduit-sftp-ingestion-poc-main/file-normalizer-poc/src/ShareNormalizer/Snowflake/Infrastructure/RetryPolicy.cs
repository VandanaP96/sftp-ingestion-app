using System;
using System.Threading;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class RetryPolicy
    {
        private readonly Logger _logger;

        private readonly RetryOptions _options;

        public RetryPolicy(
            Logger logger,
            RetryOptions options)
        {
            if (logger == null)
                throw new ArgumentNullException("logger");

            if (options == null)
                throw new ArgumentNullException("options");

            _logger = logger;
            _options = options;
        }

        public void Execute(
            Action action,
            string operationName)
        {
            if (action == null)
                throw new ArgumentNullException("action");

            Exception lastException = null;

            for (int attempt = 1;
                 attempt <= _options.MaxAttempts;
                 attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (Exception ex)
                {
                    lastException = ex;

                    _logger.Log(
                        string.Format(
                            "{0} failed. Attempt {1} of {2}.",
                            operationName,
                            attempt,
                            _options.MaxAttempts));

                    if (attempt < _options.MaxAttempts)
                    {
                        Thread.Sleep(
                            ComputeDelayMilliseconds(attempt));
                    }
                }
            }

            throw lastException;
        }

        // RetryDelayMilliseconds as-is when RetryUseExponentialBackoff is off; otherwise doubled per
        // attempt (RetryDelayMilliseconds * 2^(attempt-1)) so a flaky Snowflake call backs off instead
        // of hammering it at a fixed interval.
        private int ComputeDelayMilliseconds(int attempt)
        {
            if (!_options.UseExponentialBackoff)
                return _options.DelayMilliseconds;

            return _options.DelayMilliseconds * (int)Math.Pow(2, attempt - 1);
        }

        public T Execute<T>(
            Func<T> func,
            string operationName)
        {
            if (func == null)
                throw new ArgumentNullException("func");

            Exception lastException = null;

            for (int attempt = 1;
                 attempt <= _options.MaxAttempts;
                 attempt++)
            {
                try
                {
                    return func();
                }
                catch (Exception ex)
                {
                    lastException = ex;

                    _logger.Log(
                        string.Format(
                            "{0} failed. Attempt {1} of {2}.",
                            operationName,
                            attempt,
                            _options.MaxAttempts));

                    if (attempt < _options.MaxAttempts)
                    {
                        int delay =
                            ComputeDelayMilliseconds(attempt);

                        _logger.Log(
                            string.Format(
                                "Waiting {0} ms before retry.",
                                delay));

                        Thread.Sleep(delay);
                    }
                }
            }

            throw lastException;
        }
    }
}