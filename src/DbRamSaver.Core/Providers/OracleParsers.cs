using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DbRamSaver.Core
{
    public static class AlertLog
    {
        private static readonly string[] LegacyFormats = { "ddd MMM d HH:mm:ss yyyy", "ddd MMM dd HH:mm:ss yyyy" };
        private static readonly Regex IsoLine = new Regex(@"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}", RegexOptions.CultureInvariant);

        /// <summary>
        /// True if the text contains "Completed: ALTER DATABASE OPEN" under a timestamp at or after <paramref name="sinceUtc"/>.
        /// </summary>
        public static bool WasOpenedSince(string text, DateTime sinceUtc)
        {
            if (string.IsNullOrEmpty(text)) return false;
            // Legacy timestamps have second precision; allow a small margin.
            var threshold = sinceUtc.AddSeconds(-2);
            DateTime? current = null;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (TryParseTimestamp(line, out var ts)) { current = ts; continue; }
                if (current.HasValue && current.Value >= threshold &&
                    line.IndexOf("Completed: ALTER DATABASE OPEN", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        public static bool TryParseTimestamp(string line, out DateTime utc)
        {
            utc = default(DateTime);
            if (IsoLine.IsMatch(line) &&
                DateTimeOffset.TryParse(line, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dto))
            {
                utc = dto.UtcDateTime;
                return true;
            }
            if (DateTime.TryParseExact(line, LegacyFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var legacy))
            {
                utc = legacy;
                return true;
            }
            return false;
        }
    }

    public static class Lsnrctl
    {
        public static bool IsReady(string output, string sid)
        {
            if (string.IsNullOrEmpty(output)) return false;
            return Regex.IsMatch(output,
                "Instance\\s+\"" + Regex.Escape(sid) + "\",\\s*status\\s+READY\\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }
}
