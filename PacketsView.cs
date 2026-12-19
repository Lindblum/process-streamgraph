using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace ProcessStreamgraph
{
    /// <summary>
    /// The Packets tab: the packets of one connection, captured while Start Capture is on, in a table,
    /// with the selected packet's headers and contents beside it. One connection at a time, since all
    /// of them at once would be more than anyone could read.
    /// </summary>
    internal sealed class PacketsView : UserControl
    {
        private enum Column { Number, Time, Direction, LocalPort, Protocol, Size, Data, Path, Info }

        // The most kept, so that a long capture cannot fill the memory; capturing stops there.
        private const int MaxPackets = 200000;
        private const long MaxBytes = 256L * 1024 * 1024;

        /// <summary>A connection the filter offers.</summary>
        private sealed class Choice
        {
            public Endpoint Endpoint;
            public string Label;
            public DateTime LastActive;
            public override string ToString() => Label;
        }

        private readonly ProcessMonitor monitor;
        private Theme theme;
        private readonly float scale;
        private readonly ComboBox connection, direction;
        private readonly Button capture, clear, save, copy;
        private readonly Button elevate;
        private readonly Label status, note, summary;
        private readonly ListView list;
        private readonly SplitContainer split, details;
        private readonly RichTextBox headers, contents;
        private readonly Panel detailsFrame;
        private readonly ContextMenuStrip menu;
        private readonly ToolStripMenuItem copyValue, copyRows, copyAll, copyHex;
        private ConnectionsView.HeaderFiller headerFiller;
        private readonly Timer timer;
        private Font mono, monoBold;

        private readonly List<Packet> packets = new List<Packet>();    // every packet captured
        private readonly List<Packet> rows = new List<Packet>();       // those the Direction filter shows, in the table
        private long packetBytes;
        private PacketCapture running;
        private Endpoint? target;           // the connection chosen
        private string targetLabel;
        // The first sequence number seen each way, by local port, for relative numbers.
        private readonly Dictionary<int, uint> firstSent = new Dictionary<int, uint>(), firstReceived = new Dictionary<int, uint>();
        // The paths of plain HTTP requests not yet answered, by local port: HTTP/1.1 answers in order.
        private readonly Dictionary<int, Queue<string>> unanswered = new Dictionary<int, Queue<string>>();
        private int hotIndex = -1;
        private Packet shown;               // in the details

        /// <param name="font">The main window's font, so that text here is the same size.</param>
        public PacketsView(ProcessMonitor monitor, Theme theme, int dpi, Font font, Action restartElevated)
        {
            this.monitor = monitor;
            this.theme = theme;
            scale = dpi / 96f;
            Font = font;
            AutoScaleMode = AutoScaleMode.None;
            mono = new Font("Consolas", font.SizeInPoints);
            monoBold = new Font(mono, FontStyle.Bold);

            // The header's controls share one height, the dropdowns' (which Windows fixes from the font), and
            // sit centred on one line: in a flow panel a control anchored only to the left is centred in its row.
            connection = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = S(520), Font = font, Anchor = AnchorStyles.Left, Margin = new Padding(S(3), S(3), S(14), S(3)) };
            int height = Math.Max(connection.Height, connection.PreferredHeight);
            connection.DropDown += (s, e) => FillChoices();
            connection.SelectionChangeCommitted += (s, e) =>
            {
                if (connection.SelectedItem is Choice choice) Choose(choice.Endpoint, choice.Label);
            };
            direction = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = S(100), Font = font, Anchor = AnchorStyles.Left, Margin = new Padding(S(3), S(3), S(14), S(3)) };
            direction.Items.AddRange(new object[] { "All", "Sent", "Received" });
            direction.SelectedIndex = 0;
            direction.SelectedIndexChanged += (s, e) => Refilter();
            Button MakeButton(string text) => new Button
            {
                Text = text,
                AutoSize = true,
                Padding = new Padding(S(8), 0, S(8), 0),
                MinimumSize = new Size(S(72), height),
                MaximumSize = new Size(0, height),
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, S(3), S(6), S(3))
            };
            Label MakeLabel(string text) => new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, S(3), 0, S(3)) };
            capture = MakeButton("Start Capture");
            capture.Click += (s, e) => { if (running == null) StartCapture(); else StopCapture(null); };
            clear = MakeButton("Clear");
            clear.Click += (s, e) => ClearPackets();
            save = MakeButton("Save…");
            save.Click += (s, e) => Save();
            status = MakeLabel("");
            status.Margin = new Padding(S(8), S(3), 0, S(3));
            var top = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Top, Padding = new Padding(S(14), S(8), S(14), 0) };
            top.Controls.AddRange(new Control[] { MakeLabel("Connection:"), connection, MakeLabel("Direction:"), direction, capture, clear, save, status });

            note = new Label { AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(S(14), S(6), S(14), S(8)) };
            note.Text = "Packets to and from the chosen connection's remote address and port, captured while Start Capture is on. " +
                        "Most traffic is encrypted (HTTPS, QUIC), so beyond the headers it shows the unencrypted start of the TLS " +
                        "handshake, such as the site name, and the size and timing of the rest. Packets are read one at a time, not " +
                        "put back together, so a message spread over several shows only as far as its first. Save writes a .pcap " +
                        "file for Wireshark. Path shows the address of plain HTTP requests and their responses; with HTTPS it is " +
                        "encrypted along with the rest. If only sent packets appear, Windows Firewall is holding back the received ones: allow " +
                        "Process Streamgraph through it." +
                        (FileLocks.IsElevated ? "" : " Capturing needs Process Streamgraph to run as administrator.");

            list = new WheelListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                HideSelection = false,
                BorderStyle = BorderStyle.None,
                OwnerDraw = true,
                VirtualMode = true
            };
            typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(list, true);
            AddColumn("No.", 60, HorizontalAlignment.Right);
            AddColumn("Time", 110, HorizontalAlignment.Left);
            AddColumn("Direction", 80, HorizontalAlignment.Left);
            AddColumn("Local Port", 80, HorizontalAlignment.Right);
            AddColumn("Protocol", 70, HorizontalAlignment.Left);
            AddColumn("Size", 70, HorizontalAlignment.Right);
            AddColumn("Data", 70, HorizontalAlignment.Right);
            AddColumn("Path", 220, HorizontalAlignment.Left);
            AddColumn("Info", 420, HorizontalAlignment.Left);
            // The list can ask for a row while its size is being changed; a blank one is better than a crash.
            list.RetrieveVirtualItem += (s, e) =>
                e.Item = e.ItemIndex >= 0 && e.ItemIndex < rows.Count ? MakeItem(rows[e.ItemIndex])
                    : new ListViewItem(Enumerable.Repeat("", list.Columns.Count).ToArray());
            list.DrawColumnHeader += DrawHeader;
            list.DrawItem += (s, e) => { };
            list.DrawSubItem += DrawCell;
            list.HandleCreated += (s, e) =>
            {
                NativeMethods.SetWindowTheme(list.Handle, this.theme.IsDark ? "DarkMode_Explorer" : null, null);
                headerFiller = new ConnectionsView.HeaderFiller(list, this.theme);
            };
            list.HandleDestroyed += (s, e) => headerFiller?.ReleaseHandle();
            list.MouseMove += (s, e) => SetHot(list.HitTest(e.Location).Item?.Index ?? -1);
            list.MouseLeave += (s, e) => SetHot(-1);
            list.GotFocus += (s, e) => list.Invalidate();
            list.LostFocus += (s, e) => list.Invalidate();
            list.SelectedIndexChanged += (s, e) => ShowDetails();
            list.VirtualItemsSelectionRangeChanged += (s, e) => ShowDetails();
            list.MouseUp += (s, e) => { if (e.Button == MouseButtons.Right) ShowMenu(e.Location); };
            list.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.C && e.Control)
                {
                    CopyRows(list.SelectedIndices.Count > 0);
                    e.Handled = true;
                }
                else if (e.KeyCode == Keys.A && e.Control)
                {
                    for (int i = 0; i < rows.Count; i++) list.SelectedIndices.Add(i);
                    e.Handled = true;
                }
                else if ((e.KeyCode == Keys.Apps || (e.KeyCode == Keys.F10 && e.Shift)) && list.FocusedItem != null)
                {
                    Rectangle bounds = list.FocusedItem.Bounds;
                    ShowMenu(new Point(bounds.Left + S(20), bounds.Bottom));
                    e.Handled = true;
                }
            };

            menu = new ContextMenuStrip { ShowImageMargin = false, Font = Font };
            copyValue = new ToolStripMenuItem("Copy Value");
            copyValue.Click += (s, e) => CopyText(copyValue.Tag as string);
            copyRows = new ToolStripMenuItem("Copy Selected Rows", null, (s, e) => CopyRows(true));
            copyAll = new ToolStripMenuItem("Copy All Rows", null, (s, e) => CopyRows(false));
            copyHex = new ToolStripMenuItem("Copy Contents as Hex", null, (s, e) =>
            {
                Packet p = CurrentPacket();
                if (p != null) CopyText(PacketDecoder.HexDump(p.Data, p.Layout.PayloadOffset, p.Layout.PayloadLength));
            });
            menu.Items.AddRange(new ToolStripItem[] { copyValue, copyRows, copyAll, new ToolStripSeparator(), copyHex });

            headers = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, WordWrap = false, DetectUrls = false, Font = mono };
            contents = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, WordWrap = false, DetectUrls = false, Font = mono };
            // Their scroll bars in the theme, as the table's are.
            foreach (RichTextBox box in new[] { headers, contents })
            {
                RichTextBox b = box;
                b.HandleCreated += (s, e) =>
                {
                    NativeMethods.SetWindowTheme(b.Handle, this.theme.IsDark ? "DarkMode_Explorer" : null, null);
                    ShowDetails(true);
                };
                // Text sizes are worked out for the display the box is on; written again when that changes.
                b.DpiChangedAfterParent += (s, e) => ShowDetails(true);
            }
            details = new ThemedSplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
            details.Panel1.Controls.Add(new ScrollFrame(headers) { Dock = DockStyle.Fill });
            details.Panel2.Controls.Add(new ScrollFrame(contents) { Dock = DockStyle.Fill });
            details.Panel1.Padding = details.Panel2.Padding = new Padding(S(8), S(6), S(6), S(4));
            detailsFrame = new Panel { Dock = DockStyle.Fill };
            detailsFrame.Controls.Add(details);

            summary = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(S(4), S(3), S(12), S(3)) };
            copy = MakeButton("Copy");
            copy.Margin = new Padding(S(6), S(3), 0, S(3));
            copy.Click += (s, e) => CopyRows(list.SelectedIndices.Count > 0);
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(S(10), S(6), S(10), S(10)) };
            buttons.Controls.Add(copy);
            if (!FileLocks.IsElevated && restartElevated != null)
            {
                elevate = MakeButton("Restart as Administrator");
                elevate.Margin = new Padding(S(6), S(3), 0, S(3));
                elevate.Click += (s, e) => restartElevated();
                buttons.Controls.Add(elevate);
            }
            buttons.Controls.Add(summary);

            var listFrame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(S(14), 0, 0, 0) };
            // The program's own scroll bars, the same as everywhere, in place of the list's and the boxes'.
            listFrame.Controls.Add(new ScrollFrame(list) { Dock = DockStyle.Fill });
            split = new ThemedSplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
            split.Panel1.Controls.Add(listFrame);
            split.Panel2.Controls.Add(detailsFrame);
            Controls.Add(split);
            Controls.Add(note);
            Controls.Add(top);
            Controls.Add(buttons);
            ApplyTheme(theme);

            bool placed = false;
            split.SizeChanged += (s, e) =>
            {
                if (placed || split.Width < S(300) + S(300) + split.SplitterWidth || split.Height < S(200)) return;
                placed = true;
                split.SplitterDistance = Math.Max(S(300), split.Width * 55 / 100);
                split.Panel1MinSize = S(300);
                split.Panel2MinSize = S(300);
                details.SplitterDistance = Math.Max(S(60), details.Height * 55 / 100);
            };
            Resize += (s, e) => note.MaximumSize = new Size(Math.Max(S(200), ClientSize.Width - note.Padding.Horizontal), 0);
            VisibleChanged += (s, e) => { if (Visible && target == null) FillChoices(); };

            timer = new Timer { Interval = 250 };
            timer.Tick += (s, e) => Drain();
            timer.Start();
            FillChoices();
            UpdateControls();
            ShowDetails();
        }

        private int S(int pixels) => (int)(pixels * scale);

        private void AddColumn(string title, int width, HorizontalAlignment align) =>
            list.Columns.Add(new ColumnHeader { Text = title, Width = S(width), TextAlign = align });

        public void ApplyTheme(Theme theme)
        {
            this.theme = theme;
            SafetyDrawing.Style(this, theme);
            status.ForeColor = theme.MutedInk;
            list.BackColor = theme.Window;
            list.ForeColor = theme.WindowText;
            if (list.IsHandleCreated) NativeMethods.SetWindowTheme(list.Handle, theme.IsDark ? "DarkMode_Explorer" : null, null);
            if (headerFiller != null) headerFiller.Theme = theme;
            menu.Renderer = theme.IsDark ? new ThemedMenuRenderer(theme) : (ToolStripRenderer)new ToolStripProfessionalRenderer();
            menu.ForeColor = theme.ControlText;
            foreach (ComboBox box in new[] { connection, direction })
            {
                box.FlatStyle = theme.IsDark ? FlatStyle.Flat : FlatStyle.Standard;
                box.BackColor = theme.IsDark ? theme.InactiveSelection : theme.Window;
                box.ForeColor = theme.WindowText;
            }
            split.BackColor = theme.Control;
            split.Panel1.BackColor = theme.Control;
            details.BackColor = theme.Control;
            foreach (Control c in new Control[] { details.Panel1, details.Panel2, headers, contents })
            {
                c.BackColor = theme.Window;
                c.ForeColor = theme.WindowText;
            }
            foreach (RichTextBox box in new[] { headers, contents })
                if (box.IsHandleCreated) NativeMethods.SetWindowTheme(box.Handle, theme.IsDark ? "DarkMode_Explorer" : null, null);
            ShowDetails(true);
            list.Invalidate();
        }

        // ---- The connection ----

        /// <summary>Shows a connection's packets, as from Show Packets in the Connections tab's menu.</summary>
        public void ShowConnection(Endpoint endpoint)
        {
            FillChoices(endpoint);
            Choice choice = connection.Items.Cast<Choice>().FirstOrDefault(c => c.Endpoint.Equals(endpoint));
            if (choice == null) return;
            connection.SelectedItem = choice;
            Choose(choice.Endpoint, choice.Label);
        }

        // A new connection starts a new table, and stops any capture: it starts again only with Start Capture.
        private void Choose(Endpoint endpoint, string label)
        {
            targetLabel = label;
            if (target.HasValue && target.Value.Equals(endpoint)) return;
            StopCapture(null);
            target = endpoint;
            ClearPackets();
            UpdateControls();
        }

        /// <summary>
        /// Lists the connections there are to choose from, by process, keeping the chosen one even
        /// when it has closed; <paramref name="include"/> is one to list in any case.
        /// </summary>
        private void FillChoices(Endpoint? include = null)
        {
            var byEndpoint = new Dictionary<Endpoint, (List<ProcInfo> processes, string domain, DateTime last, long total)>();
            void Add(Endpoint endpoint, ProcInfo p, DateTime last, long total)
            {
                if (!byEndpoint.TryGetValue(endpoint, out var entry)) entry = (new List<ProcInfo>(), null, DateTime.MinValue, 0);
                if (p != null && !entry.processes.Contains(p)) entry.processes.Add(p);
                if (entry.domain == null && p != null) entry.domain = monitor.Network.NameFor(p.Pid, endpoint.Address);
                if (last > entry.last) entry.last = last;
                entry.total += total;
                byEndpoint[endpoint] = entry;
            }
            if (monitor.NetworkAvailable)
            {
                foreach (ProcInfo p in monitor.Processes)
                {
                    if (p.Connections == null) continue;
                    foreach (Connection c in p.Connections.Values) Add(c.Endpoint, p, c.LastActive, c.Sent + c.Received);
                }
            }
            else
            {
                var byPid = new Dictionary<int, ProcInfo>();
                foreach (ProcInfo p in monitor.Processes)
                    if (p.Alive) byPid[p.Pid] = p;
                foreach (KeyValuePair<int, Connection> entry in ConnectionInfo.TcpConnections(new HashSet<int>(byPid.Keys)))
                    Add(entry.Value.Endpoint, byPid.TryGetValue(entry.Key, out ProcInfo p) ? p : null, DateTime.Now, 0);
            }

            var choices = new List<Choice>();
            foreach (KeyValuePair<Endpoint, (List<ProcInfo> processes, string domain, DateTime last, long total)> pair in byEndpoint)
                choices.Add(new Choice { Endpoint = pair.Key, LastActive = pair.Value.last, Label = ChoiceLabel(pair.Key, pair.Value.domain, pair.Value.processes, false) });
            // Connections that would read alike, as one program's to two ports of a host, have their ports added.
            foreach (IGrouping<string, Choice> same in choices.GroupBy(c => c.Label).Where(g => g.Count() > 1).ToList())
                foreach (Choice c in same)
                    c.Label = ChoiceLabel(c.Endpoint, byEndpoint[c.Endpoint].domain, byEndpoint[c.Endpoint].processes, true);
            // By process, then by name and address, so that a program's connections are together.
            choices = choices.OrderBy(c => c.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
            foreach (Endpoint? keep in new[] { target, include })
                if (keep.HasValue && !choices.Any(c => c.Endpoint.Equals(keep.Value)))
                    choices.Insert(0, new Choice { Endpoint = keep.Value, Label = keep.Equals(target) && targetLabel != null ? targetLabel : ChoiceLabel(keep.Value, null, new List<ProcInfo>(), false) });

            connection.BeginUpdate();
            connection.Items.Clear();
            connection.Items.AddRange(choices.ToArray());
            if (target.HasValue)
                connection.SelectedItem = choices.FirstOrDefault(c => c.Endpoint.Equals(target.Value));
            connection.EndUpdate();
            // Wide enough for the longest, within reason.
            using (Graphics g = connection.CreateGraphics())
            {
                int widest = choices.Count == 0 ? 0 : choices.Max(c => TextRenderer.MeasureText(g, c.Label, connection.Font).Width);
                connection.DropDownWidth = Math.Max(connection.Width, Math.Min(widest + S(30), S(900)));
            }
        }

        /// <summary>
        /// "Process (PID)  ·  address  ·  domain"; with several processes, the first and how many more.
        /// The port and protocol follow the address when <paramref name="withPort"/> is set.
        /// </summary>
        private static string ChoiceLabel(Endpoint endpoint, string domain, List<ProcInfo> processes, bool withPort)
        {
            System.Net.IPAddress address = endpoint.Address.ToIPAddress();
            if (domain == null) domain = ConnectionInfo.LocalLabel(address) ?? ConnectionInfo.ReverseName(endpoint.Address);
            var parts = new List<string>();
            List<ProcInfo> ordered = processes.OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Pid).ToList();
            if (ordered.Count > 0)
                parts.Add(ordered[0].DisplayName + " (" + ordered[0].Pid.ToString(CultureInfo.InvariantCulture) + ")" +
                          (ordered.Count > 1 ? " +" + (ordered.Count - 1) + " more" : ""));
            string ip = address.ToString();
            if (withPort) ip = (endpoint.Address.V6 ? "[" + ip + "]" : ip) + ":" + endpoint.Port + " " + (endpoint.Udp ? "UDP" : "TCP");
            parts.Add(ip);
            if (!string.IsNullOrEmpty(domain)) parts.Add(domain);
            return string.Join("  ·  ", parts);
        }

        // ---- Capturing ----

        private void StartCapture()
        {
            if (running != null || !target.HasValue) return;
            if (packets.Count >= MaxPackets || packetBytes >= MaxBytes)
            {
                status.Text = "The table is full: Clear it, or Save it first, to capture more.";
                return;
            }
            running = PacketCapture.Start(target.Value, out string error);
            status.Text = error ?? "";
            UpdateControls();
        }

        private void StopCapture(string why)
        {
            if (running == null) return;
            Drain();
            running.Dispose();
            running = null;
            status.Text = why ?? "";
            UpdateControls();
        }

        private void UpdateControls()
        {
            capture.Text = running != null ? "Stop Capture" : "Start Capture";
            capture.Enabled = target.HasValue || running != null;
            clear.Enabled = packets.Count > 0;
            save.Enabled = rows.Count > 0;
            if (running != null && status.Text == "") status.Text = "Capturing on " + running.Interface + "…";
            UpdateSummary();
        }

        private void UpdateSummary()
        {
            int sent = 0;
            long sentBytes = 0, receivedBytes = 0;
            foreach (Packet p in packets)
            {
                if (p.Sent)
                {
                    sent++;
                    sentBytes += p.Layout.PayloadLength;
                }
                else receivedBytes += p.Layout.PayloadLength;
            }
            summary.Text = packets.Count == 0 ? (target.HasValue ? "No packets yet" : "Choose a connection above")
                : $"{packets.Count:N0} packet{(packets.Count == 1 ? "" : "s")}  ·  {sent:N0} sent, {ConnectionsView.Bytes(sentBytes)} of data  ·  " +
                  $"{packets.Count - sent:N0} received, {ConnectionsView.Bytes(receivedBytes)} of data";
        }

        // Takes in what has been captured since the last tick.
        private void Drain()
        {
            if (running == null) return;
            int before = packets.Count, shownBefore = rows.Count;
            bool atEnd = shownBefore == 0 || IsVisible(shownBefore - 1);
            while (running.TryTake(out Packet packet))
            {
                packet.Number = packets.Count + 1;
                Relate(packet);
                packets.Add(packet);
                ActivityLog.Current?.SeePacket(packet);
                if (Shows(packet)) rows.Add(packet);
                packetBytes += packet.Data.Length;
                if (packets.Count >= MaxPackets || packetBytes >= MaxBytes) break;
            }
            string failure = running.Failure;
            if (rows.Count != shownBefore)
            {
                list.VirtualListSize = rows.Count;
                // Follows new packets while the newest is in view, as a log does.
                if (atEnd) list.EnsureVisible(rows.Count - 1);
            }
            if (packets.Count != before) UpdateControls();
            if (packets.Count >= MaxPackets || packetBytes >= MaxBytes)
                StopCapture($"Stopped at {packets.Count:N0} packets, as many as are kept. Save them, then Clear to capture more.");
            else if (failure != null) StopCapture(failure);
        }

        private bool IsVisible(int index)
        {
            if (!list.IsHandleCreated || index < 0 || index >= list.VirtualListSize) return true;
            Rectangle item = list.GetItemRect(index);
            return item.Top < list.ClientSize.Height;
        }

        // Relative sequence numbers, counted from the first packet each way of each local port's connection.
        private void Relate(Packet packet)
        {
            PacketLayout p = packet.Layout;
            if (p.Transport != 6) return;
            int localPort = packet.Sent ? p.SourcePort : p.DestinationPort;
            if (packet.Sent && PacketDecoder.HttpRequest(packet, out _, out string path))
            {
                if (!unanswered.TryGetValue(localPort, out Queue<string> paths)) unanswered[localPort] = paths = new Queue<string>();
                paths.Enqueue(path);
                packet.Path = path;
            }
            else if (!packet.Sent && PacketDecoder.HttpResponse(packet) && unanswered.TryGetValue(localPort, out Queue<string> paths) && paths.Count > 0)
                packet.Path = paths.Dequeue();
            Dictionary<int, uint> own = packet.Sent ? firstSent : firstReceived, other = packet.Sent ? firstReceived : firstSent;
            if ((p.TcpFlags & PacketLayout.SYN) != 0 || !own.ContainsKey(localPort)) own[localPort] = p.Seq;
            packet.RelativeSeq = unchecked(p.Seq - own[localPort]);
            if ((p.TcpFlags & PacketLayout.ACK) != 0 && other.TryGetValue(localPort, out uint first))
                packet.RelativeAck = unchecked(p.Ack - first);
        }

        private bool Shows(Packet packet) =>
            direction.SelectedIndex == 0 || (direction.SelectedIndex == 1) == packet.Sent;

        /// <summary>Shows the packets going the chosen way, keeping the selected packet selected when it still shows.</summary>
        private void Refilter()
        {
            Packet selected = CurrentPacket();
            list.SelectedIndices.Clear();
            list.VirtualListSize = 0;
            rows.Clear();
            rows.AddRange(packets.Where(Shows));
            hotIndex = -1;
            list.VirtualListSize = rows.Count;
            int index = selected == null ? -1 : rows.IndexOf(selected);
            if (index >= 0)
            {
                list.SelectedIndices.Add(index);
                list.Items[index].Focused = true;
                list.EnsureVisible(index);
            }
            else if (rows.Count > 0) list.EnsureVisible(rows.Count - 1);
            ShowDetails();
            UpdateControls();
        }

        private void ClearPackets()
        {
            // The list first: clearing its selection asks for the selected rows, which must still be there.
            list.SelectedIndices.Clear();
            list.VirtualListSize = 0;
            rows.Clear();
            packets.Clear();
            packetBytes = 0;
            firstSent.Clear();
            firstReceived.Clear();
            unanswered.Clear();
            hotIndex = -1;
            if (running == null) status.Text = "";
            ShowDetails();
            UpdateControls();
        }

        private void Save()
        {
            if (rows.Count == 0) return;
            using (var dialog = new SaveFileDialog
            {
                Filter = "Packet capture (*.pcap)|*.pcap",
                FileName = "packets " + DateTime.Now.ToString("yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture) + ".pcap"
            })
            {
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                try
                {
                    PacketCapture.SavePcap(dialog.FileName, rows);
                }
                catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException)
                {
                    MessageBox.Show(FindForm(), "Could not save the packets: " + e.Message, "Process Streamgraph", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        // ---- The table ----

        private ListViewItem MakeItem(Packet p)
        {
            return new ListViewItem(Cells(p)) { Tag = p };
        }

        private static string[] Cells(Packet p)
        {
            PacketLayout l = p.Layout;
            return new[]
            {
                p.Number.ToString("N0", CultureInfo.CurrentCulture),
                p.Time.ToString("HH:mm:ss.fff", CultureInfo.CurrentCulture),
                p.Sent ? "Sent" : "Received",
                (p.Sent ? l.SourcePort : l.DestinationPort).ToString(CultureInfo.InvariantCulture),
                p.Protocol,
                p.Data.Length.ToString("N0", CultureInfo.CurrentCulture),
                l.PayloadLength.ToString("N0", CultureInfo.CurrentCulture),
                p.Path,
                p.Info
            };
        }

        private void DrawHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            using (var back = new SolidBrush(theme.Control))
                e.Graphics.FillRectangle(back, e.Bounds);
            using (var pen = new Pen(theme.Border))
            {
                e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                e.Graphics.DrawLine(pen, e.Bounds.Right - 1, e.Bounds.Top + S(4), e.Bounds.Right - 1, e.Bounds.Bottom - S(5));
            }
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
                        (e.Header.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left);
            TextRenderer.DrawText(e.Graphics, e.Header.Text, Font, Rectangle.Inflate(e.Bounds, -S(6), 0), theme.ControlText, flags);
        }

        private Color RowBack(int index, bool selected) =>
            selected ? (list.Focused ? theme.Selection : theme.InactiveSelection) : index == hotIndex ? theme.Hover : theme.Window;

        private void DrawCell(object sender, DrawListViewSubItemEventArgs e)
        {
            bool selected = list.SelectedIndices.Contains(e.ItemIndex);
            Color back = RowBack(e.ItemIndex, selected);
            Rectangle bounds = e.Bounds;
            // The last column's background runs on to the list's edge.
            if (e.ColumnIndex == list.Columns.Count - 1) bounds.Width = Math.Max(bounds.Width, list.ClientSize.Width - bounds.Left);
            using (var brush = new SolidBrush(back))
                e.Graphics.FillRectangle(brush, bounds);
            if (!(e.Item.Tag is Packet p)) return;
            Color ink = selected ? (list.Focused ? theme.SelectionText : theme.InactiveSelectionText) : theme.WindowText;
            // Received packets' direction in the muted colour, so that the two ways tell apart at a glance.
            if (!selected && (Column)e.ColumnIndex == Column.Direction && !p.Sent) ink = theme.MutedInk;
            bool right = list.Columns[e.ColumnIndex].TextAlign == HorizontalAlignment.Right;
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine |
                        (right ? TextFormatFlags.Right : TextFormatFlags.Left);
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, Font, Rectangle.Inflate(e.Bounds, -S(6), 0), ink, flags);
        }

        private void SetHot(int index)
        {
            if (index == hotIndex) return;
            foreach (int i in new[] { hotIndex, index })
                if (i >= 0 && i < list.VirtualListSize)
                {
                    Rectangle row = list.GetItemRect(i);
                    list.Invalidate(new Rectangle(0, row.Top, list.ClientSize.Width, row.Height));
                }
            hotIndex = index;
        }

        private Packet CurrentPacket()
        {
            int index = list.FocusedItem != null && list.SelectedIndices.Contains(list.FocusedItem.Index) ? list.FocusedItem.Index
                : list.SelectedIndices.Count > 0 ? list.SelectedIndices[0] : -1;
            return index >= 0 && index < rows.Count ? rows[index] : null;
        }

        // ---- The details ----

        private void ShowDetails(bool force = false)
        {
            // Writing to a box makes Windows create it, and one created before it is in the window is made
            // for the wrong display scale and keeps its text too small; so nothing is written until both are.
            if (!headers.IsHandleCreated || !contents.IsHandleCreated || !headers.Parent.IsHandleCreated) return;
            Packet p = CurrentPacket();
            if (p == shown && !force) return;
            shown = p;
            headers.Clear();
            contents.Clear();
            if (p == null)
            {
                Write(headers, packets.Count == 0 ? "Choose a connection, then Start Capture."
                    : rows.Count == 0 ? "No packets have gone this way yet." : "Select a packet to see its headers and contents.", mono, theme.MutedInk);
                return;
            }
            headers.SuspendLayout();
            foreach (PacketDecoder.Line line in PacketDecoder.Details(p))
            {
                if (line.Depth == 0)
                {
                    if (headers.TextLength > 0) Write(headers, "\n", mono, theme.WindowText);
                    Write(headers, line.Name + "\n", monoBold, theme.WindowText);
                    continue;
                }
                string indent = new string(' ', line.Depth * 2);
                if (line.Value == null)
                {
                    Write(headers, indent + line.Name + "\n", mono, theme.WindowText);
                    continue;
                }
                Write(headers, (indent + line.Name).PadRight(28) + " ", mono, theme.MutedInk);
                Write(headers, line.Value + "\n", mono, theme.WindowText);
            }
            headers.SelectionStart = 0;
            headers.ResumeLayout();

            PacketLayout l = p.Layout;
            Write(contents, "Contents  ·  " + PacketDecoder.Bytes(l.PayloadLength) + "\n", monoBold, theme.WindowText);
            if (l.PayloadLength == 0)
            {
                Write(contents, "\nNo data: this packet carries only its headers" +
                                (l.Transport == 6 ? ", as acknowledgements and the opening and closing of a connection do." : "."), mono, theme.MutedInk);
                return;
            }
            string text = PacketDecoder.AsText(p.Data, l.PayloadOffset, l.PayloadLength);
            if (text != null)
            {
                Write(contents, "\nAs text\n", monoBold, theme.MutedInk);
                Write(contents, text.TrimEnd() + "\n", mono, theme.WindowText);
                Write(contents, "\nAs bytes\n", monoBold, theme.MutedInk);
            }
            else Write(contents, "\n", mono, theme.WindowText);
            Write(contents, PacketDecoder.HexDump(p.Data, l.PayloadOffset, l.PayloadLength).Replace("\r\n", "\n"), mono, theme.WindowText);
            contents.SelectionStart = 0;
        }

        private static void Write(RichTextBox box, string text, Font font, Color color)
        {
            box.SelectionStart = box.TextLength;
            box.SelectionLength = 0;
            box.SelectionFont = font;
            box.SelectionColor = color;
            box.AppendText(text);
        }

        // ---- Menu and copying ----

        private List<KeyValuePair<string, string>> CellsOf(Packet p)
        {
            string[] values = Cells(p);
            return list.Columns.Cast<ColumnHeader>().Select(c => new KeyValuePair<string, string>(c.Text, values[c.Index])).ToList();
        }

        private void ShowMenu(Point location)
        {
            ListViewItem item = list.HitTest(location).Item;
            if (!(item?.Tag is Packet p)) return;
            if (!list.SelectedIndices.Contains(item.Index))
            {
                list.SelectedIndices.Clear();
                list.SelectedIndices.Add(item.Index);
            }
            item.Focused = true;
            int clicked = -1;
            for (int i = 0; i < list.Columns.Count; i++)
                if (item.SubItems[i].Bounds.Contains(location.X, item.SubItems[i].Bounds.Top)) clicked = i;
            if (!Equals(menu.Font, Font)) menu.Font = Font;
            CellMenu.Fill(copyValue, CellsOf(p), clicked);
            copyRows.Text = list.SelectedIndices.Count == 1 ? "Copy Row" : $"Copy {list.SelectedIndices.Count:N0} Selected Rows";
            copyHex.Enabled = p.Layout.PayloadLength > 0;
            menu.Show(list, location);
        }

        private static void CopyText(string text)
        {
            if (!string.IsNullOrEmpty(text)) Clipboard.SetText(text);
        }

        private void CopyRows(bool selectedOnly)
        {
            if (rows.Count == 0) return;
            var text = new StringBuilder();
            text.AppendLine(string.Join("\t", list.Columns.Cast<ColumnHeader>().Select(c => c.Text)));
            IEnumerable<int> indices = selectedOnly ? list.SelectedIndices.Cast<int>().OrderBy(i => i) : Enumerable.Range(0, rows.Count);
            foreach (int i in indices)
                text.AppendLine(CellMenu.RowText(CellsOf(rows[i])));
            CopyText(text.ToString());
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                running?.Dispose();
                running = null;
                timer.Dispose();
                menu.Dispose();
                mono.Dispose();
                monoBold.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
