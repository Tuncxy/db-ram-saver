using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DbRamSaver.Core
{
    public sealed class StartResult
    {
        public bool Success;
        public bool Verified;
        public bool OwnsAny;
        public string Error;
    }

    public sealed class StopResult
    {
        public bool Success;
        public string Error;
        public long FreedBytes;
    }

    /// <summary>Executes the effects requested by a group's state machine against the service manager.</summary>
    public sealed class GroupOperations
    {
        private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(3);

        private readonly IDatabaseProvider _provider;
        private readonly IReadOnlyList<ManagedInstance> _instances;
        private readonly IServiceManager _services;
        private readonly IStateStore _state;
        private readonly IClock _clock;
        private readonly ILog _log;
        private readonly Dictionary<string, DateTime> _startedAt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public GroupOperations(IDatabaseProvider provider, IReadOnlyList<ManagedInstance> instances,
            IServiceManager services, IStateStore state, IClock clock, ILog log)
        {
            _provider = provider;
            _instances = instances;
            _services = services;
            _state = state;
            _clock = clock;
            _log = log;
        }

        private string Id => _provider.Id;
        private TimeSpan StopTimeout => TimeSpan.FromMinutes(Id == ServiceNameRules.Oracle ? 3 : 2);

        private List<string> Owned() => _state.Read().Group(Id).OwnedServices.ToList();

        private void Own(string service) => _state.Update(s =>
        {
            var owned = s.Group(Id).OwnedServices;
            if (!owned.Contains(service, StringComparer.OrdinalIgnoreCase)) owned.Add(service);
        });

        private void Disown(string service) => _state.Update(s =>
            s.Group(Id).OwnedServices.RemoveAll(x => string.Equals(x, service, StringComparison.OrdinalIgnoreCase)));

        private bool IsActive(string service)
        {
            var state = _services.GetState(service);
            return state != ServiceRunState.Stopped && state != ServiceRunState.NotFound;
        }

        /// <summary>Database engine services, i.e. everything that is always started except listeners.</summary>
        private IEnumerable<string> MainServices() =>
            _instances.SelectMany(i => i.Services).Where(s => !ServiceNameRules.IsOracleListener(s));

        public Observation Observe()
        {
            var owned = Owned();
            var main = MainServices().ToList();
            return new Observation
            {
                AnyRunning = main.Any(IsActive),
                AllRunning = _instances.SelectMany(i => i.Services).All(s => _services.GetState(s) == ServiceRunState.Running),
                OwnedRunning = main.Any(s => owned.Contains(s, StringComparer.OrdinalIgnoreCase) && IsActive(s))
            };
        }

        public void TakeOver()
        {
            foreach (var s in _instances.SelectMany(i => i.Services.Concat(i.ExtraServices)).Where(IsActive))
                if (ServiceNameRules.IsManageable(Id, s)) Own(s);
            _log.Info($"[{Id}] took over running services.");
        }

        public void ReleaseOwnership()
        {
            _startedAt.Clear();
            _state.Update(s => s.Group(Id).OwnedServices.Clear());
        }

        public async Task<StartResult> StartAsync(IProgress<string> progress, CancellationToken ct)
        {
            foreach (var managed in _instances)
            {
                var instance = DbInstance.FromConfig(managed);
                foreach (var service in _provider.GetStartOrder(instance))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!ServiceNameRules.IsManageable(Id, service))
                        return Failed($"Refusing to start '{service}': not a {Id} service.");
                    if (_services.GetState(service) == ServiceRunState.Running) continue;

                    var optional = !managed.Services.Contains(service, StringComparer.OrdinalIgnoreCase);
                    if (!_startedAt.ContainsKey(instance.Key)) _startedAt[instance.Key] = _clock.UtcNow;

                    // Ownership is recorded before the start so that a crash in between
                    // does not leave a running service that nobody will ever stop.
                    Own(service);
                    try
                    {
                        _log.Info($"[{Id}] starting {service}");
                        progress?.Report("ServiceStarting|" + service);
                        _services.Start(service, StartTimeout);
                        progress?.Report("ServiceStarted|" + service);
                    }
                    catch (Exception ex)
                    {
                        _log.Error($"[{Id}] could not start {service}", ex);
                        if (!IsActive(service)) Disown(service);
                        if (!optional) return Failed(service + ": " + Describe(ex));
                        progress?.Report("OptionalFailed|" + service);
                    }
                }
            }

            var waits = _instances
                .Select(DbInstance.FromConfig)
                .Where(i => _startedAt.ContainsKey(i.Key))
                .Select(i => _provider.WaitUntilReadyAsync(i, _startedAt[i.Key], progress, ct))
                .ToArray();
            var results = await Task.WhenAll(waits).ConfigureAwait(false);
            foreach (var r in results)
                _log.Info($"[{Id}] readiness: {(r.Verified ? "verified" : "not verified")} ({r.Detail})");

            return new StartResult { Success = true, Verified = results.All(r => r.Verified), OwnsAny = Owned().Count > 0 };
        }

        private StartResult Failed(string error) => new StartResult { Error = error, OwnsAny = Owned().Count > 0 };

        public StopResult Stop(IProgress<string> progress)
        {
            var result = new StopResult();
            var owned = new HashSet<string>(Owned(), StringComparer.OrdinalIgnoreCase);
            var known = new HashSet<string>(_instances.SelectMany(i => i.AllServices), StringComparer.OrdinalIgnoreCase);

            var order = new List<string>();
            foreach (var managed in _instances)
            {
                var instance = DbInstance.FromConfig(managed);
                var ownsMain = managed.Services.Any(s => !ServiceNameRules.IsOracleListener(s) && owned.Contains(s));
                foreach (var service in _provider.GetStopOrder(instance))
                {
                    var companion = managed.Companions.Contains(service, StringComparer.OrdinalIgnoreCase);
                    if (owned.Contains(service) || (companion && ownsMain)) order.Add(service);
                }
            }
            order = order.Distinct(StringComparer.OrdinalIgnoreCase)
                         // A listener may serve several instances: it goes after every database.
                         .OrderBy(s => ServiceNameRules.IsOracleListener(s) ? 1 : 0)
                         .ToList();

            foreach (var service in order)
            {
                if (!ServiceNameRules.IsManageable(Id, service))
                {
                    result.Error = $"Refusing to stop '{service}': not a {Id} service.";
                    return result;
                }
                if (!IsActive(service)) { Disown(service); continue; }

                if (ServiceNameRules.IsOracleListener(service) && OtherOracleDatabaseRunning())
                {
                    _log.Info($"[{Id}] leaving {service} running: another Oracle database is using it.");
                    Disown(service);
                    continue;
                }

                try
                {
                    var dependents = _services.GetActiveDependents(service);
                    var foreign = dependents.FirstOrDefault(d => !known.Contains(d) || !ServiceNameRules.IsManageable(Id, d));
                    if (foreign != null)
                    {
                        result.Error = $"{service}: the service '{foreign}' depends on it and is running. It is not managed by DB RAM Saver, so nothing was stopped.";
                        return result;
                    }
                    foreach (var dependent in dependents) StopOne(dependent, progress, result);
                    StopOne(service, progress, result);
                }
                catch (Exception ex)
                {
                    _log.Error($"[{Id}] could not stop {service}", ex);
                    result.Error = service + ": " + Describe(ex);
                    return result;
                }
            }

            _startedAt.Clear();
            _state.Update(s => s.Group(Id).OwnedServices.Clear());
            result.Success = true;
            return result;
        }

        private void StopOne(string service, IProgress<string> progress, StopResult result)
        {
            if (!IsActive(service)) return;
            var bytes = _services.GetWorkingSetBytes(service);
            _log.Info($"[{Id}] stopping {service}");
            progress?.Report("ServiceStopping|" + service);
            _services.Stop(service, StopTimeout);
            Disown(service);
            result.FreedBytes += bytes;
        }

        private bool OtherOracleDatabaseRunning() =>
            _services.GetServiceNames().Where(ServiceNameRules.IsOracleDatabase).Any(IsActive);

        private static string Describe(Exception ex)
        {
            var message = ex.Message;
            for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
                message += " " + inner.Message;
            return message;
        }
    }
}
