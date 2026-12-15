using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace DbRamSaver.Core
{
    public sealed class DetectedInstance
    {
        public DbInstance Instance;
        public string ProviderDisplay;
        public ServiceStartType StartType;
        public bool Running;
        public bool Managed;
        public IReadOnlyList<string> Warnings;
    }

    public sealed class DetectedClient
    {
        public ClientDefinition Client;
        public bool Found;
        public string Detail;
    }

    public sealed class DetectionReport
    {
        public List<DetectedInstance> Instances = new List<DetectedInstance>();
        public List<DetectedClient> Clients = new List<DetectedClient>();
        public bool LocalDbInstalled;

        public static DetectionReport Build(IEnumerable<IDatabaseProvider> providers, IServiceManager services,
            IRegistry registry, ClientInstallDetector clientDetector, Config config, bool hasExistingConfig)
        {
            var report = new DetectionReport
            {
                LocalDbInstalled = MssqlProvider.IsLocalDbInstalled(registry)
            };
            foreach (var provider in providers)
            {
                foreach (var instance in provider.Detect())
                {
                    var main = instance.Services.Last();
                    report.Instances.Add(new DetectedInstance
                    {
                        Instance = instance,
                        ProviderDisplay = provider.DisplayName,
                        StartType = services.GetStartType(main),
                        Running = services.GetState(main) == ServiceRunState.Running,
                        // On a first install everything that was found is preselected.
                        Managed = !hasExistingConfig || config.Instances.Any(m => m.Provider == provider.Id &&
                                  string.Equals(m.Name, instance.Name, StringComparison.OrdinalIgnoreCase)),
                        Warnings = provider.CheckPrerequisites(instance)
                    });
                }
            }
            foreach (var client in config.Clients)
            {
                var info = clientDetector.Detect(client);
                report.Clients.Add(new DetectedClient { Client = client, Found = info.Found, Detail = info.Detail });
            }
            return report;
        }

        public string ToText()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Databases:");
            if (Instances.Count == 0) sb.AppendLine("  (none found)");
            foreach (var i in Instances)
            {
                sb.AppendLine($"  {i.ProviderDisplay} ({i.Instance.Name}) - {i.StartType}, {(i.Running ? "running" : "not running")}");
                sb.AppendLine("    services: " + string.Join(", ", i.Instance.Services));
                if (i.Instance.OptionalServices.Count > 0)
                    sb.AppendLine("    optional: " + string.Join(", ", i.Instance.OptionalServices));
                foreach (var w in i.Warnings) sb.AppendLine("    warning:  " + w);
            }
            if (LocalDbInstalled) sb.AppendLine("  SQL Server LocalDB - no management needed (runs on demand)");
            sb.AppendLine("Clients:");
            foreach (var c in Clients)
                sb.AppendLine($"  {c.Client.DisplayName} - {(c.Found ? "found: " + c.Detail : "not found / unknown")}");
            return sb.ToString();
        }

        public string ToIni()
        {
            var sb = new StringBuilder();
            void Section(string name) => sb.Append('[').Append(name).Append("]\r\n");
            void Value(string key, object value) =>
                sb.Append(key).Append('=')
                  .Append(Convert.ToString(value, CultureInfo.InvariantCulture).Replace("\r", " ").Replace("\n", " "))
                  .Append("\r\n");

            Section("General");
            Value("Instances", Instances.Count);
            for (var n = 0; n < Instances.Count; n++)
            {
                var i = Instances[n];
                Section("Instance" + n);
                Value("Key", i.Instance.Key);
                Value("Display", $"{i.ProviderDisplay} ({i.Instance.Name})");
                Value("Managed", i.Managed ? 1 : 0);
            }
            return sb.ToString();
        }
    }
}
