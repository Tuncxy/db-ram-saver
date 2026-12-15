using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace DbRamSaver.Core
{
    public static class AppPaths
    {
        public static string DefaultDataDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DbRamSaver");

        public const string ServiceName = "DbRamSaver";
        public const string DefaultPipeName = "DbRamSaver";

        public static string ConfigFile(string dataDir) => Path.Combine(dataDir, "config.json");
        public static string StateFile(string dataDir) => Path.Combine(dataDir, "state.json");
        public static string LogDir(string dataDir) => Path.Combine(dataDir, "logs");
    }

    [DataContract]
    public sealed class ManagedInstance
    {
        [DataMember(Name = "provider", Order = 0)] public string Provider { get; set; }
        [DataMember(Name = "name", Order = 1)] public string Name { get; set; }
        /// <summary>Services that are always started and stopped together, in start order.</summary>
        [DataMember(Name = "services", Order = 2)] public List<string> Services { get; set; }
        /// <summary>Optional services the user chose to start with the instance (e.g. SQL Server Agent).</summary>
        [DataMember(Name = "extraServices", Order = 3)] public List<string> ExtraServices { get; set; }
        /// <summary>Related services that are kept on Manual so they do not come up (or pull the engine up) at boot.</summary>
        [DataMember(Name = "companions", Order = 4)] public List<string> Companions { get; set; }

        public ManagedInstance() { Init(); }
        [OnDeserializing] private void OnDeserializing(StreamingContext c) => Init();
        [OnDeserialized] private void OnDeserialized(StreamingContext c)
        {
            Services = Services ?? new List<string>();
            ExtraServices = ExtraServices ?? new List<string>();
            Companions = Companions ?? new List<string>();
        }
        private void Init()
        {
            Services = new List<string>();
            ExtraServices = new List<string>();
            Companions = new List<string>();
        }

        public IEnumerable<string> AllServices => Services.Concat(ExtraServices).Concat(Companions);
    }

    [DataContract]
    public sealed class ClientDefinition
    {
        [DataMember(Name = "id", Order = 0)] public string Id { get; set; }
        [DataMember(Name = "displayName", Order = 1)] public string DisplayName { get; set; }
        [DataMember(Name = "enabled", Order = 2)] public bool Enabled { get; set; }
        [DataMember(Name = "processNames", Order = 3)] public List<string> ProcessNames { get; set; }
        /// <summary>If set, a process from ProcessNames only counts when its command line contains this text.</summary>
        [DataMember(Name = "commandLineContains", Order = 4)] public string CommandLineContains { get; set; }
        /// <summary>If set, java.exe / javaw.exe processes whose command line contains this text also count.</summary>
        [DataMember(Name = "javaCommandLineContains", Order = 5)] public string JavaCommandLineContains { get; set; }
        [DataMember(Name = "targets", Order = 6)] public List<string> Targets { get; set; }

        public ClientDefinition() { Init(); }
        [OnDeserializing] private void OnDeserializing(StreamingContext c) => Init();
        [OnDeserialized] private void OnDeserialized(StreamingContext c)
        {
            ProcessNames = ProcessNames ?? new List<string>();
            Targets = Targets ?? new List<string>();
        }
        private void Init()
        {
            Enabled = true;
            ProcessNames = new List<string>();
            Targets = new List<string>();
        }

        public static List<ClientDefinition> BuiltIn() => new List<ClientDefinition>
        {
            new ClientDefinition
            {
                Id = "ssms", DisplayName = "SQL Server Management Studio",
                ProcessNames = new List<string> { "ssms.exe" },
                Targets = new List<string> { "mssql" }
            },
            new ClientDefinition
            {
                Id = "sqldeveloper", DisplayName = "Oracle SQL Developer",
                ProcessNames = new List<string> { "sqldeveloper64w.exe", "sqldeveloper64.exe", "sqldeveloper.exe" },
                JavaCommandLineContains = "sqldeveloper",
                Targets = new List<string> { "oracle" }
            }
        };
    }

    [DataContract]
    public sealed class Config
    {
        public const int CurrentSchemaVersion = 1;

        [DataMember(Name = "schemaVersion", Order = 0)] public int SchemaVersion { get; set; }
        [DataMember(Name = "graceMinutes", Order = 1)] public int GraceMinutes { get; set; }
        [DataMember(Name = "statusAutoCloseSeconds", Order = 2)] public int StatusAutoCloseSeconds { get; set; }
        [DataMember(Name = "language", Order = 3)] public string Language { get; set; }
        [DataMember(Name = "instances", Order = 4)] public List<ManagedInstance> Instances { get; set; }
        [DataMember(Name = "clients", Order = 5)] public List<ClientDefinition> Clients { get; set; }

        public Config() { Init(); Clients = ClientDefinition.BuiltIn(); }
        [OnDeserializing] private void OnDeserializing(StreamingContext c) => Init();
        [OnDeserialized] private void OnDeserialized(StreamingContext c)
        {
            Language = Language ?? "auto";
            Instances = Instances ?? new List<ManagedInstance>();
            Clients = Clients ?? ClientDefinition.BuiltIn();
        }
        private void Init()
        {
            SchemaVersion = CurrentSchemaVersion;
            GraceMinutes = 3;
            StatusAutoCloseSeconds = 5;
            Language = "auto";
            Instances = new List<ManagedInstance>();
        }

        public static bool IsManageableByAnyProvider(string service) =>
            ServiceNameRules.IsManageable(ServiceNameRules.Mssql, service) || ServiceNameRules.IsManageable(ServiceNameRules.Oracle, service);

        /// <summary>Returns a list of problems; empty means the config is structurally valid.</summary>
        public List<string> Validate()
        {
            var errors = new List<string>();
            if (SchemaVersion < 1 || SchemaVersion > CurrentSchemaVersion)
                errors.Add($"Unsupported schemaVersion {SchemaVersion}.");
            if (GraceMinutes < 0 || GraceMinutes > 60)
                errors.Add("graceMinutes must be between 0 and 60.");
            if (StatusAutoCloseSeconds < 0 || StatusAutoCloseSeconds > 600)
                errors.Add("statusAutoCloseSeconds must be between 0 and 600.");
            if (Language != "auto" && Language != "tr" && Language != "en")
                errors.Add("language must be auto, tr or en.");

            foreach (var i in Instances)
            {
                if (i == null) { errors.Add("Null instance entry."); continue; }
                if (!ServiceNameRules.IsKnownProvider(i.Provider))
                {
                    errors.Add($"Unknown provider '{i.Provider}'.");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(i.Name)) errors.Add("Instance name is empty.");
                if (i.Services.Count == 0) errors.Add($"Instance '{i.Name}' has no services.");
                foreach (var s in i.AllServices)
                    if (!ServiceNameRules.IsManageable(i.Provider, s))
                        errors.Add($"Service '{s}' is not a manageable {i.Provider} service.");
            }

            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in Clients)
            {
                if (c == null || string.IsNullOrWhiteSpace(c.Id)) { errors.Add("Client id is empty."); continue; }
                if (!ids.Add(c.Id)) errors.Add($"Duplicate client id '{c.Id}'.");
                if (c.ProcessNames.Count == 0 && string.IsNullOrWhiteSpace(c.JavaCommandLineContains))
                    errors.Add($"Client '{c.Id}' has no process name.");
                foreach (var p in c.ProcessNames)
                    if (string.IsNullOrWhiteSpace(p) || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        errors.Add($"Client '{c.Id}' has an invalid process name '{p}'.");
                foreach (var t in c.Targets)
                    if (!ServiceNameRules.IsKnownProvider(t))
                        errors.Add($"Client '{c.Id}' targets unknown provider '{t}'.");
            }
            return errors;
        }
    }

    [DataContract]
    public sealed class GroupPersistedState
    {
        [DataMember(Name = "id", Order = 0)] public string Id { get; set; }
        [DataMember(Name = "ownedServices", Order = 1)] public List<string> OwnedServices { get; set; }
        [DataMember(Name = "hold", Order = 2)] public bool Hold { get; set; }
        [DataMember(Name = "paused", Order = 3)] public bool Paused { get; set; }
        [DataMember(Name = "stopRequested", Order = 4)] public bool StopRequested { get; set; }

        public GroupPersistedState() { OwnedServices = new List<string>(); }
        [OnDeserialized] private void OnDeserialized(StreamingContext c) => OwnedServices = OwnedServices ?? new List<string>();
    }

    [DataContract]
    public sealed class OriginalStartType
    {
        [DataMember(Name = "service", Order = 0)] public string Service { get; set; }
        [DataMember(Name = "startType", Order = 1)] public string StartType { get; set; }
    }

    /// <summary>A registry value that `apply` set to TRUE, with what it was before.</summary>
    [DataContract]
    public sealed class OriginalRegistryValue
    {
        [DataMember(Name = "instance", Order = 0)] public string Instance { get; set; }
        [DataMember(Name = "key", Order = 1)] public string Key { get; set; }
        [DataMember(Name = "wow32", Order = 2)] public bool Wow32 { get; set; }
        [DataMember(Name = "name", Order = 3)] public string Name { get; set; }
        /// <summary>Null means the value did not exist.</summary>
        [DataMember(Name = "value", Order = 4)] public string Value { get; set; }
    }

    [DataContract]
    public sealed class State
    {
        [DataMember(Name = "schemaVersion", Order = 0)] public int SchemaVersion { get; set; }
        [DataMember(Name = "groups", Order = 1)] public List<GroupPersistedState> Groups { get; set; }
        [DataMember(Name = "originals", Order = 2)] public List<OriginalStartType> Originals { get; set; }
        [DataMember(Name = "registryOriginals", Order = 3)] public List<OriginalRegistryValue> RegistryOriginals { get; set; }

        public State() { Init(); }
        [OnDeserializing] private void OnDeserializing(StreamingContext c) => Init();
        [OnDeserialized] private void OnDeserialized(StreamingContext c)
        {
            Groups = Groups ?? new List<GroupPersistedState>();
            Originals = Originals ?? new List<OriginalStartType>();
            RegistryOriginals = RegistryOriginals ?? new List<OriginalRegistryValue>();
        }
        private void Init()
        {
            SchemaVersion = 1;
            Groups = new List<GroupPersistedState>();
            Originals = new List<OriginalStartType>();
            RegistryOriginals = new List<OriginalRegistryValue>();
        }

        public GroupPersistedState Group(string id)
        {
            var g = Groups.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (g == null) Groups.Add(g = new GroupPersistedState { Id = id });
            return g;
        }
    }

    public static class Json
    {
        public static string Serialize<T>(T value, bool indent = false)
        {
            var serializer = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream())
            {
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(ms, new UTF8Encoding(false), false, indent, "  "))
                    serializer.WriteObject(writer, value);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static T Deserialize<T>(string json)
        {
            var serializer = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json.TrimStart('﻿'))))
                return (T)serializer.ReadObject(ms);
        }

        public static void WriteFileAtomic<T>(string path, T value)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, Serialize(value, indent: true), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
    }

    public static class ConfigStore
    {
        public static Config Load(string path)
        {
            if (!File.Exists(path)) return new Config();
            var config = Json.Deserialize<Config>(File.ReadAllText(path));
            var errors = config.Validate();
            if (errors.Count > 0) throw new InvalidDataException(string.Join(" ", errors));
            return config;
        }
    }

    public interface IStateStore
    {
        State Read();
        void Update(Action<State> change);
    }

    /// <summary>
    /// state.json is written by both the running service and the elevated CLI,
    /// so every read-modify-write happens under an exclusive lock file.
    /// </summary>
    public sealed class FileStateStore : IStateStore
    {
        private readonly string _path;
        public FileStateStore(string dataDir) => _path = AppPaths.StateFile(dataDir);

        public State Read()
        {
            using (Lock()) return ReadUnlocked();
        }

        public void Update(Action<State> change)
        {
            using (Lock())
            {
                var state = ReadUnlocked();
                change(state);
                Json.WriteFileAtomic(_path, state);
            }
        }

        private State ReadUnlocked() =>
            File.Exists(_path) ? Json.Deserialize<State>(File.ReadAllText(_path)) : new State();

        private IDisposable Lock()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                try
                {
                    return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) when (DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }
}
