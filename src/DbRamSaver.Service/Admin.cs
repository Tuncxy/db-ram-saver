using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using DbRamSaver.Core;

namespace DbRamSaver.Service
{
    /// <summary>Commands that need administrative rights.</summary>
    internal static class Admin
    {
        private static void RequireAdministrator()
        {
            using (var identity = WindowsIdentity.GetCurrent())
                if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new UnauthorizedAccessException("This command must be run as administrator.");
        }

        public static int Apply(string configSource, string selectionSource, bool stopNow)
        {
            RequireAdministrator();
            var dataDir = AppPaths.DefaultDataDir;
            SecureDataDirectory(dataDir);
            var log = new FileLog(AppPaths.LogDir(dataDir), echoToConsole: true);

            var services = new WindowsServiceManager();
            var registry = new WindowsRegistry();
            var providers = Providers.Create(registry, services, new WindowsFileSystem());
            var applier = new Applier(services, new FileStateStore(dataDir), providers, log, registry, new WindowsRegistryEditor());
            var target = AppPaths.ConfigFile(dataDir);

            Config config;
            if (selectionSource != null)
            {
                var values = Ini.ReadSection(selectionSource, "Selection");
                Config existing;
                try { existing = ConfigStore.Load(target); }
                catch (Exception ex)
                {
                    log.Error("Existing configuration is unreadable; starting from defaults", ex);
                    existing = new Config();
                }
                config = applier.FromSelection(existing, Ini.List(values, "Instances"));
            }
            else if (configSource != null)
            {
                config = Json.Deserialize<Config>(File.ReadAllText(configSource));
            }
            else throw new ArgumentException("apply needs --config <path> or --selection <path>.");

            applier.Apply(config, target, stopNow);
            log.Info("Configuration applied.");
            return 0;
        }

        public static int Restore()
        {
            RequireAdministrator();
            var dataDir = AppPaths.DefaultDataDir;
            if (!File.Exists(AppPaths.StateFile(dataDir))) return 0;
            var log = new FileLog(AppPaths.LogDir(dataDir), echoToConsole: true);
            var applier = new Applier(new WindowsServiceManager(), new FileStateStore(dataDir), new IDatabaseProvider[0], log,
                new WindowsRegistry(), new WindowsRegistryEditor());
            return applier.RestoreAll() == 0 ? 0 : 1;
        }

        /// <summary>
        /// Makes the data directory writable by SYSTEM and Administrators only. Any user can create
        /// folders under ProgramData, so a directory that already exists under someone else's
        /// ownership is emptied first and nothing in it is trusted.
        /// </summary>
        private static void SecureDataDirectory(string path)
        {
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

            var info = new DirectoryInfo(path);
            if (info.Exists)
            {
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    info.Delete(); // removes the link itself, not its target
                }
                else
                {
                    var owner = info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
                    if (!admins.Equals(owner) && !system.Equals(owner)) info.Delete(recursive: true);
                }
            }

            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(admins);
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));

            Directory.CreateDirectory(path, security);
            new DirectoryInfo(path).SetAccessControl(security);
        }

        public static int InstallService()
        {
            RequireAdministrator();
            var exe = Assembly.GetExecutingAssembly().Location;
            var binPath = "\"\\\"" + exe + "\\\"\"";
            var exists = new WindowsServiceManager().GetServiceNames().Any(s => string.Equals(s, AppPaths.ServiceName, StringComparison.OrdinalIgnoreCase));
            Sc((exists ? "config " : "create ") + AppPaths.ServiceName + " binPath= " + binPath + " start= auto obj= LocalSystem DisplayName= \"DB RAM Saver\"");
            Sc("description " + AppPaths.ServiceName + " \"Starts database services when a database client is opened and stops them when it is closed.\"");
            Sc("failure " + AppPaths.ServiceName + " reset= 86400 actions= restart/5000/restart/30000/\"\"/0");
            return 0;
        }

        public static int UninstallService()
        {
            RequireAdministrator();
            var manager = new WindowsServiceManager();
            if (!manager.GetServiceNames().Any(s => string.Equals(s, AppPaths.ServiceName, StringComparison.OrdinalIgnoreCase))) return 0;
            manager.Stop(AppPaths.ServiceName, TimeSpan.FromSeconds(30));
            Sc("delete " + AppPaths.ServiceName);
            return 0;
        }

        private static void Sc(string arguments)
        {
            var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
            var result = new CommandRunner().Run(sc, arguments, null, null, TimeSpan.FromSeconds(30));
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"sc.exe {arguments} failed ({result.ExitCode}): {result.Output.Trim()}");
        }
    }

    internal static class Ini
    {
        public static Dictionary<string, string> ReadSection(string path, string section)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var inside = false;
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    inside = string.Equals(line.Substring(1, line.Length - 2), section, StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                var eq = line.IndexOf('=');
                if (inside && eq > 0) result[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            return result;
        }

        public static string Get(Dictionary<string, string> values, string key) =>
            values.TryGetValue(key, out var v) ? v : null;

        public static string[] List(Dictionary<string, string> values, string key) =>
            (Get(values, key) ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
    }
}
