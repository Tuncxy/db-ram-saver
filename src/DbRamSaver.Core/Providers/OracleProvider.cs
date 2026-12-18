using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DbRamSaver.Core
{
    public sealed class OracleProvider : IDatabaseProvider
    {
        private const string OracleKey = @"SOFTWARE\ORACLE";
        private const string ServicePrefix = "OracleService";

        private readonly IRegistry _registry;
        private readonly IServiceManager _services;
        private readonly IFileSystem _files;
        private readonly ICommandRunner _commands;
        private readonly IClock _clock;
        private readonly ReadinessOptions _options;

        public OracleProvider(IRegistry registry, IServiceManager services, IFileSystem files,
                              ICommandRunner commands, IClock clock, ReadinessOptions options = null)
        {
            _registry = registry;
            _services = services;
            _files = files;
            _commands = commands;
            _clock = clock;
            _options = options ?? new ReadinessOptions();
        }

        public string Id => ServiceNameRules.Oracle;
        public string DisplayName => "Oracle Database";

        public sealed class OracleHome
        {
            public string KeyPath;
            public bool Wow32;
            public string Home;
            public string HomeName;
            public string Base;
            public IReadOnlyDictionary<string, string> Values;
        }

        public IReadOnlyList<OracleHome> GetHomes()
        {
            var homes = new List<OracleHome>();
            foreach (var wow in new[] { false, true })
            {
                foreach (var sub in _registry.GetSubKeyNames(OracleKey, wow))
                {
                    if (!sub.StartsWith("KEY_", StringComparison.OrdinalIgnoreCase)) continue;
                    var path = OracleKey + "\\" + sub;
                    var values = _registry.GetValues(path, wow);
                    var home = Get(values, "ORACLE_HOME");
                    var name = Get(values, "ORACLE_HOME_NAME");
                    if (home == null || name == null) continue;
                    if (homes.Any(h => string.Equals(h.HomeName, name, StringComparison.OrdinalIgnoreCase))) continue;
                    homes.Add(new OracleHome
                    {
                        KeyPath = path, Wow32 = wow, Home = home, HomeName = name,
                        Base = Get(values, "ORACLE_BASE") ?? DeriveBase(home), Values = values
                    });
                }
            }
            return homes;
        }

        private static string Get(IReadOnlyDictionary<string, string> values, string name)
        {
            foreach (var kv in values)
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            return null;
        }

        // <base>\product\<version>\<home> is the standard layout.
        private static string DeriveBase(string home)
        {
            var idx = home.IndexOf("\\product\\", StringComparison.OrdinalIgnoreCase);
            return idx > 0 ? home.Substring(0, idx) : Path.GetDirectoryName(home);
        }

        public IReadOnlyList<DbInstance> Detect()
        {
            var all = _services.GetServiceNames();
            var homes = GetHomes();
            var result = new List<DbInstance>();

            foreach (var service in all.Where(ServiceNameRules.IsOracleDatabase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var sid = service.Substring(ServicePrefix.Length);
                var home = FindHome(homes, sid);
                var listeners = all.Where(ServiceNameRules.IsOracleListener)
                                   .Where(l => home == null || IsListenerOf(l, home.HomeName))
                                   .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                                   .ToList();

                var optional = all.Where(s => string.Equals(s, "OracleVssWriter" + sid, StringComparison.OrdinalIgnoreCase)
                                           || string.Equals(s, "OracleJobScheduler" + sid, StringComparison.OrdinalIgnoreCase)
                                           || (home != null && string.Equals(s, "Oracle" + home.HomeName + "MTSRecoveryService", StringComparison.OrdinalIgnoreCase)))
                                  .ToList();

                result.Add(new DbInstance
                {
                    ProviderId = Id,
                    Name = sid,
                    Services = listeners.Concat(new[] { service }).ToList(),
                    OptionalServices = optional
                });
            }
            return result;
        }

        private static bool IsListenerOf(string service, string homeName) =>
            service.StartsWith("Oracle" + homeName + "TNSListener", StringComparison.OrdinalIgnoreCase);

        private OracleHome FindHome(IReadOnlyList<OracleHome> homes, string sid)
        {
            foreach (var h in homes)
                if (Get(h.Values, "ORA_" + sid + "_AUTOSTART") != null) return h;
            foreach (var h in homes)
                if (string.Equals(Get(h.Values, "ORACLE_SID"), sid, StringComparison.OrdinalIgnoreCase)) return h;
            return homes.Count == 1 ? homes[0] : null;
        }

        /// <summary>The ORA_&lt;SID&gt;_AUTOSTART value of an instance (Value is null if absent), or null if its home is unknown.</summary>
        public OriginalRegistryValue FindAutostart(string sid)
        {
            var home = FindHome(GetHomes(), sid);
            if (home == null) return null;
            var name = "ORA_" + sid + "_AUTOSTART";
            return new OriginalRegistryValue { Instance = sid, Key = home.KeyPath, Wow32 = home.Wow32, Name = name, Value = Get(home.Values, name) };
        }

        public IReadOnlyList<string> GetStartOrder(DbInstance instance) =>
            instance.Services.OrderBy(s => ServiceNameRules.IsOracleListener(s) ? 0 : 1)
                    .Concat(instance.ExtraServices).ToList();

        public IReadOnlyList<string> GetStopOrder(DbInstance instance) =>
            instance.OptionalServices.Concat(instance.ExtraServices)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Concat(instance.Services.OrderBy(s => ServiceNameRules.IsOracleListener(s) ? 1 : 0))
                    .ToList();

        public async Task<ReadinessResult> WaitUntilReadyAsync(DbInstance instance, DateTime startedAt,
            IProgress<string> progress, CancellationToken ct)
        {
            var sid = instance.Name;
            var home = FindHome(GetHomes(), sid);
            var alertLog = home == null ? null : FindAlertLog(home.Base, sid);
            var began = _clock.UtcNow;
            var watch = Stopwatch.StartNew();
            var opened = false;
            var registerTried = false;
            progress?.Report("WaitingOracleOpen|" + sid);

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var running = instance.Services.All(s => _services.GetState(s) == ServiceRunState.Running);
                if (running)
                {
                    if (!opened && alertLog != null)
                    {
                        opened = AlertLog.WasOpenedSince(SafeReadTail(alertLog), startedAt);
                        if (opened) progress?.Report("WaitingOracleListener|" + sid);
                    }

                    // Without a readable alert log the listener status is the only signal.
                    if ((opened || alertLog == null) && home != null)
                    {
                        if (Lsnrctl.IsReady(RunLsnrctl(home, instance), sid))
                            return ReadinessResult.Ready(opened ? "alert log + listener" : "listener");

                        if (!registerTried && _clock.UtcNow - began >= _options.RegisterAfter)
                        {
                            registerTried = true;
                            progress?.Report("OracleRegister|" + sid);
                            TryRegister(home, sid);
                        }
                    }
                }
                if (watch.Elapsed >= _options.Timeout)
                    return ReadinessResult.Unverified(opened ? "database open, listener registration not seen" : "open not seen in alert log");
                await Task.Delay(_options.PollInterval, ct).ConfigureAwait(false);
            }
        }

        public string FindAlertLog(string oracleBase, string sid)
        {
            if (string.IsNullOrEmpty(oracleBase)) return null;
            var rdbms = Path.Combine(oracleBase, "diag", "rdbms");
            var file = "alert_" + sid + ".log";
            var standard = Path.Combine(rdbms, sid.ToLowerInvariant(), sid, "trace", file);
            if (_files.FileExists(standard)) return standard;
            // DB_UNIQUE_NAME can differ from the SID.
            foreach (var db in _files.GetDirectories(rdbms))
            {
                var candidate = Path.Combine(db, sid, "trace", file);
                if (_files.FileExists(candidate)) return candidate;
            }
            return null;
        }

        private string SafeReadTail(string path)
        {
            try { return _files.ReadTail(path, 512 * 1024); }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }

        private string RunLsnrctl(OracleHome home, DbInstance instance)
        {
            var exe = Path.Combine(home.Home, "bin", "lsnrctl.exe");
            if (!_files.FileExists(exe)) return "";
            var output = "";
            foreach (var service in instance.Services.Where(ServiceNameRules.IsOracleListener))
            {
                var prefix = "Oracle" + home.HomeName + "TNSListener";
                var name = service.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && service.Length > prefix.Length
                    ? service.Substring(prefix.Length) : "";
                try
                {
                    output += _commands.Run(exe, ("status " + name).Trim(), null, Env(home, instance.Name), TimeSpan.FromSeconds(15)).Output + "\n";
                }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { }
            }
            return output;
        }

        private void TryRegister(OracleHome home, string sid)
        {
            var exe = Path.Combine(home.Home, "bin", "sqlplus.exe");
            if (!_files.FileExists(exe)) return;
            try
            {
                _commands.Run(exe, "-S -L \"/ as sysdba\"", "alter system register;\r\nexit\r\n", Env(home, sid), TimeSpan.FromSeconds(20));
            }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { /* best effort */ }
        }

        // NLS_LANG is pinned because lsnrctl localizes its messages and the output is parsed.
        internal static IDictionary<string, string> Env(OracleHome home, string sid) => new Dictionary<string, string>
        {
            ["ORACLE_HOME"] = home.Home,
            ["ORACLE_SID"] = sid,
            ["NLS_LANG"] = "AMERICAN_AMERICA.AL32UTF8"
        };

        public IReadOnlyList<string> CheckPrerequisites(DbInstance instance)
        {
            var warnings = new List<string>();
            var sid = instance.Name;
            var home = FindHome(GetHomes(), sid);
            if (home == null)
            {
                warnings.Add("OracleHomeNotFound:" + sid);
            }
            else
            {
                if (!IsTrue(Get(home.Values, "ORA_" + sid + "_AUTOSTART"))) warnings.Add("OracleAutostartDisabled:" + sid);
                if (!IsTrue(Get(home.Values, "ORA_" + sid + "_SHUTDOWN"))) warnings.Add("OracleShutdownDisabled:" + sid);
                if (string.Equals(Get(home.Values, "ORA_" + sid + "_SHUTDOWNTYPE"), "abort", StringComparison.OrdinalIgnoreCase))
                    warnings.Add("OracleShutdownAbort:" + sid);
            }
            if (!instance.Services.Any(ServiceNameRules.IsOracleListener)) warnings.Add("OracleListenerNotFound:" + sid);
            foreach (var s in instance.Services)
                if (_services.GetStartType(s) == ServiceStartType.Disabled)
                    warnings.Add("ServiceDisabled:" + s);
            return warnings;
        }

        private static bool IsTrue(string value) => string.Equals(value, "TRUE", StringComparison.OrdinalIgnoreCase);
    }
}
