using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ProcessStreamgraph
{
    /// <summary>
    /// How the draggable dividers look: a band set off by a line along each edge, with a row of grip dots
    /// in the middle that darken under the pointer and take the selection colour while dragged. The
    /// splitters between panes (<see cref="ThemedSplitContainer"/>) and the bottom edges of the graphs
    /// share it.
    /// </summary>
    internal static class Divider
    {
        /// <summary>The band's thickness at 100% scaling.</summary>
        public const int ThicknessAt96 = 9;

        /// <summary>The band's thickness at a DPI.</summary>
        public static int Thickness(int dpi) => (int)Math.Round(ThicknessAt96 * dpi / 96.0);

        public enum State { Normal, Hover, Dragging }

        /// <param name="across">Whether the band runs left to right, as between panes stacked one above the other.</param>
        /// <param name="edges">Draw the edge line before the band (top or left), after it (bottom or right), or both.</param>
        public static void Paint(Graphics g, Rectangle band, bool across, State state, Theme theme, float scale,
                                 bool leadingEdge = true, bool trailingEdge = true)
        {
            if (band.Width <= 0 || band.Height <= 0) return;
            Color back = state == State.Normal ? theme.Control : Blend(theme.Control, theme.ControlText, theme.IsDark ? 0.10 : 0.08);
            using (var brush = new SolidBrush(back)) g.FillRectangle(brush, band);

            SmoothingMode smoothing = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.None;
            Color edgeColor = Blend(theme.Control, theme.ControlText, theme.IsDark ? 0.22 : 0.20);
            using (var edge = new Pen(edgeColor, 1))
            {
                if (across)
                {
                    if (leadingEdge) g.DrawLine(edge, band.Left, band.Top, band.Right - 1, band.Top);
                    if (trailingEdge) g.DrawLine(edge, band.Left, band.Bottom - 1, band.Right - 1, band.Bottom - 1);
                }
                else
                {
                    if (leadingEdge) g.DrawLine(edge, band.Left, band.Top, band.Left, band.Bottom - 1);
                    if (trailingEdge) g.DrawLine(edge, band.Right - 1, band.Top, band.Right - 1, band.Bottom - 1);
                }
            }

            // Grip: a row of dots along the middle of the band.
            const int dots = 6;
            float size = Math.Max(2f, 3f * scale), spacing = 6f * scale;
            float length = (dots - 1) * spacing + size;
            if ((across ? band.Width : band.Height) < length + 8 * scale) { g.SmoothingMode = smoothing; return; }
            Color dotColor = state == State.Dragging ? theme.Selection
                : state == State.Hover ? Blend(theme.Control, theme.ControlText, 0.75)
                : Blend(theme.Control, theme.ControlText, 0.45);
            float cx = band.Left + band.Width / 2f, cy = band.Top + band.Height / 2f;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new SolidBrush(dotColor))
            {
                for (int i = 0; i < dots; i++)
                {
                    float along = -length / 2 + i * spacing;
                    float x = across ? cx + along : cx - size / 2, y = across ? cy - size / 2 : cy + along;
                    g.FillEllipse(brush, x, y, size, size);
                }
            }
            g.SmoothingMode = smoothing;
        }

        private static Color Blend(Color from, Color to, double amount) => Color.FromArgb(
            (int)Math.Round(from.R + (to.R - from.R) * amount),
            (int)Math.Round(from.G + (to.G - from.G) * amount),
            (int)Math.Round(from.B + (to.B - from.B) * amount));
    }

    /// <summary>
    /// A split container whose splitter is drawn as a <see cref="Divider"/>, the same width at every
    /// scale, and moves the panes live while it is dragged instead of showing the hatched outline
    /// Windows Forms draws. It takes its colours from <see cref="ThemedScrollBar.CurrentTheme"/>.
    /// </summary>
    internal sealed class ThemedSplitContainer : SplitContainer
    {
        private bool hover, dragging;
        private int grabOffset;     // where in the splitter it was grabbed, so it does not jump to the pointer

        public ThemedSplitContainer()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = false;
            ApplyWidth();
            ThemedScrollBar.ThemeChanged += Invalidate;
        }

        private bool Across => Orientation == Orientation.Horizontal;

        private void ApplyWidth() => SplitterWidth = Divider.Thickness(DeviceDpi);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyWidth();
        }

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            ApplyWidth();
        }

        // The width already follows the DPI, so the window's own scaling is not applied on top.
        protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
        {
            base.ScaleControl(factor, specified);
            ApplyWidth();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // Not the base class's painting, which only adds a focus rectangle on the splitter.
            Divider.Paint(e.Graphics, SplitterRectangle, Across,
                dragging ? Divider.State.Dragging : hover ? Divider.State.Hover : Divider.State.Normal,
                ThemedScrollBar.CurrentTheme, DeviceDpi / 96f);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && !IsSplitterFixed && SplitterRectangle.Contains(e.Location))
            {
                dragging = true;
                grabOffset = (Across ? e.Y : e.X) - SplitterDistance;
                Capture = true;
                Invalidate(SplitterRectangle);
                return;     // the base class would start its own drag with the hatched outline
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging)
            {
                int size = Across ? Height : Width;
                int max = size - Panel2MinSize - SplitterWidth;
                int distance = Math.Max(Panel1MinSize, Math.Min((Across ? e.Y : e.X) - grabOffset, max));
                if (distance != SplitterDistance && distance >= Panel1MinSize)
                {
                    SplitterDistance = distance;
                    Update();   // repaint the panes now, so they keep up with the pointer
                }
                return;
            }
            base.OnMouseMove(e);    // sets the splitter cursor
            bool over = !IsSplitterFixed && SplitterRectangle.Contains(e.Location);
            if (over != hover)
            {
                hover = over;
                Invalidate(SplitterRectangle);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (dragging)
            {
                EndDrag();
                return;
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (dragging && !Capture) EndDrag();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover && !dragging)
            {
                hover = false;
                Invalidate(SplitterRectangle);
            }
        }

        private void EndDrag()
        {
            dragging = false;
            Capture = false;
            hover = SplitterRectangle.Contains(PointToClient(Cursor.Position));
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) ThemedScrollBar.ThemeChanged -= Invalidate;
            base.Dispose(disposing);
        }
    }
}
