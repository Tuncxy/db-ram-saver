using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace DbRamSaver.Core
{
    /// <summary>Opens the status window for a group on a user's desktop.</summary>
    public interface IStatusWindowLauncher
    {
        /// <summary>Starts the window process in the given session; throws if that is not possible.</summary>
        void Launch(int sessionId, string groupId);
    }

    /// <summary>
    /// Decides when a status window is needed: once, when a group enters Starting, in every
    /// interactive session that has a client for it open. A window that cannot be shown is
    /// only logged; the database is started regardless.
    /// </summary>
    public sealed class StatusWindows
    {
        private readonly IStatusWindowLauncher _launcher;
        private readonly ILog _log;
        private readonly Dictionary<string, string> _last = new Dictionary<string, string>();

        public StatusWindows(IStatusWindowLauncher launcher, ILog log)
        {
            _launcher = launcher;
            _log = log;
        }

        public void Update(StatusChanged status, Func<string, IReadOnlyCollection<int>> sessionsFor)
        {
            foreach (var g in status.Groups)
            {
                _last.TryGetValue(g.Id, out var before);
                _last[g.Id] = g.State;
                if (_launcher == null || g.State != "Starting" || before == "Starting") continue;

                // Session 0 belongs to services and has no desktop anyone can see.
                var sessions = sessionsFor(g.Id).Where(s => s > 0).ToList();
                if (sessions.Count == 0)
                {
                    _log.Info($"[{g.Id}] no interactive session with a client; no status window.");
                    continue;
                }

                foreach (var session in sessions)
                {
                    try
                    {
                        _launcher.Launch(session, g.Id);
                        _log.Info($"[{g.Id}] status window opened in session {session}");
                    }
                    catch (Exception ex)
                    {
                        _log.Warn($"[{g.Id}] no status window in session {session}: {ex.Message}");
                    }
                }
            }
        }
    }

    /// <summary>
    /// Holds a name for as long as it is not disposed. Unlike taking ownership of a mutex, only
    /// the existence of the object matters, so it does not depend on the calling thread.
    /// </summary>
    public sealed class NameGuard : IDisposable
    {
        private readonly Mutex _mutex;
        private NameGuard(Mutex mutex) => _mutex = mutex;

        /// <summary>Returns a guard, or null if somebody already holds the name.</summary>
        public static NameGuard TryTake(string name)
        {
            var mutex = new Mutex(false, name, out var created);
            if (created) return new NameGuard(mutex);
            mutex.Dispose();
            return null;
        }

        public static string ForWindow(string groupId) => @"Local\DbRamSaver.Notify." + groupId;

        public void Dispose() => _mutex.Dispose();
    }
}
