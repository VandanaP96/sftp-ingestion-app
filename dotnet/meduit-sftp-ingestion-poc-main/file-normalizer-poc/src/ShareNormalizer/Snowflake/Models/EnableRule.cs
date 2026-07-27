using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Meduit.ShareNormalizer.Snowflake.Models
{
    public class EnableRule
    {
        public string SourceSystem { get; set; }

        public string Client { get; set; }

        public string EnableName { get; set; }

        public string FileType { get; set; }

        public string FilePattern { get; set; }

        public Regex CompiledRegex { get; set; }

        public string OriginalPattern { get; set; }
    }
}
