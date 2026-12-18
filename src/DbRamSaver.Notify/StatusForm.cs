using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using DbRamSaver.Core;

namespace DbRamSaver.Notify
{
    /// <summary>
    /// Small non-modal window that follows one database group while it starts. It has the same
    /// size and layout in every state; only texts, the ring color and the buttons change.
    /// </summary>
    internal sealed class StatusForm : Form
    {
        private const int WsExTopmost = 0x00000008;

        private static readonly Color Amber = Color.FromArgb(0xE0, 0xA5, 0x26);
        private static readonly Color Green = Color.FromArgb(0x2E, 0x9E, 0x5B);
        private static readonly Color Orange = Color.FromArgb(0xE0, 0x7B, 0x39);
        private static readonly Color Red = Color.FromArgb(0xD6, 0x45, 0x45);

        private const double PulseSeconds = 1.2;
        private const double PulseLow = 0.45;

        private readonly int _autoCloseSeconds;
        private readonly Ring _ring;
        private readonly Label _title;
        private readonly Label _detail;
        private readonly Label _elapsed;
        private readonly Label _progress;
        private readonly ProgressBar _bar;
        private readonly Button _ok;
        private readonly Button _retry;
        private readonly Button _logs;
        private readonly ToolTip _tips = new ToolTip();
        private readonly Icon _icon;
        private readonly Timer _timer = new Timer { Interval = 50 };
        private readonly Stopwatch _watch = new Stopwatch();
        private readonly Stopwatch _pulse = Stopwatch.StartNew();
        private DateTime? _closeAt;
        private string _phase;

        /// <param name="extraScale">Enlarges the whole window on top of the real DPI; only used by --preview.</param>
        public StatusForm(int autoCloseSeconds, Action retry, Action openLogs, float extraScale = 1f)
        {
            _autoCloseSeconds = autoCloseSeconds;

            SuspendLayout();
            Text = Texts.Get("AppName");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = true;
            _icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (_icon != null) Icon = _icon;
            StartPosition = FormStartPosition.Manual;
            var system = SystemFonts.MessageBoxFont;
            Font = new Font(system.FontFamily, system.SizeInPoints * extraScale, GraphicsUnit.Point);
            AutoSize = false;
            ClientSize = new Size(460, 180);

            // All bounds are in 96-DPI pixels; AutoScaleMode.Dpi scales them once, below.
            _ring = new Ring { Bounds = new Rectangle(20, 20, 44, 44) };
            _title = NewLabel(new Rectangle(80, 16, 364, 20));
            _title.Font = new Font(Font, FontStyle.Bold);
            _detail = NewLabel(new Rectangle(80, 41, 364, 50));
            _bar = new ProgressBar { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30, Bounds = new Rectangle(83, 96, 357, 8) };
            _elapsed = NewLabel(new Rectangle(80, 110, 364, 17));
            _progress = NewLabel(new Rectangle(80, 127, 364, 17));
            _progress.ForeColor = SystemColors.GrayText;

            _ok = NewButton(Texts.Get("Button_OK"), 344);
            _ok.Click += (s, e) => Close();
            _logs = NewButton(Texts.Get("Button_OpenLogs"), 236);
            _logs.Click += (s, e) => openLogs();
            _retry = NewButton(Texts.Get("Button_Retry"), 128);
            _retry.Click += (s, e) => retry();

            Controls.AddRange(new Control[] { _ring, _title, _detail, _bar, _elapsed, _progress, _ok, _logs, _retry });
            AutoScaleDimensions = new SizeF(96f / extraScale, 96f / extraScale);
            AutoScaleMode = AutoScaleMode.Dpi;
            ResumeLayout(false);
            PerformLayout();

            _timer.Tick += OnTimer;
            _timer.Start();
        }

        private static Label NewLabel(Rectangle bounds) =>
            new Label { AutoSize = false, AutoEllipsis = true, UseMnemonic = false, Bounds = bounds };

        private static Button NewButton(string text, int left) =>
            new Button { Text = text, Bounds = new Rectangle(left, 146, 100, 26), UseVisualStyleBackColor = true };

