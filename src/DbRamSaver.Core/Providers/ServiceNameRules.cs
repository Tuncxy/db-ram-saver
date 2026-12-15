using System;
using System.Text.RegularExpressions;

namespace DbRamSaver.Core
{
    /// <summary>
    /// Allow-list of service name shapes. Checked when a config is applied and again
    /// before every start/stop/start-type change, so a bad config cannot point the
    /// LocalSystem service at an unrelated Windows service.
    /// </summary>
    public static class ServiceNameRules
    {
        public const string Mssql = "mssql";
        public const string Oracle = "oracle";

        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private const string Instance = @"[\p{L}\p{Nd}_#$]{1,64}";

        private static readonly Regex MssqlServices = new Regex(
            @"\A(MSSQLSERVER|SQLSERVERAGENT|MSSQLFDLauncher|MSSQLLaunchpad|SQLTELEMETRY" +
            @"|(MSSQL|SQLAgent|MSSQLFDLauncher|MSSQLLaunchpad|SQLTELEMETRY)\$" + Instance + @")\z", Options);

        private static readonly Regex OracleDatabase = new Regex(@"\AOracleService[A-Za-z0-9_$#]{1,64}\z", Options);

        private static readonly Regex OracleListener = new Regex(@"\AOracle[A-Za-z0-9_]{1,128}TNSListener[A-Za-z0-9_]{0,64}\z", Options);

        // Optional Oracle services a user may add explicitly.
        private static readonly Regex OracleOptional = new Regex(
            @"\A(OracleVssWriter[A-Za-z0-9_$#]{1,64}|OracleJobScheduler[A-Za-z0-9_$#]{1,64}|Oracle[A-Za-z0-9_]{1,128}MTSRecoveryService)\z", Options);

        public static bool IsKnownProvider(string provider) => provider == Mssql || provider == Oracle;

        public static bool IsManageable(string provider, string service)
        {
            if (string.IsNullOrEmpty(service)) return false;
            switch (provider)
            {
                case Mssql: return MssqlServices.IsMatch(service);
                case Oracle: return OracleDatabase.IsMatch(service) || OracleListener.IsMatch(service) || OracleOptional.IsMatch(service);
                default: return false;
            }
        }

        public static bool IsOracleListener(string service) => service != null && OracleListener.IsMatch(service);
        public static bool IsOracleDatabase(string service) => service != null && OracleDatabase.IsMatch(service);
    }
}
