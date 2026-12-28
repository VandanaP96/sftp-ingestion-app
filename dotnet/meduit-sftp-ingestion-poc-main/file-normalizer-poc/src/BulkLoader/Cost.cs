using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Meduit.ShareNormalizer;

namespace Meduit.BulkLoader
{
    /// <summary>
    /// What the load costs in Snowflake credits, for the log, cost_log.csv and the report's Cost sheet.
    ///
    /// Two figures, and the log always says which one it is:
    ///   METERED  Snowflake's own bill (INFORMATION_SCHEMA.WAREHOUSE_METERING_HISTORY) for the warehouse during the load,
    ///            next to its usual credits per hour over the 24 hours before the load, so the spike is visible. It needs
    ///            the MONITOR privilege on the warehouse; without it Snowflake returns nothing.
    ///   SAMPLED  every minute: the warehouse's running clusters x its size's credits per hour (X-Small 1, Small 2,
    ///            Medium 4, Large 8 ...), added up over the load. Approximate (Snowflake bills per second, with a minimum
    ///            minute each time a cluster starts), and it is the whole warehouse: other work on it during the load counts.
    /// The load's own share of the warehouse is not separable from Snowflake's bill; a warehouse used only by the load
    /// makes METERED exactly the load's cost.
    /// </summary>
    internal sealed class CostMeter
    {
        private readonly Db _db;
        private readonly Logger _log;
        private readonly string _warehouse;
        private readonly double _price;
        private readonly string _csv;
        private readonly DateTime _start = DateTime.Now;
        private DateTime _lastSample = DateTime.MinValue;
        private double _sampled;
        private string _size = "";
        private int _clusters;
        private int _maxClusters;
        private int _peakClusters;
        private long _running;
        private long _queued;
        private int _queuedSamples;
        private bool _meteredTried;
        private bool _metered;
        private double _meteredCredits;
        private double _meteredCloud;
        private double _baselinePerHour = -1;
        private bool _saidNoMonitor;

        public CostMeter(Db db, Logger log, string warehouse, double pricePerCredit, string runFolder)
        {
            _db = db;
            _log = log;
            _warehouse = (warehouse ?? "").Trim().ToUpperInvariant();
            _price = pricePerCredit;
            _csv = Path.Combine(runFolder, "cost_log.csv");
            if (!File.Exists(_csv))
            {
                File.WriteAllText(_csv, "TIME,WAREHOUSE,SIZE,CLUSTERS_RUNNING,MAX_CLUSTERS,QUERIES_RUNNING,QUERIES_QUEUED,CREDITS_SAMPLED,CREDITS_METERED,FILES_LOADED,ROWS_LOADED\r\n",
                    new UTF8Encoding(false));
            }
        }

        /// <summary>Credits per hour of one running cluster of a warehouse size, as Snowflake bills a standard warehouse.</summary>
        public static double Rate(string size)
        {
            string s = (size ?? "").Replace("-", "").Replace(" ", "").ToUpperInvariant();
            switch (s)
            {
                case "XSMALL": return 1;
                case "SMALL": return 2;
                case "MEDIUM": return 4;
                case "LARGE": return 8;
                case "XLARGE": return 16;
                case "2XLARGE": case "XXLARGE": return 32;
                case "3XLARGE": case "XXXLARGE": return 64;
                case "4XLARGE": return 128;
                case "5XLARGE": return 256;
                case "6XLARGE": return 512;
                default: return 0;
            }
        }