        // The window informs; it must not take the keyboard away from SSMS or SQL Developer.
        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WsExTopmost;
                return cp;
            }
        }

        /// <summary>Which of the four looks a snapshot needs, or null if there is nothing to show.</summary>
        public static string PhaseFor(GroupSnapshot g)
        {
            switch (g.State)
            {
                case "Stopped":
                case "Stopping": return null;
                case "Starting": return "Starting";
                case "Error": return "Error";
                default: return g.Verified ? "Ready" : "Unverified";
            }
        }

        public void Apply(GroupSnapshot g)
        {
            var phase = PhaseFor(g);
            if (phase == null)
            {
                Close();
                return;
            }

            SetText(_progress, phase == "Starting" ? Texts.Code("Progress_", g.Progress, '|') : "");
            if (phase == _phase) return;
            _phase = phase;
            _closeAt = null;

            switch (phase)
            {
                case "Starting":
                    _ring.Color = Amber;
                    SetText(_title, Texts.Format("Status_Starting", g.DisplayName));
                    SetText(_detail, Texts.Get("Status_StartingDetail"));
                    _watch.Restart();
                    _pulse.Restart();
                    break;
                case "Ready":
                    _ring.Color = Green;
                    SetText(_title, Texts.Get("Status_Ready"));
                    SetText(_detail, Texts.Format("Status_ReadyDetail", g.DisplayName));
                    _watch.Stop();
                    if (_autoCloseSeconds > 0) _closeAt = DateTime.UtcNow.AddSeconds(_autoCloseSeconds);
                    break;
                case "Unverified":
                    _ring.Color = Orange;
                    SetText(_title, Texts.Get("Status_Unverified"));
                    SetText(_detail, Texts.Get("Status_UnverifiedDetail"));
                    _watch.Stop();
                    break;
                default:
                    _ring.Color = Red;
                    SetText(_title, Texts.Format("Status_Error", g.DisplayName));
                    SetText(_detail, g.Error ?? "");
                    _watch.Stop();
                    break;
            }

            _ring.Opacity = 1;
            _bar.Visible = phase == "Starting";
            _retry.Visible = phase == "Error";
            _logs.Visible = phase == "Error" || phase == "Unverified";
            _ok.Text = Texts.Get("Button_OK");
            UpdateTimes();
        }

        private void SetText(Label label, string text)
        {
            if (label.Text == text) return;
            label.Text = text;
            _tips.SetToolTip(label, text);
        }

        private void OnTimer(object sender, EventArgs e)
        {
            if (_phase == "Starting")
            {
                var wave = 0.5 + 0.5 * Math.Cos(2 * Math.PI * _pulse.Elapsed.TotalSeconds / PulseSeconds);
                _ring.Opacity = PulseLow + (1 - PulseLow) * wave;
            }
            if (_closeAt.HasValue && DateTime.UtcNow >= _closeAt.Value)
            {
                Close();
                return;
            }
            UpdateTimes();
        }

        private void UpdateTimes()
        {
            var t = _watch.Elapsed;
            // A failed start has no meaningful duration; the line keeps its place but stays empty.
            var elapsed = _phase == "Error" ? "" : Texts.Format("Status_Elapsed", $"{(int)t.TotalMinutes}:{t.Seconds:00}");
            if (_elapsed.Text != elapsed) _elapsed.Text = elapsed;
            if (_closeAt.HasValue)
            {
                var text = Texts.Format("Status_AutoClose", Math.Max(1, (int)Math.Ceiling((_closeAt.Value - DateTime.UtcNow).TotalSeconds)));
                if (_ok.Text != text) _ok.Text = text;
            }
        }

        /// <summary>For --preview: the texts that do not fit where they are shown.</summary>
        public IReadOnlyList<string> FindClippedTexts()
        {
            var clipped = new List<string>();
            foreach (var label in new[] { _title, _detail, _elapsed, _progress })
            {
                if (label.Text.Length == 0) continue;
                var singleLine = label != _detail;
                var flags = singleLine ? TextFormatFlags.SingleLine : TextFormatFlags.WordBreak;
                var size = TextRenderer.MeasureText(label.Text, label.Font, new Size(label.Width, int.MaxValue), flags | TextFormatFlags.NoPrefix);
                if (size.Width > label.Width || size.Height > label.Height)
                    clipped.Add($"{size.Width}x{size.Height} in {label.Width}x{label.Height}: {label.Text}");
            }
            foreach (var button in new[] { _ok, _logs, _retry })
                if (button.Visible && TextRenderer.MeasureText(button.Text, button.Font).Width > button.Width - 6)
                    clipped.Add("button: " + button.Text);
            return clipped;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Dispose();
                _tips.Dispose();
                _icon?.Dispose();
            }
            base.Dispose(disposing);
        }

        /// <summary>An unfilled circle: just a colored outline on the window background.</summary>
        private sealed class Ring : Control
        {
            private Color _color = Amber;
            private double _opacity = 1;

            public Ring()
            {
                SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                         ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                SetStyle(ControlStyles.Selectable, false);
            }

            public Color Color
            {
                set { _color = value; Invalidate(); }
            }

            public double Opacity
            {
                set
                {
                    if (Math.Abs(_opacity - value) < 0.005) return;
                    _opacity = value;
                    Invalidate();
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.Clear(BackColor);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                // 4 px at the designed 44 px diameter; follows the DPI scaling of the control.
                var stroke = Width * 4f / 44f;
                var inset = stroke / 2 + 0.5f;
                using (var pen = new Pen(Color.FromArgb((int)Math.Round(255 * _opacity), _color), stroke))
                    e.Graphics.DrawEllipse(pen, inset, inset, Width - 2 * inset, Height - 2 * inset);
            }
        }
    }
}
