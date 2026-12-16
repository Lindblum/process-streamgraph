using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ProcessStreamgraph
{
    /// <summary>
    /// A scroll bar drawn by the program in the theme's colours, the same thickness everywhere: a band with
    /// a solid thumb and no arrow buttons. Windows draws its own scroll bars at its own thickness for each
    /// monitor, and in Windows 11 as a thin line until hovered, so the program's lists, trees and panes use
    /// these instead (see <see cref="ScrollFrame"/>). Its range works as a Windows scroll bar's does: the
    /// value goes from Minimum to Maximum - LargeChange + 1.
    /// </summary>
    internal sealed class ThemedScrollBar : Control
    {
        // The band at 100% scaling, and the thumb's share of it.
        private const int BandAt96 = 26, ThumbAt96 = 11;

        /// <summary>The bars' thickness at a DPI.</summary>
        public static int Thickness(int dpi) => (int)Math.Round(BandAt96 * dpi / 96.0);

        private static Theme current = Theme.Light;
        /// <summary>Raised when <see cref="CurrentTheme"/> changes.</summary>
        internal static event Action ThemeChanged;

        /// <summary>The theme every bar is drawn in; set by the main window when its theme changes.</summary>
        public static Theme CurrentTheme
        {
            get => current;
            set { current = value; ThemeChanged?.Invoke(); }
        }

        private readonly bool vertical;
        private int minimum, maximum = 100, largeChange = 10, smallChange = 1, value;
        private bool hot, dragging;
        private int dragOffset;                 // from the thumb's start to where it was grabbed, in pixels
        private readonly Timer repeat = new Timer();
        private int repeatDirection;            // while the track is held: +1 or -1 pages

        /// <summary>Raised whenever the value changes, by the user or the program.</summary>
        public event EventHandler ValueChanged;

        /// <summary>Raised when the user moves the bar, with the new value.</summary>
        public event Action<int> Scrolled;

        public ThemedScrollBar(Orientation orientation)
        {
            vertical = orientation == Orientation.Vertical;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            ApplyThickness();
            ThemeChanged += Invalidate;
            repeat.Tick += (s, e) =>
            {
                repeat.Interval = 50;
                PageTowardsMouse();
            };
        }

        public int Minimum { get => minimum; set { minimum = value; Clamp(); Invalidate(); } }

        public int Maximum { get => maximum; set { maximum = value; Clamp(); Invalidate(); } }

        public int LargeChange { get => largeChange; set { largeChange = Math.Max(1, value); Clamp(); Invalidate(); } }

        public int SmallChange { get => smallChange; set => smallChange = Math.Max(1, value); }

        private int MaxValue => Math.Max(minimum, maximum - largeChange + 1);

        public int Value
        {
            get => value;
            set
            {
                value = Math.Max(minimum, Math.Min(MaxValue, value));
                if (value == this.value) return;
                this.value = value;
                Invalidate();
                ValueChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>Sets the whole range at once, as a Windows scroll bar reports it, without raising Scrolled.</summary>
        public void SetRange(int min, int max, int page, int position)
        {
            minimum = min;
            maximum = max;
            largeChange = Math.Max(1, page);
            Value = position;
            Clamp();
            Invalidate();
        }

        private void Clamp()
        {
            if (value > MaxValue || value < minimum) Value = Math.Max(minimum, Math.Min(MaxValue, value));
        }

        private void UserScroll(int to)
        {
            int before = value;
            Value = to;
            if (value != before) Scrolled?.Invoke(value);
        }

        private void ApplyThickness()
        {
            int t = Thickness(DeviceDpi);
            if (vertical) Width = t; else Height = t;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyThickness();
        }

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            ApplyThickness();
        }

        // The thickness already follows the DPI, so the window's own scaling is not applied on top.
        protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
        {
            base.ScaleControl(factor, specified & ~(vertical ? BoundsSpecified.Width : BoundsSpecified.Height));
            ApplyThickness();
        }

        // ---- Geometry ----

        private int Length => vertical ? ClientSize.Height : ClientSize.Width;

        private int Band => vertical ? ClientSize.Width : ClientSize.Height;

        private Rectangle ThumbRect
        {
            get
            {
                int range = maximum - minimum + 1;
                if (range <= 0 || largeChange >= range || Length <= 0) return Rectangle.Empty;
                int length = Math.Max(Band * 2, (int)((long)Length * largeChange / range));
                length = Math.Min(length, Length);
                int travel = Length - length;
                int span = MaxValue - minimum;
                int start = span <= 0 ? 0 : (int)((long)travel * (value - minimum) / span);
                int thick = Math.Max(2, (int)Math.Round(Band * (double)ThumbAt96 / BandAt96));
                int inset = (Band - thick) / 2;
                return vertical ? new Rectangle(inset, start, thick, length) : new Rectangle(start, inset, length, thick);
            }
        }

        private int Along(Point p) => vertical ? p.Y : p.X;

        private int ValueAt(int thumbStart)
        {
            Rectangle thumb = ThumbRect;
            int length = vertical ? thumb.Height : thumb.Width;
            int travel = Length - length;
            if (travel <= 0) return minimum;
            return minimum + (int)Math.Round((double)(MaxValue - minimum) * thumbStart / travel);
        }

        // ---- Drawing ----

        private static Color Gray(int level) => Color.FromArgb(level, level, level);

        protected override void OnPaint(PaintEventArgs e)
        {
            bool dark = current.IsDark;
            using (var track = new SolidBrush(dark ? Gray(23) : Gray(240)))
                e.Graphics.FillRectangle(track, ClientRectangle);
            Rectangle thumb = ThumbRect;
            if (thumb.IsEmpty || !Enabled) return;
            Color color = dragging ? (dark ? Gray(200) : Gray(120)) : hot ? (dark ? Gray(175) : Gray(150)) : (dark ? Gray(149) : Gray(192));
            using (var brush = new SolidBrush(color))
                e.Graphics.FillRectangle(brush, thumb);
        }

        // ---- Mouse ----

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging)
            {
                UserScroll(ValueAt(Along(e.Location) - dragOffset));
                return;
            }
            bool over = ThumbRect.Contains(e.Location);
            if (over != hot)
            {
                hot = over;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!hot) return;
            hot = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Rectangle thumb = ThumbRect;
            if (thumb.IsEmpty) return;
            if (thumb.Contains(e.Location))
            {
                dragging = true;
                dragOffset = Along(e.Location) - (vertical ? thumb.Top : thumb.Left);
                Capture = true;
                Invalidate();
                return;
            }
            // A press on the track pages towards it, and keeps paging while held, as Windows' bars do.
            repeatDirection = Along(e.Location) < (vertical ? thumb.Top : thumb.Left) ? -1 : 1;
            Capture = true;
            PageTowardsMouse();
            repeat.Interval = 400;
            repeat.Start();
        }

        private void PageTowardsMouse()
        {
            Point mouse = PointToClient(MousePosition);
            Rectangle thumb = ThumbRect;
            int start = vertical ? thumb.Top : thumb.Left, end = vertical ? thumb.Bottom : thumb.Right;
            // Stop once the thumb has reached the mouse.
            if ((repeatDirection < 0 && Along(mouse) >= start) || (repeatDirection > 0 && Along(mouse) < end))
            {
                repeat.Stop();
                return;
            }
            UserScroll(value + repeatDirection * largeChange);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            EndPress();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) EndPress();
        }

        private void EndPress()
        {
            repeat.Stop();
            if (!dragging) return;
            dragging = false;
            Capture = false;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            int lines = SystemInformation.MouseWheelScrollLines;
            int step = lines > 0 ? smallChange * lines : largeChange;
            UserScroll(value - e.Delta * step / 120);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ThemeChanged -= Invalidate;
                repeat.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Holds a control that scrolls by itself (a list, tree, rich text box or scrolling panel) and shows
    /// <see cref="ThemedScrollBar"/>s for it in place of its own: the control is made larger than the frame
    /// by its own scroll bars' thickness, so they fall outside it and are clipped away, and the frame's bars
    /// follow its scrolling and scroll it in turn.
    /// </summary>
    internal sealed class ScrollFrame : Panel
    {
        private readonly Control target;
        private readonly bool watchVertical, watchHorizontal;
        private readonly ThemedScrollBar vBar, hBar;
        private readonly Control corner;
        private readonly Watcher watcher;
        private bool syncQueued, laidOutV, laidOutH, laidOut;

        public ScrollFrame(Control target, bool vertical = true, bool horizontal = true)
        {
            this.target = target;
            watchVertical = vertical;
            watchHorizontal = horizontal;
            target.Dock = DockStyle.None;
            vBar = new ThemedScrollBar(Orientation.Vertical) { Visible = false };
            hBar = new ThemedScrollBar(Orientation.Horizontal) { Visible = false };
            corner = new CornerBox { Visible = false };
            vBar.Scrolled += position => ScrollTarget(true, position);
            hBar.Scrolled += position => ScrollTarget(false, position);
            // The bars go over the target, where its own bars are.
            Controls.Add(vBar);
            Controls.Add(hBar);
            Controls.Add(corner);
            Controls.Add(target);
            watcher = new Watcher(this);
            target.HandleCreated += (s, e) => { watcher.AssignHandle(target.Handle); QueueSync(); };
            target.HandleDestroyed += (s, e) => watcher.ReleaseHandle();
            if (target.IsHandleCreated) watcher.AssignHandle(target.Handle);
            Resize += (s, e) => Relayout();
            Relayout();
        }

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            laidOut = false;
            Relayout();
        }

        /// <summary>Brings the bars up to date with the target; for scrolling done from code, such as a panel's.</summary>
        public void Sync()
        {
            syncQueued = false;
            if (!target.IsHandleCreated) return;
            bool v = NativeBar(true), h = NativeBar(false);
            if (!laidOut || v != laidOutV || h != laidOutH) Relayout();
            if (v) SyncBar(vBar, NativeMethodsScroll.SB_VERT);
            if (h) SyncBar(hBar, NativeMethodsScroll.SB_HORZ);
        }

        private void QueueSync()
        {
            if (syncQueued || !IsHandleCreated) return;
            syncQueued = true;
            BeginInvoke((Action)Sync);
        }

        private bool NativeBar(bool vertical)
        {
            if (!target.IsHandleCreated || !(vertical ? watchVertical : watchHorizontal)) return false;
            long style = NativeMethodsScroll.GetWindowLong(target.Handle, NativeMethodsScroll.GWL_STYLE);
            return (style & (vertical ? NativeMethodsScroll.WS_VSCROLL : NativeMethodsScroll.WS_HSCROLL)) != 0;
        }

        private void SyncBar(ThemedScrollBar bar, int which)
        {
            var info = new NativeMethodsScroll.SCROLLINFO { cbSize = Marshal.SizeOf<NativeMethodsScroll.SCROLLINFO>(), fMask = NativeMethodsScroll.SIF_ALL };
            if (!NativeMethodsScroll.GetScrollInfo(target.Handle, which, ref info)) return;
            bar.SetRange(info.nMin, info.nMax, (int)info.nPage, info.nPos);
            // Small steps: a row for lists and trees, which scroll by rows; otherwise a few lines' worth of pixels.
            bar.SmallChange = target is ListView && which == NativeMethodsScroll.SB_VERT || target is TreeView ? 1 : Math.Max(1, target.Font.Height);
        }

        private void Relayout()
        {
            bool v = NativeBar(true), h = NativeBar(false);
            laidOut = target.IsHandleCreated;
            laidOutV = v;
            laidOutH = h;
            int t = ThemedScrollBar.Thickness(DeviceDpi);
            // The target's own bars' thickness: how much of it is not client area (it has no border of its own).
            int ownV = v ? Math.Max(0, target.Width - target.ClientSize.Width) : 0;
            int ownH = h ? Math.Max(0, target.Height - target.ClientSize.Height) : 0;
            if (v && ownV == 0) ownV = SystemInformation.VerticalScrollBarWidth;
            if (h && ownH == 0) ownH = SystemInformation.HorizontalScrollBarHeight;
            int w = Math.Max(0, ClientSize.Width - (v ? t : 0)), height = Math.Max(0, ClientSize.Height - (h ? t : 0));
            target.SetBounds(0, 0, w + ownV, height + ownH);
            vBar.SetBounds(w, 0, t, height);
            hBar.SetBounds(0, height, w, t);
            corner.SetBounds(w, height, t, t);
            vBar.Visible = v;
            hBar.Visible = h;
            corner.Visible = v && h;
        }

        /// <summary>Scrolls the target to a position of one of its bars, in the units its bars count in.</summary>
        private void ScrollTarget(bool vertical, int position)
        {
            if (!target.IsHandleCreated) return;
            int which = vertical ? NativeMethodsScroll.SB_VERT : NativeMethodsScroll.SB_HORZ;
            var info = new NativeMethodsScroll.SCROLLINFO { cbSize = Marshal.SizeOf<NativeMethodsScroll.SCROLLINFO>(), fMask = NativeMethodsScroll.SIF_ALL };
            NativeMethodsScroll.GetScrollInfo(target.Handle, which, ref info);
            int delta = position - info.nPos;
            if (delta == 0) return;
            switch (target)
            {
                case ListView list:
                    // A list in details view scrolls by rows vertically, by pixels sideways.
                    int dy = 0, dx = 0;
                    if (vertical)
                    {
                        int row = list.Items.Count > 0 ? list.GetItemRect(0).Height : list.Font.Height;
                        dy = delta * row;
                    }
                    else dx = delta;
                    NativeMethods.SendMessage(list.Handle, NativeMethodsScroll.LVM_SCROLL, (IntPtr)dx, (IntPtr)dy);
                    break;
                case RichTextBox box:
                    var point = new NativeMethodsScroll.POINT();
                    NativeMethodsScroll.SendMessage(box.Handle, NativeMethodsScroll.EM_GETSCROLLPOS, IntPtr.Zero, ref point);
                    if (vertical) point.Y = position; else point.X = position;
                    NativeMethodsScroll.SendMessage(box.Handle, NativeMethodsScroll.EM_SETSCROLLPOS, IntPtr.Zero, ref point);
                    break;
                case ScrollableControl panel when panel.AutoScroll:
                    Point at = panel.AutoScrollPosition;
                    panel.AutoScrollPosition = vertical ? new Point(-at.X, position) : new Point(position, -at.Y);
                    break;
                default:
                    int message = vertical ? NativeMethodsScroll.WM_VSCROLL : NativeMethodsScroll.WM_HSCROLL;
                    NativeMethods.SendMessage(target.Handle, message, (IntPtr)(NativeMethodsScroll.SB_THUMBPOSITION | (position << 16)), IntPtr.Zero);
                    NativeMethods.SendMessage(target.Handle, message, (IntPtr)NativeMethodsScroll.SB_ENDSCROLL, IntPtr.Zero);
                    break;
            }
            Sync();
        }

        /// <summary>Watches the target's messages for anything that may have moved or resized its scroll bars.</summary>
        private sealed class Watcher : NativeWindow
        {
            private readonly ScrollFrame frame;

            public Watcher(ScrollFrame frame) => this.frame = frame;

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                switch (m.Msg)
                {
                    case 0x0005:    // WM_SIZE
                    case 0x000F:    // WM_PAINT
                    case 0x007D:    // WM_STYLECHANGED
                    case 0x0083:    // WM_NCCALCSIZE
                    case 0x0100:    // WM_KEYDOWN
                    case 0x0114:    // WM_HSCROLL
                    case 0x0115:    // WM_VSCROLL
                    case 0x020A:    // WM_MOUSEWHEEL
                    case 0x020E:    // WM_MOUSEHWHEEL
                        frame.QueueSync();
                        break;
                }
            }
        }

        /// <summary>The square where a vertical and a horizontal bar meet.</summary>
        private sealed class CornerBox : Control
        {
            public CornerBox()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
                SetStyle(ControlStyles.Selectable, false);
                ThemedScrollBar.ThemeChanged += Invalidate;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) ThemedScrollBar.ThemeChanged -= Invalidate;
                base.Dispose(disposing);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                int level = ThemedScrollBar.CurrentTheme.IsDark ? 23 : 240;
                using (var brush = new SolidBrush(Color.FromArgb(level, level, level)))
                    e.Graphics.FillRectangle(brush, ClientRectangle);
            }
        }
    }

    internal static class NativeMethodsScroll
    {
        public const int SB_HORZ = 0, SB_VERT = 1, SB_THUMBPOSITION = 4, SB_ENDSCROLL = 8, SIF_ALL = 0x17;
        public const int WM_HSCROLL = 0x0114, WM_VSCROLL = 0x0115, LVM_SCROLL = 0x1014;
        public const int EM_GETSCROLLPOS = 0x0400 + 221, EM_SETSCROLLPOS = 0x0400 + 222;
        public const int GWL_STYLE = -16;
        public const long WS_HSCROLL = 0x00100000, WS_VSCROLL = 0x00200000;

        [StructLayout(LayoutKind.Sequential)]
        public struct SCROLLINFO
        {
            public int cbSize;
            public int fMask;
            public int nMin;
            public int nMax;
            public uint nPage;
            public int nPos;
            public int nTrackPos;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [DllImport("user32.dll")]
        public static extern bool GetScrollInfo(IntPtr hwnd, int bar, ref SCROLLINFO info);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        public static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, ref POINT lParam);
    }
}
