using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DbRamSaver.Core
{
    public sealed class ClientInstallInfo
    {
        public string Id;
        public bool Found;
        public string Detail;
    }

    public sealed class ClientInstallDetector
    {
        private readonly IFileSystem _files;
        private readonly Func<Environment.SpecialFolder, string> _folder;

        public ClientInstallDetector(IFileSystem files, Func<Environment.SpecialFolder, string> folder = null)
        {
            _files = files;
            _folder = folder ?? Environment.GetFolderPath;
        }

        public ClientInstallInfo Detect(ClientDefinition client)
        {
            switch (client.Id)
            {
                case "ssms": return Info(client.Id, FindSsms());
                case "sqldeveloper": return Info(client.Id, FindSqlDeveloper());
                default: return Info(client.Id, null);
            }
        }

        private static ClientInstallInfo Info(string id, string detail) =>
            new ClientInstallInfo { Id = id, Found = detail != null, Detail = detail };

        private string FindSsms()
        {
            var roots = new[] { _folder(Environment.SpecialFolder.ProgramFiles), _folder(Environment.SpecialFolder.ProgramFilesX86) };
            var found = new List<string>();
            foreach (var root in roots.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var dir in _files.GetDirectories(root))
                {
                    var name = Path.GetFileName(dir);
                    if (!name.StartsWith("Microsoft SQL Server Management Studio", StringComparison.OrdinalIgnoreCase)) continue;
                    var candidates = new[]
                    {
                        Path.Combine(dir, "Release", "Common7", "IDE", "SSMS.exe"),   // 21+
                        Path.Combine(dir, "Common7", "IDE", "Ssms.exe")               // 18-20
                    };
                    found.AddRange(candidates.Where(_files.FileExists));
                }
            }
            return found.Count == 0 ? null : string.Join("; ", found);
        }

        private string FindSqlDeveloper()
        {
            var known = new[]
            {
                @"C:\sqldeveloper\sqldeveloper.exe",
                Path.Combine(_folder(Environment.SpecialFolder.ProgramFiles), "sqldeveloper", "sqldeveloper.exe")
            };
            var exe = known.FirstOrDefault(_files.FileExists);
            if (exe != null) return exe;

            foreach (var menu in new[] { _folder(Environment.SpecialFolder.CommonPrograms), _folder(Environment.SpecialFolder.Programs) })
            {
                if (string.IsNullOrEmpty(menu)) continue;
                var link = _files.GetFiles(menu, "*SQL Developer*.lnk", recursive: true).FirstOrDefault();
                if (link != null) return link;
            }

            var appData = Path.Combine(_folder(Environment.SpecialFolder.ApplicationData), "SQL Developer");
            return _files.DirectoryExists(appData) ? appData : null;
        }
    }
}
