using System.Collections.Generic;
using System.Runtime.Serialization;

namespace DbRamSaver.Core
{
    [DataContract]
    public sealed class GroupSnapshot
    {
        [DataMember(Name = "id", Order = 0)] public string Id { get; set; }
        [DataMember(Name = "displayName", Order = 1)] public string DisplayName { get; set; }
        [DataMember(Name = "state", Order = 2)] public string State { get; set; }
        [DataMember(Name = "verified", Order = 3)] public bool Verified { get; set; }
        [DataMember(Name = "clients", Order = 4)] public int Clients { get; set; }
        [DataMember(Name = "paused", Order = 5)] public bool Paused { get; set; }
        [DataMember(Name = "error", Order = 6)] public string Error { get; set; }
        /// <summary>Progress key with arguments, e.g. "ServiceStarting|MSSQLSERVER".</summary>
        [DataMember(Name = "progress", Order = 7)] public string Progress { get; set; }
    }

    /// <summary>Service to client: the complete current state. Sent on connect and on every change.</summary>
    [DataContract]
    public sealed class StatusChanged
    {
        [DataMember(Name = "groups", Order = 0)] public List<GroupSnapshot> Groups { get; set; } = new List<GroupSnapshot>();
    }

    [DataContract]
    public sealed class ServerMessage
    {
        [DataMember(Name = "status", Order = 0, EmitDefaultValue = false)] public StatusChanged Status { get; set; }
    }

    /// <summary>Client to service. Addresses a managed group only; service names are never accepted.</summary>
    [DataContract]
    public sealed class Command
    {
        public const string StartNow = "startNow";
        public const string StopNow = "stopNow";
        public const string Hold = "hold";
        public const string Unhold = "unhold";
        public const string Pause = "pause";
        public const string Resume = "resume";
        public const string TakeOver = "takeOver";

        [DataMember(Name = "action", Order = 0)] public string Action { get; set; }
        [DataMember(Name = "group", Order = 1)] public string Group { get; set; }
    }
}
