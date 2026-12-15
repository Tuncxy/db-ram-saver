using System.Globalization;
using System.Linq;
using System.Resources;
using System.Threading;

namespace DbRamSaver.Notify
{
    internal static class Texts
    {
        private static readonly ResourceManager Resources = new ResourceManager("DbRamSaver.Notify.Strings", typeof(Texts).Assembly);
        private static readonly CultureInfo WindowsUiCulture = CultureInfo.CurrentUICulture;

        public static void SetLanguage(string language)
        {
            var culture = language == "tr" ? new CultureInfo("tr-TR")
                        : language == "en" ? new CultureInfo("en-US")
                        : WindowsUiCulture;
            Thread.CurrentThread.CurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
        }

        public static string Get(string key) => Resources.GetString(key) ?? key;
        public static string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentUICulture, Get(key), args);

        /// <summary>Localizes codes such as "ServiceStarting|MSSQLSERVER".</summary>
        public static string Code(string prefix, string code, char separator)
        {
            if (string.IsNullOrEmpty(code)) return "";
            var parts = code.Split(separator);
            var template = Resources.GetString(prefix + parts[0]);
            if (template == null) return code;
            return string.Format(CultureInfo.CurrentUICulture, template, parts.Skip(1).Cast<object>().ToArray());
        }
    }
}
