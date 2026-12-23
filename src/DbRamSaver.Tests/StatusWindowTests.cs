using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using DbRamSaver.Core;
using Xunit;

namespace DbRamSaver.Tests
{
    public class StatusWindowTests
    {
        private sealed class FakeLauncher : IStatusWindowLauncher
        {
            public readonly List<string> Launched = new List<string>();
            public void Launch(int sessionId, string groupId)
            {
                lock (Launched) Launched.Add(sessionId + ":" + groupId);
            }
        }

        private sealed class FailingLauncher : IStatusWindowLauncher
        {
            public int Calls;
            public void Launch(int sessionId, string groupId)
            {
                Interlocked.Increment(ref Calls);
                throw new InvalidOperationException("WTSQueryUserToken failed");
            }
        }

        private readonly FakeLauncher _launcher = new FakeLauncher();
        private readonly StatusWindows _windows;
        private int[] _sessions = { 1 };

        public StatusWindowTests() => _windows = new StatusWindows(_launcher, new NullLog());

        private void State(string state, string group = "mssql") =>
            _windows.Update(new StatusChanged { Groups = { new GroupSnapshot { Id = group, State = state } } }, id => _sessions);

        [Fact]
        public void Opens_when_a_group_begins_to_start()
        {
            State("Stopped");
            State("Starting");
            Assert.Equal(new[] { "1:mssql" }, _launcher.Launched);
        }

        [Theory]
        [InlineData("Ready")]
        [InlineData("Grace")]
        [InlineData("Hold")]
        [InlineData("External")]
        public void Does_not_open_when_the_database_is_already_up(string state)
        {
            State(state);
            Assert.Empty(_launcher.Launched);
        }

        [Fact]
        public void Does_not_open_when_the_client_is_reopened_during_the_grace_period()
        {
            State("Starting");
            State("Ready");
            _launcher.Launched.Clear();
            State("Grace");
            State("Ready");
            Assert.Empty(_launcher.Launched);
        }

        [Fact]
        public void Does_not_open_a_second_time_while_the_same_start_is_going_on()
        {
            State("Starting");
            State("Starting"); // progress update, or the automatic second attempt
            State("Starting");
            Assert.Single(_launcher.Launched);
        }

        [Fact]
        public void Opens_again_for_the_next_start()
        {
            State("Starting");
            State("Ready");
            State("Stopped");
            State("Starting");
            Assert.Equal(2, _launcher.Launched.Count);
        }

        [Fact]
        public void Each_group_has_its_own_window()
        {
            State("Starting", "mssql");
            State("Starting", "oracle");
            Assert.Equal(new[] { "1:mssql", "1:oracle" }, _launcher.Launched);
        }

        [Fact]
        public void Opens_in_the_session_of_the_client()
        {
            _sessions = new[] { 3 };
            State("Starting");
            Assert.Equal(new[] { "3:mssql" }, _launcher.Launched);
        }

        [Fact]
        public void Nothing_is_launched_without_an_interactive_session()
        {
            _sessions = new[] { 0 };
            State("Starting");
            Assert.Empty(_launcher.Launched);
        }

        [Fact]
        public void A_launcher_that_throws_is_contained()
        {
            var failing = new FailingLauncher();
            var windows = new StatusWindows(failing, new NullLog());
            windows.Update(new StatusChanged { Groups = { new GroupSnapshot { Id = "mssql", State = "Starting" } } }, id => new[] { 1 });
            Assert.Equal(1, failing.Calls);
        }

        [Fact]
        public void A_second_window_for_the_same_group_cannot_take_the_name()
        {
            var name = NameGuard.ForWindow("test-" + Guid.NewGuid().ToString("N"));
            using (var first = NameGuard.TryTake(name))
            {
                Assert.NotNull(first);
                Assert.Null(NameGuard.TryTake(name));
            }
            using (var afterwards = NameGuard.TryTake(name)) Assert.NotNull(afterwards);
        }

        [Fact]
        public void Client_sessions_are_reported_per_database()
        {
            var source = new Source(
                new ProcessInfo { Pid = 1, SessionId = 2, Name = "ssms.exe" },
                new ProcessInfo { Pid = 2, SessionId = 4, Name = "sqldeveloper64w.exe" });
            new ClientTracker(source).CountByTarget(ClientDefinition.BuiltIn(), out var sessions);
            Assert.Equal(new[] { 2 }, sessions["mssql"]);
            Assert.Equal(new[] { 4 }, sessions["oracle"]);
        }

