using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DbRamSaver.Core;
using Xunit;

namespace DbRamSaver.Tests
{
    internal sealed class MemoryStateStore : IStateStore
    {
        private string _json = Json.Serialize(new State());
        public State Read() => Json.Deserialize<State>(_json);
        public void Update(Action<State> change)
        {
            var s = Read();
            change(s);
            _json = Json.Serialize(s);
        }
    }

    internal sealed class StubProvider : IDatabaseProvider
    {
        private readonly IDatabaseProvider _inner;
        public readonly List<string> Waited = new List<string>();
        public StubProvider(IDatabaseProvider inner) => _inner = inner;
        public string Id => _inner.Id;
        public string DisplayName => _inner.DisplayName;
        public IReadOnlyList<DbInstance> Detect() => _inner.Detect();
        public IReadOnlyList<string> GetStartOrder(DbInstance i) => _inner.GetStartOrder(i);
        public IReadOnlyList<string> GetStopOrder(DbInstance i) => _inner.GetStopOrder(i);
        public IReadOnlyList<string> CheckPrerequisites(DbInstance i) => _inner.CheckPrerequisites(i);
        public Task<ReadinessResult> WaitUntilReadyAsync(DbInstance i, DateTime startedAt, IProgress<string> p, CancellationToken ct)
        {
            Waited.Add(i.Name);
            return Task.FromResult(ReadinessResult.Ready("stub"));
        }
    }

    public class GroupOperationsTests
    {
        private const string Listener = "OracleOraDB19Home1TNSListener";
        private const string Db = "OracleServiceORCL";

        private readonly FakeServiceManager _svc = new FakeServiceManager();
        private readonly MemoryStateStore _state = new MemoryStateStore();
        private readonly StubProvider _oracle;
        private readonly GroupOperations _ops;

        public GroupOperationsTests()
        {
            _svc.Add(Listener, Db);
            _oracle = new StubProvider(new OracleProvider(new FakeRegistry(), _svc, new FakeFileSystem(), new FakeCommandRunner(), new FakeClock()));
            _ops = Ops(_oracle, new ManagedInstance { Provider = "oracle", Name = "ORCL", Services = { Listener, Db } });
        }

        private GroupOperations Ops(IDatabaseProvider p, params ManagedInstance[] instances) =>
            new GroupOperations(p, instances, _svc, _state, new FakeClock(), new NullLog());

        private Task<StartResult> Start() => _ops.StartAsync(null, CancellationToken.None);

        [Fact]
        public async Task Starts_listener_then_database_and_owns_both()
        {
            var r = await Start();
            Assert.True(r.Success && r.Verified && r.OwnsAny);
            Assert.Equal(new[] { "start " + Listener, "start " + Db }, _svc.Calls);
            Assert.Equal(new[] { Listener, Db }, _state.Read().Group("oracle").OwnedServices);
        }

        [Fact]
        public async Task Ownership_is_persisted_before_the_service_is_started()
        {
            _svc.BeforeStart = name => Assert.Contains(name, _state.Read().Group("oracle").OwnedServices);
            Assert.True((await Start()).Success);
        }

        [Fact]
        public async Task Does_not_own_what_was_already_running()
        {
            _svc.States[Listener] = ServiceRunState.Running;
            await Start();
            Assert.Equal(new[] { Db }, _state.Read().Group("oracle").OwnedServices);
            _svc.Calls.Clear();
            Assert.True(_ops.Stop(null).Success);
            Assert.Equal(new[] { "stop " + Db }, _svc.Calls);
            Assert.Equal(ServiceRunState.Running, _svc.GetState(Listener));
        }

        [Fact]
        public async Task Everything_already_running_owns_nothing()
        {
            _svc.States[Listener] = _svc.States[Db] = ServiceRunState.Running;
            var r = await Start();
            Assert.True(r.Success);
            Assert.False(r.OwnsAny);
            Assert.Empty(_oracle.Waited);
        }

        [Fact]
        public async Task A_failed_start_is_reported_and_the_dead_service_is_not_owned()
        {
            _svc.FailStart.Add(Db);
            var r = await Start();
            Assert.False(r.Success);
            Assert.Contains("boom", r.Error);
            Assert.Equal(new[] { Listener }, _state.Read().Group("oracle").OwnedServices);
        }

