using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DbRamSaver.Core;

namespace DbRamSaver.Tests
{
    internal sealed class FakeClock : IClock
    {
        public DateTime UtcNow { get; set; } = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        public void Advance(TimeSpan by) => UtcNow += by;
    }

    internal sealed class FakeRegistry : IRegistry
    {
        private readonly Dictionary<string, Dictionary<string, string>> _keys =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        private static string K(string path, bool wow32) => (wow32 ? "32:" : "64:") + path;

        public void Set(string path, string name, string value, bool wow32 = false)
        {
            if (!_keys.TryGetValue(K(path, wow32), out var values))
                _keys[K(path, wow32)] = values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            values[name] = value;
        }

        public IReadOnlyList<string> GetSubKeyNames(string path, bool wow32 = false)
        {
            var prefix = K(path, wow32) + "\\";
            return _keys.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        .Select(k => k.Substring(prefix.Length).Split('\\')[0]).Distinct().ToList();
        }

        public IReadOnlyDictionary<string, string> GetValues(string path, bool wow32 = false) =>
            _keys.TryGetValue(K(path, wow32), out var v) ? v : new Dictionary<string, string>();
    }

    internal sealed class FakeServiceManager : IServiceManager
    {
        public readonly Dictionary<string, ServiceRunState> States = new Dictionary<string, ServiceRunState>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, ServiceStartType> StartTypes = new Dictionary<string, ServiceStartType>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<string>> Dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> FailStart = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> FailStop = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Calls = new List<string>();
        public Action<string> BeforeStart = null;

        public void Add(params string[] names)
        {
            foreach (var n in names) { States[n] = ServiceRunState.Stopped; StartTypes[n] = ServiceStartType.Automatic; }
        }

        public IReadOnlyList<string> GetServiceNames() => States.Keys.ToList();
        public ServiceRunState GetState(string name) => States.TryGetValue(name, out var s) ? s : ServiceRunState.NotFound;
        public ServiceStartType GetStartType(string name) => StartTypes.TryGetValue(name, out var s) ? s : ServiceStartType.Unknown;
        public void SetStartType(string name, ServiceStartType type)
        {
            Calls.Add($"set {name} {type}");
            StartTypes[name] = type;
        }

        public void Start(string name, TimeSpan timeout)
        {
            BeforeStart?.Invoke(name);
            Calls.Add("start " + name);
            if (FailStart.Contains(name)) throw new InvalidOperationException("boom " + name);
            States[name] = ServiceRunState.Running;
        }

        public void Stop(string name, TimeSpan timeout)
        {
            Calls.Add("stop " + name);
            if (FailStop.Contains(name)) throw new TimeoutException("stuck " + name);
            States[name] = ServiceRunState.Stopped;
        }

        public IReadOnlyList<string> GetActiveDependents(string name) =>
            Dependents.TryGetValue(name, out var d)
                ? d.Where(x => GetState(x) != ServiceRunState.Stopped).ToList()
                : new List<string>();

        public long GetWorkingSetBytes(string name) => GetState(name) == ServiceRunState.Running ? 1000 : 0;
    }

    internal sealed class FakeFileSystem : IFileSystem
    {
        private readonly Dictionary<string, string> _files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public void AddFile(string path, string content = "") => _files[path] = content;
        public bool FileExists(string path) => _files.ContainsKey(path);
        public bool DirectoryExists(string path) => _files.Keys.Any(f => f.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase));
        public IReadOnlyList<string> GetDirectories(string path) =>
            _files.Keys.Where(f => f.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase))
                  .Select(f => f.Substring(path.Length + 1)).Where(r => r.Contains("\\"))
                  .Select(r => Path.Combine(path, r.Split('\\')[0])).Distinct().ToList();
        public IReadOnlyList<string> GetFiles(string path, string pattern, bool recursive) => new List<string>();
        public string ReadTail(string path, int maxBytes) => _files[path];
    }

    internal sealed class FakeCommandRunner : ICommandRunner
    {
        public readonly List<string> Calls = new List<string>();
        public Func<string, string, string> Respond = (exe, args) => "";
        public readonly List<IDictionary<string, string>> Environments = new List<IDictionary<string, string>>();
        public CommandResult Run(string exe, string arguments, string stdin, IDictionary<string, string> environment, TimeSpan timeout)
        {
            Environments.Add(environment);
            Calls.Add(Path.GetFileName(exe) + " " + arguments + (stdin == null ? "" : " <<" + stdin));
            return new CommandResult { Output = Respond(Path.GetFileName(exe), arguments) };
        }
    }

    internal sealed class FakeEventLog : IEventLogReader
    {
        public Func<string, int, DateTime, bool> Has = (s, i, t) => false;
        public bool HasApplicationEvent(string source, int eventId, DateTime sinceUtc) => Has(source, eventId, sinceUtc);
    }

    internal sealed class FakeSqlProbe : ISqlProbe
    {
        public Func<string, bool> Responds = n => false;
        public bool ServerResponds(string instanceName) => Responds(instanceName);
    }
}
