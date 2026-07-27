using System.Collections.Generic;

namespace Meduit.ShareNormalizer.Snowflake.Models
{
    internal sealed class ClientInventoryContext
    {
        public string SourceSystem
        {
            get;
            set;
        }

        public string ClientName
        {
            get;
            set;
        }

        public string ClientCode
        {
            get;
            set;
        }

        public string ClientRootFolder
        {
            get;
            set;
        }

        public List<EnableInventoryContext> Enables
        {
            get;
            set;
        }

        public ClientInventoryContext()
        {
            Enables =
                new List<EnableInventoryContext>();
        }
    }
}