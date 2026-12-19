using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace ProcessStreamgraph
{
    /// <summary>
    /// What System &amp; shared is made of, and how each part and each kernel pool tag has changed, so
    /// that steady growth such as a driver's leak can be found.
    /// </summary>
    internal sealed class SystemMemoryForm : Form
    {
        private enum TagColumn { Tag, Driver, NonPaged, Paged, Total, Change, PerHour, Allocations }

        private readonly SystemMemoryMonitor data;
        private readonly Theme theme;
        private readonly float scale;
        private readonly SystemPartsChart chart;
        private readonly WheelListView parts, tags;
        private readonly Label tagStatus, since;
        private readonly ContextMenuStrip menu;
        private readonly List<ConnectionsView.HeaderFiller> headerFillers = new List<ConnectionsView.HeaderFiller>();
        private List<PoolTag> rows = new List<PoolTag>();
        private TagColumn sortColumn = TagColumn.Total;
        private bool sortDescending = true;
        private int hotPart = -1, hotTag = -1;
        private bool findingDrivers;

        // Lengths of the chart's time axis, in seconds, that its slider steps through; 0 is all there is, this run's and what was logged before.
        private static readonly int[] TimeSpans = TimeSpanChoices.All;
        // Kept while the program runs, so the window opens again at the span last chosen.
        private static int spanIndex = TimeSpans.Length - 1;

        private static string SpanText(int seconds) => TimeSpanChoices.Text(seconds);

        public SystemMemoryForm(ProcessMonitor monitor, Theme theme, int dpi, Font font)
        {
            data = monitor.SystemBreakdown;
            this.theme = theme;
            scale = dpi / 96f;

            Text = "System & Shared Memory";
            using (var stream = typeof(SystemMemoryForm).Assembly.GetManifestResourceStream("ProcessStreamgraph.app.ico"))
                if (stream != null) Icon = new Icon(stream);
            Font = font;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(S(1100), S(860));
            MinimumSize = new Size(S(640), S(520));

            var note = new Label
            {
                AutoSize = true,
                Dock = DockStyle.Top,
                Padding = new Padding(S(14), S(10), S(14), S(8)),
                Text = "Memory in use that no process holds privately, split into the parts Windows counts, with how each has changed. " +
                       "Kernel memory that keeps growing while the computer sits idle usually means a driver is leaking it: sort the pool " +
                       "tags by Change to see which. Drivers are found by looking for each tag's letters in the loaded driver files, which " +
                       "is a strong hint rather than proof."
            };

            chart = new SystemPartsChart(data, theme, scale) { Dock = DockStyle.Top, Height = S(190), Font = font };

            // The chart's own time span. The main window's reaches back only five minutes, too short to see
            // slow growth, so this one runs from minutes to days, with earlier runs read back from the logs.
            var spanBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(S(10), 0, S(14), S(2)) };
            var timeSpan = new TrackBar
            {
                Minimum = 0,
                Maximum = TimeSpans.Length - 1,
                Value = spanIndex,
                LargeChange = 1,
                TickStyle = TickStyle.None,
                AutoSize = false,
                Width = S(160),
                Height = S(26),
                Anchor = AnchorStyles.Left
            };
            var spanShown = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
            void ShowSpan()
            {
                spanIndex = timeSpan.Value;
                chart.VisibleSeconds = TimeSpans[spanIndex];
                spanShown.Text = SpanText(TimeSpans[spanIndex]);
            }
            timeSpan.ValueChanged += (s, e) => ShowSpan();
            ShowSpan();
            spanBar.Controls.Add(new Label { Text = "Time span:", AutoSize = true, Anchor = AnchorStyles.Left });
            spanBar.Controls.Add(timeSpan);
            spanBar.Controls.Add(spanShown);

            parts = MakeList(false);
            AddColumn(parts, "Part", 230, HorizontalAlignment.Left);
            AddColumn(parts, "Now", 90, HorizontalAlignment.Right);
            AddColumn(parts, "At Start", 90, HorizontalAlignment.Right);
            AddColumn(parts, "Change", 90, HorizontalAlignment.Right);
            AddColumn(parts, "Per Hour", 90, HorizontalAlignment.Right);
            AddColumn(parts, "What It Is", 900, HorizontalAlignment.Left);
            for (int i = 0; i <= SystemParts.Count; i++)
            {
                var item = new ListViewItem(Enumerable.Repeat("", parts.Columns.Count).ToArray()) { Tag = i };
                parts.Items.Add(item);
            }
            parts.DrawSubItem += DrawPartCell;
            parts.MouseMove += (s, e) => SetHot(parts, ref hotPart, parts.HitTest(e.Location).Item?.Index ?? -1);
            parts.MouseLeave += (s, e) => SetHot(parts, ref hotPart, -1);
            var partsFrame = new Panel { Dock = DockStyle.Top, Padding = new Padding(S(14), S(8), S(14), 0) };
            partsFrame.Controls.Add(parts);
            parts.Dock = DockStyle.Fill;

            var tagHeading = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(S(14), S(12), S(14), S(4)) };
            tagHeading.Controls.Add(new Label { Text = "Kernel pool by tag", AutoSize = true, Font = new Font(font, FontStyle.Bold), Margin = new Padding(0, 0, S(10), 0) });
            tagStatus = new Label { AutoSize = true, Margin = Padding.Empty };
            tagHeading.Controls.Add(tagStatus);

            tags = MakeList(true);
            AddColumn(tags, "Tag", 70, HorizontalAlignment.Left);
            AddColumn(tags, "Driver", 340, HorizontalAlignment.Left);
            AddColumn(tags, "Non-paged", 95, HorizontalAlignment.Right);
            AddColumn(tags, "Paged", 95, HorizontalAlignment.Right);
            AddColumn(tags, "Total", 95, HorizontalAlignment.Right);
            AddColumn(tags, "Change", 95, HorizontalAlignment.Right);
            AddColumn(tags, "Per Hour", 95, HorizontalAlignment.Right);
            AddColumn(tags, "Allocations", 95, HorizontalAlignment.Right);
            tags.RetrieveVirtualItem += (s, e) => e.Item = e.ItemIndex >= 0 && e.ItemIndex < rows.Count ? MakeTagItem(rows[e.ItemIndex])
                : new ListViewItem(Enumerable.Repeat("", tags.Columns.Count).ToArray());
            tags.DrawSubItem += DrawTagCell;
            tags.ColumnClick += (s, e) =>
            {
                var column = (TagColumn)e.Column;
                // Amounts read best biggest-first; names alphabetically.
                sortDescending = column == sortColumn ? !sortDescending : column >= TagColumn.NonPaged;
                sortColumn = column;
                tags.Invalidate();
                RefreshTags();
            };
            tags.MouseMove += (s, e) => SetHot(tags, ref hotTag, tags.HitTest(e.Location).Item?.Index ?? -1);
            tags.MouseLeave += (s, e) => SetHot(tags, ref hotTag, -1);
            tags.MouseUp += (s, e) => { if (e.Button == MouseButtons.Right) menu.Show(tags, e.Location); };
            tags.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.C && e.Control)
                {
                    CopyTags(tags.SelectedIndices.Count > 0);
                    e.Handled = true;
                }
            };
            var tagsFrame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(S(14), 0, S(14), 0) };
            // The program's own scroll bars, the same as everywhere, in place of the list's.
            tagsFrame.Controls.Add(new ScrollFrame(tags) { Dock = DockStyle.Fill });

            menu = new ContextMenuStrip { ShowImageMargin = false, Font = font };
            menu.Items.Add("Copy Selected Rows", null, (s, e) => CopyTags(true));
            menu.Items.Add("Copy All Rows", null, (s, e) => CopyTags(false));
            menu.Renderer = theme.IsDark ? new ThemedMenuRenderer(theme) : (ToolStripRenderer)new ToolStripProfessionalRenderer();
            menu.ForeColor = theme.ControlText;

            since = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, S(12), 0) };
            var reset = new Button { Text = "Count Changes from Now", AutoSize = true, Anchor = AnchorStyles.Right, Padding = new Padding(S(6), S(2), S(6), S(2)), Margin = new Padding(S(6), 0, 0, 0) };
            reset.Click += (s, e) =>
            {
                data.ResetChanges();
                RefreshData();
            };
            var copy = new Button { Text = "Copy", AutoSize = true, Anchor = AnchorStyles.Right, Padding = new Padding(S(6), S(2), S(6), S(2)), Margin = new Padding(S(6), 0, 0, 0) };
            copy.Click += (s, e) => CopyAll();
            var close = new Button { Text = "Close", AutoSize = true, Anchor = AnchorStyles.Right, DialogResult = DialogResult.Cancel, Padding = new Padding(S(6), S(2), S(6), S(2)), Margin = new Padding(S(6), 0, 0, 0) };
            close.Click += (s, e) => Close();
            CancelButton = close;
            var buttons = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 4, Padding = new Padding(S(14), S(10), S(14), S(12)) };
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 3; i++) buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons.Controls.Add(since, 0, 0);
            buttons.Controls.Add(reset, 1, 0);
            buttons.Controls.Add(copy, 2, 0);
            buttons.Controls.Add(close, 3, 0);

            var chartFrame = new Panel { Dock = DockStyle.Top, Padding = new Padding(S(14), 0, S(14), 0), Height = chart.Height };
            chartFrame.Controls.Add(chart);
            chart.Dock = DockStyle.Fill;

            // Docked last to first: the tag list takes whatever is left.
            Controls.Add(tagsFrame);
            Controls.Add(tagHeading);
            Controls.Add(partsFrame);
            Controls.Add(chartFrame);
            Controls.Add(spanBar);
            Controls.Add(note);
            Controls.Add(buttons);
            SafetyDrawing.Style(this, theme);
            note.ForeColor = theme.MutedInk;
            timeSpan.BackColor = theme.Control;
            tagStatus.ForeColor = since.ForeColor = theme.SecondaryInk;
            foreach (ListView list in new ListView[] { parts, tags })
            {
                list.BackColor = theme.Window;
                list.ForeColor = theme.WindowText;
            }
            HandleCreated += (s, e) =>
            {
                // Tall enough for every part and the total, with no scroll bar.
                int row = parts.Items.Count > 0 ? parts.GetItemRect(0).Height : Font.Height + S(6);
                partsFrame.Height = partsFrame.Padding.Vertical + row * (parts.Items.Count + 1) + S(4);
            };
            void FitNote() => note.MaximumSize = new Size(Math.Max(S(200), ClientSize.Width - note.Padding.Horizontal), 0);
            Resize += (s, e) => FitNote();
            FitNote();
            // The descriptions are long, so the whole of one shows when its row is pointed at.
            var tip = new ToolTip { InitialDelay = 400, AutoPopDelay = 20000 };
            Disposed += (s, e) => tip.Dispose();
            int tipRow = -1;
            parts.MouseMove += (s, e) =>
            {
                int row = parts.HitTest(e.Location).Item?.Index ?? -1;
                if (row == tipRow) return;
                tipRow = row;
                string text = row >= 0 && row < SystemParts.Count ? SystemParts.Names[row] + ": " + SystemParts.Descriptions[row] : null;
                tip.SetToolTip(parts, text);
            };
            RefreshData();
        }

        private int S(int pixels) => (int)(pixels * scale);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            NativeMethods.SetDarkTitleBar(Handle, theme.IsDark);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Icon?.Dispose();
            menu.Dispose();
            base.OnFormClosed(e);
        }

        private WheelListView MakeList(bool virtualMode)
        {
            var list = new WheelListView
            {
                View = View.Details,
                FullRowSelect = true,
                HideSelection = false,
                BorderStyle = BorderStyle.None,
                OwnerDraw = true,
                VirtualMode = virtualMode,
                Scrollable = virtualMode,
                HeaderStyle = virtualMode ? ColumnHeaderStyle.Clickable : ColumnHeaderStyle.Nonclickable
            };
            // Updated every sample; without double buffering each update flickers.
            typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(list, true);
            list.DrawColumnHeader += DrawHeader;
            list.DrawItem += (s, e) => { };
            list.HandleCreated += (s, e) =>
            {
                NativeMethods.SetWindowTheme(list.Handle, theme.IsDark ? "DarkMode_Explorer" : null, null);
                headerFillers.Add(new ConnectionsView.HeaderFiller(list, theme));
            };
            list.GotFocus += (s, e) => list.Invalidate();
            list.LostFocus += (s, e) => list.Invalidate();
            return list;
        }

        private void AddColumn(ListView list, string title, int width, HorizontalAlignment align) =>
            list.Columns.Add(new ColumnHeader { Text = title, Width = S(width), TextAlign = align });

        /// <summary>Shows the latest sample. Called by the main window after each one.</summary>
        public void RefreshData()
        {
            if (IsDisposed) return;
            double hours = (DateTime.Now - data.Since).TotalHours;
            for (int i = 0; i <= SystemParts.Count; i++)
            {
                bool total = i == SystemParts.Count;
                long now = total ? data.Total : data.Parts[i], start = total ? data.StartTotal : data.StartParts[i];
                ListViewItem item = parts.Items[i];
                SetText(item, 0, total ? "System & shared" : SystemParts.Names[i]);
                SetText(item, 1, Format.Memory(now / 1048576.0));
                SetText(item, 2, Format.Memory(start / 1048576.0));
                SetText(item, 3, Change(now - start));
                SetText(item, 4, PerHour(now - start, hours));
                SetText(item, 5, total ? "Everything above. With the processes' private memory it makes up the memory in use." : SystemParts.Descriptions[i]);
            }
            since.Text = "Changes are counted from " + data.Since.ToString(data.Since.Date == DateTime.Today ? "T" : "g") +
                         ", " + Elapsed(DateTime.Now - data.Since) + " ago. Per Hour shows once 5 minutes have passed." +
                         (data.LoggedPoints > 0 && data.Trend.Count > 0
                             ? " The chart goes back to " + data.Trend[0].Time.ToString("g") + " with earlier runs' logs; gaps are when the program wasn't running."
                             : "");
            chart.Invalidate();
            RefreshTags();
        }

        private static void SetText(ListViewItem item, int column, string text)
        {
            if (item.SubItems[column].Text != text) item.SubItems[column].Text = text;
        }

        private void RefreshTags()
        {
            if (!data.PoolTagsAvailable)
            {
                tagStatus.Text = "Windows did not give the pool use by tag.";
                return;
            }
            uint? selected = CurrentTag()?.Key;
            var list = new List<PoolTag>();
            foreach (PoolTag tag in data.Tags.Values)
                if (tag.Total > 0 || tag.Change != 0) list.Add(tag);
            double hours = (DateTime.Now - data.Since).TotalHours;
            list.Sort((a, b) =>
            {
                int order = Compare(a, b, sortColumn, hours);
                if (order == 0) order = string.CompareOrdinal(a.Tag, b.Tag);
                return sortDescending && order != 0 ? -order : order;
            });
            rows = list;
            if (tags.VirtualListSize != rows.Count) tags.VirtualListSize = rows.Count;
            // The selection stays with the tag as the rows reorder.
            if (selected.HasValue)
            {
                int index = rows.FindIndex(t => t.Key == selected.Value);
                if (index >= 0 && !(tags.SelectedIndices.Count == 1 && tags.SelectedIndices[0] == index))
                {
                    tags.SelectedIndices.Clear();
                    tags.SelectedIndices.Add(index);
                    tags.FocusedItem = tags.Items[index];
                }
            }
            tags.Invalidate();

            long nonPaged = 0, paged = 0;
            var missing = new List<PoolTag>();
            foreach (PoolTag tag in list)
            {
                nonPaged += tag.NonPaged;
                paged += tag.Paged;
                if (tag.Drivers == null) missing.Add(tag);
            }
            string totals = $"{rows.Count:N0} tags in use: {Format.Memory(nonPaged / 1048576.0)} non-paged, {Format.Memory(paged / 1048576.0)} paged (counting paged-out parts too).";
            if (missing.Count > 0 && !findingDrivers) FindDrivers(missing);
            tagStatus.Text = totals + (findingDrivers ? " Looking for each tag in the loaded drivers…" : "");
        }

        private async void FindDrivers(List<PoolTag> missing)
        {
            findingDrivers = true;
            try
            {
                await DriverTags.FindAsync(missing);
            }
            finally
            {
                findingDrivers = false;
            }
            if (!IsDisposed) RefreshTags();
        }

        private static int Compare(PoolTag a, PoolTag b, TagColumn column, double hours)
        {
            switch (column)
            {
                case TagColumn.Tag: return string.Compare(a.Tag, b.Tag, StringComparison.OrdinalIgnoreCase);
                case TagColumn.Driver: return string.Compare(a.Drivers ?? "", b.Drivers ?? "", StringComparison.OrdinalIgnoreCase);
                case TagColumn.NonPaged: return a.NonPaged.CompareTo(b.NonPaged);
                case TagColumn.Paged: return a.Paged.CompareTo(b.Paged);
                case TagColumn.Change:
                case TagColumn.PerHour: return a.Change.CompareTo(b.Change);
                case TagColumn.Allocations: return a.Allocations.CompareTo(b.Allocations);
                default: return a.Total.CompareTo(b.Total);
            }
        }

        private PoolTag CurrentTag()
        {
            int index = tags.FocusedItem != null && tags.SelectedIndices.Contains(tags.FocusedItem.Index) ? tags.FocusedItem.Index
                : tags.SelectedIndices.Count > 0 ? tags.SelectedIndices[0] : -1;
            return index >= 0 && index < rows.Count ? rows[index] : null;
        }

        private string[] TagCells(PoolTag tag)
        {
            double hours = (DateTime.Now - data.Since).TotalHours;
            return new[]
            {
                tag.Tag,
                tag.Drivers ?? "…",
                Bytes(tag.NonPaged),
                Bytes(tag.Paged),
                Bytes(tag.Total),
                Change(tag.Change),
                PerHour(tag.Change, hours),
                tag.Allocations.ToString("N0", CultureInfo.CurrentCulture)
            };
        }

        private ListViewItem MakeTagItem(PoolTag tag) => new ListViewItem(TagCells(tag)) { Tag = tag };

        private static string Bytes(long bytes) => bytes == 0 ? "" : Format.Memory(bytes / 1048576.0);

        private static string Change(long bytes) =>
            Math.Abs(bytes) < 512 ? "" : (bytes > 0 ? "+" : "−") + Format.Memory(Math.Abs(bytes) / 1048576.0);

        // Too soon a rate would turn a moment's swing into an alarming figure.
        private static string PerHour(long bytes, double hours) =>
            hours < 5 / 60.0 || bytes == 0 ? "" : Change((long)(bytes / hours));

        internal static string Elapsed(TimeSpan span) =>
            span.TotalMinutes < 1 ? $"{(int)span.TotalSeconds} s"
            : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min"
            : span.TotalDays < 1 ? $"{(int)span.TotalHours} h {span.Minutes} min"
            : $"{(int)span.TotalDays} d {span.Hours} h";

        // ---- Drawing ----

        private void DrawHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            using (var back = new SolidBrush(theme.Control))
                e.Graphics.FillRectangle(back, e.Bounds);
            using (var pen = new Pen(theme.Border))
            {
                e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                e.Graphics.DrawLine(pen, e.Bounds.Right - 1, e.Bounds.Top + S(4), e.Bounds.Right - 1, e.Bounds.Bottom - S(5));
            }
            string title = e.Header.Text;
            if (sender == tags && (TagColumn)e.ColumnIndex == sortColumn) title = sortDescending ? title + "  ▼" : title + "  ▲";
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
                        (e.Header.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left);
            TextRenderer.DrawText(e.Graphics, title, Font, Rectangle.Inflate(e.Bounds, -S(6), 0), theme.ControlText, flags);
        }

        private Color RowBack(ListView list, int index, int hot, bool selected) =>
            selected ? (list.Focused ? theme.Selection : theme.InactiveSelection) : index == hot ? theme.Hover : theme.Window;

        private void FillCell(ListView list, DrawListViewSubItemEventArgs e, Color back)
        {
            Rectangle bounds = e.Bounds;
            // The last column's background runs on to the list's edge.
            if (e.ColumnIndex == list.Columns.Count - 1) bounds.Width = Math.Max(bounds.Width, list.ClientSize.Width - bounds.Left);
            using (var brush = new SolidBrush(back))
                e.Graphics.FillRectangle(brush, bounds);
        }

        private void DrawText(ListView list, DrawListViewSubItemEventArgs e, Rectangle bounds, Color ink, bool bold = false)
        {
            bool right = list.Columns[e.ColumnIndex].TextAlign == HorizontalAlignment.Right;
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine |
                        (right ? TextFormatFlags.Right : TextFormatFlags.Left);
            using (Font font = bold ? new Font(Font, FontStyle.Bold) : null)
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, font ?? Font, bounds, ink, flags);
        }

        private void DrawPartCell(object sender, DrawListViewSubItemEventArgs e)
        {
            bool selected = e.Item.Selected;
            FillCell(parts, e, RowBack(parts, e.ItemIndex, hotPart, selected));
            Color ink = selected ? (parts.Focused ? theme.SelectionText : theme.InactiveSelectionText) : theme.WindowText;
            int part = (int)e.Item.Tag;
            bool total = part == SystemParts.Count;
            Rectangle text = Rectangle.Inflate(e.Bounds, -S(6), 0);
            if (e.ColumnIndex == 0)
            {
                // The swatch ties the row to its band in the chart above, so the table is the chart's legend.
                int size = S(12);
                if (!total)
                {
                    var swatch = new Rectangle(text.Left, e.Bounds.Top + (e.Bounds.Height - size) / 2, size, size);
                    using (Brush brush = SystemPartsChart.PartBrush(part, theme))
                        e.Graphics.FillRectangle(brush, swatch);
                }
                text = Rectangle.FromLTRB(text.Left + size + S(8), text.Top, text.Right, text.Bottom);
            }
            if (e.ColumnIndex == 5 && !selected) ink = theme.SecondaryInk;
            DrawText(parts, e, text, ink, total && e.ColumnIndex < 5);
        }

        private void DrawTagCell(object sender, DrawListViewSubItemEventArgs e)
        {
            bool selected = tags.SelectedIndices.Contains(e.ItemIndex);
            FillCell(tags, e, RowBack(tags, e.ItemIndex, hotTag, selected));
            Color ink = selected ? (tags.Focused ? theme.SelectionText : theme.InactiveSelectionText) : theme.WindowText;
            // Not found, or still being looked for, in the muted colour.
            if (!selected && (TagColumn)e.ColumnIndex == TagColumn.Driver && (e.Item.Tag as PoolTag)?.Drivers is var drivers && string.IsNullOrEmpty(drivers))
                ink = theme.MutedInk;
            DrawText(tags, e, Rectangle.Inflate(e.Bounds, -S(6), 0), ink);
        }

        private static void SetHot(ListView list, ref int hot, int index)
        {
            if (index == hot) return;
            int count = list.VirtualMode ? list.VirtualListSize : list.Items.Count;
            foreach (int i in new[] { hot, index })
                if (i >= 0 && i < count)
                {
                    Rectangle row = list.GetItemRect(i);
                    list.Invalidate(new Rectangle(0, row.Top, list.ClientSize.Width, row.Height));
                }
            hot = index;
        }

        // ---- Copying ----

        private void CopyTags(bool selectedOnly)
        {
            var text = new StringBuilder();
            text.AppendLine(string.Join("\t", tags.Columns.Cast<ColumnHeader>().Select(c => c.Text)));
            for (int i = 0; i < rows.Count; i++)
                if (!selectedOnly || tags.SelectedIndices.Contains(i)) text.AppendLine(string.Join("\t", TagCells(rows[i])));
            SetClipboard(text.ToString());
        }

        /// <summary>The parts and every tag, as tab-separated text that pastes into a spreadsheet.</summary>
        private void CopyAll()
        {
            var text = new StringBuilder();
            text.AppendLine($"System & shared memory at {DateTime.Now:g}, changes counted from {data.Since:g}");
            text.AppendLine();
            for (int i = 0; i < parts.Columns.Count - 1; i++) text.Append(i == 0 ? "" : "\t").Append(parts.Columns[i].Text);
            text.AppendLine();
            foreach (ListViewItem item in parts.Items)
            {
                for (int i = 0; i < parts.Columns.Count - 1; i++) text.Append(i == 0 ? "" : "\t").Append(item.SubItems[i].Text);
                text.AppendLine();
            }
            text.AppendLine();
            text.AppendLine(string.Join("\t", tags.Columns.Cast<ColumnHeader>().Select(c => c.Text)));
            foreach (PoolTag tag in rows) text.AppendLine(string.Join("\t", TagCells(tag)));
            SetClipboard(text.ToString());
        }

        private void SetClipboard(string text)
        {
            try
            {
                Clipboard.SetText(text);
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                // Another program has the clipboard open; a second try a moment later normally works.
            }
        }
    }

    /// <summary>
    /// The parts of System &amp; shared stacked over the session, one point every few seconds, so slow
    /// growth shows. Hovering shows each part's size at that moment.
    /// </summary>
    internal sealed class SystemPartsChart : Control
    {
        // The reference palette's categorical slots in their validated order, light and dark. Shared
        // files and the rest wears the hatch of the System & shared band itself.
        private static readonly Color[] Light = { Hex(0x257de0), Hex(0xf47230), Hex(0x00b894), Hex(0xf2a600), Hex(0xee7fac), Hex(0x008a17), Hex(0x6a4ce2) };
        private static readonly Color[] Dark = { Hex(0x338ced), Hex(0xe76624), Hex(0x00a888), Hex(0xd28e05), Hex(0xe24d8b), Hex(0x0aac23), Hex(0x9887ef) };

        private readonly SystemMemoryMonitor data;
        private readonly Theme theme;
        private readonly float scale;
        private Point? mouse;
        private int visibleSeconds;

        /// <summary>How far back the chart reaches, in seconds; 0 shows the whole session.</summary>
        public int VisibleSeconds
        {
            get => visibleSeconds;
            set
            {
                if (visibleSeconds == value) return;
                visibleSeconds = value;
                Invalidate();
            }
        }

        public SystemPartsChart(SystemMemoryMonitor data, Theme theme, float scale)
        {
            this.data = data;
            this.theme = theme;
            this.scale = scale;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        private static Color Hex(int rgb) => Color.FromArgb(0xff, Color.FromArgb(rgb));

        public static Brush PartBrush(int part, Theme theme) =>
            part == (int)SystemPart.Other
                ? (Brush)new HatchBrush(HatchStyle.WideUpwardDiagonal, theme.SystemHatch, theme.Silhouette)
                : new SolidBrush((theme.IsDark ? Dark : Light)[part]);

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            mouse = e.Location;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            mouse = null;
            Invalidate();
        }

        private int S(float pixels) => (int)(pixels * scale);

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(theme.Surface);
            // Spans of a few minutes take every sample; longer ones the points kept every few seconds.
            bool everySample = visibleSeconds > 0 && visibleSeconds <= ProcessMonitor.HistorySeconds;
            List<TrendPoint> all = everySample ? data.Recent(DateTime.Now.AddSeconds(-visibleSeconds - 5)) : data.Trend;
            // The window ends at the newest point and reaches back the time span. With a span set, the
            // axis always covers the whole of it, so a short session leaves the left side empty.
            DateTime end = all.Count > 0 ? all[all.Count - 1].Time : DateTime.Now;
            DateTime start = visibleSeconds > 0 ? end.AddSeconds(-visibleSeconds) : all.Count > 0 ? all[0].Time : end;
            // The points inside it, and the one just before so the bands reach its left edge.
            int first = 0;
            while (first < all.Count && all[first].Time < start) first++;
            if (first > 0) first--;
            List<TrendPoint> points = all.GetRange(first, all.Count - first);
            float latestMax = 0;
            foreach (TrendPoint p in points) latestMax = Math.Max(latestMax, p.Megabytes.Sum());

            string tickSample = Format.MemoryTick(Math.Max(latestMax, 1024) * 4);
            int axisWidth = TextRenderer.MeasureText(g, tickSample, Font).Width + S(10);
            int textHeight = Font.Height;
            var plot = Rectangle.FromLTRB(axisWidth, S(10), ClientSize.Width - S(10), ClientSize.Height - textHeight - S(10));
            if (plot.Width < 20 || plot.Height < 20) return;
            if (points.Count < 2)
            {
                TextRenderer.DrawText(g, $"The chart fills in as the session goes on, with a point every {SystemMemoryMonitor.TrendSeconds} seconds.",
                    Font, plot, theme.MutedInk, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
                return;
            }

            // Round steps in MB or GB, four or so of them.
            double top = Math.Max(latestMax, 8);
            double unit = top >= 1024 ? 1024 : 1;
            double step = NiceStep(top / unit / 4) * unit;
            double max = Math.Ceiling(top / step) * step;
            double span = Math.Max(1, (end - start).TotalSeconds);
            float X(DateTime t) => plot.Left + (float)((t - start).TotalSeconds / span) * plot.Width;
            float Y(double megabytes) => plot.Bottom - (float)(megabytes / max) * plot.Height;

            using (var grid = new Pen(theme.Grid))
            {
                for (double v = 0; v <= max + step / 2; v += step)
                {
                    float y = Y(v);
                    g.DrawLine(grid, plot.Left, y, plot.Right, y);
                    var label = new Rectangle(0, (int)y - textHeight / 2, plot.Left - S(6), textHeight);
                    TextRenderer.DrawText(g, Format.MemoryTick(v), Font, label, theme.MutedInk, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                }
            }
            // Seconds for spans of minutes, the date for those of days.
            string format = (end - start).TotalDays >= 1 ? "g" : (end - start).TotalMinutes <= 30 ? "T" : "t";
            TextRenderer.DrawText(g, start.ToString(format), Font, new Point(plot.Left, plot.Bottom + S(4)), theme.MutedInk);
            TextRenderer.DrawText(g, end.ToString(format), Font, new Rectangle(plot.Left, plot.Bottom + S(4), plot.Width, textHeight), theme.MutedInk, TextFormatFlags.Right);

            // Each run of the program is drawn on its own, so the time between runs, when nothing was
            // measured, stays empty. Within a run, at most one point per pixel column: more would only be
            // drawn over each other.
            var runs = new List<List<int>>();
            float lastX = float.NegativeInfinity;
            for (int i = 0; i < points.Count; i++)
            {
                if (runs.Count == 0 || points[i].StartsRun)
                {
                    runs.Add(new List<int>());
                    lastX = float.NegativeInfinity;
                }
                List<int> run = runs[runs.Count - 1];
                float x = X(points[i].Time);
                bool lastOfRun = i == points.Count - 1 || points[i + 1].StartsRun;
                if (x - lastX >= 1 || lastOfRun)
                {
                    run.Add(i);
                    lastX = x;
                }
            }
            g.SetClip(plot);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var gap = new Pen(theme.Surface, Math.Max(1, scale)))
            {
                foreach (List<int> shown in runs)
                {
                    if (shown.Count < 2) continue;
                    var lower = new PointF[shown.Count];
                    var upper = new PointF[shown.Count];
                    var below = new float[shown.Count];
                    for (int part = 0; part < SystemParts.Count; part++)
                    {
                        for (int k = 0; k < shown.Count; k++)
                        {
                            TrendPoint p = points[shown[k]];
                            float x = X(p.Time);
                            lower[k] = new PointF(x, Y(below[k]));
                            below[k] += p.Megabytes[part];
                            upper[k] = new PointF(x, Y(below[k]));
                        }
                        using (var path = new GraphicsPath())
                        {
                            path.AddLines(upper);
                            var back = (PointF[])lower.Clone();
                            Array.Reverse(back);
                            path.AddLines(back);
                            path.CloseFigure();
                            using (Brush brush = PartBrush(part, theme))
                                g.FillPath(brush, path);
                        }
                        // A thin gap in the surface colour between neighbouring parts.
                        g.DrawLines(gap, upper);
                    }
                }
            }
            g.SmoothingMode = SmoothingMode.None;
            g.ResetClip();
            using (var axis = new Pen(theme.Axis))
                g.DrawLine(axis, plot.Left, plot.Bottom, plot.Right, plot.Bottom);

            if (mouse.HasValue && plot.Contains(mouse.Value)) DrawHover(g, plot, points, X);
        }

        private void DrawHover(Graphics g, Rectangle plot, List<TrendPoint> points, Func<DateTime, float> x)
        {
            // The point nearest the pointer.
            int nearest = 0;
            float best = float.MaxValue;
            for (int i = 0; i < points.Count; i++)
            {
                // The point kept from before the window is off the plot and can't be pointed at.
                if (x(points[i].Time) < plot.Left - 0.5f) continue;
                float distance = Math.Abs(x(points[i].Time) - mouse.Value.X);
                if (distance < best)
                {
                    best = distance;
                    nearest = i;
                }
            }
            TrendPoint p = points[nearest];
            float px = x(p.Time);
            using (var crosshair = new Pen(Color.FromArgb(110, theme.PrimaryInk)))
                g.DrawLine(crosshair, px, plot.Top, px, plot.Bottom);

            // Top part first, as the bands are stacked.
            var lines = new List<KeyValuePair<int, string>>();
            for (int part = SystemParts.Count - 1; part >= 0; part--)
                lines.Add(new KeyValuePair<int, string>(part, Format.Memory(p.Megabytes[part])));
            string title = p.Time.ToString(p.Time.Date == DateTime.Today ? "T" : "g") + "   " + Format.Memory(p.Megabytes.Sum());
            int lineHeight = Font.Height + S(2), pad = S(8), swatch = S(10);
            int nameWidth = SystemParts.Names.Max(n => TextRenderer.MeasureText(g, n, Font).Width);
            int valueWidth = lines.Max(l => TextRenderer.MeasureText(g, l.Value, Font).Width);
            int width = Math.Max(TextRenderer.MeasureText(g, title, Font).Width, swatch + S(6) + nameWidth + S(16) + valueWidth) + pad * 2;
            int height = pad * 2 + lineHeight * (lines.Count + 1);
            int left = (int)px + S(14);
            if (left + width > ClientSize.Width - 2) left = (int)px - S(14) - width;
            int topEdge = Math.Max(2, Math.Min(mouse.Value.Y - height / 2, ClientSize.Height - height - 2));
            var box = new Rectangle(left, topEdge, width, height);
            using (var back = new SolidBrush(theme.TooltipBack))
            using (var border = new Pen(Color.FromArgb(60, theme.PrimaryInk)))
            {
                g.FillRectangle(back, box);
                g.DrawRectangle(border, box);
            }
            int y = box.Top + pad;
            using (var bold = new Font(Font, FontStyle.Bold))
                TextRenderer.DrawText(g, title, bold, new Point(box.Left + pad, y), theme.PrimaryInk);
            foreach (KeyValuePair<int, string> line in lines)
            {
                y += lineHeight;
                using (Brush brush = PartBrush(line.Key, theme))
                    g.FillRectangle(brush, box.Left + pad, y + (lineHeight - swatch) / 2, swatch, swatch);
                TextRenderer.DrawText(g, SystemParts.Names[line.Key], Font, new Point(box.Left + pad + swatch + S(6), y), theme.SecondaryInk);
                TextRenderer.DrawText(g, line.Value, Font, new Rectangle(box.Left, y, box.Width - pad, lineHeight), theme.PrimaryInk, TextFormatFlags.Right);
            }
        }

        private static double NiceStep(double raw)
        {
            if (raw <= 0) return 1;
            double magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
            double fraction = raw / magnitude;
            return (fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10) * magnitude;
        }
    }
}
