using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace VoiceBridge
{
    internal static class Ice
    {
        internal static readonly Color Ink = Color.FromArgb(25, 62, 92);
        internal static readonly Color Muted = Color.FromArgb(66, 100, 126);
        internal static readonly Color Card = Color.FromArgb(222, 238, 249);
        internal static readonly Color Field = Color.FromArgb(243, 249, 254);
        internal static readonly Color Snow = Color.FromArgb(243, 249, 255);

        internal static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = Math.Min(Math.Min(r.Width, r.Height), radius * 2);
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        internal static LinearGradientBrush CardFill(RectangleF bounds)
        {
            var fill = new LinearGradientBrush(bounds, Color.White, Card, 90f);
            fill.InterpolationColors = new ColorBlend { Positions = new[] { 0f, .25f, 1f },
                Colors = new[] { Color.FromArgb(244, 250, 255), Card, Card } };
            return fill;
        }

        internal static void PaintCardBehind(Control face, Graphics graphics)
        {
            int offset = 0;
            Control parent = face;
            while (parent != null && !(parent is IceCard)) { offset += parent.Top; parent = parent.Parent; }
            if (parent == null) return;
            using (var fill = CardFill(new RectangleF(0, 1 - offset, 2, Math.Max(2, parent.Height - 4))))
                graphics.FillRectangle(fill, face.ClientRectangle);
        }
    }

    internal sealed class IceCanvas : Panel
    {
        Bitmap backdrop;
        internal IceCanvas() { DoubleBuffered = true; }

        protected override void OnSizeChanged(EventArgs e)
        {
            if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
            base.OnSizeChanged(e);
            Invalidate(true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (ClientSize.Width < 2 || ClientSize.Height < 2) return;
            if (backdrop == null)
            {
                backdrop = new Bitmap(ClientSize.Width, ClientSize.Height);
                using (var g = Graphics.FromImage(backdrop))
                {
                    var bounds = ClientRectangle;
                    using (var depth = new LinearGradientBrush(bounds, Color.FromArgb(58, 100, 138), Color.FromArgb(18, 53, 84), 64f))
                        g.FillRectangle(depth, bounds);
                    using (var edges = new LinearGradientBrush(bounds, Color.Transparent, Color.Transparent, 0f))
                    {
                        edges.InterpolationColors = new ColorBlend {
                            Positions = new[] { 0f, .012f, .045f, .18f, .76f, .95f, 1f },
                            Colors = new[] { Color.FromArgb(175, 213, 238, 255), Color.FromArgb(112, 157, 209, 241),
                                Color.FromArgb(45, 138, 191, 230), Color.Transparent, Color.Transparent,
                                Color.FromArgb(44, 123, 173, 216), Color.FromArgb(122, 172, 209, 238) }
                        };
                        g.FillRectangle(edges, bounds);
                    }
                    using (var edges = new LinearGradientBrush(bounds, Color.Transparent, Color.Transparent, 90f))
                    {
                        edges.InterpolationColors = new ColorBlend {
                            Positions = new[] { 0f, .014f, .14f, .85f, .985f, 1f },
                            Colors = new[] { Color.FromArgb(118, 194, 225, 249), Color.FromArgb(38, 151, 196, 228),
                                Color.Transparent, Color.Transparent, Color.FromArgb(22, 131, 177, 217), Color.FromArgb(110, 180, 220, 250) }
                        };
                        g.FillRectangle(edges, bounds);
                    }
                }
            }
            e.Graphics.DrawImageUnscaled(backdrop, 0, 0);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && backdrop != null) backdrop.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class IceCard : Panel
    {
        internal IceCard() { BackColor = Color.Transparent; DoubleBuffered = true; }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            if (Width < 6 || Height < 6) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float scale = g.DpiX / 96f;
            var bounds = new RectangleF(1, 1, Width - 3, Height - 4);
            using (var shadow = Ice.Round(new RectangleF(bounds.X + 1, bounds.Y + 2, bounds.Width, bounds.Height), 23 * scale))
            using (var shadowBrush = new SolidBrush(Color.FromArgb(50, 8, 32, 57))) g.FillPath(shadowBrush, shadow);
            using (var surface = Ice.Round(bounds, 23 * scale))
            using (var fill = Ice.CardFill(bounds))
            using (var rim = new Pen(Color.FromArgb(229, 249, 255, 255), 1.2f * scale))
            {
                g.FillPath(fill, surface);
                g.DrawPath(rim, surface);
            }
        }
    }

    internal sealed class IceButton : Button
    {
        internal bool Primary;
        internal bool? Expanded;
        bool hover, pressed;
        internal IceButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Ice.Card;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            Cursor = Cursors.Hand;
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hover = pressed = false; base.OnMouseLeave(e); Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { pressed = e.Button == MouseButtons.Left; base.OnMouseDown(e); Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; base.OnMouseUp(e); Invalidate(); }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space) pressed = true; base.OnKeyDown(e); Invalidate(); }
        protected override void OnKeyUp(KeyEventArgs e) { pressed = false; base.OnKeyUp(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { pressed = false; base.OnLostFocus(e); Invalidate(); }
        protected override void OnPaintBackground(PaintEventArgs e) { Ice.PaintCardBehind(this, e.Graphics); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SetClip(ClientRectangle, CombineMode.Intersect);
            Ice.PaintCardBehind(this, g);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int inset = pressed && Enabled ? 3 : 1;
            var r = new RectangleF(inset, inset, Width - 2 * inset - 1, Height - 2 * inset - 1);
            Color top = !Enabled ? Ice.Card : Primary ? (hover ? Color.FromArgb(62, 116, 155) : Color.FromArgb(52, 98, 136)) : Color.White;
            Color bottom = !Enabled ? Ice.Card : Primary ? Ice.Ink : hover ? Color.FromArgb(199, 225, 244) : Color.FromArgb(222, 236, 247);
            using (var p = Ice.Round(r, r.Height / 2))
            using (var fill = new LinearGradientBrush(r, top, bottom, 90f))
            using (var outline = new Pen(Primary && Enabled ? Color.FromArgb(175, 213, 241) : Color.FromArgb(150, 180, 203)))
            {
                g.FillPath(fill, p);
                g.DrawPath(outline, p);
            }
            if (Focused && ShowFocusCues)
            {
                r.Inflate(-3, -3);
                using (var p = Ice.Round(r, r.Height / 2))
                using (var pen = new Pen(Primary ? Ice.Snow : Ice.Muted) { DashStyle = DashStyle.Dot }) g.DrawPath(pen, p);
            }
            var textArea = Rectangle.Round(r);
            Color ink = !Enabled ? Color.FromArgb(97, 118, 135) : Primary ? Ice.Snow : Ice.Ink;
            if (Expanded.HasValue)
            {
                float scale = g.DpiX / 96f;
                textArea.Width -= (int)(12 * scale);
                float x = r.Right - 17 * scale, y = r.Top + r.Height / 2, step = Expanded.Value ? -2 : 2;
                using (var line = new Pen(ink, 1.3f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawLines(line, new[] { new PointF(x - 3 * scale, y - step / 2), new PointF(x, y + step / 2), new PointF(x + 3 * scale, y - step / 2) });
            }
            TextRenderer.DrawText(g, Text, Font, textArea, ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    // Keep the native selection, keyboard handling and UIA expand/collapse
    // provider. Only the closed face and individual list items are painted.
    internal sealed class IceSelector : ComboBox
    {
        internal string EmptyLabel;

        internal IceSelector()
        {
            DropDownStyle = ComboBoxStyle.DropDownList;
            FlatStyle = FlatStyle.Flat;
            DrawMode = DrawMode.OwnerDrawFixed;
            ItemHeight = 26;
            Font = new Font("Segoe UI", 10);
            BackColor = Ice.Field;
            ForeColor = Ice.Ink;
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= Items.Count) return;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            using (var surface = new SolidBrush(selected ? Ice.Ink : Ice.Field)) e.Graphics.FillRectangle(surface, e.Bounds);
            var box = e.Bounds;
            box.X += 7;
            box.Width -= 11;
            TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, box, selected ? Ice.Snow : Ice.Ink,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x000F && IsHandleCreated)
            {
                using (var g = CreateGraphics()) PaintSelection(g);
            }
            else if ((m.Msg == 0x0317 || m.Msg == 0x0318) && m.WParam != IntPtr.Zero)
            {
                using (var g = Graphics.FromHdc(m.WParam)) PaintSelection(g);
            }
        }

        void PaintSelection(Graphics g)
        {
            if (Width < 16 || Height < 8) return;
            float scale = g.DpiX / 96f;
            // WM_PRINT may supply the parent's composite DC. Bound all drawing
            // to this combo's own face, including the four outer corners.
            g.SetClip(ClientRectangle, CombineMode.Intersect);
            Ice.PaintCardBehind(this, g);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var area = new RectangleF(1, 1, Width - 3, Height - 3);
            using (var outline = Ice.Round(area, area.Height / 2))
            using (var surface = new SolidBrush(Enabled ? Ice.Field : Ice.Card))
            using (var rim = new Pen(Focused && ShowFocusCues ? Ice.Ink : Color.FromArgb(151, 180, 202), scale))
            {
                g.FillPath(surface, outline);
                g.DrawPath(rim, outline);
            }
            string text = SelectedIndex >= 0 ? GetItemText(SelectedItem) : EmptyLabel;
            var textArea = new Rectangle((int)(10 * scale), 0, Width - (int)(35 * scale), Height);
            TextRenderer.DrawText(g, text ?? "", Font, textArea, Enabled ? Ice.Ink : Ice.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            float x = Width - 15 * scale, y = Height / 2f;
            using (var pen = new Pen(Ice.Muted, 1.4f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLines(pen, new[] { new PointF(x - 3 * scale, y - scale), new PointF(x, y + 2 * scale), new PointF(x + 3 * scale, y - scale) });
        }
    }

    internal enum LinkGlyph { Sound, Wifi, Bluetooth, NearLink }

    internal sealed class TransportIcon : Control
    {
        readonly LinkGlyph glyph;
        internal TransportIcon(LinkGlyph glyph)
        {
            this.glyph = glyph;
            SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Color.Transparent;
            AccessibleRole = AccessibleRole.None;
            TabStop = false;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(Width / 40f, Height / 40f);
            bool dark = glyph == LinkGlyph.Sound;
            using (var outline = Ice.Round(new RectangleF(1, 1, 38, 38), dark ? 13 : 12))
            using (var surface = new SolidBrush(dark ? Color.FromArgb(38, 229, 247, 255) : Color.FromArgb(199, 222, 240)))
            using (var rim = new Pen(dark ? Color.FromArgb(148, 221, 245, 255) : Color.FromArgb(183, 211, 233), 1))
            { g.FillPath(surface, outline); g.DrawPath(rim, outline); }
            using (var p = new Pen(dark ? Ice.Snow : Ice.Ink, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                switch (glyph)
                {
                    case LinkGlyph.Sound:
                        g.DrawLine(p, 10, 17, 10, 23); g.DrawLine(p, 15, 12, 15, 28); g.DrawLine(p, 20, 8, 20, 32);
                        g.DrawLine(p, 25, 14, 25, 26); g.DrawLine(p, 30, 17, 30, 23); break;
                    case LinkGlyph.Wifi:
                        g.DrawArc(p, 4, 12, 32, 31, 225, 90); g.DrawArc(p, 9, 18, 22, 20, 225, 90);
                        g.DrawArc(p, 14, 23, 12, 11, 225, 90); g.DrawLine(p, 20, 28, 20, 28.4f); break;
                    case LinkGlyph.Bluetooth:
                        g.DrawLines(p, new[] {new Point(13, 14),new Point(26, 25),new Point(19, 31),new Point(19, 9),new Point(26, 15),new Point(13, 26)}); break;
                    case LinkGlyph.NearLink:
                        g.DrawLines(p, new[] {new Point(22, 9),new Point(12, 22),new Point(19, 22),new Point(17, 31),new Point(28, 17),new Point(21, 17),new Point(22, 9)}); break;
                }
            }
        }
    }
}
