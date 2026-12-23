using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DbRamSaver.Core
{
    /// <summary>
    /// Owns one state machine per database group and drives it from a single thread:
    /// client scans, service observations, pipe commands and operation results.
    /// </summary>
    public sealed class Coordinator : IDisposable
    {
        private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MinScanInterval = TimeSpan.FromSeconds(1);

        private readonly string _configPath;
        private readonly IReadOnlyList<IDatabaseProvider> _providers;
        private readonly IServiceManager _services;
        private readonly IStateStore _state;
        private readonly ClientTracker _tracker;
        private readonly IClock _clock;
        private readonly ILog _log;
        private readonly StatusWindows _windows;
        private Dictionary<string, HashSet<int>> _clientSessions = new Dictionary<string, HashSet<int>>();

        private readonly BlockingCollection<Action> _queue = new BlockingCollection<Action>();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Dictionary<string, Group> _groups = new Dictionary<string, Group>();
        private readonly Stopwatch _sinceScan = new Stopwatch();
        private Config _config;
        private DateTime _configStamp;
        private volatile bool _processesChanged;
        private Thread _thread;
        private string _lastPublished;
        private volatile StatusChanged _snapshot = new StatusChanged();

        public event Action<ServerMessage> Published;
        public StatusChanged Snapshot => _snapshot;

        private sealed class Group
        {
            public IDatabaseProvider Provider;
            public GroupOperations Operations;
            public GroupStateMachine Machine;
            public string Progress;
            public bool PersistedPaused;
        }

        public Coordinator(string dataDir, IReadOnlyList<IDatabaseProvider> providers, IServiceManager services,
            IStateStore state, IProcessSource processes, IClock clock, ILog log, IStatusWindowLauncher launcher = null)
        {
            _windows = new StatusWindows(launcher, log);
            _configPath = AppPaths.ConfigFile(dataDir);
            _providers = providers;
            _services = services;
            _state = state;
            _tracker = new ClientTracker(processes);
            _clock = clock;
            _log = log;
        }

        public void Start()
        {
            _thread = new Thread(Loop) { Name = "Coordinator", IsBackground = true };
            _thread.Start();
        }

        public void NotifyProcessesChanged() => _processesChanged = true;

        public void RequestReconcile(string reason) => Post(() =>
        {
            _log.Info("Reconciling: " + reason);
            var counts = CountClients();
            foreach (var g in _groups.Values) Reconcile(g, counts, serviceStart: false);
        });

        public void Handle(Command command) => Post(() =>
        {
            if (command.Group == null || !_groups.TryGetValue(command.Group, out var g))
            {
                _log.Warn($"Ignoring command '{command.Action}' for unknown group '{command.Group}'.");
                return;
            }
            var m = g.Machine;
            IReadOnlyList<Effect> effects;
            switch (command.Action)
            {
                case Command.StartNow: effects = m.StartNow(); break;
                case Command.StopNow: effects = m.StopNow(); break;
                case Command.Hold: effects = m.SetHold(true); break;
                case Command.Unhold: effects = m.SetHold(false); break;
                case Command.Pause: effects = m.SetPaused(true); break;
                case Command.Resume: effects = m.SetPaused(false); break;
                case Command.TakeOver: effects = m.TakeOver(); break;
                default:
                    _log.Warn($"Ignoring unknown command '{command.Action}'.");
                    return;
            }
            _log.Info($"[{command.Group}] command {command.Action}");
            Execute(g, effects);
        });

        private void Post(Action action)
        {
            try { _queue.Add(action); }
            catch (InvalidOperationException) { /* shutting down */ }
        }

        private void Loop()
        {
            var initialized = false;
            string lastError = null;
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    if (!initialized)
                    {
                        Initialize();
                        initialized = true;
                    }

                    if (_queue.TryTake(out var action, 250, _cts.Token)) action();

                    var due = _sinceScan.Elapsed >= ScanInterval ||
                              (_processesChanged && _sinceScan.Elapsed >= MinScanInterval);
                    if (due) Scan();

                    foreach (var g in _groups.Values) Execute(g, g.Machine.Tick());
                    Publish();
                    lastError = null;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    // Retried every 2 seconds, so a lasting problem (e.g. an invalid config.json) is logged once.
                    var error = ex.GetType().Name + ": " + ex.Message;
                    if (error != lastError) _log.Error("Coordinator loop error; retrying until it is resolved", ex);
                    lastError = error;
                    _cts.Token.WaitHandle.WaitOne(2000);
                }
            }
        }

        private void Initialize()
        {
            _configStamp = Stamp();
            _config = ConfigStore.Load(_configPath);
            BuildGroups();
            var counts = CountClients();
            foreach (var g in _groups.Values) Reconcile(g, counts, serviceStart: true);
            _sinceScan.Restart();
            _log.Info($"Coordinator started with {_groups.Count} group(s).");
        }

        private DateTime Stamp() => File.Exists(_configPath) ? File.GetLastWriteTimeUtc(_configPath) : DateTime.MinValue;

        private void BuildGroups()
        {
            var wanted = _config.Instances.GroupBy(i => i.Provider).ToDictionary(x => x.Key, x => x.ToList());
            foreach (var id in _groups.Keys.Where(k => !wanted.ContainsKey(k)).ToList()) _groups.Remove(id);

            foreach (var kv in wanted)
            {
                var provider = _providers.FirstOrDefault(p => p.Id == kv.Key);
                if (provider == null) continue;
                if (!_groups.TryGetValue(kv.Key, out var g))
                    _groups[kv.Key] = g = new Group { Provider = provider, Machine = new GroupStateMachine(_clock, TimeSpan.Zero) };
                g.Operations = new GroupOperations(provider, kv.Value, _services, _state, _clock, _log);
                g.Machine.Grace = TimeSpan.FromMinutes(_config.GraceMinutes);

                foreach (var service in kv.Value.SelectMany(i => i.Services))
                {
                    var type = _services.GetStartType(service);
                    if (type != ServiceStartType.Manual && type != ServiceStartType.Unknown)
                        _log.Warn($"{service} has start type {type}, expected Manual. Another tool may have changed it.");
                }
            }
        }

        private void Reconcile(Group g, Dictionary<string, int> counts, bool serviceStart)
        {
            var id = g.Provider.Id;
            var persisted = _state.Read().Group(id);
            g.PersistedPaused = persisted.Paused;
            var clients = CountFor(counts, id);
            // "Keep running" does not survive a restart of the service (i.e. a real reboot).
            var hold = !serviceStart && g.Machine.Hold;
            var paused = serviceStart ? persisted.Paused : g.Machine.Paused;
            Execute(g, g.Machine.Reconcile(clients, g.Operations.Observe(), hold, paused));

            if (serviceStart && persisted.StopRequested)
            {
                _state.Update(s => s.Group(id).StopRequested = false);
                if (clients == 0) Execute(g, g.Machine.StopNow());
            }
        }

        private Dictionary<string, int> CountClients() => _tracker.CountByTarget(_config.Clients, out _clientSessions);

        private IReadOnlyCollection<int> SessionsFor(string id) =>
            _clientSessions.TryGetValue(id, out var sessions) ? (IReadOnlyCollection<int>)sessions : new int[0];

        private static int CountFor(Dictionary<string, int> counts, string id) => counts.TryGetValue(id, out var n) ? n : 0;

        private void Scan()
        {
            _processesChanged = false;
            _sinceScan.Restart();

            var stamp = Stamp();
            if (stamp != _configStamp && !_groups.Values.Any(g => g.Machine.Busy))
            {
                try
                {
                    _config = ConfigStore.Load(_configPath);
                    _configStamp = stamp;
                    _log.Info("Configuration reloaded.");
                    BuildGroups();
                    var fresh = CountClients();
                    foreach (var g in _groups.Values) Reconcile(g, fresh, serviceStart: false);
                }
                catch (Exception ex) when (ex is InvalidDataException || ex is System.Runtime.Serialization.SerializationException)
                {
                    _configStamp = stamp;
                    _log.Error("The new configuration is invalid; keeping the previous one", ex);
                }
                catch (IOException ex)
                {
                    _log.Warn($"Could not read updated configuration (will retry): {ex.Message}");
                }
            }

            var counts = CountClients();
            foreach (var g in _groups.Values)
            {
                if (!g.Machine.Busy) Execute(g, g.Machine.Observe(g.Operations.Observe()));
                Execute(g, g.Machine.SetClients(CountFor(counts, g.Provider.Id)));
            }
        }

        private void Execute(Group g, IReadOnlyList<Effect> effects)
        {
            var id = g.Provider.Id;
            // Pause is the only user preference that must survive a reboot.
            if (g.PersistedPaused != g.Machine.Paused)
            {
                var paused = g.Machine.Paused;
                _state.Update(s => s.Group(id).Paused = paused);
                g.PersistedPaused = paused;
            }

            foreach (var effect in effects)
            {
                var operations = g.Operations;
                var progress = new InlineProgress(p => Post(() => g.Progress = p));
                switch (effect)
                {
                    case Effect.Start:
                        g.Progress = null;
                        Task.Run(async () =>
                        {
                            StartResult result;
                            try { result = await operations.StartAsync(progress, _cts.Token).ConfigureAwait(false); }
                            catch (OperationCanceledException) { return; }
                            catch (Exception ex)
                            {
                                _log.Error($"[{id}] start failed", ex);
                                result = new StartResult { Error = ex.Message };
                            }
                            Post(() => Execute(g, g.Machine.StartFinished(result.Success, result.Verified, result.OwnsAny, result.Error)));
                        });
                        break;

                    case Effect.Stop:
                        g.Progress = null;
                        Task.Run(() =>
                        {
                            StopResult result;
                            try { result = operations.Stop(progress); }
                            catch (Exception ex)
                            {
                                _log.Error($"[{id}] stop failed", ex);
                                result = new StopResult { Error = ex.Message };
                            }
                            Post(() =>
                            {
                                if (result.Success && result.FreedBytes > 0) _log.Info($"[{id}] freed about {result.FreedBytes / (1024 * 1024)} MB");
                                Execute(g, g.Machine.StopFinished(result.Success, result.Error));
                            });
                        });
                        break;

                    case Effect.TakeOver:
                        operations.TakeOver();
                        break;

                    case Effect.ReleaseOwnership:
                        operations.ReleaseOwnership();
                        break;
                }
            }
        }

        private void Publish()
        {
            var status = new StatusChanged
            {
                Groups = _groups.Values.OrderBy(g => g.Provider.Id).Select(g => new GroupSnapshot
                {
                    Id = g.Provider.Id,
                    DisplayName = g.Provider.DisplayName,
                    State = g.Machine.State.ToString(),
                    Verified = g.Machine.Verified,
                    Clients = g.Machine.Clients,
                    Paused = g.Machine.Paused,
                    Error = g.Machine.Error,
                    Progress = g.Machine.Busy ? g.Progress : null
                }).ToList()
            };
            var json = Json.Serialize(status);
            if (json == _lastPublished) return;
            _lastPublished = json;
            _snapshot = status;
            foreach (var g in status.Groups) _log.Info($"[{g.Id}] {g.State}, clients={g.Clients}{(g.Progress == null ? "" : ", " + g.Progress)}");
            Published?.Invoke(new ServerMessage { Status = status });
            // After the snapshot is out, so a window that connects at once sees "Starting".
            _windows.Update(status, SessionsFor);
        }

        // Progress<T> would hop through the thread pool and could reorder messages.
        private sealed class InlineProgress : IProgress<string>
        {
            private readonly Action<string> _action;
            public InlineProgress(Action<string> action) => _action = action;
            public void Report(string value) => _action(value);
        }

        public void Dispose()
        {
            _cts.Cancel();
            _queue.CompleteAdding();
            _thread?.Join(TimeSpan.FromSeconds(5));
        }
    }
}
