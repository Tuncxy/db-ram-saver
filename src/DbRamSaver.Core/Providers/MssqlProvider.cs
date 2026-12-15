using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DbRamSaver.Core
{
    public sealed class MssqlProvider : IDatabaseProvider
    {
        private const string InstanceNamesKey = @"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL";
        private const int ReadyForConnectionsEventId = 17126;

        private readonly IRegistry _registry;
        private readonly IServiceManager _services;
        private readonly IEventLogReader _events;
        private readonly ISqlProbe _probe;
        private readonly ReadinessOptions _options;

        public MssqlProvider(IRegistry registry, IServiceManager services, IEventLogReader events,
                             ISqlProbe probe, ReadinessOptions options = null)
        {
            _registry = registry;
            _services = services;
            _events = events;
            _probe = probe;
            _options = options ?? new ReadinessOptions();
        }

        public string Id => ServiceNameRules.Mssql;
        public string DisplayName => "SQL Server";

        public static string EngineService(string instance) =>
            IsDefault(instance) ? "MSSQLSERVER" : "MSSQL$" + instance;

        private static bool IsDefault(string instance) =>
            string.Equals(instance, "MSSQLSERVER", StringComparison.OrdinalIgnoreCase);

        public IReadOnlyList<DbInstance> Detect()
        {
            var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var wow in new[] { false, true })
                foreach (var name in _registry.GetValues(InstanceNamesKey, wow).Keys)
                    names.Add(name);

            var existing = new HashSet<string>(_services.GetServiceNames(), StringComparer.OrdinalIgnoreCase);
            var result = new List<DbInstance>();
            foreach (var name in names)
            {
                var engine = EngineService(name);
                // A registry entry without a service is a leftover of an uninstalled instance.
                if (!existing.Contains(engine) || !ServiceNameRules.IsManageable(Id, engine)) continue;

                var optional = IsDefault(name)
                    ? new[] { "SQLSERVERAGENT", "MSSQLFDLauncher", "MSSQLLaunchpad", "SQLTELEMETRY" }
                    : new[] { "SQLAgent$" + name, "MSSQLFDLauncher$" + name, "MSSQLLaunchpad$" + name, "SQLTELEMETRY$" + name };

                result.Add(new DbInstance
                {
                    ProviderId = Id,
                    Name = name,
                    Services = new List<string> { engine },
                    OptionalServices = optional.Where(existing.Contains).ToList()
                });
            }
            return result;
        }

        public IReadOnlyList<string> GetStartOrder(DbInstance instance) =>
            instance.Services.Concat(instance.ExtraServices).ToList();

        public IReadOnlyList<string> GetStopOrder(DbInstance instance) =>
            instance.OptionalServices.Concat(instance.ExtraServices)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Concat(instance.Services.AsEnumerable().Reverse())
                .ToList();

        public async Task<ReadinessResult> WaitUntilReadyAsync(DbInstance instance, DateTime startedAt,
            IProgress<string> progress, CancellationToken ct)
        {
            var engine = EngineService(instance.Name);
            var watch = Stopwatch.StartNew();
            progress?.Report("WaitingMssql|" + instance.Name);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (_services.GetState(engine) == ServiceRunState.Running)
                {
                    // Event log first (cheap and precise); a connection attempt is the fallback.
                    if (_events.HasApplicationEvent(engine, ReadyForConnectionsEventId, startedAt))
                        return ReadinessResult.Ready("event 17126");
                    if (_probe.ServerResponds(instance.Name))
                        return ReadinessResult.Ready("connection probe");
                }
                if (watch.Elapsed >= _options.Timeout)
                    return ReadinessResult.Unverified("timeout waiting for " + engine);
                await Task.Delay(_options.PollInterval, ct).ConfigureAwait(false);
            }
        }

        public IReadOnlyList<string> CheckPrerequisites(DbInstance instance)
        {
            var warnings = new List<string>();
            foreach (var s in instance.Services)
                if (_services.GetStartType(s) == ServiceStartType.Disabled)
                    warnings.Add("ServiceDisabled:" + s);
            return warnings;
        }

        public static bool IsLocalDbInstalled(IRegistry registry) =>
            registry.GetSubKeyNames(@"SOFTWARE\Microsoft\Microsoft SQL Server Local DB\Installed Versions").Count > 0;
    }
}
