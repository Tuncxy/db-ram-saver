using System;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using DbRamSaver.Core;

namespace DbRamSaver.Service
{
    internal static class Program
    {
        private const string Usage = @"DB RAM Saver service and command line tool

  detect [--ini <path>]                 List databases and clients (read-only)
  status                                Show what the running service is doing (read-only)
  start | stop | hold | unhold | pause | resume | takeover <mssql|oracle>
                                        Control one database group of the running service:
                                          start, stop      now, regardless of open clients
                                          hold, unhold     keep it running until released
                                          pause, resume    turn automatic start and stop off or on
                                          takeover         manage a database that is running externally
  apply --config <path>                 Validate and apply a config file (administrator)
  apply --selection <path> [--stop-now] Apply choices from the installer (administrator)
  restore                               Restore original service start types (administrator)
  install-service | uninstall-service   Register or remove the Windows service (administrator)
  --console --dry-run [--data-dir <dir>] [--pipe <name>] [--seconds <n>]
                                        Run in the console without touching any service";

        private static int Main(string[] args)
        {
            if (args.Length == 0 && !Environment.UserInteractive)
            {
                ServiceBase.Run(new WindowsService());
                return 0;
            }

            var command = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            try
            {
                switch (command)
                {
                    case "detect": return Detect(args);
                    case "status": return Status(Option(args, "--pipe") ?? AppPaths.DefaultPipeName);
                    case "start": return Control(args, Command.StartNow);
                    case "stop": return Control(args, Command.StopNow);
                    case "hold": return Control(args, Command.Hold);
                    case "unhold": return Control(args, Command.Unhold);
                    case "pause": return Control(args, Command.Pause);
                    case "resume": return Control(args, Command.Resume);
                    case "takeover": return Control(args, Command.TakeOver);
                    case "apply": return Admin.Apply(Option(args, "--config"), Option(args, "--selection"), Flag(args, "--stop-now"));
                    case "restore": return Admin.Restore();
                    case "install-service": return Admin.InstallService();
                    case "uninstall-service": return Admin.UninstallService();
                    case "--console": return RunConsole(args);
                    default:
                        Console.Error.WriteLine(Usage);
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Error: " + ex.Message);
                return 1;
            }
        }

        private static string Option(string[] args, string name)
        {
            for (var i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        private static bool Flag(string[] args, string name) => args.Contains(name, StringComparer.OrdinalIgnoreCase);

        private static int Detect(string[] args)
        {
            var configPath = AppPaths.ConfigFile(AppPaths.DefaultDataDir);
            var exists = File.Exists(configPath);
            Config config;
            if (exists)
            {
                try { config = ConfigStore.Load(configPath); }
                catch (Exception)
                {
                    config = new Config();
                    exists = false;
                }
            }
            else
            {
                config = new Config();
            }
            var services = new WindowsServiceManager();
            var registry = new WindowsRegistry();
            var files = new WindowsFileSystem();
            var providers = Providers.Create(registry, services, files);
            var report = DetectionReport.Build(providers, services, registry,
                new ClientInstallDetector(files), config, exists);

            var ini = Option(args, "--ini");
            // UTF-16LE with BOM is what GetPrivateProfileString reads reliably.
            if (ini != null) File.WriteAllText(ini, report.ToIni(), Encoding.Unicode);
            else Console.Write(report.ToText());
            return 0;
        }

        private static int Status(string pipeName)
        {
            PipeClient client;
            try { client = PipeClient.Connect(pipeName, TimeSpan.FromSeconds(2)); }
            catch (System.TimeoutException)
            {
                Console.WriteLine("The DB RAM Saver service is not running.");
                return 3;
            }
            using (client)
            {
                var read = client.ReadAsync();
                if (!read.Wait(TimeSpan.FromSeconds(5)) || read.Result?.Status == null)
                {
                    Console.WriteLine("The service did not answer.");
                    return 1;
                }
                var groups = read.Result.Status.Groups;
                if (groups.Count == 0) Console.WriteLine("No databases are managed.");
                foreach (var g in groups) Console.WriteLine(Describe(g));
            }
            return 0;
        }

        private static string Describe(GroupSnapshot g)
        {
            var line = $"{g.DisplayName}: {g.State}";
            if (g.State == "Ready" && !g.Verified) line += " (readiness not verified)";
            line += $", clients: {g.Clients}";
            if (g.Paused) line += ", automation paused";
            if (!string.IsNullOrEmpty(g.Error)) line += ", error: " + g.Error;
            return line;
        }

        private static int Control(string[] args, string action)
        {
            var id = args.Length > 1 ? args[1].ToLowerInvariant() : null;
            if (!ServiceNameRules.IsKnownProvider(id))
            {
                Console.Error.WriteLine(Usage);
                return 2;
            }

            PipeClient client;
            try { client = PipeClient.Connect(Option(args, "--pipe") ?? AppPaths.DefaultPipeName, TimeSpan.FromSeconds(2)); }
            catch (System.TimeoutException)
            {
                Console.WriteLine("The DB RAM Saver service is not running.");
                return 3;
            }
            using (client)
            {
                var read = client.ReadAsync();
                if (!read.Wait(TimeSpan.FromSeconds(5)) || read.Result?.Status == null)
                {
                    Console.WriteLine("The service did not answer.");
                    return 1;
                }
                var group = read.Result.Status.Groups.FirstOrDefault(g => g.Id == id);
                if (group == null)
                {
                    Console.WriteLine($"'{id}' is not managed.");
                    return 1;
                }

                client.Send(new Command { Action = action, Group = id });
                // The service answers only if something changed; otherwise the state is still the first one.
                read = client.ReadAsync();
                if (read.Wait(TimeSpan.FromSeconds(2)))
                    group = read.Result?.Status?.Groups.FirstOrDefault(g => g.Id == id) ?? group;
                Console.WriteLine(Describe(group));
            }
            return 0;
        }

        private static int RunConsole(string[] args)
        {
            if (!Flag(args, "--dry-run"))
            {
                Console.Error.WriteLine("--console is for development and requires --dry-run.");
                return 2;
            }

            var dataDir = Option(args, "--data-dir") ?? Path.Combine(Path.GetTempPath(), "DbRamSaver-dry-run");
            if (string.Equals(Path.GetFullPath(dataDir).TrimEnd('\\'), AppPaths.DefaultDataDir, StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("A dry run cannot use the real data directory.");
                return 2;
            }
            Directory.CreateDirectory(dataDir);
            var log = new FileLog(AppPaths.LogDir(dataDir), echoToConsole: true);

            var configPath = AppPaths.ConfigFile(dataDir);
            if (!File.Exists(configPath))
            {
                var providers = Providers.Create(new WindowsRegistry(), new WindowsServiceManager(), new WindowsFileSystem());
                var config = new Config();
                foreach (var p in providers)
                    config.Instances.AddRange(p.Detect().Select(i => Applier.ToManaged(i, new string[0])));
                Json.WriteFileAtomic(configPath, config);
                log.Info("Created " + configPath + " from detection.");
            }

            var pipe = Option(args, "--pipe") ?? AppPaths.DefaultPipeName + "-dry-run";
            var seconds = int.TryParse(Option(args, "--seconds"), out var s) ? s : -1;
            using (var done = new ManualResetEventSlim())
            {
                Console.CancelKeyPress += (o, e) => { e.Cancel = true; done.Set(); };
                using (new Host(dataDir, pipe, dryRun: true, log: log))
                {
                    log.Info($"Dry run on pipe '{pipe}'. Ctrl+C to exit.");
                    done.Wait(seconds < 0 ? Timeout.Infinite : seconds * 1000);
                }
            }
            return 0;
        }
    }
}
