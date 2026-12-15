using System;
using System.Collections.Generic;

namespace DbRamSaver.Core
{
    public interface IClock
    {
        DateTime UtcNow { get; }
    }

    public sealed class SystemClock : IClock
    {
        public DateTime UtcNow => DateTime.UtcNow;
    }

    public interface ILog
    {
        void Info(string message);
        void Warn(string message);
        void Error(string message, Exception ex = null);
    }

    public sealed class NullLog : ILog
    {
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception ex = null) { }
    }

    /// <summary>Read-only view of HKEY_LOCAL_MACHINE.</summary>
    public interface IRegistry
    {
        IReadOnlyList<string> GetSubKeyNames(string path, bool wow32 = false);
        IReadOnlyDictionary<string, string> GetValues(string path, bool wow32 = false);
    }

    /// <summary>String values under HKEY_LOCAL_MACHINE that the privileged `apply` / `restore` may change.</summary>
    public interface IRegistryEditor
    {
        void SetValue(string path, bool wow32, string name, string value);
        void DeleteValue(string path, bool wow32, string name);
    }

    public interface IFileSystem
    {
        bool FileExists(string path);
        bool DirectoryExists(string path);
        IReadOnlyList<string> GetDirectories(string path);
        IReadOnlyList<string> GetFiles(string path, string pattern, bool recursive);
        /// <summary>Reads at most <paramref name="maxBytes"/> from the end of a file that may be open for writing.</summary>
        string ReadTail(string path, int maxBytes);
    }

    public enum ServiceRunState
    {
        NotFound,
        Stopped,
        StartPending,
        Running,
        StopPending,
        Paused
    }

    public enum ServiceStartType
    {
        Unknown,
        Automatic,
        AutomaticDelayed,
        Manual,
        Disabled
    }

    public interface IServiceManager
    {
        IReadOnlyList<string> GetServiceNames();
        ServiceRunState GetState(string name);
        ServiceStartType GetStartType(string name);
        void SetStartType(string name, ServiceStartType type);
        /// <summary>Starts the service and blocks until it is Running; throws on failure or timeout.</summary>
        void Start(string name, TimeSpan timeout);
        /// <summary>Stops the service and blocks until it is Stopped; throws on failure or timeout.</summary>
        void Stop(string name, TimeSpan timeout);
        /// <summary>Names of services that depend on this one and are not stopped.</summary>
        IReadOnlyList<string> GetActiveDependents(string name);
        long GetWorkingSetBytes(string name);
    }

    public sealed class CommandResult
    {
        public int ExitCode;
        public string Output = "";
    }

    public interface ICommandRunner
    {
        CommandResult Run(string exe, string arguments, string stdin,
                          IDictionary<string, string> environment, TimeSpan timeout);
    }

    public interface IEventLogReader
    {
        bool HasApplicationEvent(string source, int eventId, DateTime sinceUtc);
    }

    public interface ISqlProbe
    {
        /// <summary>True when the server answered in any way, including "login failed".</summary>
        bool ServerResponds(string instanceName);
    }
}
