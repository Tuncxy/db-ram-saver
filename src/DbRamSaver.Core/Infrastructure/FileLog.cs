using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace DbRamSaver.Core
{
    /// <summary>One log file per day; files older than 14 days are deleted.</summary>
    public sealed class FileLog : ILog
    {
        private const int KeepDays = 14;
        private readonly string _dir;
        private readonly bool _echo;
        private readonly object _lock = new object();
        private DateTime _day;

        public FileLog(string dir, bool echoToConsole = false)
        {
            _dir = dir;
            _echo = echoToConsole;
        }

        public void Info(string message) => Write("INFO ", message);
        public void Warn(string message) => Write("WARN ", message);
        public void Error(string message, Exception ex = null) => Write("ERROR", ex == null ? message : message + Environment.NewLine + ex);

        private void Write(string level, string message)
        {
            var now = DateTime.Now;
            var line = now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + level + " " + message;
            lock (_lock)
            {
                if (_echo) Console.WriteLine(line);
                try
                {
                    Directory.CreateDirectory(_dir);
                    if (now.Date != _day)
                    {
                        _day = now.Date;
                        DeleteOld(now);
                    }
                    var file = Path.Combine(_dir, "dbramsaver-" + now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
                    File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private void DeleteOld(DateTime now)
        {
            foreach (var file in Directory.GetFiles(_dir, "dbramsaver-*.log"))
            {
                var stamp = Path.GetFileNameWithoutExtension(file).Substring("dbramsaver-".Length);
                if (DateTime.TryParseExact(stamp, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) &&
                    day < now.Date.AddDays(-KeepDays))
                    File.Delete(file);
            }
        }
    }
}
