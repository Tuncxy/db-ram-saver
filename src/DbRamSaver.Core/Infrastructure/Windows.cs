using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;

namespace DbRamSaver.Core
{
    public sealed class WindowsRegistry : IRegistry
    {
        private static RegistryKey Open(string path, bool wow32)
        {
            var view = wow32 ? RegistryView.Registry32 : RegistryView.Registry64;
            using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                return root.OpenSubKey(path, writable: false);
        }

        public IReadOnlyList<string> GetSubKeyNames(string path, bool wow32 = false)
        {
            using (var key = Open(path, wow32))
                return key?.GetSubKeyNames() ?? new string[0];
        }

        public IReadOnlyDictionary<string, string> GetValues(string path, bool wow32 = false)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var key = Open(path, wow32))
            {
                if (key == null) return result;
                foreach (var name in key.GetValueNames())
                    result[name] = Convert.ToString(key.GetValue(name), CultureInfo.InvariantCulture);
            }
            return result;
        }
    }

    public sealed class WindowsRegistryEditor : IRegistryEditor
    {
        private static RegistryKey Open(string path, bool wow32)
        {
            var view = wow32 ? RegistryView.Registry32 : RegistryView.Registry64;
            using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                return root.OpenSubKey(path, writable: true);
        }

        public void SetValue(string path, bool wow32, string name, string value)
        {
            using (var key = Open(path, wow32))
            {
                if (key == null) throw new InvalidOperationException(@"Registry key HKLM\" + path + " does not exist.");
                key.SetValue(name, value, RegistryValueKind.String);
            }
        }

        public void DeleteValue(string path, bool wow32, string name)
        {
            using (var key = Open(path, wow32))
                key?.DeleteValue(name, throwOnMissingValue: false);
        }
    }

    public sealed class WindowsFileSystem : IFileSystem
    {
        public bool FileExists(string path) => File.Exists(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);

        public IReadOnlyList<string> GetDirectories(string path)
        {
            try { return Directory.Exists(path) ? Directory.GetDirectories(path) : new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
            catch (IOException) { return new string[0]; }
        }

        public IReadOnlyList<string> GetFiles(string path, string pattern, bool recursive)
        {
            try
            {
                return Directory.Exists(path)
                    ? Directory.GetFiles(path, pattern, recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                    : new string[0];
            }
            catch (UnauthorizedAccessException) { return new string[0]; }
            catch (IOException) { return new string[0]; }
        }

        public string ReadTail(string path, int maxBytes)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length > maxBytes) fs.Seek(-maxBytes, SeekOrigin.End);
                using (var reader = new StreamReader(fs, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
        }
    }

    public sealed class WindowsServiceManager : IServiceManager
    {
        private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services\";

        public IReadOnlyList<string> GetServiceNames()
        {
            var all = ServiceController.GetServices();
            try { return all.Select(s => s.ServiceName).ToList(); }
            finally { foreach (var s in all) s.Dispose(); }
        }

        public ServiceRunState GetState(string name)
        {
            using (var sc = new ServiceController(name))
            {
                try { return Map(sc.Status); }
                catch (InvalidOperationException) { return ServiceRunState.NotFound; }
            }
        }

        private static ServiceRunState Map(ServiceControllerStatus status)
        {
            switch (status)
            {
                case ServiceControllerStatus.Running: return ServiceRunState.Running;
                case ServiceControllerStatus.Stopped: return ServiceRunState.Stopped;
                case ServiceControllerStatus.StartPending:
                case ServiceControllerStatus.ContinuePending: return ServiceRunState.StartPending;
                case ServiceControllerStatus.StopPending: return ServiceRunState.StopPending;
                default: return ServiceRunState.Paused;
            }
        }

        public ServiceStartType GetStartType(string name)
        {
            using (var key = Registry.LocalMachine.OpenSubKey(ServicesKey + name))
            {
                if (key == null) return ServiceStartType.Unknown;
                switch (Convert.ToInt32(key.GetValue("Start", -1), CultureInfo.InvariantCulture))
                {
                    case 2:
                        return Convert.ToInt32(key.GetValue("DelayedAutostart", 0), CultureInfo.InvariantCulture) == 1
                            ? ServiceStartType.AutomaticDelayed : ServiceStartType.Automatic;
                    case 3: return ServiceStartType.Manual;
                    case 4: return ServiceStartType.Disabled;
                    default: return ServiceStartType.Unknown;
                }
            }
        }

        public void SetStartType(string name, ServiceStartType type)
        {
            string mode;
            switch (type)
            {
                case ServiceStartType.Automatic:
                case ServiceStartType.AutomaticDelayed: mode = "Automatic"; break;
                case ServiceStartType.Manual: mode = "Manual"; break;
                case ServiceStartType.Disabled: mode = "Disabled"; break;
                default: throw new ArgumentOutOfRangeException(nameof(type));
            }

            var path = "Win32_Service.Name='" + name.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
            using (var service = new ManagementObject(path))
            {
                var code = Convert.ToUInt32(service.InvokeMethod("ChangeStartMode", new object[] { mode }), CultureInfo.InvariantCulture);
                if (code != 0) throw new InvalidOperationException($"ChangeStartMode({name}, {mode}) failed with code {code}.");
            }

            if (mode == "Automatic")
            {
                using (var key = Registry.LocalMachine.OpenSubKey(ServicesKey + name, writable: true))
                {
                    if (key == null) throw new InvalidOperationException($"Registry key for service '{name}' was not found.");
                    if (type == ServiceStartType.AutomaticDelayed) key.SetValue("DelayedAutostart", 1, RegistryValueKind.DWord);
                    else key.DeleteValue("DelayedAutostart", throwOnMissingValue: false);
                }
            }
        }

        public void Start(string name, TimeSpan timeout)
        {
            using (var sc = new ServiceController(name))
            {
                var status = sc.Status;
                if (status == ServiceControllerStatus.Running) return;
                if (status == ServiceControllerStatus.StopPending)
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
                else if (status == ServiceControllerStatus.PausePending)
                    sc.WaitForStatus(ServiceControllerStatus.Paused, timeout);
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Stopped) sc.Start();
                else if (sc.Status == ServiceControllerStatus.Paused) sc.Continue();
                WaitFor(sc, ServiceControllerStatus.Running, ServiceControllerStatus.Stopped, timeout);
            }
        }

        public void Stop(string name, TimeSpan timeout)
        {
            using (var sc = new ServiceController(name))
            {
                var status = sc.Status;
                if (status == ServiceControllerStatus.Stopped) return;
                if (status == ServiceControllerStatus.StartPending)
                    sc.WaitForStatus(ServiceControllerStatus.Running, timeout);
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Stopped) return;
                if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
            }
        }

        // A service that dies during startup falls back to Stopped; report that at once
        // instead of waiting for the whole timeout.
        private static void WaitFor(ServiceController sc, ServiceControllerStatus wanted, ServiceControllerStatus failed, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            var failures = 0;
            while (true)
            {
                sc.Refresh();
                if (sc.Status == wanted) return;
                failures = sc.Status == failed ? failures + 1 : 0;
                if (failures >= 6) throw new InvalidOperationException($"Service {sc.ServiceName} stopped while starting.");
                if (watch.Elapsed >= timeout) throw new System.TimeoutException($"Service {sc.ServiceName} did not reach {wanted} in {timeout.TotalSeconds:0} s.");
                System.Threading.Thread.Sleep(500);
            }
        }

        public IReadOnlyList<string> GetActiveDependents(string name)
        {
            using (var sc = new ServiceController(name))
            {
                var deps = sc.DependentServices;
                try
                {
                    return deps.Where(d => d.Status != ServiceControllerStatus.Stopped).Select(d => d.ServiceName).ToList();
                }
                finally { foreach (var d in deps) d.Dispose(); }
            }
        }

        public long GetWorkingSetBytes(string name)
        {
            try
            {
                var query = "SELECT ProcessId FROM Win32_Service WHERE Name='" + name.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
                using (var searcher = new ManagementObjectSearcher(query))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject mo in results)
                    using (mo)
                    {
                        var pid = Convert.ToInt32(mo["ProcessId"], CultureInfo.InvariantCulture);
                        if (pid <= 0) continue;
                        using (var p = Process.GetProcessById(pid)) return p.WorkingSet64;
                    }
                }
            }
            catch (Exception ex) when (ex is ManagementException || ex is ArgumentException || ex is InvalidOperationException || ex is Win32Exception) { }
            return 0;
        }
    }

    public sealed class CommandRunner : ICommandRunner
    {
        public CommandResult Run(string exe, string arguments, string stdin, IDictionary<string, string> environment, TimeSpan timeout)
        {
            var psi = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(exe)
            };
            if (environment != null)
                foreach (var kv in environment) psi.EnvironmentVariables[kv.Key] = kv.Value;

            var output = new StringBuilder();
            using (var process = new Process { StartInfo = psi })
            {
                DataReceivedEventHandler collect = (s, e) =>
                {
                    if (e.Data == null) return;
                    lock (output) output.AppendLine(e.Data);
                };
                process.OutputDataReceived += collect;
                process.ErrorDataReceived += collect;
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                // Write raw bytes: StandardInput may carry a UTF-8 preamble, which SQL*Plus rejects.
                var input = process.StandardInput.BaseStream;
                if (!string.IsNullOrEmpty(stdin))
                {
                    var bytes = Encoding.ASCII.GetBytes(stdin);
                    input.Write(bytes, 0, bytes.Length);
                    input.Flush();
                }
                input.Close();

                if (!process.WaitForExit((int)timeout.TotalMilliseconds))
                {
                    try { process.Kill(); } catch (InvalidOperationException) { } catch (Win32Exception) { }
                    throw new System.TimeoutException(Path.GetFileName(exe) + " timed out.");
                }
                process.WaitForExit();
                lock (output) return new CommandResult { ExitCode = process.ExitCode, Output = output.ToString() };
            }
        }
    }

    public sealed class WindowsEventLogReader : IEventLogReader
    {
        public bool HasApplicationEvent(string source, int eventId, DateTime sinceUtc)
        {
            var since = sinceUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            var xpath = $"*[System[Provider[@Name='{source}'] and (EventID={eventId}) and TimeCreated[@SystemTime>='{since}']]]";
            try
            {
                using (var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, xpath) { ReverseDirection = true }))
                using (var record = reader.ReadEvent())
                    return record != null;
            }
            catch (EventLogException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    public sealed class SqlProbe : ISqlProbe
    {
        // Errors that can only come from a server that is up and answering.
        private static readonly HashSet<int> ServerAnswered = new HashSet<int> { 18456, 18452, 18470, 18486, 18487, 18488, 4060, 4064 };

        public bool ServerResponds(string instanceName)
        {
            var target = string.Equals(instanceName, "MSSQLSERVER", StringComparison.OrdinalIgnoreCase) ? "." : @".\" + instanceName;
            var builder = new SqlConnectionStringBuilder
            {
                DataSource = target,
                IntegratedSecurity = true,
                ConnectTimeout = 3,
                Pooling = false,
                InitialCatalog = "master"
            };
            try
            {
                using (var connection = new SqlConnection(builder.ConnectionString))
                {
                    connection.Open();
                    return true;
                }
            }
            catch (SqlException ex)
            {
                return ex.Errors.Cast<SqlError>().Any(e => ServerAnswered.Contains(e.Number));
            }
            catch (InvalidOperationException) { return false; }
        }
    }
}