        [Fact]
        public async Task A_failing_optional_service_does_not_fail_the_group()
        {
            _svc.Add("MSSQLSERVER", "SQLSERVERAGENT");
            _svc.FailStart.Add("SQLSERVERAGENT");
            var p = new StubProvider(new MssqlProvider(new FakeRegistry(), _svc, new FakeEventLog(), new FakeSqlProbe()));
            var ops = Ops(p, new ManagedInstance { Provider = "mssql", Name = "MSSQLSERVER", Services = { "MSSQLSERVER" }, ExtraServices = { "SQLSERVERAGENT" } });
            Assert.True((await ops.StartAsync(null, CancellationToken.None)).Success);
            Assert.Equal(new[] { "MSSQLSERVER" }, _state.Read().Group("mssql").OwnedServices);
        }

        [Fact]
        public async Task Stops_database_before_listener_and_reports_freed_memory()
        {
            await Start();
            _svc.Calls.Clear();
            var r = _ops.Stop(null);
            Assert.True(r.Success);
            Assert.Equal(2000, r.FreedBytes);
            Assert.Equal(new[] { "stop " + Db, "stop " + Listener }, _svc.Calls);
            Assert.Empty(_state.Read().Group("oracle").OwnedServices);
        }

        [Fact]
        public async Task Shared_listener_stays_up_while_an_unmanaged_database_runs()
        {
            await Start();
            _svc.Add("OracleServiceXE");
            _svc.States["OracleServiceXE"] = ServiceRunState.Running;
            _svc.Calls.Clear();
            Assert.True(_ops.Stop(null).Success);
            Assert.Equal(new[] { "stop " + Db }, _svc.Calls);
        }

        [Fact]
        public async Task An_unknown_running_dependent_blocks_the_stop()
        {
            await Start();
            _svc.Add("MyWebApp");
            _svc.States["MyWebApp"] = ServiceRunState.Running;
            _svc.Dependents[Db] = new List<string> { "MyWebApp" };
            _svc.Calls.Clear();
            var r = _ops.Stop(null);
            Assert.False(r.Success);
            Assert.Contains("MyWebApp", r.Error);
            Assert.Empty(_svc.Calls);
        }

        [Fact]
        public async Task A_failed_stop_keeps_ownership_for_the_retry()
        {
            await Start();
            _svc.FailStop.Add(Db);
            Assert.False(_ops.Stop(null).Success);
            Assert.Contains(Db, _state.Read().Group("oracle").OwnedServices);
        }

        [Fact]
        public async Task Companions_that_are_running_are_stopped_with_the_engine()
        {
            _svc.Add("MSSQLSERVER", "SQLSERVERAGENT");
            var p = new StubProvider(new MssqlProvider(new FakeRegistry(), _svc, new FakeEventLog(), new FakeSqlProbe()));
            var ops = Ops(p, new ManagedInstance { Provider = "mssql", Name = "MSSQLSERVER", Services = { "MSSQLSERVER" }, Companions = { "SQLSERVERAGENT" } });
            await ops.StartAsync(null, CancellationToken.None);
            _svc.States["SQLSERVERAGENT"] = ServiceRunState.Running;
            _svc.Calls.Clear();
            Assert.True(ops.Stop(null).Success);
            Assert.Equal(new[] { "stop SQLSERVERAGENT", "stop MSSQLSERVER" }, _svc.Calls);
        }

        [Fact]
        public void Refuses_to_touch_a_service_outside_the_allow_list()
        {
            _svc.Add("WinDefend");
            var ops = Ops(_oracle, new ManagedInstance { Provider = "oracle", Name = "X", Services = { "WinDefend" } });
            _state.Update(s => s.Group("oracle").OwnedServices.Add("WinDefend"));
            _svc.States["WinDefend"] = ServiceRunState.Running;
            Assert.False(ops.Stop(null).Success);
            Assert.Empty(_svc.Calls);
        }

        [Fact]
        public void A_running_listener_alone_is_not_an_external_database()
        {
            _svc.States[Listener] = ServiceRunState.Running;
            Assert.False(_ops.Observe().AnyRunning);
            _svc.States[Db] = ServiceRunState.Running;
            Assert.True(_ops.Observe().AnyRunning);
            Assert.False(_ops.Observe().OwnedRunning);
            _ops.TakeOver();
            Assert.True(_ops.Observe().OwnedRunning);
        }
    }

