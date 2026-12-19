using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ProcessStreamgraph
{
    internal enum DeviceColumn
    {
        Name, Type, Status, Model, BluetoothAddress, Drive, Resolution, Connected, Disconnected, Installed, Manufacturer, DriverVersion, DriverProvider, DriverDate,
        Service, Location, Enumerator, BiosName, PdoName, HardwareId, InstanceId
    }

    /// <summary>A device type's row in the tree grouped by type, as in Device Manager.</summary>
    internal sealed class DeviceGroup
    {
        public string Name;
        public int Count;
    }

    /// <summary>The devices, as a tree by type or by connection, or a flat table while sorted by a column.</summary>
    internal sealed class DeviceTree : ColumnTree
    {
        private static ColumnSpec[] Specs() => new[]
        {
            new ColumnSpec("Device", 340),
            new ColumnSpec("Type", 150),
            new ColumnSpec("Status", 150),
            new ColumnSpec("Model", 230),
            new ColumnSpec("Bluetooth Address", 140),
            new ColumnSpec("Drive", 70),
            new ColumnSpec("Resolution", 190),
            new ColumnSpec("Connected", 130) { Text = false, DescendingFirst = true },
            new ColumnSpec("Disconnected", 130) { Text = false, DescendingFirst = true },
            new ColumnSpec("First Installed", 130) { Text = false, DescendingFirst = true },
            new ColumnSpec("Manufacturer", 170),
            new ColumnSpec("Driver Version", 130) { Shown = true },
            new ColumnSpec("Driver Provider", 150) { Shown = false },
            new ColumnSpec("Driver Date", 100) { Text = false, DescendingFirst = true, Shown = false },
            new ColumnSpec("Service", 110) { Shown = false },
            new ColumnSpec("Location", 220) { Shown = false },
            new ColumnSpec("Bus", 80) { Shown = false },
            new ColumnSpec("BIOS Device Name", 230),
            new ColumnSpec("Physical Device Object Name", 210),
            new ColumnSpec("Hardware ID", 280) { Shown = false },
            new ColumnSpec("Instance ID", 320),
        };

        public DeviceTree() : base(Specs(), (int[])Enum.GetValues(typeof(DeviceColumn))) { }

        public static string FormatDate(DateTime? when)
        {
            if (!when.HasValue) return "";
            return when.Value.ToString(when.Value.Date == DateTime.Today ? "T" : "g");
        }

        public string ValueOf(DeviceInfo d, DeviceColumn column)
        {
            switch (column)
            {
                case DeviceColumn.Name: return d.Name;
                case DeviceColumn.Type: return d.ClassName;
                case DeviceColumn.Status: return d.State == DeviceState.Problem ? "⚠ " + d.StatusText : d.StatusText;
                case DeviceColumn.Connected: return FormatDate(d.Connected);
                case DeviceColumn.Disconnected: return FormatDate(d.Disconnected);
                case DeviceColumn.Installed: return FormatDate(d.Installed);
                case DeviceColumn.Manufacturer: return d.Manufacturer;
                case DeviceColumn.DriverVersion: return d.DriverVersion;
                case DeviceColumn.DriverProvider: return d.DriverProvider;
                case DeviceColumn.DriverDate: return d.DriverDate?.ToString("d") ?? "";
                case DeviceColumn.Service: return d.Service;
                case DeviceColumn.Location: return d.Location;
                case DeviceColumn.Enumerator: return d.Enumerator;
                case DeviceColumn.Model: return d.Model;
                case DeviceColumn.BluetoothAddress: return d.BluetoothAddress;
                case DeviceColumn.Drive: return d.Drives;
                case DeviceColumn.Resolution: return d.Resolution;
                case DeviceColumn.BiosName: return d.BiosName;
                case DeviceColumn.PdoName: return d.PdoName;
                case DeviceColumn.HardwareId: return d.HardwareIds.Length > 0 ? d.HardwareIds[0] : "";
                default: return d.InstanceId;
            }
        }

        protected override string NameText(TreeNode node) =>
            node.Tag is DeviceGroup g ? $"{g.Name} ({g.Count})" : node.Tag is DeviceInfo d ? d.Name : node.Text;

        protected override string CellText(TreeNode node, int column) =>
            node.Tag is DeviceInfo d ? ValueOf(d, (DeviceColumn)column) : "";

        protected override Color? RowTextColor(TreeNode node) =>
            node.Tag is DeviceInfo d && (d.Hidden || d.State == DeviceState.Disconnected) ? theme.MutedInk : (Color?)null;

        protected override string TipText(TreeNode node, int column)
        {
            if (!(node.Tag is DeviceInfo d)) return null;
            switch ((DeviceColumn)column)
            {
                case DeviceColumn.Name:
                    var text = new System.Text.StringBuilder(d.Name);
                    if (d.Location.Length > 0) text.AppendLine().Append("Location: ").Append(d.Location);
                    if (d.HardwareIds.Length > 0) text.AppendLine().Append("Hardware IDs: ").Append(string.Join(", ", d.HardwareIds.Take(4)));
                    text.AppendLine().Append("Instance ID: ").Append(d.InstanceId);
                    if (d.Hidden && d.Present) text.AppendLine().Append("Hidden: Device Manager shows it only with Show hidden devices.");
                    text.AppendLine().Append("Double-click for its Properties.");
                    return text.ToString();
                case DeviceColumn.Status:
                    return d.State == DeviceState.Problem ? $"Device Manager problem code {d.ProblemCode}: {d.StatusText}." : null;
                case DeviceColumn.Connected:
                    return "When Windows last found the device: when it was plugged in or turned on, or when the computer started.";
                case DeviceColumn.Disconnected:
                    return "When the device was last unplugged, turned off or removed.";
                case DeviceColumn.Model:
                {
                    var ids = DeviceModels.UsbIdsOf(d);
                    string reported = ids.HasValue ? $"Vendor ID {ids.Value.Vendor:X4}, product ID {ids.Value.Product:X4}." : null;
                    if (d.Model.Length > 0)
                        return "Named from the vendor and product IDs the device reports" + (reported != null ? ": " + reported : ", which its Bluetooth services report.") +
                               " The full model number and serial on its label aren't sent to the computer.";
                    return reported != null ? reported + " Not a product the program knows by name." : null;
                }
                case DeviceColumn.BluetoothAddress:
                    return d.BluetoothAddress.Length > 0
                        ? "The Bluetooth address: the one identifier unique to this device that it reports. Devices under a Bluetooth link show the link's."
                        : null;
                case DeviceColumn.Drive:
                    return d.Drives.Length > 0 ? "The drive letters of the disk, volume or USB storage device." : null;
                case DeviceColumn.Resolution:
                    return d.Resolution.Length > 0 ? "The display's current resolution, refresh rate and scale (Settings > System > Display)." : null;
                case DeviceColumn.BiosName:
                    return d.BiosName.Length > 0 ? "The name the computer's firmware (ACPI) gives the device." : null;
                case DeviceColumn.PdoName:
                    return d.PdoName.Length > 0 ? "The name of the Windows kernel's device object for it, its physical device object." : null;
                default:
                    return null;
            }
        }

        /// <summary>Orders two devices by the sort column; empty dates go last either way, and ties go by name.</summary>
        public int Compare(DeviceInfo a, DeviceInfo b)
        {
            var column = (DeviceColumn)(SortColumn ?? 0);
            int result;
            DateTime? da = DateOf(a, column), db = DateOf(b, column);
            if (da.HasValue || db.HasValue || IsDate(column))
            {
                if (da.HasValue != db.HasValue) return da.HasValue ? -1 : 1;
                result = Nullable.Compare(da, db);
            }
            else
            {
                // Empty values go last either way, as empty dates do.
                string ta = ValueOf(a, column), tb = ValueOf(b, column);
                if ((ta.Length == 0) != (tb.Length == 0)) return ta.Length > 0 ? -1 : 1;
                result = string.Compare(ta, tb, StringComparison.CurrentCultureIgnoreCase);
            }
            if (!SortAscending) result = -result;
            return result != 0 ? result : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        }

        private static bool IsDate(DeviceColumn column) =>
            column == DeviceColumn.Connected || column == DeviceColumn.Disconnected || column == DeviceColumn.Installed ||
            column == DeviceColumn.DriverDate;

        private static DateTime? DateOf(DeviceInfo d, DeviceColumn column)
        {
            switch (column)
            {
                case DeviceColumn.Connected: return d.Connected;
                case DeviceColumn.Disconnected: return d.Disconnected;
                case DeviceColumn.Installed: return d.Installed;
                case DeviceColumn.DriverDate: return d.DriverDate;
                default: return null;
            }
        }
    }

    /// <summary>
    /// The Devices tab: the computer's devices as Device Manager lists them, grouped by type or by what
    /// they are connected to, or as a table sorted by any column, such as when each was last connected.
    /// It reads them again whenever Windows reports that devices have come or gone.
    /// </summary>
    internal sealed class DevicesView : UserControl
    {
        private readonly DeviceTree tree;
        private readonly ColumnTreePanel panel;
        private readonly ComboBox grouping;
        private readonly CheckBox showHidden;
        private readonly TextBox find;
        private readonly Label summary, note;
        private readonly ImageList images;
        private readonly ContextMenuStrip menu;
        private readonly ToolStripMenuItem properties, copyValue, copyRow, copyId, copyAll;
        private readonly Timer refreshDelay;
        private readonly DeviceChangeWindow changes;
        private Theme theme;
        private readonly float scale;
        private List<DeviceInfo> devices = new List<DeviceInfo>();
        private readonly HashSet<string> expanded = new HashSet<string>();     // groups and devices left open, across refreshes
        private bool loading, reloadWanted, stale = true, arranging;
        private TreeNode menuNode;

        public DevicesView(Theme theme, int dpi, Font font)
        {
            this.theme = theme;
            scale = dpi / 96f;
            Font = font;
            AutoScaleMode = AutoScaleMode.None;

            grouping = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = S(140), Anchor = AnchorStyles.Left, Margin = new Padding(S(3), S(3), S(14), S(3)) };
            grouping.Items.AddRange(new object[] { "By type", "By connection" });
            grouping.SelectedIndex = 0;
            grouping.SelectedIndexChanged += (s, e) => Arrange(false);
            find = new TextBox { Width = S(200), Anchor = AnchorStyles.Left, Margin = new Padding(S(3), S(3), S(14), S(3)) };
            find.TextChanged += (s, e) => Arrange();
            showHidden = new CheckBox { Text = "Show hidden and disconnected devices", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, S(5), S(14), 0) };
            showHidden.CheckedChanged += (s, e) => Reload();
            var top = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Top, Padding = new Padding(S(14), S(8), S(14), 0) };
            top.Controls.AddRange(new Control[]
            {
                new Label { Text = "Group:", AutoSize = true, Anchor = AnchorStyles.Left }, grouping,
                new Label { Text = "Find:", AutoSize = true, Anchor = AnchorStyles.Left }, find,
                showHidden
            });

            note = new Label
            {
                AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(S(14), S(6), S(14), S(8)),
                Text = "The devices Device Manager lists. Click a column's title to list them by it instead of as a tree, for " +
                       "instance Connected to see the newest first; click Device to go back to the tree. Connected is when " +
                       "Windows last found the device, which for devices that are always there is when the computer started. " +
                       "Double-click a device for Windows' Properties for it."
            };

            images = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(S(16), S(16)) };
            Devices.LoadClassIcons(images);
            tree = new DeviceTree { Font = font, ImageList = images };
            panel = new ColumnTreePanel(tree) { Dock = DockStyle.Fill };
            tree.SortChanged += () => Arrange(false);
            tree.AfterExpand += (s, e) => { if (!arranging) expanded.Add(KeyOf(e.Node)); };
            tree.AfterCollapse += (s, e) => { if (!arranging) expanded.Remove(KeyOf(e.Node)); };
            tree.NodeMouseDoubleClick += (s, e) => { if (e.Button == MouseButtons.Left && e.Node.Tag is DeviceInfo d) OpenProperties(d); };
            tree.MouseUp += (s, e) =>
            {
                if (e.Button != MouseButtons.Right || !(tree.GetNodeAt(e.Location) is TreeNode node)) return;
                tree.SelectedNode = node;
                ShowMenu(node, tree.PointToScreen(e.Location), tree.ShownIndexAt(e.X));
            };
            tree.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.C && e.Control && tree.SelectedNode != null)
                {
                    CopyText(CellMenu.RowText(tree.CellsOf(tree.SelectedNode)));
                    e.Handled = true;
                }
                else if (e.KeyCode == Keys.Enter && tree.SelectedNode?.Tag is DeviceInfo d)
                {
                    OpenProperties(d);
                    e.Handled = true;
                }
                else if ((e.KeyCode == Keys.Apps || (e.KeyCode == Keys.F10 && e.Shift)) && tree.SelectedNode != null)
                {
                    Rectangle row = tree.SelectedNode.Bounds;
                    ShowMenu(tree.SelectedNode, tree.PointToScreen(new Point(row.Left, row.Bottom)), -1);
                    e.Handled = true;
                }
            };

            menu = new ContextMenuStrip { ShowImageMargin = false, Font = font };
            properties = new ToolStripMenuItem("Properties…", null, (s, e) => { if (menuNode?.Tag is DeviceInfo d) OpenProperties(d); });
            properties.Font = new Font(font, FontStyle.Bold);
            copyValue = new ToolStripMenuItem("Copy Value");
            copyValue.Click += (s, e) => CopyText(copyValue.Tag as string);
            copyRow = new ToolStripMenuItem("Copy Row", null, (s, e) => { if (menuNode != null) CopyText(CellMenu.RowText(tree.CellsOf(menuNode))); });
            copyId = new ToolStripMenuItem("Copy Instance ID", null, (s, e) => { if (menuNode?.Tag is DeviceInfo d) CopyText(d.InstanceId); });
            copyAll = new ToolStripMenuItem("Copy All Rows", null, (s, e) => CopyAll());
            menu.Items.AddRange(new ToolStripItem[] { properties, new ToolStripSeparator(), copyValue, copyRow, copyId, copyAll });

            summary = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(S(4), S(8), S(12), 0) };
            var refresh = new Button { Text = "Refresh", AutoSize = true, Padding = new Padding(S(6), S(2), S(6), S(2)) };
            refresh.Click += (s, e) => Reload();
            var deviceManager = new Button { Text = "Device Manager", AutoSize = true, Padding = new Padding(S(6), S(2), S(6), S(2)) };
            deviceManager.Click += (s, e) => Start("devmgmt.msc");
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(S(10), S(6), S(10), S(10)) };
            buttons.Controls.Add(deviceManager);
            buttons.Controls.Add(refresh);
            buttons.Controls.Add(summary);

            var frame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(S(14), 0, 0, 0) };
            frame.Controls.Add(panel);
            Controls.Add(frame);
            Controls.Add(note);
            Controls.Add(top);
            Controls.Add(buttons);
            Resize += (s, e) => note.MaximumSize = new Size(Math.Max(S(200), ClientSize.Width - note.Padding.Horizontal), 0);
            ApplyTheme(theme);

            // Devices come and go in bursts (a hub brings several), so a change waits a moment for the rest.
            refreshDelay = new Timer { Interval = 800 };
            refreshDelay.Tick += (s, e) =>
            {
                refreshDelay.Stop();
                if (Visible) Reload(); else stale = true;
            };
            changes = new DeviceChangeWindow();
            changes.Changed += () => { refreshDelay.Stop(); refreshDelay.Start(); };
            VisibleChanged += (s, e) => { if (Visible && stale) Reload(); };
            Reload();
        }

        private int S(int pixels) => (int)(pixels * scale);

        public void ApplyTheme(Theme theme)
        {
            this.theme = theme;
            SafetyDrawing.Style(this, theme);
            note.ForeColor = theme.MutedInk;
            grouping.FlatStyle = theme.IsDark ? FlatStyle.Flat : FlatStyle.Standard;
            grouping.BackColor = theme.IsDark ? theme.InactiveSelection : theme.Window;
            grouping.ForeColor = theme.WindowText;
            panel.ApplyTheme(theme);
            menu.Renderer = theme.IsDark ? new ThemedMenuRenderer(theme) : (ToolStripRenderer)new ToolStripProfessionalRenderer();
            menu.ForeColor = theme.ControlText;
        }

        /// <summary>Reads the devices again, off the UI thread, and shows them when done.</summary>
        private void Reload()
        {
            stale = false;
            if (loading)
            {
                reloadWanted = true;
                return;
            }
            loading = true;
            if (devices.Count == 0) summary.Text = "Reading devices…";
            bool all = showHidden.Checked;
            Task.Run(() => Devices.Enumerate(all)).ContinueWith(task =>
            {
                loading = false;
                if (IsDisposed) return;
                if (task.Status == TaskStatus.RanToCompletion) devices = task.Result;
                if (reloadWanted)
                {
                    reloadWanted = false;
                    Reload();
                    return;
                }
                Arrange();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private static string KeyOf(TreeNode node) =>
            node.Tag is DeviceGroup g ? "type:" + g.Name : node.Tag is DeviceInfo d ? d.InstanceId : node.Text;

        private bool Matches(DeviceInfo d, string text) =>
            text.Length == 0 ||
            d.Name.IndexOf(text, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
            d.ClassName.IndexOf(text, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
            d.Manufacturer.IndexOf(text, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
            d.InstanceId.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0 ||
            d.Drives.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0 ||
            d.Model.IndexOf(text, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
            d.BluetoothAddress.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0 ||
            d.Resolution.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0 ||
            d.BiosName.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0 ||
            d.PdoName.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0 ||
            d.HardwareIds.Any(id => id.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary>
        /// Lays out the rows: a tree by type or connection, or a flat table while sorted. A refresh keeps the
        /// list scrolled where it was; a new layout starts at the top, or at the selected device.
        /// </summary>
        private void Arrange() => Arrange(true);

        private void Arrange(bool keepScroll)
        {
            string selectedKey = tree.SelectedNode != null ? KeyOf(tree.SelectedNode) : null;
            string topKey = tree.TopNode != null ? KeyOf(tree.TopNode) : null;
            string text = find.Text.Trim();
            bool all = showHidden.Checked;
            var shown = devices.Where(d => (all || !d.Hidden) && Matches(d, text)).ToList();
            bool filtering = text.Length > 0;

            arranging = true;
            tree.BeginUpdate();
            tree.Nodes.Clear();
            var nodes = new Dictionary<string, TreeNode>(StringComparer.OrdinalIgnoreCase);
            TreeNode NodeFor(DeviceInfo d)
            {
                int image = Devices.ClassImageIndex(d.ClassGuid);
                var node = new TreeNode(d.Name, image, image) { Tag = d };
                d.Node = node;
                nodes[d.InstanceId] = node;
                return node;
            }

            if (tree.SortColumn.HasValue)
            {
                shown.Sort(tree.Compare);
                foreach (DeviceInfo d in shown) tree.Nodes.Add(NodeFor(d));
            }
            else if (grouping.SelectedIndex == 0)
            {
                foreach (var type in shown.GroupBy(d => d.ClassName).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
                {
                    var members = type.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                    int image = Devices.ClassImageIndex(members[0].ClassGuid);
                    var group = new TreeNode(type.Key, image, image) { Tag = new DeviceGroup { Name = type.Key, Count = members.Count } };
                    foreach (DeviceInfo d in members) group.Nodes.Add(NodeFor(d));
                    tree.Nodes.Add(group);
                    if (filtering || expanded.Contains(KeyOf(group))) group.Expand();
                }
            }
            else
            {
                // By connection: each device under the one it is connected to, as Device Manager's
                // Devices by connection shows. When the device it is connected to is not listed (hidden,
                // or filtered out), it goes under the nearest one up the chain that is, or at the top.
                var byId = new Dictionary<string, DeviceInfo>(StringComparer.OrdinalIgnoreCase);
                foreach (DeviceInfo d in devices) byId[d.InstanceId] = d;
                shown.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
                foreach (DeviceInfo d in shown) NodeFor(d);
                foreach (DeviceInfo d in shown)
                {
                    TreeNode parent = null;
                    string up = d.ParentId;
                    for (int depth = 0; up.Length > 0 && depth < 64; depth++)
                    {
                        if (nodes.TryGetValue(up, out parent) && parent != d.Node) break;
                        parent = null;
                        up = byId.TryGetValue(up, out DeviceInfo ancestor) ? ancestor.ParentId : "";
                    }
                    if (parent != null) parent.Nodes.Add(d.Node);
                    else tree.Nodes.Add(d.Node);
                }
                foreach (DeviceInfo d in shown)
                {
                    bool top = d.Node.Parent == null;
                    if (d.Node.Nodes.Count > 0 && (filtering || top || expanded.Contains(d.InstanceId))) d.Node.Expand();
                }
            }
            tree.ShowRootLines = !tree.SortColumn.HasValue;

            TreeNode Find(string key)
            {
                if (key == null) return null;
                if (nodes.TryGetValue(key, out TreeNode n)) return n;
                foreach (TreeNode g in tree.Nodes) if (KeyOf(g) == key) return g;
                return null;
            }
            TreeNode selected = Find(selectedKey);
            if (selected != null) tree.SelectedNode = selected;
            TreeNode topNode = keepScroll ? Find(topKey) : null;
            if (topNode != null) tree.TopNode = topNode;
            else if (selected != null) selected.EnsureVisible();
            else if (tree.Nodes.Count > 0) tree.TopNode = tree.Nodes[0];
            tree.EndUpdate();
            arranging = false;
            tree.MeasureContent();

            int absent = shown.Count(d => d.State == DeviceState.Disconnected);
            int problems = shown.Count(d => d.State == DeviceState.Problem);
            int disabled = shown.Count(d => d.State == DeviceState.Disabled);
            var parts = new List<string> { shown.Count == 1 ? "1 device" : $"{shown.Count} devices" };
            if (absent > 0) parts.Add($"{absent} not connected");
            if (disabled > 0) parts.Add($"{disabled} disabled");
            if (problems > 0) parts.Add(problems == 1 ? "1 with a problem" : $"{problems} with problems");
            summary.Text = string.Join(" · ", parts);
        }

        private void ShowMenu(TreeNode node, Point screen, int clicked)
        {
            menuNode = node;
            bool device = node.Tag is DeviceInfo;
            properties.Visible = copyId.Visible = device;
            menu.Items[1].Visible = device;
            CellMenu.Fill(copyValue, tree.CellsOf(node), clicked);
            menu.Show(screen);
        }

        private void OpenProperties(DeviceInfo d)
        {
            try
            {
                Devices.ShowProperties(d.InstanceId);
            }
            catch (Exception e)
            {
                MessageBox.Show(this, "Could not open the device's Properties: " + e.Message, "Process Streamgraph",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void Start(string file)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = true });
            }
            catch (Exception e)
            {
                MessageBox.Show(this, $"Could not open {file}: {e.Message}", "Process Streamgraph", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void CopyAll()
        {
            var lines = new List<string>();
            void Add(TreeNodeCollection rows)
            {
                foreach (TreeNode row in rows)
                {
                    if (row.Tag is DeviceInfo) lines.Add(CellMenu.RowText(tree.CellsOf(row)));
                    Add(row.Nodes);
                }
            }
            Add(tree.Nodes);
            if (lines.Count == 0) return;
            if (tree.Nodes.Count > 0)
            {
                TreeNode first = tree.Nodes[0];
                lines.Insert(0, string.Join("\t", tree.CellsOf(first).Select(c => c.Key)));
            }
            CopyText(string.Join(Environment.NewLine, lines));
        }

        private static void CopyText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try { Clipboard.SetText(text); }
            catch (System.Runtime.InteropServices.ExternalException) { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                changes.DestroyHandle();
                refreshDelay.Dispose();
                images.Dispose();
                menu.Dispose();
            }
            base.Dispose(disposing);
        }

        /// <summary>
        /// A hidden top-level window, which Windows tells whenever a device is added or removed (the
        /// WM_DEVICECHANGE broadcast goes to top-level windows only).
        /// </summary>
        private sealed class DeviceChangeWindow : NativeWindow
        {
            private const int WM_DEVICECHANGE = 0x0219, DBT_DEVNODES_CHANGED = 0x0007,
                              DBT_DEVICEARRIVAL = 0x8000, DBT_DEVICEREMOVECOMPLETE = 0x8004;

            public event Action Changed;

            public DeviceChangeWindow() => CreateHandle(new CreateParams());

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_DEVICECHANGE)
                {
                    int kind = (int)m.WParam.ToInt64();
                    if (kind == DBT_DEVNODES_CHANGED || kind == DBT_DEVICEARRIVAL || kind == DBT_DEVICEREMOVECOMPLETE)
                        Changed?.Invoke();
                }
                base.WndProc(ref m);
            }
        }
    }
}
