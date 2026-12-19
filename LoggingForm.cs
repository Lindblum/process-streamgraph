using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace ProcessStreamgraph
{
    /// <summary>
    /// What to log, how often, and how much to keep, with how fast each choice fills the disk: estimated from
    /// what a snapshot of the computer takes now, and measured from the log files already written.
    /// </summary>
    internal sealed class LoggingForm : Form
    {
        private readonly ActivityLog log;
        private readonly ProcessMonitor monitor;
        private readonly Theme theme;
        private readonly float scale;
        private readonly CheckBox enabled;
        private readonly TextBox folder;
        private readonly CheckBox[] featureOn = new CheckBox[ActivityLog.Features.Length];
        private readonly NumericUpDown[] seconds = new NumericUpDown[ActivityLog.Features.Length];
        private readonly Label[] perHour = new Label[ActivityLog.Features.Length], perDay = new Label[ActivityLog.Features.Length],
                                 measuredDay = new Label[ActivityLog.Features.Length], onDisk = new Label[ActivityLog.Features.Length];
        private readonly Label totalHour, totalDay, totalMeasured, totalDisk, summary, status;
        private readonly NumericUpDown maxMegabytes, maxDays;
        private DateTime lastEstimate, lastMeasure;
        private readonly double[] estimates = new double[ActivityLog.Features.Length];
        private bool loading;

        public LoggingForm(ActivityLog log, ProcessMonitor monitor, Theme theme, int dpi, Font font)
        {
            this.log = log;
            this.monitor = monitor;
            this.theme = theme;
            scale = dpi / 96f;

            Text = "Logging";
            using (var stream = typeof(LoggingForm).Assembly.GetManifestResourceStream("ProcessStreamgraph.app.ico"))
                if (stream != null) Icon = new Icon(stream);
            Font = font;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(S(1000), S(620));
            MinimumSize = new Size(S(760), S(520));

            var note = new Label
            {
                AutoSize = true,
                Dock = DockStyle.Top,
                Padding = new Padding(S(14), S(10), S(14), S(6)), UseMnemonic = false,
                Text = "Logs are written in the background, while the program runs, as files a spreadsheet opens (packets as files Wireshark opens). " +
                       "Estimated is what each choice would add, from what a snapshot of this computer takes now. Measured is from the log files " +
                       "already written: their size over the time they were being written, so the time between runs doesn't count."
            };

            enabled = new CheckBox { Text = "Write logs", AutoSize = true, Font = new Font(font, FontStyle.Bold), Margin = new Padding(0, S(4), S(24), S(4)) };
            enabled.CheckedChanged += (s, e) => Changed();
            folder = new TextBox { Width = S(420), Margin = new Padding(S(4), S(2), S(4), S(2)) };
            folder.Leave += (s, e) => SetFolder(folder.Text);
            folder.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                SetFolder(folder.Text);
                e.SuppressKeyPress = true;
            };
            var browse = SmallButton("Browse\u2026");
            browse.Click += (s, e) =>
            {
                using (var dialog = new FolderBrowserDialog { Description = "Where the logs are written", SelectedPath = log.Settings.Folder, ShowNewFolderButton = true })
                    if (dialog.ShowDialog(this) == DialogResult.OK) SetFolder(dialog.SelectedPath);
            };
            var openFolder = SmallButton("Open Folder");
            openFolder.Click += (s, e) =>
            {
                try
                {
                    Directory.CreateDirectory(log.Settings.Folder);
                    Process.Start("explorer.exe", "\"" + log.Settings.Folder + "\"");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception)
                {
                    MessageBox.Show(this, "Couldn't open the folder: " + ex.Message, "Logging", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(S(14), S(4), S(14), S(8)) };
            top.Controls.AddRange(new Control[] { enabled, new Label { Text = "Folder:", AutoSize = true, Anchor = AnchorStyles.Left }, folder, browse, openFolder });

            // The features, one row each, with their estimates.
            var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 6, Padding = new Padding(S(14), S(4), S(14), S(4)) };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 1; i < 6; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(i == 1 ? 120 : 112)));
            string[] titles = { "Log", "Every", "Estimated an hour", "Estimated a day", "Measured a day", "On disk" };
            for (int c = 0; c < titles.Length; c++)
                grid.Controls.Add(new Label { Text = titles[c], AutoSize = true, Font = new Font(font, FontStyle.Bold), Anchor = c >= 2 ? AnchorStyles.Right : AnchorStyles.Left, Margin = new Padding(0, 0, 0, S(6)) }, c, 0);
            int row = 1;
            foreach (LogFeature feature in ActivityLog.Features)
            {
                int f = (int)feature;
                var cell = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, S(10), S(8)), Dock = DockStyle.Fill };
                featureOn[f] = new CheckBox { Text = ActivityLog.Names[f], AutoSize = true, Margin = Padding.Empty, UseMnemonic = false };
                featureOn[f].CheckedChanged += (s, e) => Changed();
                var description = new Label { Text = ActivityLog.Descriptions[f], AutoSize = true, UseMnemonic = false, Margin = new Padding(S(18), 0, 0, 0), Tag = "muted" };
                cell.Controls.Add(featureOn[f]);
                cell.Controls.Add(description);
                grid.Controls.Add(cell, 0, row);
                if (feature == LogFeature.Packets)
                {
                    grid.Controls.Add(new Label { Text = "As captured", AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(0, S(2), 0, 0) }, 1, row);
                }
                else
                {
                    var every = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, Anchor = AnchorStyles.Left | AnchorStyles.Top };
                    seconds[f] = new NumericUpDown { Minimum = 1, Maximum = 3600, Width = S(64), TextAlign = HorizontalAlignment.Right, Margin = Padding.Empty };
                    seconds[f].ValueChanged += (s, e) => Changed();
                    every.Controls.Add(seconds[f]);
                    every.Controls.Add(new Label { Text = "s", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(S(3), S(3), 0, 0) });
                    grid.Controls.Add(every, 1, row);
                }
                perHour[f] = Number(grid, 2, row);
                perDay[f] = Number(grid, 3, row);
                measuredDay[f] = Number(grid, 4, row);
                onDisk[f] = Number(grid, 5, row);
                row++;
            }
            grid.Controls.Add(new Label { Text = "Together, for what's ticked", AutoSize = true, Font = new Font(font, FontStyle.Bold), Margin = new Padding(0, S(4), 0, 0) }, 0, row);
            totalHour = Number(grid, 2, row, true);
            totalDay = Number(grid, 3, row, true);
            totalMeasured = Number(grid, 4, row, true);
            totalDisk = Number(grid, 5, row, true);

            // The limits, and what they come to at these rates.
            maxMegabytes = new NumericUpDown { Minimum = 10, Maximum = 1000000, Increment = 256, Width = S(80), TextAlign = HorizontalAlignment.Right, Anchor = AnchorStyles.Left };
            maxDays = new NumericUpDown { Minimum = 1, Maximum = 3650, Width = S(60), TextAlign = HorizontalAlignment.Right, Anchor = AnchorStyles.Left };
            maxMegabytes.ValueChanged += (s, e) => Changed();
            maxDays.ValueChanged += (s, e) => Changed();
            var limits = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(S(14), S(10), S(14), S(2)) };
            limits.Controls.AddRange(new Control[]
            {
                new Label { Text = "Keep at most", AutoSize = true, Anchor = AnchorStyles.Left, Font = new Font(font, FontStyle.Bold) }, maxMegabytes,
                new Label { Text = "MB of logs, and none older than", AutoSize = true, Anchor = AnchorStyles.Left }, maxDays,
                new Label { Text = "days. The oldest files are deleted first.", AutoSize = true, Anchor = AnchorStyles.Left }
            });
            summary = new Label { AutoSize = true, UseMnemonic = false, Dock = DockStyle.Top, Padding = new Padding(S(14), S(6), S(14), S(4)) };
            status = new Label { AutoSize = true, UseMnemonic = false, Dock = DockStyle.Top, Padding = new Padding(S(14), S(2), S(14), S(4)) };

            var deleteAll = new Button { Text = "Delete All Logs\u2026", AutoSize = true, Padding = new Padding(S(6), S(2), S(6), S(2)), Anchor = AnchorStyles.Left };
            deleteAll.Click += (s, e) =>
            {
                if (MessageBox.Show(this, "Delete every log file in " + log.Settings.Folder + "?", "Logging", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK)
                    log.DeleteAll();
            };
            var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel, Padding = new Padding(S(6), S(2), S(6), S(2)), Anchor = AnchorStyles.Right };
            close.Click += (s, e) => Close();
            CancelButton = close;
            var buttons = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2, Padding = new Padding(S(14), S(10), S(14), S(12)) };
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons.Controls.Add(deleteAll, 0, 0);
            buttons.Controls.Add(close, 1, 0);

            var body = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            // Docked last to first.
            body.Controls.Add(status);
            body.Controls.Add(summary);
            body.Controls.Add(limits);
            body.Controls.Add(grid);
            body.Controls.Add(top);
            body.Controls.Add(note);
            Controls.Add(body);
            Controls.Add(buttons);

            SafetyDrawing.Style(this, theme);
            note.ForeColor = theme.MutedInk;
            foreach (Control c in All(grid))
                if (c is Label label && (string)label.Tag == "muted") label.ForeColor = theme.MutedInk;
            foreach (NumericUpDown box in new[] { maxMegabytes, maxDays, seconds[0], seconds[1], seconds[2] })
            {
                box.BackColor = theme.IsDark ? theme.InactiveSelection : theme.Window;
                box.ForeColor = theme.WindowText;
            }

            void Fit()
            {
                int width = Math.Max(S(300), ClientSize.Width - S(28) - SystemInformation.VerticalScrollBarWidth);
                note.MaximumSize = summary.MaximumSize = status.MaximumSize = new Size(width, 0);
                int descriptionWidth = Math.Max(S(200), width - S(120) - 4 * S(112) - S(40));
                foreach (Control c in All(grid))
                    if (c is Label label && (string)label.Tag == "muted") label.MaximumSize = new Size(descriptionWidth, 0);
            }
            Resize += (s, e) => Fit();
            Fit();

            loading = true;
            enabled.Checked = log.Settings.Enabled;
            folder.Text = log.Settings.Folder;
            foreach (LogFeature feature in ActivityLog.Features)
            {
                int f = (int)feature;
                featureOn[f].Checked = log.Settings.On[f];
                if (seconds[f] != null) seconds[f].Value = Math.Max(1, Math.Min(3600, log.Settings.Seconds[f]));
            }
            maxMegabytes.Value = Math.Max(10, Math.Min(1000000, log.Settings.MaxMegabytes));
            maxDays.Value = Math.Max(1, Math.Min(3650, log.Settings.MaxDays));
            loading = false;

            log.MeasuredChanged += OnMeasured;
            log.Measure();
            RefreshData();
        }

        private int S(int pixels) => (int)(pixels * scale);

        private Button SmallButton(string text) =>
            new Button { Text = text, AutoSize = true, Padding = new Padding(S(4), 0, S(4), 0), Margin = new Padding(S(2), 0, S(2), 0), Anchor = AnchorStyles.Left };

        private static Label Number(TableLayoutPanel grid, int column, int row, bool bold = false)
        {
            var label = new Label { AutoSize = true, Anchor = AnchorStyles.Right | AnchorStyles.Top, Margin = new Padding(0, bold ? 4 : 2, 0, 0), Text = "" };
            if (bold) label.Font = new Font(grid.Font, FontStyle.Bold);
            grid.Controls.Add(label, column, row);
            return label;
        }

        private static System.Collections.Generic.IEnumerable<Control> All(Control root)
        {
            foreach (Control c in root.Controls)
            {
                yield return c;
                foreach (Control inner in All(c)) yield return inner;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            NativeMethods.SetDarkTitleBar(Handle, theme.IsDark);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            log.MeasuredChanged -= OnMeasured;
            Icon?.Dispose();
            base.OnFormClosed(e);
        }

        private void OnMeasured()
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)ShowNumbers);
        }

        private void SetFolder(string path)
        {
            path = (path ?? "").Trim();
            if (path.Length == 0 || !Path.IsPathRooted(path))
            {
                folder.Text = log.Settings.Folder;
                return;
            }
            folder.Text = path;
            if (string.Equals(path, log.Settings.Folder, StringComparison.OrdinalIgnoreCase)) return;
            log.Settings.Folder = path;
            log.SettingsChanged();
        }

        private void Changed()
        {
            if (loading) return;
            LogSettings settings = log.Settings;
            settings.Enabled = enabled.Checked;
            foreach (LogFeature feature in ActivityLog.Features)
            {
                int f = (int)feature;
                settings.On[f] = featureOn[f].Checked;
                if (seconds[f] != null) settings.Seconds[f] = (int)seconds[f].Value;
            }
            settings.MaxMegabytes = (int)maxMegabytes.Value;
            settings.MaxDays = (int)maxDays.Value;
            log.SettingsChanged();
            lastEstimate = default;
            RefreshData();
        }

        /// <summary>Brings the estimates up to date. Called by the main window after each sample.</summary>
        public void RefreshData()
        {
            DateTime now = DateTime.Now;
            if ((now - lastMeasure).TotalSeconds >= 10)
            {
                lastMeasure = now;
                log.Measure();
            }
            if ((now - lastEstimate).TotalSeconds < 2) return;
            lastEstimate = now;
            foreach (LogFeature feature in ActivityLog.Features)
            {
                int f = (int)feature;
                estimates[f] = log.EstimateBytesPerHour(feature, monitor, seconds[f] != null ? (int)seconds[f].Value : 0);
            }
            ShowNumbers();
        }

        private static string Bytes(double bytes) =>
            double.IsNaN(bytes) ? "" : bytes <= 0 ? "0 KB" : Format.Memory(bytes / 1048576.0);

        private void ShowNumbers()
        {
            LogMeasurement[] measured = log.Measured;
            double hour = 0, measuredTotal = 0;
            long disk = 0;
            bool anyMeasured = false;
            foreach (LogFeature feature in ActivityLog.Features)
            {
                int f = (int)feature;
                bool on = featureOn[f].Checked;
                double estimate = estimates[f];
                if (feature == LogFeature.Packets && double.IsNaN(estimate))
                {
                    perHour[f].Text = "With a capture";
                    perDay[f].Text = "";
                }
                else
                {
                    perHour[f].Text = Bytes(estimate);
                    perDay[f].Text = Bytes(estimate * 24);
                    if (on && !double.IsNaN(estimate)) hour += estimate;
                }
                double rate = measured[f].BytesPerHour;
                measuredDay[f].Text = measured[f].Files == 0 ? "" : double.IsNaN(rate) ? "Too soon" : Bytes(rate * 24);
                if (on && !double.IsNaN(rate))
                {
                    measuredTotal += rate;
                    anyMeasured = true;
                }
                onDisk[f].Text = measured[f].Files == 0 ? "" : Bytes(measured[f].Bytes);
                disk += measured[f].Bytes;
                Color ink = on ? theme.ControlText : theme.MutedInk;
                perHour[f].ForeColor = perDay[f].ForeColor = measuredDay[f].ForeColor = ink;
            }
            totalHour.Text = Bytes(hour);
            totalDay.Text = Bytes(hour * 24);
            totalMeasured.Text = anyMeasured ? Bytes(measuredTotal * 24) : "";
            totalDisk.Text = Bytes(disk);

            // What the limits come to at the estimated rate, if the program ran all day.
            double day = hour * 24;
            long cap = (long)maxMegabytes.Value * 1024 * 1024;
            int days = (int)maxDays.Value;
            string text;
            if (!enabled.Checked) text = "Logging is off.";
            else if (day <= 0) text = "Nothing ticked adds to the logs at the moment.";
            else
            {
                double daysToCap = cap / day;
                text = daysToCap >= days
                    ? $"At about {Bytes(day)} a day of running, {days} days of logs come to about {Bytes(day * days)}, within the {Bytes(cap)} limit: logs are deleted as they pass {days} days old."
                    : $"At about {Bytes(day)} a day of running, the {Bytes(cap)} limit holds about {FormatDays(daysToCap)} of logs: older ones are deleted to make room, well before {days} days.";
                if (featureOn[(int)LogFeature.Packets].Checked && double.IsNaN(estimates[(int)LogFeature.Packets]))
                    text += " Packets add as much again as the traffic a capture catches.";
            }
            long free = log.FreeSpace();
            if (free >= 0)
            {
                string drive = Path.GetPathRoot(log.Settings.Folder)?.TrimEnd('\\') ?? "";
                text += $" {drive} has {Bytes(free)} free.";
                if (enabled.Checked && cap > free - (1L << 30))
                    text += " The limit is more than that drive can spare; logging pauses if less than 1 GB is left.";
            }
            summary.Text = text;
            status.Text = log.Status;
            status.ForeColor = theme.IsDark ? Color.FromArgb(0xf2, 0xa6, 0x00) : Color.FromArgb(0xa0, 0x5a, 0x00);
        }

        private static string FormatDays(double days) =>
            days >= 2 ? Math.Floor(days).ToString("N0") + " days" : days >= 1 / 24.0 ? Math.Round(days * 24).ToString("N0") + " hours" : "less than an hour";
    }
}
