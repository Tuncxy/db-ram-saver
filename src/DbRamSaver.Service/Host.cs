using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceProcess;
using DbRamSaver.Core;

namespace DbRamSaver.Service
{
    /// <summary>Wires the coordinator, the process watcher and the pipe server together.</summary>
    internal sealed class Host : IDisposable
    {
        private readonly Coordinator _coordinator;
        private readonly PipeServer _pipe;
        private readonly ProcessWatcher _watcher;

        public Host(string dataDir, string pipeName, bool dryRun, ILog log)
        {
            IServiceManager services = new WindowsServiceManager();
            if (dryRun) services = new DryRunServiceManager(services, log);

            IReadOnlyList<IDatabaseProvider> providers = Providers.Create(new WindowsRegistry(), services, new WindowsFileSystem());
            if (dryRun) providers = providers.Select(p => (IDatabaseProvider)new DryRunProvider(p)).ToList();

            _coordinator = new Coordinator(dataDir, providers, services, new FileStateStore(dataDir),
                new WindowsProcessSource(), new SystemClock(), log,
                dryRun ? null : new SessionWindowLauncher());
            _pipe = new PipeServer(pipeName, () => _coordinator.Snapshot, _coordinator.Handle, log);
            _coordinator.Published += _pipe.Broadcast;
            _coordinator.Start();
            _pipe.Start();
            _watcher = new ProcessWatcher(_coordinator.NotifyProcessesChanged, log);
        }

        public void Reconcile(string reason) => _coordinator.RequestReconcile(reason);

        public void Dispose()
        {
            _watcher.Dispose();
            _pipe.Dispose();
            _coordinator.Dispose();
        }
    }

    internal sealed class WindowsService : ServiceBase
    {
        private Host _host;
        private ILog _log;

        public WindowsService()
        {
            ServiceName = AppPaths.ServiceName;
            CanHandlePowerEvent = true;
            CanHandleSessionChangeEvent = true;
            CanShutdown = true;
        }

        protected override void OnStart(string[] args)
        {
            var dataDir = AppPaths.DefaultDataDir;
            _log = new FileLog(AppPaths.LogDir(dataDir));
            _log.Info("Service starting.");
            _host = new Host(dataDir, AppPaths.DefaultPipeName, dryRun: false, log: _log);
        }

        protected override void OnStop()
        {
            // Database services are deliberately left as they are.
            _log?.Info("Service stopping.");
            _host?.Dispose();
            _host = null;
        }

        protected override void OnShutdown() => OnStop();

        protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
        {
            switch (powerStatus)
            {
                case PowerBroadcastStatus.ResumeAutomatic:
                case PowerBroadcastStatus.ResumeCritical:
                case PowerBroadcastStatus.ResumeSuspend:
                    _host?.Reconcile("resume (" + powerStatus + ")");
                    break;
            }
            return base.OnPowerEvent(powerStatus);
        }

        protected override void OnSessionChange(SessionChangeDescription change)
        {
            if (change.Reason == SessionChangeReason.SessionLogon) _host?.Reconcile("logon");
            base.OnSessionChange(change);
        }
    }
}