        /// <summary>Every minute: the warehouse's running clusters, added up as credits.</summary>
        public void Sample(int filesLoaded, long rowsLoaded)
        {
            try
            {
                Dictionary<string, object> w = _db.Select("SHOW WAREHOUSES LIKE '" + _warehouse.Replace("'", "''") + "'").Find(r =>
                    string.Equals(r.S("name"), _warehouse, StringComparison.OrdinalIgnoreCase));
                if (w == null)
                {
                    return;
                }

                DateTime now = DateTime.Now;
                _size = w.S("size");
                _clusters = (int)w.L("started_clusters");
                _maxClusters = (int)w.L("max_cluster_count");
                _running = w.L("running");
                _queued = w.L("queued");
                _peakClusters = Math.Max(_peakClusters, _clusters);
                if (_queued > 0)
                {
                    _queuedSamples++;
                }

                if (_lastSample != DateTime.MinValue)
                {
                    double hours = Math.Min((now - _lastSample).TotalSeconds, 180) / 3600.0;
                    _sampled += _clusters * Rate(_size) * hours;
                }

                _lastSample = now;
                File.AppendAllText(_csv, string.Join(",", now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), _warehouse, _size,
                    _clusters.ToString(CultureInfo.InvariantCulture), _maxClusters.ToString(CultureInfo.InvariantCulture), _running.ToString(CultureInfo.InvariantCulture),
                    _queued.ToString(CultureInfo.InvariantCulture), Math.Round(_sampled, 3).ToString(CultureInfo.InvariantCulture),
                    _metered ? Math.Round(_meteredCredits, 3).ToString(CultureInfo.InvariantCulture) : "",
                    filesLoaded.ToString(CultureInfo.InvariantCulture), rowsLoaded.ToString(CultureInfo.InvariantCulture)) + "\r\n");
            }
            catch (Exception ex)
            {
                _log.Log("COST : warehouse sample skipped (" + ex.Message + ")");
            }
        }

        /// <summary>Snowflake's own metering for the warehouse since the load began, and its usual rate the day before.</summary>
        public void Metered()
        {
            try
            {
                string from = _start.AddMinutes(-_start.Minute).AddSeconds(-_start.Second).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                List<Dictionary<string, object>> r = _db.Select(
                    "SELECT SUM(CREDITS_USED) AS C, SUM(CREDITS_USED_CLOUD_SERVICES) AS CS, COUNT(*) AS N FROM TABLE(INFORMATION_SCHEMA.WAREHOUSE_METERING_HISTORY(" +
                    "DATE_RANGE_START => TO_TIMESTAMP_LTZ(?), DATE_RANGE_END => CURRENT_TIMESTAMP(), WAREHOUSE_NAME => ?))", from, _warehouse);
                bool any = r.Count > 0 && r[0].L("N") > 0;
                if (any)
                {
                    _metered = true;
                    _meteredCredits = r[0].D("C");
                    _meteredCloud = r[0].D("CS");
                    if (_baselinePerHour < 0)
                    {
                        List<Dictionary<string, object>> b = _db.Select(
                            "SELECT SUM(CREDITS_USED) AS C FROM TABLE(INFORMATION_SCHEMA.WAREHOUSE_METERING_HISTORY(" +
                            "DATE_RANGE_START => DATEADD('hour', -24, TO_TIMESTAMP_LTZ(?)), DATE_RANGE_END => TO_TIMESTAMP_LTZ(?), WAREHOUSE_NAME => ?))", from, from, _warehouse);
                        _baselinePerHour = b.Count > 0 ? b[0].D("C") / 24.0 : 0;
                    }
                }
                else if (!_meteredTried || !_saidNoMonitor)
                {
                    _saidNoMonitor = true;
                    _log.Log("COST : Snowflake returns no metering for " + _warehouse + " to this role - exact credits need the MONITOR privilege " +
                             "(an admin runs: GRANT MONITOR ON WAREHOUSE " + _warehouse + " TO ROLE <this role>). Until then the credits below are SAMPLED " +
                             "(running clusters x size rate, every minute).");
                }
            }
            catch (Exception ex)
            {
                if (!_saidNoMonitor)
                {
                    _saidNoMonitor = true;
                    _log.Log("COST : metering not readable (" + ex.Message + ") - credits below are SAMPLED (running clusters x size rate, every minute).");
                }
            }

            _meteredTried = true;
        }

