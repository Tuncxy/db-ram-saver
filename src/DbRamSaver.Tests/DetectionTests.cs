using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DbRamSaver.Core;
using Xunit;

namespace DbRamSaver.Tests
{
    public class DetectionTests
    {
        private const string SqlKey = @"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL";

        [Fact]
        public void Mssql_finds_default_and_named_instances_from_both_registry_views()
        {
            var reg = new FakeRegistry();
            reg.Set(SqlKey, "MSSQLSERVER", "MSSQL17.MSSQLSERVER");
            reg.Set(SqlKey, "SQLEXPRESS", "MSSQL16.SQLEXPRESS", wow32: true);
            var svc = new FakeServiceManager();
            svc.Add("MSSQLSERVER", "SQLSERVERAGENT", "SQLTELEMETRY", "MSSQL$SQLEXPRESS", "SQLAgent$SQLEXPRESS", "SQLBrowser");

            var found = new MssqlProvider(reg, svc, new FakeEventLog(), new FakeSqlProbe()).Detect();

            Assert.Equal(new[] { "MSSQLSERVER", "SQLEXPRESS" }, found.Select(i => i.Name));
            Assert.Equal(new[] { "MSSQLSERVER" }, found[0].Services);
            Assert.Equal(new[] { "SQLSERVERAGENT", "SQLTELEMETRY" }, found[0].OptionalServices);
            Assert.Equal(new[] { "MSSQL$SQLEXPRESS" }, found[1].Services);
            Assert.DoesNotContain(found.SelectMany(i => i.OptionalServices), s => s == "SQLBrowser");
        }

        [Fact]
        public void Mssql_ignores_registry_leftovers_without_a_service()
        {
            var reg = new FakeRegistry();
            reg.Set(SqlKey, "OLD", "MSSQL15.OLD");
            Assert.Empty(new MssqlProvider(reg, new FakeServiceManager(), new FakeEventLog(), new FakeSqlProbe()).Detect());
        }

        private static OracleProvider Oracle(FakeRegistry reg, FakeServiceManager svc) =>
            new OracleProvider(reg, svc, new FakeFileSystem(), new FakeCommandRunner(), new FakeClock());

        [Fact]
        public void Oracle_orders_listener_before_database_and_reverses_for_stop()
        {
            var reg = OracleRegistry("TRUE");
            var svc = new FakeServiceManager();
            svc.Add("OracleServiceORCL", "OracleOraDB19Home1TNSListener", "OracleVssWriterORCL", "OracleRemExecServiceV2");
            var provider = Oracle(reg, svc);

            var instance = Assert.Single(provider.Detect());
            Assert.Equal("ORCL", instance.Name);
            Assert.Equal(new[] { "OracleOraDB19Home1TNSListener", "OracleServiceORCL" }, provider.GetStartOrder(instance));
            Assert.Equal(new[] { "OracleVssWriterORCL", "OracleServiceORCL", "OracleOraDB19Home1TNSListener" }, provider.GetStopOrder(instance));
            Assert.Empty(provider.CheckPrerequisites(instance));
        }

        [Fact]
        public void Oracle_matches_each_sid_to_the_listener_of_its_own_home()
        {
            var reg = OracleRegistry("TRUE");
            reg.Set(@"SOFTWARE\ORACLE\KEY_XE", "ORACLE_HOME", @"C:\app\xe\product\21c\dbhomeXE");
            reg.Set(@"SOFTWARE\ORACLE\KEY_XE", "ORACLE_HOME_NAME", "OraDB21Home1");
            reg.Set(@"SOFTWARE\ORACLE\KEY_XE", "ORA_XE_AUTOSTART", "TRUE");
            var svc = new FakeServiceManager();
            svc.Add("OracleServiceORCL", "OracleServiceXE", "OracleOraDB19Home1TNSListener", "OracleOraDB21Home1TNSListener");

            var found = Oracle(reg, svc).Detect();

            Assert.Equal(new[] { "OracleOraDB19Home1TNSListener", "OracleServiceORCL" }, found.Single(i => i.Name == "ORCL").Services);
            Assert.Equal(new[] { "OracleOraDB21Home1TNSListener", "OracleServiceXE" }, found.Single(i => i.Name == "XE").Services);
        }

        [Fact]
        public void Oracle_warns_when_autostart_is_off()
        {
            var reg = OracleRegistry("FALSE");
            var svc = new FakeServiceManager();
            svc.Add("OracleServiceORCL", "OracleOraDB19Home1TNSListener");
            var provider = Oracle(reg, svc);
            Assert.Contains("OracleAutostartDisabled:ORCL", provider.CheckPrerequisites(provider.Detect()[0]));
        }

