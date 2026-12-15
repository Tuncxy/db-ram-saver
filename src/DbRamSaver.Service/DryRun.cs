using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DbRamSaver.Core;

namespace DbRamSaver.Service
{
    /// <summary>Simulated service manager: logs what would happen and keeps state in memory only.</summary>
    internal sealed class DryRunServiceManager : IServiceManager
    {
        private readonly IServiceManager _real;
        private readonly ILog _log;
        private readonly Dictionary<string, ServiceRunState> _states = new Dictionary<string, ServiceRunState>(StringComparer.OrdinalIgnoreCase);

        public DryRunServiceManager(IServiceManager real, ILog log)
        {
            _real = real;
            _log = log;
        }

        public IReadOnlyList<string> GetServiceNames() => _real.GetServiceNames();

        public ServiceRunState GetState(string name)
        {
            lock (_states) return _states.TryGetValue(name, out var s) ? s : ServiceRunState.Stopped;
        }

        public ServiceStartType GetStartType(string name) => ServiceStartType.Manual;

        public void SetStartType(string name, ServiceStartType type) =>
            _log.Info($"[dry-run] would set start type of {name} to {type}");

        public void Start(string name, TimeSpan timeout)
        {
            _log.Info($"[dry-run] would start {name}");
            Thread.Sleep(800);
            lock (_states) _states[name] = ServiceRunState.Running;
        }

        public void Stop(string name, TimeSpan timeout)
        {
            _log.Info($"[dry-run] would stop {name}");
            Thread.Sleep(800);
            lock (_states) _states[name] = ServiceRunState.Stopped;
        }

        public IReadOnlyList<string> GetActiveDependents(string name) => new string[0];
        public long GetWorkingSetBytes(string name) => 512L * 1024 * 1024;
    }

    internal sealed class DryRunProvider : IDatabaseProvider
    {
        private readonly IDatabaseProvider _inner;
        public DryRunProvider(IDatabaseProvider inner) => _inner = inner;

        public string Id => _inner.Id;
        public string DisplayName => _inner.DisplayName;
        public IReadOnlyList<DbInstance> Detect() => _inner.Detect();
        public IReadOnlyList<string> GetStartOrder(DbInstance i) => _inner.GetStartOrder(i);
        public IReadOnlyList<string> GetStopOrder(DbInstance i) => _inner.GetStopOrder(i);
        public IReadOnlyList<string> CheckPrerequisites(DbInstance i) => _inner.CheckPrerequisites(i);

        public async Task<ReadinessResult> WaitUntilReadyAsync(DbInstance i, DateTime startedAt, IProgress<string> progress, CancellationToken ct)
        {
            progress?.Report((Id == ServiceNameRules.Oracle ? "WaitingOracleOpen|" : "WaitingMssql|") + i.Name);
            await Task.Delay(3000, ct).ConfigureAwait(false);
            return ReadinessResult.Ready("dry-run");
        }
    }
}
