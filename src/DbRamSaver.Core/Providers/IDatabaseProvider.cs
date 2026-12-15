using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DbRamSaver.Core
{
    public sealed class DbInstance
    {
        public string ProviderId { get; set; }
        public string Name { get; set; }
        /// <summary>Services always started with the instance, in start order.</summary>
        public List<string> Services { get; set; } = new List<string>();
        /// <summary>Services the user may choose to start with the instance.</summary>
        public List<string> OptionalServices { get; set; } = new List<string>();
        /// <summary>User-selected optional services (filled from config).</summary>
        public List<string> ExtraServices { get; set; } = new List<string>();

        public string Key => ProviderId + ":" + Name;

        public static DbInstance FromConfig(ManagedInstance m) => new DbInstance
        {
            ProviderId = m.Provider,
            Name = m.Name,
            Services = m.Services.ToList(),
            ExtraServices = m.ExtraServices.ToList(),
            OptionalServices = m.ExtraServices.Concat(m.Companions).ToList()
        };
    }

    public sealed class ReadinessResult
    {
        public bool Verified { get; private set; }
        public string Detail { get; private set; }
        public static ReadinessResult Ready(string detail) => new ReadinessResult { Verified = true, Detail = detail };
        public static ReadinessResult Unverified(string detail) => new ReadinessResult { Verified = false, Detail = detail };
    }

    public interface IDatabaseProvider
    {
        string Id { get; }
        string DisplayName { get; }
        IReadOnlyList<DbInstance> Detect();
        IReadOnlyList<string> GetStartOrder(DbInstance instance);
        IReadOnlyList<string> GetStopOrder(DbInstance instance);
        Task<ReadinessResult> WaitUntilReadyAsync(DbInstance instance, DateTime startedAt,
                                                  IProgress<string> progress, CancellationToken ct);
        /// <summary>Warning codes such as "OracleAutostartDisabled:ORCL". The UI localizes them.</summary>
        IReadOnlyList<string> CheckPrerequisites(DbInstance instance);
    }

    public sealed class ReadinessOptions
    {
        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(4);
        public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);
        public TimeSpan RegisterAfter { get; set; } = TimeSpan.FromSeconds(20);
    }
}
