using System;
using System.Drawing;
using System.Windows.Forms;

namespace Explorer
{
    // Разделитель по краю панели: тянется мышью и меняет ширину этой панели.
    // Живёт внутри самой панели (Dock = Right для левой панели, Dock = Left для правой).
    internal sealed class PanelGrip : Control
    {
        private readonly Control target;
        private readonly bool panelOnLeft;     // true: панель слева от центра (разделитель на её правом краю)
        private readonly int defaultWidth;     // ширина по двойному клику (в логических пикселях)

        private bool hover;
        private bool dragging;
        private int startMouseX;
        private int startWidth;

        public int MinWidth { get; set; } = 180;
        public Func<int> MaxWidthProvider { get; set; }
        public Func<Color> Background { get; set; }

        // Ширина изменилась (можно, например, сохранить)
        public event Action Resized;

        public PanelGrip(Control target, bool panelOnLeft, int defaultWidth)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);

            this.target = target;
            this.panelOnLeft = panelOnLeft;
            this.defaultWidth = defaultWidth;

            Width = LogicalToDeviceUnits(5);
            Dock = panelOnLeft ? DockStyle.Right : DockStyle.Left;
            Cursor = Cursors.SizeWE;
        }

        private int ClampWidth(int w)
        {
            int max = MaxWidthProvider?.Invoke() ?? int.MaxValue;
            int min = LogicalToDeviceUnits(MinWidth);
            return Math.Clamp(w, min, Math.Max(min, max));
        }

        // ---------- мышь ----------

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            dragging = true;
            startMouseX = MousePosition.X;     // экранная координата: не «дрожит», когда сам разделитель смещается
            startWidth = target.Width;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging) return;

            int dx = MousePosition.X - startMouseX;
            int w = ClampWidth(panelOnLeft ? startWidth + dx : startWidth - dx);

            if (w != target.Width)
                target.Width = w;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragging) return;

            dragging = false;
            Invalidate();
            Resized?.Invoke();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && dragging) { dragging = false; Invalidate(); }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hover = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hover = false;
            Invalidate();
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left) return;

            target.Width = ClampWidth(LogicalToDeviceUnits(defaultWidth));
            Resized?.Invoke();
        }

        // ---------- вид ----------

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            bool active = hover || dragging;

            g.Clear(Background?.Invoke() ?? p.Surface);

            if (active)
            {
                using var glow = new SolidBrush(Color.FromArgb(dragging ? 60 : 36, p.Accent));
                g.FillRectangle(glow, ClientRectangle);
            }

            // линия по границе с центральной частью окна
            int lineW = active ? Math.Max(2, LogicalToDeviceUnits(2)) : 1;
            int x = panelOnLeft ? Width - lineW : 0;
            using (var line = new SolidBrush(active ? p.Accent : p.Border))
                g.FillRectangle(line, x, 0, lineW, Height);

            // три точки посередине: «за это можно тянуть»
            int dot = Math.Max(2, LogicalToDeviceUnits(2));
            int cx = (panelOnLeft ? (Width - lineW) : (lineW + Width)) / 2 - dot / 2;
            int cy = Height / 2 - LogicalToDeviceUnits(8);
            int step = LogicalToDeviceUnits(7);

            using var db = new SolidBrush(active ? p.Accent : Color.FromArgb(160, p.TextMuted));
            for (int i = 0; i < 3; i++)
                g.FillRectangle(db, cx, cy + i * step, dot, dot);
        }
    }
}