        [Theory]
        [InlineData(0, "no session")]
        [InlineData(1, "launcher fails")]
        public void The_database_is_started_even_if_no_window_can_be_shown(int sessionId, string why)
        {
            var dir = Path.Combine(Path.GetTempPath(), "dbrs-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var services = new FakeServiceManager();
                services.Add("MSSQLSERVER");
                var config = new Config();
                config.Instances.Add(new ManagedInstance { Provider = "mssql", Name = "MSSQLSERVER", Services = { "MSSQLSERVER" } });
                Json.WriteFileAtomic(AppPaths.ConfigFile(dir), config);

                var provider = new StubProvider(new MssqlProvider(new FakeRegistry(), services, new FakeEventLog(), new FakeSqlProbe()));
                var processes = new Source(new ProcessInfo { Pid = 10, SessionId = sessionId, Name = "ssms.exe" });
                using (var coordinator = new Coordinator(dir, new IDatabaseProvider[] { provider }, services, new MemoryStateStore(),
                           processes, new SystemClock(), new NullLog(), new FailingLauncher()))
                {
                    coordinator.Start();
                    var watch = Stopwatch.StartNew();
                    while (!coordinator.Snapshot.Groups.Any(g => g.State == "Ready") && watch.Elapsed < TimeSpan.FromSeconds(10))
                        Thread.Sleep(50);
                    Assert.True(coordinator.Snapshot.Groups.Any(g => g.State == "Ready"), why);
                    Assert.Contains("start MSSQLSERVER", services.Calls);
                }
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void An_invalid_config_at_startup_is_logged_once()
        {
            var dir = Path.Combine(Path.GetTempPath(), "dbrs-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(AppPaths.ConfigFile(dir), "{ \"graceMinutes\": 999 }");
                var log = new CountingLog();
                using (var coordinator = new Coordinator(dir, new IDatabaseProvider[0], new FakeServiceManager(), new MemoryStateStore(),
                           new Source(), new SystemClock(), log))
                {
                    coordinator.Start();
                    Thread.Sleep(5000); // two retries
                }
                Assert.Equal(1, log.Errors);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        private sealed class CountingLog : ILog
        {
            public int Errors;
            public void Info(string message) { }
            public void Warn(string message) { }
            public void Error(string message, Exception ex = null) => Interlocked.Increment(ref Errors);
        }

        private sealed class Source : IProcessSource
        {
            private readonly ProcessInfo[] _processes;
            public Source(params ProcessInfo[] processes) => _processes = processes;
            public IReadOnlyList<ProcessInfo> List() => _processes;
            public string GetCommandLine(int pid) => "";
        }
    }

    public class OracleAutostartTests : IDisposable
    {
        private const string Key = @"SOFTWARE\ORACLE\KEY_OraDB19Home1";
        private const string Name = "ORA_ORCL_AUTOSTART";

        private sealed class Editor : IRegistryEditor
        {
            private readonly FakeRegistry _registry;
            public readonly List<string> Calls = new List<string>();
            public Editor(FakeRegistry registry) => _registry = registry;
            public void SetValue(string path, bool wow32, string name, string value)
            {
                Calls.Add($"set {name} {value}");
                _registry.Set(path, name, value, wow32);
            }
            public void DeleteValue(string path, bool wow32, string name)
            {
                Calls.Add("delete " + name);
                ((Dictionary<string, string>)_registry.GetValues(path, wow32)).Remove(name);
            }
        }

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbrs-test-" + Guid.NewGuid().ToString("N"));
        private readonly FakeRegistry _registry = new FakeRegistry();
        private readonly MemoryStateStore _state = new MemoryStateStore();
        private readonly Editor _editor;
        private readonly Applier _applier;

        public OracleAutostartTests()
        {
            Directory.CreateDirectory(_dir);
            _registry.Set(Key, "ORACLE_HOME", @"C:\app\oracle\product\19.0.0\dbhome_1");
            _registry.Set(Key, "ORACLE_HOME_NAME", "OraDB19Home1");
            var services = new FakeServiceManager();
            services.Add("OracleOraDB19Home1TNSListener", "OracleServiceORCL");
            _editor = new Editor(_registry);
            var provider = new OracleProvider(_registry, services, new FakeFileSystem(), new FakeCommandRunner(), new FakeClock());
            _applier = new Applier(services, _state, new IDatabaseProvider[] { provider }, new NullLog(), _registry, _editor);
        }

        public void Dispose() => Directory.Delete(_dir, true);

        private void Apply(params string[] keys) =>
            _applier.Apply(_applier.FromSelection(new Config(), keys), Path.Combine(_dir, "config.json"), stopNow: false);

        private string Value => _registry.GetValues(Key).TryGetValue(Name, out var v) ? v : null;

        [Fact]
        public void A_selected_database_gets_autostart_enabled_and_restored_on_uninstall()
        {
            _registry.Set(Key, Name, "FALSE");
            Apply("oracle:ORCL");
            Assert.Equal("TRUE", Value);
            Assert.Equal("FALSE", Assert.Single(_state.Read().RegistryOriginals).Value);
            Assert.Equal(0, _applier.RestoreAll());
            Assert.Equal("FALSE", Value);
            Assert.Empty(_state.Read().RegistryOriginals);
        }

        [Fact]
        public void A_value_that_did_not_exist_is_removed_again()
        {
            Apply("oracle:ORCL");
            Assert.Equal("TRUE", Value);
            _applier.RestoreAll();
            Assert.Null(Value);
        }

        [Fact]
        public void A_value_that_is_already_TRUE_is_never_touched()
        {
            _registry.Set(Key, Name, "TRUE");
            Apply("oracle:ORCL");
            _applier.RestoreAll();
            Assert.Empty(_editor.Calls);
            Assert.Equal("TRUE", Value);
        }

        [Fact]
        public void Running_setup_again_keeps_the_first_original()
        {
            _registry.Set(Key, Name, "FALSE");
            Apply("oracle:ORCL");
            Apply("oracle:ORCL");
            Assert.Equal("FALSE", Assert.Single(_state.Read().RegistryOriginals).Value);
        }

        [Fact]
        public void Unticking_the_database_restores_the_value()
        {
            _registry.Set(Key, Name, "FALSE");
            Apply("oracle:ORCL");
            Apply();
            Assert.Equal("FALSE", Value);
        }

        [Fact]
        public void A_value_changed_by_the_user_afterwards_is_left_alone()
        {
            _registry.Set(Key, Name, "FALSE");
            Apply("oracle:ORCL");
            _registry.Set(Key, Name, "MANUAL");
            _applier.RestoreAll();
            Assert.Equal("MANUAL", Value);
        }
    }
}