        private static FakeRegistry OracleRegistry(string autostart)
        {
            var reg = new FakeRegistry();
            const string key = @"SOFTWARE\ORACLE\KEY_OraDB19Home1";
            reg.Set(key, "ORACLE_HOME", @"C:\app\oracle\product\19.0.0\dbhome_1");
            reg.Set(key, "ORACLE_HOME_NAME", "OraDB19Home1");
            reg.Set(key, "ORACLE_BASE", @"C:\app\oracle");
            reg.Set(key, "ORA_ORCL_AUTOSTART", autostart);
            reg.Set(key, "ORA_ORCL_SHUTDOWN", "TRUE");
            reg.Set(key, "ORA_ORCL_SHUTDOWNTYPE", "immediate");
            return reg;
        }

        [Theory]
        [InlineData("mssql", "MSSQLSERVER", true)]
        [InlineData("mssql", "MSSQL$SQLEXPRESS", true)]
        [InlineData("mssql", "SQLAgent$SQLEXPRESS", true)]
        [InlineData("mssql", "WinDefend", false)]
        [InlineData("mssql", "MSSQLSERVER\n", false)]
        [InlineData("mssql", "SQLBrowser", false)]
        [InlineData("oracle", "OracleServiceORCL", true)]
        [InlineData("oracle", "OracleServiceXE", true)]
        [InlineData("oracle", "OracleOraDB19Home1TNSListener", true)]
        [InlineData("oracle", "OracleOraDB19Home1TNSListenerLISTENER2", true)]
        [InlineData("oracle", "OracleRemExecServiceV2", false)]
        [InlineData("oracle", "EventLog", false)]
        [InlineData("oracle", "OracleServiceORCL' OR Name='x", false)]
        [InlineData("postgres", "postgresql-x64-16", false)]
        public void Service_name_allow_list(string provider, string service, bool allowed) =>
            Assert.Equal(allowed, ServiceNameRules.IsManageable(provider, service));

        [Fact]
        public void Client_detector_finds_new_and_old_ssms_layouts()
        {
            var fs = new FakeFileSystem();
            fs.AddFile(@"C:\PF\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\SSMS.exe");
            fs.AddFile(@"C:\PF86\Microsoft SQL Server Management Studio 18\Common7\IDE\Ssms.exe");
            var detector = new ClientInstallDetector(fs, f =>
                f == Environment.SpecialFolder.ProgramFiles ? @"C:\PF" :
                f == Environment.SpecialFolder.ProgramFilesX86 ? @"C:\PF86" : @"C:\Other");

            var info = detector.Detect(ClientDefinition.BuiltIn()[0]);
            Assert.True(info.Found);
            Assert.Contains("Studio 22", info.Detail);
            Assert.Contains("Studio 18", info.Detail);
            Assert.False(detector.Detect(ClientDefinition.BuiltIn()[1]).Found);
        }
    }

    public class ConfigTests
    {
        [Fact]
        public void Round_trips_through_json()
        {
            var config = new Config { GraceMinutes = 7, Language = "tr" };
            config.Instances.Add(new ManagedInstance { Provider = "mssql", Name = "MSSQLSERVER", Services = { "MSSQLSERVER" }, ExtraServices = { "SQLSERVERAGENT" } });
            var copy = Json.Deserialize<Config>(Json.Serialize(config, indent: true));
            Assert.Equal(7, copy.GraceMinutes);
            Assert.Equal("tr", copy.Language);
            Assert.Equal(new[] { "SQLSERVERAGENT" }, copy.Instances.Single().ExtraServices);
            Assert.Equal(2, copy.Clients.Count);
            Assert.Empty(copy.Validate());
        }

        [Fact]
        public void Missing_members_get_defaults()
        {
            var config = Json.Deserialize<Config>("{}");
            Assert.Equal(3, config.GraceMinutes);
            Assert.Equal(5, config.StatusAutoCloseSeconds);
            Assert.Equal(1, config.SchemaVersion);
            Assert.NotNull(config.Instances);
            Assert.Empty(config.Validate());
        }

        [Fact]
        public void Rejects_unrelated_service_names()
        {
            var config = new Config();
            config.Instances.Add(new ManagedInstance { Provider = "mssql", Name = "X", Services = { "WinDefend" } });
            Assert.Contains(config.Validate(), e => e.Contains("WinDefend"));
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(61)]
        public void Rejects_grace_out_of_range(int minutes) =>
            Assert.NotEmpty(new Config { GraceMinutes = minutes }.Validate());

        [Fact]
        public void Rejects_newer_schema() =>
            Assert.NotEmpty(new Config { SchemaVersion = 99 }.Validate());

        [Fact]
        public void State_store_persists_updates()
        {
            var dir = Path.Combine(Path.GetTempPath(), "dbrs-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new FileStateStore(dir);
                store.Update(s => s.Group("oracle").OwnedServices.Add("OracleServiceORCL"));
                store.Update(s => s.Group("oracle").Paused = true);
                var g = new FileStateStore(dir).Read().Groups.Single();
                Assert.True(g.Paused);
                Assert.Equal(new[] { "OracleServiceORCL" }, g.OwnedServices);
            }
            finally { Directory.Delete(dir, true); }
        }
    }
}
