using Meduit.ShareNormalizer.Snowflake.Models;
using System.Collections.Generic;

namespace Meduit.ShareNormalizer.Snowflake.Services.RuleEngine
{
    public class EnableRuleCache
    {
        private readonly Dictionary<
            string,
            Dictionary<string, List<EnableRule>>>
            _cache =
            new Dictionary<
                string,
                Dictionary<string, List<EnableRule>>>();

        public void Add(
            string sourceSystem,
            string client,
            EnableRule rule)
        {
            sourceSystem =
                sourceSystem.ToUpper();

            client =
                client.ToUpper();

            if (!_cache.ContainsKey(sourceSystem))
            {
                _cache[sourceSystem] =
                    new Dictionary<string, List<EnableRule>>();
            }

            if (!_cache[sourceSystem].ContainsKey(client))
            {
                _cache[sourceSystem][client] =
                    new List<EnableRule>();
            }

            _cache[sourceSystem][client]
                .Add(rule);
        }

        public List<EnableRule> GetRules(
            string sourceSystem,
            string client)
        {
            sourceSystem =
                sourceSystem.ToUpper();

            client =
                client.ToUpper();

            if (!_cache.ContainsKey(sourceSystem))
                return new List<EnableRule>();

            if (!_cache[sourceSystem].ContainsKey(client))
                return new List<EnableRule>();

            return _cache[sourceSystem][client];
        }
    }
}