        /// <summary>The COST line: credits so far, per hour, per 1,000 files, and dollars when a price is set.</summary>
        public string Line(int filesLoaded, long rowsLoaded)
        {
            double hours = Math.Max((DateTime.Now - _start).TotalHours, 1.0 / 60);
            double credits = _metered ? _meteredCredits : _sampled;
            StringBuilder s = new StringBuilder("COST : ");
            s.Append(_metered ? "METERED " : "SAMPLED ").Append(Math.Round(credits, 2).ToString(CultureInfo.InvariantCulture)).Append(" credit(s) on ").Append(_warehouse)
                .Append(" (").Append(_size).Append(", ").Append(_clusters).Append(" of ").Append(_maxClusters).Append(" cluster(s) running now, peak ").Append(_peakClusters)
                .Append(") in ").Append(Math.Round(hours, 1).ToString(CultureInfo.InvariantCulture)).Append(" h = ")
                .Append(Math.Round(credits / hours, 2).ToString(CultureInfo.InvariantCulture)).Append(" credit(s)/hour");
            if (_metered && _baselinePerHour >= 0)
            {
                s.Append(" (usual before the load: ").Append(Math.Round(_baselinePerHour, 2).ToString(CultureInfo.InvariantCulture)).Append("/hour)");
            }

            if (!_metered && _sampled > 0)
            {
                s.Append(" [whole warehouse, approximate]");
            }

            if (filesLoaded > 0)
            {
                s.Append(", ").Append(Math.Round(credits * 1000 / filesLoaded, 2).ToString(CultureInfo.InvariantCulture)).Append(" per 1,000 files");
            }

            if (_price > 0)
            {
                s.Append(", about $").Append(Math.Round(credits * _price, 2).ToString("0.00", CultureInfo.InvariantCulture));
            }

            if (_queued > 0)
            {
                s.Append(" - ").Append(_queued).Append(" quer(ies) QUEUED on the warehouse now");
            }

            return s.ToString();
        }

        /// <summary>The report's Cost sheet.</summary>
        public void Report(XlsxWriter x, int filesLoaded, long rowsLoaded)
        {
            double hours = Math.Max((DateTime.Now - _start).TotalHours, 1.0 / 60);
            XlsxWriter.Sheet c = x.AddSheet("Cost");
            c.Headers.AddRange(new[] { "Item", "Value", "How it is measured" });
            c.AddRow("Warehouse", _warehouse, "bulkWarehouse, else snowflakeWarehouse");
            c.AddRow("Size", _size, "SHOW WAREHOUSES");
            c.AddRow("Credits per hour per running cluster", Rate(_size), "Snowflake's standard rate for the size");
            c.AddRow("Peak clusters running", _peakClusters, "sampled every minute (max " + _maxClusters + ")");
            c.AddRow("Load duration (hours)", Math.Round(hours, 2), "");
            c.AddRow("Credits SAMPLED", Math.Round(_sampled, 3), "running clusters x rate, every minute; the whole warehouse; approximate");
            c.AddRow("Credits METERED", _metered ? (object)Math.Round(_meteredCredits, 3) : "not available",
                _metered ? "INFORMATION_SCHEMA.WAREHOUSE_METERING_HISTORY, whole hours overlapping the load" : "needs MONITOR on the warehouse");
            if (_metered)
            {
                c.AddRow("  of which cloud services", Math.Round(_meteredCloud, 3), "billed only above 10% of the day's compute");
                c.AddRow("Usual credits per hour (24 h before the load)", Math.Round(_baselinePerHour, 3), "the spike = load rate minus this");
            }

            double credits = _metered ? _meteredCredits : _sampled;
            c.AddRow("Credits per hour during the load", Math.Round(credits / hours, 3), _metered ? "METERED" : "SAMPLED");
            c.AddRow("Files loaded", filesLoaded, "");
            c.AddRow("Rows loaded", rowsLoaded, "");
            c.AddRow("Credits per 1,000 files", filesLoaded > 0 ? (object)Math.Round(credits * 1000 / filesLoaded, 3) : "", "");
            c.AddRow("Price per credit (USD)", _price > 0 ? (object)_price : "not set", "bulkCreditPriceUsd");
            c.AddRow("Cost (USD)", _price > 0 ? (object)Math.Round(credits * _price, 2) : "", "credits x price");
            c.AddRow("Minutes with queries queued", _queuedSamples, "0 = the warehouse kept up; many = add clusters");
            c.AddRow("Per-minute detail", _csv, "");
        }
    }
}
