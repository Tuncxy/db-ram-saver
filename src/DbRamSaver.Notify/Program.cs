using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using DbRamSaver.Core;

namespace DbRamSaver.Notify
{
    /// <summary>
    /// The status window of one database group. The Windows service starts this process when the
    /// group begins to start; the process ends as soon as the window closes.
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--preview") return Preview.Run(args[1]);
            if (args.Length != 2 || args[0] != "--group" || !ServiceNameRules.IsKnownProvider(args[1])) return 2;

            var groupId = args[1];
            using (var only = NameGuard.TryTake(NameGuard.ForWindow(groupId)))
            {
                if (only == null) return 0; // this group already has a window in this session
                Run(groupId);
            }
            return 0;
        }

        private static void Run(string groupId)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var config = LoadConfig();
            Texts.SetLanguage(config.Language);

            PipeClient client;
            try { client = PipeClient.Connect(AppPaths.DefaultPipeName, TimeSpan.FromSeconds(10)); }
            catch (Exception ex) when (ex is TimeoutException || ex is IOException || ex is UnauthorizedAccessException) { return; }

            using (client)
            {
                var first = Read(client);
                var group = Find(first, groupId);
                if (group == null || StatusForm.PhaseFor(group) == null) return;

                NameGuard slot = null;
                var index = 0;
                for (; index < 4 && slot == null; index++)
                    slot = NameGuard.TryTake(@"Local\DbRamSaver.Notify.slot" + index);
                index = slot == null ? 0 : index - 1;

                using (slot)
                using (var form = new StatusForm(config.StatusAutoCloseSeconds, () => Retry(client, groupId), OpenLogs))
                {
                    form.Load += (s, e) => form.Location = PositionFor(form, index);
                    form.Shown += (s, e) => Task.Run(() => Follow(client, form, groupId));
                    form.Apply(group);
                    Application.Run(form);
                }
            }
        }

        // Centered; a window for a second database goes below the first one.
        private static Point PositionFor(Form form, int slot)
        {
            var area = Screen.PrimaryScreen.WorkingArea;
            var gap = form.Height / 20;
            var x = area.Left + (area.Width - form.Width) / 2;
            var y = area.Top + (area.Height - form.Height) / 2 + slot * (form.Height + gap);
            return new Point(x, Math.Min(y, area.Bottom - form.Height));
        }

        private static ServerMessage Read(PipeClient client)
        {
            try
            {
                var read = client.ReadAsync();
                return read.Wait(TimeSpan.FromSeconds(10)) ? read.Result : null;
            }
            catch (AggregateException) { return null; }
        }

        private static GroupSnapshot Find(ServerMessage message, string groupId) =>
            message?.Status?.Groups?.FirstOrDefault(g => g.Id == groupId);

        private static async Task Follow(PipeClient client, StatusForm form, string groupId)
        {
            try
            {
                ServerMessage message;
                while ((message = await client.ReadAsync().ConfigureAwait(false)) != null)
                {
                    var group = Find(message, groupId);
                    if (group == null) break;
                    form.BeginInvoke((Action)(() => { if (!form.IsDisposed) form.Apply(group); }));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException ||
                                       ex is System.Runtime.Serialization.SerializationException) { }

            // The service went away or no longer manages this group.
            try { form.BeginInvoke((Action)form.Close); }
            catch (InvalidOperationException) { /* already closed */ }
        }

        private static void Retry(PipeClient client, string groupId)
        {
            Task.Run(() =>
            {
                try { client.Send(new Command { Action = Command.StartNow, Group = groupId }); }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException) { }
            });
        }

        private static Config LoadConfig()
        {
            try { return ConfigStore.Load(AppPaths.ConfigFile(AppPaths.DefaultDataDir)); }
            catch (Exception) { return new Config(); }
        }

        private static void OpenLogs()
        {
            var dir = AppPaths.LogDir(AppPaths.DefaultDataDir);
            if (!Directory.Exists(dir)) dir = AppPaths.DefaultDataDir;
            if (!Directory.Exists(dir)) return;
            try
            {
                Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + dir + "\"");
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException || ex is IOException) { }
        }
    }
}
