using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Explorer
{
    // Вкладки у стилі теми: власне малювання, кнопка «×», закриття середньою кнопкою миші,
    // кольорова смужка у вкладки активної панелі
    internal sealed class ThemedTabControl : TabControl
    {
        private int hover = -1;
        private bool hoverClose;

        // Чи належить цей TabControl активній панелі (визначає колір смужки)
        public Func<bool> IsActivePanel { get; set; }

        // Користувач натиснув «×» або середню кнопку на вкладці
        public event Action<int> CloseRequested;

        public ThemedTabControl()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            DrawMode = TabDrawMode.OwnerDrawFixed;
            SizeMode = TabSizeMode.Fixed;
            ItemSize = new Size(132, 28);
            Multiline = true;   // без вбудованих стрілок прокрутки (вони не підтримують тему)
        }

        private static Rectangle CloseRect(Rectangle tab) =>
            new Rectangle(tab.Right - 24, tab.Y + (tab.Height - 18) / 2 + 1, 18, 18);

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Surface);

            int bottom = 0;
            for (int i = 0; i < TabCount; i++)
            {
                DrawTab(g, i);
                bottom = Math.Max(bottom, GetTabRect(i).Bottom);
            }

            using var pen = new Pen(p.Border);
            g.DrawLine(pen, 0, bottom, Width, bottom);

            base.OnPaint(e);
        }

        private void DrawTab(Graphics g, int i)
        {
            var p = AppTheme.Current;
            var r = GetTabRect(i);
            bool selected = i == SelectedIndex;
            bool hot = i == hover;

            using (var back = new SolidBrush(selected ? p.Content : hot ? p.Hover : p.TabInactive))
                g.FillRectangle(back, r);

            if (selected)
            {
                bool panelActive = IsActivePanel?.Invoke() == true;
                using var accent = new SolidBrush(panelActive ? p.Accent : p.Border);
                g.FillRectangle(accent, r.X, r.Y, r.Width, 2);
            }

            var textRect = new Rectangle(r.X + 10, r.Y + 2, r.Width - 10 - 26, r.Height - 2);
            TextRenderer.DrawText(g, TabPages[i].Text, Font, textRect,
                selected ? p.Text : p.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            if (selected || hot)
            {
                var cr = CloseRect(r);
                bool overClose = hot && hoverClose;

                if (overClose)
                {
                    using var hb = new SolidBrush(p.Pressed);
                    g.FillRectangle(hb, cr);
                }

                var old = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using var pen = new Pen(overClose ? p.Text : p.TextMuted, 1.4f);
                float cx = cr.X + cr.Width / 2f, cy = cr.Y + cr.Height / 2f;
                g.DrawLine(pen, cx - 4, cy - 4, cx + 4, cy + 4);
                g.DrawLine(pen, cx - 4, cy + 4, cx + 4, cy - 4);
                g.SmoothingMode = old;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            int idx = -1;
            bool close = false;
            for (int i = 0; i < TabCount; i++)
            {
                var r = GetTabRect(i);
                if (r.Contains(e.Location))
                {
                    idx = i;
                    close = CloseRect(r).Contains(e.Location);
                    break;
                }
            }

            if (idx != hover || close != hoverClose)
            {
                hover = idx;
                hoverClose = close;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != -1)
            {
                hover = -1;
                hoverClose = false;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (hover >= 0 &&
                ((e.Button == MouseButtons.Left && hoverClose) || e.Button == MouseButtons.Middle))
            {
                int idx = hover;
                BeginInvoke(new Action(() => CloseRequested?.Invoke(idx)));
                return;   // вкладку, що закривається, не вибираємо
            }

            base.OnMouseDown(e);
        }

        protected override void OnSelectedIndexChanged(EventArgs e)
        {
            base.OnSelectedIndexChanged(e);
            Invalidate();
        }
    }
}