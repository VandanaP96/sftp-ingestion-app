using Meduit.ShareNormalizer.Snowflake.Models;

namespace Meduit.ShareNormalizer.Snowflake.Services.RuleEngine
{
    internal sealed class EnableRuleLoader
    {
        private readonly Config _config;

        internal EnableRuleLoader(
            Config config)
        {
            _config = config;
        }

        public EnableRuleCache Load()
        {
            EnableRuleCache cache =
                new EnableRuleCache();

            //
            // PHASE 2
            // Read Excel here.
            //

            return cache;
        }
    }
}