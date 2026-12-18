using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Management;

namespace DbRamSaver.Core
{
    public sealed class ProcessInfo
    {
        public int Pid;
        /// <summary>Windows session the process runs in; 0 is the non-interactive services session.</summary>
        public int SessionId;
        /// <summary>Executable name including ".exe".</summary>
        public string Name;
    }

    public interface IProcessSource
    {
        IReadOnlyList<ProcessInfo> List();
        /// <summary>Command line of a process, or null if it is gone or cannot be read.</summary>
        string GetCommandLine(int pid);
    }

    /// <summary>Counts running processes that match the configured client definitions.</summary>
    public sealed class ClientTracker
    {
        private readonly IProcessSource _source;
        // Command lines are expensive to read, so they are cached for as long as the PID lives.
        private readonly Dictionary<int, KeyValuePair<string, string>> _commandLines = new Dictionary<int, KeyValuePair<string, string>>();

        public ClientTracker(IProcessSource source) => _source = source;

        /// <summary>Returns, per provider id, how many client processes currently target it.</summary>
        public Dictionary<string, int> CountByTarget(IReadOnlyList<ClientDefinition> clients) => CountByTarget(clients, out _);

        /// <summary>As above, and also which sessions those client processes run in.</summary>
        public Dictionary<string, int> CountByTarget(IReadOnlyList<ClientDefinition> clients,
            out Dictionary<string, HashSet<int>> sessions)
        {
            sessions = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            var processes = _source.List();
            var live = new Dictionary<int, string>();
            foreach (var p in processes) live[p.Pid] = p.Name;
            foreach (var pid in _commandLines.Keys.ToList())
                if (!live.TryGetValue(pid, out var name) || !Same(name, _commandLines[pid].Key))
                    _commandLines.Remove(pid);

            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var client in clients)
            {
                if (!client.Enabled) continue;
                var matching = processes.Where(p => Matches(client, p)).ToList();
                if (matching.Count == 0) continue;
                foreach (var target in client.Targets.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    counts[target] = (counts.TryGetValue(target, out var n) ? n : 0) + matching.Count;
                    if (!sessions.TryGetValue(target, out var set)) sessions[target] = set = new HashSet<int>();
                    set.UnionWith(matching.Select(p => p.SessionId));
                }
            }
            return counts;
        }

        public bool Matches(ClientDefinition client, ProcessInfo process)
        {
            if (client.ProcessNames.Any(n => Same(WithExe(n), process.Name)))
                return string.IsNullOrEmpty(client.CommandLineContains) || CommandLineContains(process, client.CommandLineContains);

            if (!string.IsNullOrEmpty(client.JavaCommandLineContains) &&
                (Same(process.Name, "java.exe") || Same(process.Name, "javaw.exe")))
                return CommandLineContains(process, client.JavaCommandLineContains);

            return false;
        }

        private bool CommandLineContains(ProcessInfo process, string text)
        {
            if (!_commandLines.TryGetValue(process.Pid, out var cached))
            {
                var line = _source.GetCommandLine(process.Pid);
                if (line == null) return false; // not cached: try again on the next scan
                _commandLines[process.Pid] = cached = new KeyValuePair<string, string>(process.Name, line);
            }
            return cached.Value.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string WithExe(string name) =>
            name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    public sealed class WindowsProcessSource : IProcessSource
    {
        public IReadOnlyList<ProcessInfo> List()
        {
            var result = new List<ProcessInfo>();
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    try { result.Add(new ProcessInfo { Pid = p.Id, SessionId = p.SessionId, Name = p.ProcessName + ".exe" }); }
                    catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception || ex is NotSupportedException)
                    {
                        /* exited or inaccessible while we were looking */
                    }
                }
            return result;
        }

        public string GetCommandLine(int pid)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT CommandLine FROM Win32_Process WHERE ProcessId=" + pid.ToString(CultureInfo.InvariantCulture)))
                using (var results = searcher.Get())
                    foreach (ManagementObject mo in results)
                        using (mo) return mo["CommandLine"] as string;
            }
            catch (ManagementException) { }
            return null;
        }
    }

    /// <summary>
    /// Raises an event whenever any process starts or exits. Only used as a hint to rescan
    /// sooner; the periodic scan is what decides. Needs administrative rights.
    /// </summary>
    public sealed class ProcessWatcher : IDisposable
    {
        private readonly List<ManagementEventWatcher> _watchers = new List<ManagementEventWatcher>();

        public ProcessWatcher(Action changed, ILog log)
        {
            foreach (var trace in new[] { "Win32_ProcessStartTrace", "Win32_ProcessStopTrace" })
            {
                ManagementEventWatcher watcher = null;
                try
                {
                    watcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM " + trace));
                    watcher.EventArrived += (s, e) => { e.NewEvent.Dispose(); changed(); };
                    watcher.Start();
                    _watchers.Add(watcher);
                }
                catch (Exception ex) when (ex is ManagementException || ex is UnauthorizedAccessException || ex is System.Runtime.InteropServices.COMException)
                {
                    watcher?.Dispose();
                    log.Warn($"{trace} events are unavailable ({ex.Message.Trim()}); relying on periodic scans.");
                }
            }
        }

        public void Dispose()
        {
            foreach (var w in _watchers)
            {
                try { w.Stop(); } catch (ManagementException) { }
                w.Dispose();
            }
            _watchers.Clear();
        }
    }
}
