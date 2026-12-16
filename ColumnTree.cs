using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ProcessStreamgraph
{
    /// <summary>A column of a <see cref="ColumnTree"/>: its title, usual width and how it reads.</summary>
    internal sealed class ColumnSpec
    {
        public string Title;
        public int Width;               // usual width, in 96-DPI pixels; the first column's includes the indent of nested rows
        public bool Text = true;        // text, drawn left-aligned, rather than right-aligned figures
        public bool Shown = true;
        public bool DescendingFirst;    // the first click sorts biggest or newest first

        public ColumnSpec(string title, int width) { Title = title; Width = width; }
    }

    /// <summary>
    /// A tree whose rows carry a row of columns, drawn in the theme's colours, as the process tree does:
    /// the first column holds the tree with its expanders and icons, and the rest are drawn beside it.
    /// Columns can be shown or hidden, resized and moved from <see cref="ColumnTreePanel"/>'s header, and a
    /// click on a column's title sorts by it; what sorting does to the rows is up to the owner, which
    /// listens for <see cref="SortChanged"/>. Column 0 is the tree column, which always stays first.
    /// </summary>
    internal abstract class ColumnTree : TreeView
    {
        private const int MinNameWidth = 100, MinColumnWidth = 28, MaxColumnWidth = 1200;

        private readonly ColumnSpec[] specs;
        private readonly int[] widths;
        private readonly bool[] shown;
        private readonly List<int> order;      // left to right; column 0 always first
        private TreeNode hotNode;
        private readonly ToolTip tip = new ToolTip { AutoPopDelay = 30000, InitialDelay = 400, ReshowDelay = 100 };
        private string tipText;
        private int scrollX;
        protected Theme theme = Theme.Light;

        protected ColumnTree(ColumnSpec[] specs, int[] order)
        {
            this.specs = specs;
            widths = Array.ConvertAll(specs, s => s.Width);
            shown = Array.ConvertAll(specs, s => s.Shown);
            this.order = new List<int>(order);
            DrawMode = TreeViewDrawMode.OwnerDrawText;
            ShowLines = false;
            ShowRootLines = true;
            FullRowSelect = true;
            HideSelection = false;
            BorderStyle = BorderStyle.None;
        }

        public int ColumnCount => specs.Length;

        public string Title(int column) => specs[column].Title;

        public bool IsText(int column) => column == 0 || specs[column].Text;

        public int DefaultWidth(int column) => specs[column].Width;

        /// <summary>Column the rows are listed by, or null while they are shown as a tree.</summary>
        public int? SortColumn { get; private set; }

        public bool SortAscending { get; private set; }

        public event Action SortChanged;

        /// <summary>Raised when a column is shown or hidden.</summary>
        public event Action ColumnsChanged;

        /// <summary>Raised while a column is resized or moved.</summary>
        public event Action ColumnsResized;

        /// <summary>Raised when the columns are scrolled sideways.</summary>
        public event Action HorizontalScrolled;

        public bool IsShown(int column) => column == 0 || shown[column];

        public IReadOnlyList<int> DisplayOrder => order;

        public void MoveColumn(int column, int index)
        {
            int from = order.IndexOf(column);
            if (column == 0 || from < 0) return;
            if (index > from) index--;
            index = Math.Max(1, Math.Min(order.Count - 1, index));
            if (index == from) return;
            order.RemoveAt(from);
            order.Insert(index, column);
            ColumnsResized?.Invoke();
            Invalidate();
        }

        public int ColumnWidth96(int column) => widths[column];

        public void SetColumnWidth(int column, int width96)
        {
            width96 = Math.Max(column == 0 ? MinNameWidth : MinColumnWidth, Math.Min(MaxColumnWidth, width96));
            if (widths[column] == width96) return;
            widths[column] = width96;
            ColumnsResized?.Invoke();
            Invalidate();
        }

        public void SetShown(int column, bool show)
        {
            if (column == 0 || shown[column] == show) return;
            shown[column] = show;
            if (!show && SortColumn == column)
            {
                SortColumn = null;
                SortChanged?.Invoke();
            }
            ColumnsChanged?.Invoke();
            Invalidate();
        }

        /// <summary>
        /// Header click: the first sorts by the column, the second reverses it, the third returns to the tree.
        /// The tree column always shows the tree.
        /// </summary>
        public void CycleSort(int column)
        {
            if (column == 0)
            {
                if (!SortColumn.HasValue) return;
                SortColumn = null;
                SortChanged?.Invoke();
                return;
            }
            bool firstAscending = !specs[column].DescendingFirst;
            if (SortColumn != column)
            {
                SortColumn = column;
                SortAscending = firstAscending;
            }
            else if (SortAscending == firstAscending)
            {
                SortAscending = !firstAscending;
            }
            else
            {
                SortColumn = null;
            }
            SortChanged?.Invoke();
        }

        public Theme Theme
        {
            set
            {
                theme = value;
                BackColor = theme.Window;
                ForeColor = theme.WindowText;
                ApplyWindowTheme();
                Invalidate();
            }
        }

        protected float DpiScale => DeviceDpi / 96f;

        public int CellPadding => (int)(6 * DpiScale);

        private int ColumnWidth(int column) => IsShown(column) ? (int)(widths[column] * DpiScale) : 0;

        /// <summary>The last shown column when it holds text: it stretches to the right edge.</summary>
        private int? FillColumn
        {
            get
            {
                for (int i = order.Count - 1; i > 0; i--)
                    if (IsShown(order[i])) return IsText(order[i]) ? (int?)order[i] : null;
                return null;
            }
        }

        public bool HasDivider(int column) => IsShown(column) && column != FillColumn;

        private int? measuredColumn;    // the stretching column whose longest text was last measured
        private int measuredWidth;      // that text's width with the cell's margins, in pixels

        /// <summary>
        /// How wide the stretching last column must be to show its longest text, so that the columns can
        /// be scrolled far enough to read it; measured when first needed after <see cref="MeasureContent"/>.
        /// </summary>
        private int FillContentWidth
        {
            get
            {
                int? fill = FillColumn;
                if (!fill.HasValue) return 0;
                if (measuredColumn == fill) return measuredWidth;
                int widest = 0;
                void Measure(TreeNodeCollection rows)
                {
                    foreach (TreeNode row in rows)
                    {
                        string text = CellText(row, fill.Value);
                        if (!string.IsNullOrEmpty(text))
                            widest = Math.Max(widest, TextRenderer.MeasureText(text, Font, Size.Empty, TextFormatFlags.NoPrefix).Width);
                        Measure(row.Nodes);
                    }
                }
                Measure(Nodes);
                measuredColumn = fill;
                measuredWidth = widest == 0 ? 0 : widest + CellPadding * 4;
                return measuredWidth;
            }
        }

        /// <summary>Has the stretching column's longest text measured again; for after the rows have changed.</summary>
        public void MeasureContent()
        {
            measuredColumn = null;
            ColumnsResized?.Invoke();
            Invalidate();
        }

        public Rectangle ColumnRect(int column, int top, int height)
        {
            int left = 0;
            foreach (int before in order)
            {
                if (before == column) break;
                left += ColumnWidth(before);
            }
            int width = ColumnWidth(column);
            if (column == FillColumn) width = Math.Max(Math.Max(width, FillContentWidth), ClientSize.Width - CellPadding - left);
            return new Rectangle(left - scrollX, top, width, height);
        }

        public Rectangle TextCellRect(int column, int top, int height)
        {
            Rectangle cell = ColumnRect(column, top, height);
            int gap = CellPadding * 3;
            return Rectangle.FromLTRB(cell.Left + gap, cell.Top, cell.Right, cell.Bottom);
        }

        public Rectangle FigureCellRect(int column, int top, int height)
        {
            Rectangle cell = ColumnRect(column, top, height);
            return new Rectangle(cell.Left, cell.Top, Math.Max(0, cell.Width - CellPadding), cell.Height);
        }

        public int ScrollX
        {
            get => scrollX;
            set
            {
                value = Math.Max(0, Math.Min(MaxScrollX, value));
                if (value == scrollX) return;
                scrollX = value;
                Invalidate();
                HorizontalScrolled?.Invoke();
            }
        }

        public int MaxScrollX
        {
            get
            {
                int width = CellPadding;
                int? fill = FillColumn;
                foreach (int column in order)
                    width += column == fill ? Math.Max(ColumnWidth(column), FillContentWidth) : ColumnWidth(column);
                return Math.Max(0, width - ClientSize.Width);
            }
        }

        public bool ScrollByWheel(ref Message m)
        {
            int pixels = HorizontalWheel.Pixels(ref m, DpiScale);
            if (pixels == 0) return false;
            ScrollX += pixels;
            m.Result = m.Msg == NativeMethods.WM_MOUSEHWHEEL ? (IntPtr)1 : IntPtr.Zero;
            return true;
        }

        protected override void WndProc(ref Message m)
        {
            if (ScrollByWheel(ref m)) return;
            // Rows are laid out unscrolled and drawn scrollX to the left, so clicks are moved back by as
            // much: then a click on an expander lands on the control's own.
            if (scrollX != 0 && (m.Msg == NativeMethods.WM_LBUTTONDOWN || m.Msg == NativeMethods.WM_LBUTTONUP ||
                                 m.Msg == NativeMethods.WM_LBUTTONDBLCLK))
            {
                long position = m.LParam.ToInt64();
                int x = (short)(position & 0xFFFF) + scrollX, y = (short)((position >> 16) & 0xFFFF);
                m.LParam = (IntPtr)((y << 16) | (x & 0xFFFF));
            }
            base.WndProc(ref m);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style |= NativeMethods.TVS_NOHSCROLL;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            NativeMethods.SendMessage(Handle, NativeMethods.TVM_SETEXTENDEDSTYLE,
                (IntPtr)NativeMethods.TVS_EX_DOUBLEBUFFER, (IntPtr)NativeMethods.TVS_EX_DOUBLEBUFFER);
            ApplyWindowTheme();
        }

        private void ApplyWindowTheme()
        {
            if (IsHandleCreated)
                NativeMethods.SetWindowTheme(Handle, theme.IsDark ? "DarkMode_Explorer" : null, null);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Invalidate();
        }

        /// <summary>What a row shows in a column other than the first.</summary>
        protected abstract string CellText(TreeNode node, int column);

        /// <summary>What a row shows in the first column, beside its icon.</summary>
        protected virtual string NameText(TreeNode node) => node.Text;

        /// <summary>A colour for a row's text other than the usual, such as grey for something absent; null for the usual.</summary>
        protected virtual Color? RowTextColor(TreeNode node) => null;

        /// <summary>Text to show on hovering a cell; null for none.</summary>
        protected virtual string TipText(TreeNode node, int column) => null;

        private const TextFormatFlags RightText = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
        private const TextFormatFlags LeftText = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;

        protected override void OnDrawNode(DrawTreeNodeEventArgs e)
        {
            if (e.Bounds.Height == 0) return;
            bool selected = (e.State & TreeNodeStates.Selected) != 0;
            Color back = selected ? (Focused ? theme.Selection : theme.InactiveSelection) : e.Node == hotNode ? theme.Hover : theme.Window;
            Color fore = selected ? (Focused ? theme.SelectionText : theme.InactiveSelectionText)
                : RowTextColor(e.Node) ?? theme.WindowText;

            var row = new Rectangle(0, e.Bounds.Top, ClientSize.Width, e.Bounds.Height);
            using (var brush = new SolidBrush(back))
                e.Graphics.FillRectangle(brush, row);

            int nameRight = ColumnRect(0, row.Top, row.Height).Right;
            int textLeft = e.Bounds.Left - scrollX;
            int iconLeft = textLeft;
            if (ImageList != null)
            {
                Size icon = ImageList.ImageSize;
                iconLeft = textLeft - icon.Width - (int)(3 * DpiScale);
                if (e.Node.ImageIndex >= 0 && e.Node.ImageIndex < ImageList.Images.Count)
                    ImageList.Draw(e.Graphics, iconLeft, row.Top + (row.Height - icon.Height) / 2, e.Node.ImageIndex);
            }
            if (e.Node.Nodes.Count > 0)
                DrawExpander(e.Graphics, iconLeft - Indent / 2f, row.Top + row.Height / 2f, e.Node.IsExpanded, fore);
            var name = new Rectangle(textLeft + 2, row.Top, Math.Max(0, nameRight - textLeft - 2), row.Height);
            TextRenderer.DrawText(e.Graphics, NameText(e.Node), Font, name, fore, LeftText);

            for (int column = 1; column < specs.Length; column++)
            {
                if (!IsShown(column)) continue;
                string text = CellText(e.Node, column);
                if (string.IsNullOrEmpty(text)) continue;
                if (IsText(column))
                    TextRenderer.DrawText(e.Graphics, text, Font, TextCellRect(column, row.Top, row.Height), fore, LeftText);
                else
                    TextRenderer.DrawText(e.Graphics, text, Font, FigureCellRect(column, row.Top, row.Height), fore, RightText);
            }

            using (var pen = new Pen(selected ? Color.FromArgb(60, theme.Border) : theme.Border))
            {
                for (int column = 0; column < specs.Length; column++)
                {
                    if (!HasDivider(column)) continue;
                    int x = ColumnRect(column, row.Top, row.Height).Right;
                    e.Graphics.DrawLine(pen, x, row.Top, x, row.Bottom - 1);
                }
            }
        }

        private void DrawExpander(Graphics g, float x, float y, bool expanded, Color color)
        {
            float r = 3.5f * DpiScale;
            PointF[] points = expanded
                ? new[] { new PointF(x - r, y - r / 2), new PointF(x, y + r / 2), new PointF(x + r, y - r / 2) }
                : new[] { new PointF(x - r / 2, y - r), new PointF(x + r / 2, y), new PointF(x - r / 2, y + r) };
            SmoothingMode smoothing = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Color.FromArgb(170, color), 1.4f * DpiScale) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLines(pen, points);
            g.SmoothingMode = smoothing;
        }

        /// <summary>The shown columns' titles and what they show for a row, in order, for copying.</summary>
        public List<KeyValuePair<string, string>> CellsOf(TreeNode node)
        {
            var cells = new List<KeyValuePair<string, string>>();
            foreach (int column in order)
                if (IsShown(column))
                    cells.Add(new KeyValuePair<string, string>(Title(column), column == 0 ? NameText(node) : CellText(node, column) ?? ""));
            return cells;
        }

        /// <summary>Where a column falls among the shown ones, as CellsOf lists them; -1 for none.</summary>
        public int ShownIndexAt(int x)
        {
            int index = 0;
            foreach (int column in order)
            {
                if (!IsShown(column)) continue;
                Rectangle cell = ColumnRect(column, 0, 1);
                if (x >= cell.Left && x < cell.Right) return index;
                index++;
            }
            return -1;
        }

        private int ColumnAtX(int x)
        {
            foreach (int column in order)
            {
                if (!IsShown(column)) continue;
                Rectangle cell = ColumnRect(column, 0, 1);
                if (x >= cell.Left && x < cell.Right) return column;
            }
            return -1;
        }

        private void SetHotNode(TreeNode node)
        {
            if (node == hotNode) return;
            foreach (TreeNode r in new[] { hotNode, node })
                if (r != null && r.TreeView == this)
                    Invalidate(new Rectangle(0, r.Bounds.Top, ClientSize.Width, r.Bounds.Height));
            hotNode = node;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            TreeNode node = GetNodeAt(e.Location);
            SetHotNode(node);
            int column = ColumnAtX(e.X);
            string text = node != null && column >= 0 ? TipText(node, column) : null;
            if (text == tipText) return;
            tipText = text;
            tip.SetToolTip(this, text);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            SetHotNode(null);
            tipText = null;
            tip.SetToolTip(this, null);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) tip.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// A <see cref="ColumnTree"/> with its header of column titles above it and a scroll bar below it for
    /// columns wider than the pane. Its scroll bars are the program's own, as everywhere.
    /// </summary>
    internal sealed class ColumnTreePanel : UserControl
    {
        private readonly HeaderRow header;
        private readonly ThemedScrollBar scrollBar;

        public ColumnTree Tree { get; }

        public ColumnTreePanel(ColumnTree tree)
        {
            Tree = tree;
            // The tree scrolls its columns sideways itself, by the bar below; up and down is its own scrolling.
            var frame = new ScrollFrame(tree, vertical: true, horizontal: false) { Dock = DockStyle.Fill };
            header = new HeaderRow(tree) { Dock = DockStyle.Top };
            scrollBar = new ThemedScrollBar(Orientation.Horizontal) { Dock = DockStyle.Bottom, Visible = false };
            Controls.Add(frame);
            Controls.Add(header);
            Controls.Add(scrollBar);
            tree.Resize += (s, e) => { header.Invalidate(); UpdateScrollBar(); };
            tree.SortChanged += header.Invalidate;
            tree.ColumnsChanged += () => { header.Invalidate(); UpdateScrollBar(); };
            tree.ColumnsResized += () => { header.Invalidate(); UpdateScrollBar(); };
            tree.HorizontalScrolled += () =>
            {
                header.Invalidate();
                if (scrollBar.Visible && scrollBar.Value != tree.ScrollX) scrollBar.Value = tree.ScrollX;
            };
            scrollBar.ValueChanged += (s, e) => tree.ScrollX = scrollBar.Value;
        }

        public void ApplyTheme(Theme theme)
        {
            header.Theme = theme;
            Tree.Theme = theme;
        }

        private void UpdateScrollBar()
        {
            int max = Tree.MaxScrollX;
            Tree.ScrollX = Tree.ScrollX;
            if (max > 0)
            {
                scrollBar.LargeChange = Math.Max(1, Tree.ClientSize.Width);
                scrollBar.SmallChange = Math.Max(1, (int)(20 * DeviceDpi / 96f));
                scrollBar.Maximum = max + scrollBar.LargeChange - 1;
                scrollBar.Value = Tree.ScrollX;
            }
            scrollBar.Visible = max > 0;
        }

        private sealed class HeaderRow : Control
        {
            private readonly ColumnTree tree;
            private Theme theme = Theme.Light;
            private int? hot;
            private ContextMenuStrip columnMenu;
            private int? resizing;
            private int dragStartX, dragStartWidth;
            private int? pressed;
            private bool moving;
            private int dropIndex;

            public HeaderRow(ColumnTree tree)
            {
                this.tree = tree;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                         ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }

            public Theme Theme
            {
                set { theme = value; BackColor = theme.Control; Invalidate(); }
            }

            protected override void OnFontChanged(EventArgs e)
            {
                base.OnFontChanged(e);
                Height = Font.Height + 10;
            }

            protected override void OnParentChanged(EventArgs e)
            {
                base.OnParentChanged(e);
                Height = Font.Height + 10;
            }

            private Rectangle CellRect(int column)
            {
                if (column == 0)
                {
                    int left = tree.CellPadding - tree.ScrollX;
                    return new Rectangle(left, 0, Math.Max(0, tree.ColumnRect(0, 0, Height).Right - left), Height);
                }
                return tree.IsText(column) ? tree.TextCellRect(column, 0, Height) : tree.FigureCellRect(column, 0, Height);
            }

            private int? EdgeAt(Point point)
            {
                int grip = (int)(4 * DeviceDpi / 96f);
                for (int column = 0; column < tree.ColumnCount; column++)
                {
                    if (!tree.HasDivider(column)) continue;
                    if (Math.Abs(point.X - tree.ColumnRect(column, 0, Height).Right) <= grip) return column;
                }
                return null;
            }

            private int? ColumnAt(Point point)
            {
                int pad = tree.CellPadding;
                for (int column = 0; column < tree.ColumnCount; column++)
                {
                    if (!tree.IsShown(column)) continue;
                    Rectangle cell = CellRect(column);
                    if (point.X >= cell.Left - pad && point.X < cell.Right + pad) return column;
                }
                return null;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (resizing.HasValue)
                {
                    float s = DeviceDpi / 96f;
                    tree.SetColumnWidth(resizing.Value, dragStartWidth + (int)Math.Round((e.X - dragStartX) / s));
                    return;
                }
                if (pressed.HasValue)
                {
                    if (!moving && pressed != 0 && Math.Abs(e.X - dragStartX) > SystemInformation.DragSize.Width)
                        moving = true;
                    if (moving)
                    {
                        dropIndex = DropIndexAt(e.X);
                        Invalidate();
                    }
                    return;
                }
                Cursor = EdgeAt(e.Location).HasValue ? Cursors.SizeWE : Cursors.Default;
                int? column = ColumnAt(e.Location);
                if (column != hot)
                {
                    hot = column;
                    Invalidate();
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (tree.ScrollByWheel(ref m)) return;
                base.WndProc(ref m);
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                hot = null;
                Invalidate();
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button == MouseButtons.Left && EdgeAt(e.Location) is int edge)
                {
                    if (e.Clicks == 2)
                    {
                        tree.SetColumnWidth(edge, tree.DefaultWidth(edge));
                        return;
                    }
                    resizing = edge;
                    dragStartX = e.X;
                    dragStartWidth = tree.ColumnWidth96(edge);
                    Capture = true;
                    return;
                }
                int? column = ColumnAt(e.Location);
                if (e.Button == MouseButtons.Left && column.HasValue)
                {
                    pressed = column;
                    moving = false;
                    dragStartX = e.X;
                    Capture = true;
                }
            }

            protected override void OnMouseCaptureChanged(EventArgs e)
            {
                base.OnMouseCaptureChanged(e);
                if (Capture) return;
                resizing = null;
                if (moving) Invalidate();
                pressed = null;
                moving = false;
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (resizing.HasValue)
                {
                    resizing = null;
                    Capture = false;
                    return;
                }
                if (pressed.HasValue && e.Button == MouseButtons.Left)
                {
                    int column = pressed.Value;
                    bool moved = moving;
                    pressed = null;
                    moving = false;
                    Capture = false;
                    if (moved) tree.MoveColumn(column, dropIndex);
                    else tree.CycleSort(column);
                    Invalidate();
                    return;
                }
                if (e.Button != MouseButtons.Right) return;

                columnMenu?.Dispose();
                columnMenu = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true, Font = tree.Font };
                if (theme.IsDark) columnMenu.Renderer = new ThemedMenuRenderer(theme);
                columnMenu.ForeColor = theme.ControlText;
                foreach (int column in tree.DisplayOrder)
                {
                    if (column == 0) continue;
                    int c = column;
                    var item = new ToolStripMenuItem(tree.Title(c)) { Checked = tree.IsShown(c), CheckOnClick = true };
                    item.CheckedChanged += (s, a) => tree.SetShown(c, item.Checked);
                    columnMenu.Items.Add(item);
                }
                columnMenu.Show(this, e.Location);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) columnMenu?.Dispose();
                base.Dispose(disposing);
            }

            private int DropIndexAt(int x)
            {
                IReadOnlyList<int> order = tree.DisplayOrder;
                for (int i = 1; i < order.Count; i++)
                {
                    if (!tree.IsShown(order[i])) continue;
                    Rectangle cell = tree.ColumnRect(order[i], 0, Height);
                    if (x < cell.Left + cell.Width / 2) return i;
                }
                return order.Count;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                float s = DeviceDpi / 96f;
                int pad = tree.CellPadding;
                for (int column = 0; column < tree.ColumnCount; column++)
                {
                    if (!tree.IsShown(column)) continue;
                    Rectangle cell = CellRect(column);
                    bool leftAligned = tree.IsText(column);
                    if (column == hot || (moving && column == pressed))
                    {
                        using (var brush = new SolidBrush(Color.FromArgb(28, theme.ControlText)))
                            g.FillRectangle(brush, cell.Left - pad, 0, cell.Width + pad * 2, Height - 1);
                    }
                    string title = tree.Title(column);
                    TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                                            (leftAligned ? TextFormatFlags.Left : TextFormatFlags.Right);
                    TextRenderer.DrawText(g, title, Font, cell, theme.ControlText, flags);

                    if (tree.SortColumn == column)
                    {
                        int textWidth = TextRenderer.MeasureText(g, title, Font, cell.Size, flags).Width;
                        float r = 3.5f * s;
                        float x = leftAligned ? cell.Left + textWidth + r + 3 * s : cell.Right - textWidth - r - 3 * s;
                        float y = Height / 2f, tip = tree.SortAscending ? -r * 0.6f : r * 0.6f;
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        using (var brush = new SolidBrush(theme.ControlText))
                            g.FillPolygon(brush, new[] { new PointF(x - r, y - tip), new PointF(x + r, y - tip), new PointF(x, y + tip) });
                        g.SmoothingMode = SmoothingMode.None;
                    }
                }
                using (var pen = new Pen(theme.Border))
                {
                    for (int column = 0; column < tree.ColumnCount; column++)
                    {
                        if (!tree.HasDivider(column)) continue;
                        int x = tree.ColumnRect(column, 0, Height).Right;
                        g.DrawLine(pen, x, 4, x, Height - 5);
                    }
                    g.DrawLine(pen, 0, Height - 1, Width, Height - 1);
                }
                if (moving)
                {
                    IReadOnlyList<int> order = tree.DisplayOrder;
                    int x = 0;
                    for (int i = 0; i < dropIndex && i < order.Count; i++)
                        if (tree.IsShown(order[i])) x = tree.ColumnRect(order[i], 0, Height).Right;
                    using (var brush = new SolidBrush(theme.ControlText))
                        g.FillRectangle(brush, x - (int)s, 0, Math.Max(2, (int)(2 * s)), Height);
                }
            }
        }
    }
}
