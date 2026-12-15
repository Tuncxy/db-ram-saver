using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using DbRamSaver.Core;

namespace DbRamSaver.Notify
{
    /// <summary>
    /// Development aid: renders every state of the status window, in both languages and at
    /// 100 % and 150 %, to PNG files, and reports texts that do not fit.
    /// </summary>
    internal static class Preview
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        public static int Run(string folder)
        {
            // Unaware of the real monitor DPI, so "100 %" means 96 DPI on any machine.
            SetProcessDpiAwarenessContext(new IntPtr(-1));
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Directory.CreateDirectory(folder);

            var report = new StringBuilder();
            var problems = 0;
            foreach (var scale in new[] { 1f, 1.5f })
                foreach (var language in new[] { "tr", "en" })
                {
                    Texts.SetLanguage(language);
                    foreach (var sample in Samples(language))
                    {
                        var name = $"{sample.Key}-{language}-{scale * 100:0}";
                        using (var form = new OffscreenForm(scale))
                        {
                            var window = form.Window;
                            window.Apply(sample.Value);
                            form.ShowOffscreen();
                            Application.DoEvents();
                            using (var bitmap = new Bitmap(window.Width, window.Height))
                            {
                                window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, window.Size));
                                bitmap.Save(Path.Combine(folder, name + ".png"), ImageFormat.Png);
                            }
                            report.AppendLine($"{name}: client {window.ClientSize.Width}x{window.ClientSize.Height}");
                            foreach (var text in window.FindClippedTexts())
                            {
                                // A long Windows error is meant to be cut; the full text is in the logs.
                                var expected = sample.Key == "4-error";
                                if (!expected) problems++;
                                report.AppendLine((expected ? "  cut (expected): " : "  CLIPPED: ") + text);
                            }
                        }
                    }
                }

            report.AppendLine(problems == 0 ? "OK" : problems + " problem(s)");
            File.WriteAllText(Path.Combine(folder, "report.txt"), report.ToString());
            return problems == 0 ? 0 : 1;
        }

        private static IEnumerable<KeyValuePair<string, GroupSnapshot>> Samples(string language)
        {
            GroupSnapshot Make(string state, bool verified = true, string progress = null, string error = null) =>
                new GroupSnapshot { Id = "oracle", DisplayName = "Oracle Database", State = state, Verified = verified, Progress = progress, Error = error };

            yield return new KeyValuePair<string, GroupSnapshot>("1-starting", Make("Starting", progress: "ServiceStarting|OracleOraDB19Home1TNSListener"));
            yield return new KeyValuePair<string, GroupSnapshot>("2-ready", Make("Ready"));
            yield return new KeyValuePair<string, GroupSnapshot>("3-unverified", Make("Ready", verified: false));
            yield return new KeyValuePair<string, GroupSnapshot>("4-error", Make("Error", error:
                "OracleServiceORCL: Cannot start service OracleServiceORCL on computer '.'. The service did not respond to the start or control request in a timely fashion. The account may not have the right to log on as a service, or a file the service needs is missing."));
        }

        /// <summary>Shows a StatusForm far outside every monitor, without activating it.</summary>
        private sealed class OffscreenForm : IDisposable
        {
            public readonly StatusForm Window;

            public OffscreenForm(float scale)
            {
                Window = new StatusForm(0, () => { }, () => { }, scale) { ShowInTaskbar = false };
            }

            public void ShowOffscreen()
            {
                Window.Location = new Point(-20000, -20000);
                Window.Show();
            }

            public void Dispose() => Window.Dispose();
        }
    }
}