    public class ApplierTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbrs-test-" + Guid.NewGuid().ToString("N"));
        private readonly FakeServiceManager _svc = new FakeServiceManager();
        private readonly MemoryStateStore _state = new MemoryStateStore();
        private readonly Applier _applier;
        private readonly string _configPath;

        public ApplierTests()
        {
            Directory.CreateDirectory(_dir);
            _configPath = Path.Combine(_dir, "config.json");
            _svc.Add("MSSQLSERVER", "SQLSERVERAGENT", "SQLTELEMETRY");
            _svc.StartTypes["MSSQLSERVER"] = ServiceStartType.AutomaticDelayed;
            _svc.StartTypes["SQLSERVERAGENT"] = ServiceStartType.Manual;
            var reg = new FakeRegistry();
            reg.Set(@"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL", "MSSQLSERVER", "MSSQL17.MSSQLSERVER");
            _applier = new Applier(_svc, _state, new IDatabaseProvider[] { new MssqlProvider(reg, _svc, new FakeEventLog(), new FakeSqlProbe()) }, new NullLog());
        }

        public void Dispose() => Directory.Delete(_dir, true);

        private Config Selected(params string[] keys) => _applier.FromSelection(new Config(), keys);

        [Fact]
        public void Selection_becomes_a_config_with_companions()
        {
            var config = Selected("mssql:MSSQLSERVER");
            var i = Assert.Single(config.Instances);
            Assert.Equal(new[] { "MSSQLSERVER" }, i.Services);
            Assert.Equal(new[] { "SQLSERVERAGENT", "SQLTELEMETRY" }, i.Companions);
        }

        [Fact]
        public void Apply_records_originals_and_sets_manual()
        {
            _applier.Apply(Selected("mssql:MSSQLSERVER"), _configPath, stopNow: false);
            Assert.All(_svc.StartTypes.Values, t => Assert.Equal(ServiceStartType.Manual, t));
            Assert.Equal("AutomaticDelayed", _state.Read().Originals.Single(o => o.Service == "MSSQLSERVER").StartType);
            Assert.True(File.Exists(_configPath));
        }

        [Fact]
        public void Applying_twice_keeps_the_first_originals()
        {
            _applier.Apply(Selected("mssql:MSSQLSERVER"), _configPath, false);
            _applier.Apply(Selected("mssql:MSSQLSERVER"), _configPath, false);
            Assert.Equal("AutomaticDelayed", _state.Read().Originals.Single(o => o.Service == "MSSQLSERVER").StartType);
        }

        [Fact]
        public void Restore_brings_back_delayed_automatic()
        {
            _applier.Apply(Selected("mssql:MSSQLSERVER"), _configPath, false);
            Assert.Equal(0, _applier.RestoreAll());
            Assert.Equal(ServiceStartType.AutomaticDelayed, _svc.StartTypes["MSSQLSERVER"]);
            Assert.Equal(ServiceStartType.Automatic, _svc.StartTypes["SQLTELEMETRY"]);
            Assert.Equal(ServiceStartType.Manual, _svc.StartTypes["SQLSERVERAGENT"]);
            Assert.Empty(_state.Read().Originals);
        }

        [Fact]
        public void Restore_leaves_start_types_the_user_changed_afterwards()
        {
            _applier.Apply(Selected("mssql:MSSQLSERVER"), _configPath, false);
            _svc.StartTypes["MSSQLSERVER"] = ServiceStartType.Disabled;
            _applier.RestoreAll();
            Assert.Equal(ServiceStartType.Disabled, _svc.StartTypes["MSSQLSERVER"]);
        }

        [Fact]
        public void Restore_never_starts_or_stops_services()
        {
            _applier.Apply(Selected("mssql:MSSQLSERVER"), _configPath, false);
            _applier.RestoreAll();
            Assert.DoesNotContain(_svc.Calls, c => c.StartsWith("start") || c.StartsWith("stop"));
        }

        [Fact]
        public void Unselecting_an_instance_restores_it()
        {
            _applier.Apply(Selected("mssql:MSSQLSERVER"), _configPath, false);
            _applier.Apply(Selected(), _configPath, false);
            Assert.Equal(ServiceStartType.AutomaticDelayed, _svc.StartTypes["MSSQLSERVER"]);
            Assert.Empty(_state.Read().Originals);
        }

