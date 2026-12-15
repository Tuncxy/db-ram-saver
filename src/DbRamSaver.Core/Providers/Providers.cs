using System.Collections.Generic;

namespace DbRamSaver.Core
{
    public static class Providers
    {
        /// <summary>All database providers known to the application. Register new ones here.</summary>
        public static IReadOnlyList<IDatabaseProvider> Create(IRegistry registry, IServiceManager services, IFileSystem files) =>
            new IDatabaseProvider[]
            {
                new MssqlProvider(registry, services, new WindowsEventLogReader(), new SqlProbe()),
                new OracleProvider(registry, services, files, new CommandRunner(), new SystemClock())
            };
    }
}