        [Fact]
        public void Stop_now_adopts_only_running_services()
        {
            _svc.States["MSSQLSERVER"] = ServiceRunState.Running;
            _applier.Apply(Selected("mssql:MSSQLSERVER"), _configPath, stopNow: true);
            var g = _state.Read().Group("mssql");
            Assert.True(g.StopRequested);
            Assert.Equal(new[] { "MSSQLSERVER" }, g.OwnedServices);
        }

        [Fact]
        public void An_invalid_config_changes_nothing()
        {
            var config = Selected("mssql:MSSQLSERVER");
            config.Instances[0].Services.Add("WinDefend");
            Assert.Throws<InvalidDataException>(() => _applier.Apply(config, _configPath, false));
            Assert.Empty(_svc.Calls);
            Assert.False(File.Exists(_configPath));
        }
    }

    public class ReadinessTests
    {
        private static readonly ReadinessOptions Fast = new ReadinessOptions
        {
            Timeout = TimeSpan.FromMilliseconds(300),
            PollInterval = TimeSpan.FromMilliseconds(10),
            RegisterAfter = TimeSpan.Zero
        };

        private static DbInstance Sql(string name) => new DbInstance { ProviderId = "mssql", Name = name, Services = { MssqlProvider.EngineService(name) } };

        private static FakeServiceManager Running(params string[] names)
        {
            var svc = new FakeServiceManager();
            svc.Add(names);
            foreach (var n in names) svc.States[n] = ServiceRunState.Running;
            return svc;
        }

        [Fact]
        public async Task Mssql_is_ready_on_event_17126_from_the_instance_source()
        {
            var events = new FakeEventLog { Has = (source, id, since) => source == "MSSQL$SQLEXPRESS" && id == 17126 };
            var p = new MssqlProvider(new FakeRegistry(), Running("MSSQL$SQLEXPRESS"), events, new FakeSqlProbe(), Fast);
            Assert.True((await p.WaitUntilReadyAsync(Sql("SQLEXPRESS"), DateTime.UtcNow, null, CancellationToken.None)).Verified);
        }

        [Fact]
        public async Task Mssql_falls_back_to_the_connection_probe()
        {
            var probe = new FakeSqlProbe { Responds = n => true };
            var p = new MssqlProvider(new FakeRegistry(), Running("MSSQLSERVER"), new FakeEventLog(), probe, Fast);
            var r = await p.WaitUntilReadyAsync(Sql("MSSQLSERVER"), DateTime.UtcNow, null, CancellationToken.None);
            Assert.Equal("connection probe", r.Detail);
        }

        [Fact]
        public async Task Mssql_times_out_as_unverified()
        {
            var p = new MssqlProvider(new FakeRegistry(), Running("MSSQLSERVER"), new FakeEventLog(), new FakeSqlProbe(), Fast);
            Assert.False((await p.WaitUntilReadyAsync(Sql("MSSQLSERVER"), DateTime.UtcNow, null, CancellationToken.None)).Verified);
        }

        private const string Home = @"C:\app\oracle\product\19.0.0\dbhome_1";
        private const string Alert = @"C:\app\oracle\diag\rdbms\orcl\ORCL\trace\alert_ORCL.log";
        private const string ReadyOutput = "Service \"orcl\" has 1 instance(s).\r\n  Instance \"orcl\", status READY, has 1 handler(s) for this service...";
        private static readonly DateTime Started = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        private const string OpenedLog = "2026-01-10T12:00:40.123456+00:00\nCompleted: ALTER DATABASE OPEN\n";

        private static (OracleProvider, DbInstance, FakeCommandRunner) Oracle(string alertText, Func<string, string, string> respond)
        {
            var reg = new FakeRegistry();
            const string key = @"SOFTWARE\ORACLE\KEY_OraDB19Home1";
            reg.Set(key, "ORACLE_HOME", Home);
            reg.Set(key, "ORACLE_HOME_NAME", "OraDB19Home1");
            var fs = new FakeFileSystem();
            fs.AddFile(Alert, alertText);
            fs.AddFile(Home + @"\bin\lsnrctl.exe");
            fs.AddFile(Home + @"\bin\sqlplus.exe");
            var cmd = new FakeCommandRunner { Respond = respond };
            var svc = Running("OracleOraDB19Home1TNSListener", "OracleServiceORCL");
            var p = new OracleProvider(reg, svc, fs, cmd, new FakeClock(), Fast);
            return (p, p.Detect()[0], cmd);
        }

        [Fact]
        public async Task Oracle_is_ready_when_opened_and_registered()
        {
            var (p, i, _) = Oracle(OpenedLog, (exe, args) => ReadyOutput);
            var r = await p.WaitUntilReadyAsync(i, Started, null, CancellationToken.None);
            Assert.Equal("alert log + listener", r.Detail);
        }

        [Fact]
        public async Task Oracle_tools_run_with_english_messages_so_their_output_can_be_parsed()
        {
            var (p, i, cmd) = Oracle(OpenedLog, (exe, args) => ReadyOutput);
            await p.WaitUntilReadyAsync(i, Started, null, CancellationToken.None);
            Assert.All(cmd.Environments, env => Assert.StartsWith("AMERICAN_AMERICA", env["NLS_LANG"]));
            Assert.NotEmpty(cmd.Environments);
        }

        [Fact]
        public async Task Oracle_tries_alter_system_register_once_when_the_listener_does_not_know_the_sid()
        {
            var registered = false;
            var (p, i, cmd) = Oracle(OpenedLog, (exe, args) =>
            {
                if (exe == "sqlplus.exe") { registered = true; return ""; }
                return registered ? ReadyOutput : "The listener supports no services";
            });
            Assert.True((await p.WaitUntilReadyAsync(i, Started, null, CancellationToken.None)).Verified);
            var call = Assert.Single(cmd.Calls, c => c.StartsWith("sqlplus.exe"));
            Assert.Contains("alter system register;", call);
        }

        [Fact]
        public async Task Oracle_is_not_ready_on_an_old_open_message()
        {
            var (p, i, _) = Oracle("2026-01-09T08:00:00.000000+00:00\nCompleted: ALTER DATABASE OPEN\n", (exe, args) => ReadyOutput);
            Assert.False((await p.WaitUntilReadyAsync(i, Started, null, CancellationToken.None)).Verified);
        }
    }

    public class ParserTests
    {
        private static readonly DateTime Since = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

        [Theory]
        [InlineData("2026-01-10T15:00:30.5+03:00\nCompleted: ALTER DATABASE OPEN", true)]
        [InlineData("2026-01-10T12:01:00.000000+00:00\ncompleted: alter database open\n", true)]
        [InlineData("2026-01-10T12:01:00.000000+00:00\r\nalter database open\r\nCompleted: ALTER DATABASE OPEN READ WRITE\r\n", true)]
        [InlineData("2026-01-10T14:59:00.000000+03:00\nCompleted: ALTER DATABASE OPEN", false)]
        [InlineData("2026-01-10T12:01:00.000000+00:00\nALTER DATABASE OPEN\n", false)]
        [InlineData("Completed: ALTER DATABASE OPEN", false)]
        [InlineData("2026-01-09T12:00:00+00:00\nCompleted: ALTER DATABASE OPEN\n2026-01-10T12:05:00+00:00\nStarting ORACLE instance", false)]
        public void Alert_log_iso_timestamps(string text, bool opened) =>
            Assert.Equal(opened, AlertLog.WasOpenedSince(text, Since));

        [Fact]
        public void Alert_log_legacy_timestamps()
        {
            var local = new DateTime(2026, 1, 10, 9, 5, 7, DateTimeKind.Local);
            var text = "Sat Jan 10 09:05:07 2026\nCompleted: ALTER DATABASE OPEN\n";
            Assert.True(AlertLog.WasOpenedSince(text, local.ToUniversalTime().AddMinutes(-1)));
            Assert.False(AlertLog.WasOpenedSince(text, local.ToUniversalTime().AddMinutes(1)));
        }

        [Theory]
        [InlineData("  Instance \"orcl\", status READY, has 1 handler(s) for this service...", "ORCL", true)]
        [InlineData("  Instance \"ORCL\", status UNKNOWN, has 1 handler(s) for this service...", "ORCL", false)]
        [InlineData("  Instance \"orcl\", status BLOCKED, has 1 handler(s)", "ORCL", false)]
        [InlineData("  Instance \"xe\", status READY, has 1 handler(s)", "ORCL", false)]
        [InlineData("The listener supports no services", "ORCL", false)]
        [InlineData("TNS-12541: TNS:no listener", "ORCL", false)]
        public void Lsnrctl_output(string output, string sid, bool ready) =>
            Assert.Equal(ready, Lsnrctl.IsReady(output, sid));
    }
}
