using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Explorer
{
    // Дерево папок у стилі теми: розділи-заголовки, плашки зі скругленням, значки, власний шеврон
    internal sealed class ThemedTreeView : TreeView
    {
        private const int TVS_NOHSCROLL = 0x8000;
        private const int TVM_SETEXTENDEDSTYLE = 0x112C;
        private const int TVS_EX_DOUBLEBUFFER = 0x0004;
        private const int WM_LBUTTONDBLCLK = 0x0203;

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private TreeNode hot;
        private Font headerFont;
        private Font glyphFont;

        // Чи є в дереві рядки-розділи (вкладеність рахується від них)
        public bool HasHeaders { get; set; } = true;

        // (всього, вільно) для диска за його коренем — для смужки під назвою; null — не показувати
        public Func<string, (long Total, long Free)?> DriveSpace { get; set; }

        public ThemedTreeView()
        {
            DrawMode = TreeViewDrawMode.OwnerDrawAll;
            ShowLines = false;
            ShowRootLines = false;
            ShowPlusMinus = false;       // шеврон малюємо самі
            FullRowSelect = true;
            HideSelection = false;
            BorderStyle = BorderStyle.None;
            Font = new Font("Segoe UI", 9.5F);
            Indent = LogicalToDeviceUnits(16);
            ItemHeight = LogicalToDeviceUnits(30);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= TVS_NOHSCROLL;   // горизонтальної прокрутки немає: текст обрізається трикрапкою
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SendMessage(Handle, TVM_SETEXTENDEDSTYLE, (IntPtr)TVS_EX_DOUBLEBUFFER, (IntPtr)TVS_EX_DOUBLEBUFFER);
        }

        // ---------- геометрія ----------

        private int Pad => LogicalToDeviceUnits(6);
        private int IndentPx => LogicalToDeviceUnits(16);

        private int VisualLevel(TreeNode n) => HasHeaders ? Math.Max(0, n.Level - 1) : n.Level;

        private Rectangle RowRect(TreeNode n) => new Rectangle(0, n.Bounds.Y, ClientSize.Width, ItemHeight);

        private Rectangle PillRect(TreeNode n)
        {
            var r = RowRect(n);
            return new Rectangle(Pad, r.Y + 2, Math.Max(0, ClientSize.Width - Pad * 2), r.Height - 4);
        }

        private int ChevronX(TreeNode n) => PillRect(n).X + LogicalToDeviceUnits(8) + VisualLevel(n) * IndentPx;

        private Rectangle ChevronHit(TreeNode n)
        {
            var r = RowRect(n);
            return new Rectangle(ChevronX(n) - LogicalToDeviceUnits(4), r.Y, LogicalToDeviceUnits(22), r.Height);
        }

        // Вузол за Y-координатою (не залежить від того, як TreeView розпізнає «порожню» частину рядка)
        private TreeNode HitRow(int y)
        {
            for (var n = TopNode; n != null; n = n.NextVisibleNode)
            {
                int top = n.Bounds.Y;
                if (y >= top && y < top + ItemHeight) return n;
                if (top > y) break;
            }
            return null;
        }

        // ---------- малювання ----------

        protected override void OnDrawNode(DrawTreeNodeEventArgs e)
        {
            var node = e.Node;
            if (node == null || node.Bounds.IsEmpty) return;

            var p = AppTheme.Current;
            var g = e.Graphics;
            var row = RowRect(node);

            using (var bg = new SolidBrush(BackColor))
                g.FillRectangle(bg, row);

            bool isHot = ReferenceEquals(node, hot);

            if (node.Name == "hdr")
            {
                DrawHeader(g, node, row, p, isHot);
                return;
            }

            var pill = PillRect(node);
            bool selected = (e.State & TreeNodeStates.Selected) != 0;
            bool focused = Focused;

            // плашка: виділення / наведення
            Color fill = BackColor;
            if (selected)
                fill = focused
                    ? Palette.Mix(BackColor, p.Accent, p.IsDark ? 0.28 : 0.20)
                    : Palette.Mix(BackColor, p.TextMuted, 0.18);
            else if (isHot)
                fill = Palette.Mix(BackColor, p.Accent, 0.09);

            var oldMode = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            if (fill != BackColor)
            {
                using var path = RoundRect(pill, LogicalToDeviceUnits(6));
                using var b = new SolidBrush(fill);
                g.FillPath(b, path);
            }

            if (selected && focused)
            {
                int bh = LogicalToDeviceUnits(16);
                using var ab = new SolidBrush(p.Accent);
                g.FillRectangle(ab, pill.X + 1, row.Y + (row.Height - bh) / 2, LogicalToDeviceUnits(3), bh);
            }

            // шеврон (лише якщо є що розкривати)
            int cx = ChevronX(node);
            if (node.Nodes.Count > 0)
                DrawChevron(g, cx + LogicalToDeviceUnits(5), row.Y + row.Height / 2, node.IsExpanded,
                    (selected || isHot) ? p.Text : p.TextMuted);

            g.SmoothingMode = oldMode;

            // значок
            var il = ImageList;
            var isz = il?.ImageSize ?? new Size(16, 16);
            bool isDrive = node.Name == "drive";
            int ix = cx + LogicalToDeviceUnits(16);
            int iy = row.Y + (row.Height - isz.Height) / 2 - (isDrive ? LogicalToDeviceUnits(2) : 0);

            if (node.Name == "fav" || node.Name == "conn")
            {
                bool conn = node.Name == "conn";
                DrawGlyph(g, conn ? "\uE774" : "\uE735", conn ? "⌁" : "★",
                    new Rectangle(ix, iy, isz.Width, isz.Height), p.Accent);
            }


            else if (il != null && !string.IsNullOrEmpty(node.ImageKey))
            {
                int idx = il.Images.IndexOfKey(node.ImageKey);
                if (idx >= 0) il.Draw(g, ix, iy, idx);
            }

            // текст
            int tx = ix + isz.Width + LogicalToDeviceUnits(8);
            var textRect = new Rectangle(tx, row.Y - (isDrive ? LogicalToDeviceUnits(3) : 0),
                Math.Max(0, pill.Right - LogicalToDeviceUnits(8) - tx), row.Height);

            TextRenderer.DrawText(g, node.Text, Font, textRect, p.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

            // смужка зайнятого місця під назвою диска
            if (isDrive && node.Tag is string root && DriveSpace?.Invoke(root) is { } sp && sp.Total > 0)
            {
                double used = Math.Clamp(1.0 - (double)sp.Free / sp.Total, 0, 1);
                int bx = tx;
                int bw = Math.Max(0, pill.Right - LogicalToDeviceUnits(10) - tx);
                int by = pill.Bottom - LogicalToDeviceUnits(7);
                int bth = LogicalToDeviceUnits(3);

                using (var track = new SolidBrush(p.Border))
                    g.FillRectangle(track, bx, by, bw, bth);
                using (var fillB = new SolidBrush(used > 0.9 ? Color.FromArgb(220, 80, 70) : p.Accent))
                    g.FillRectangle(fillB, bx, by, (int)(bw * used), bth);
            }
        }

        private void DrawHeader(Graphics g, TreeNode node, Rectangle row, Palette p, bool isHot)
        {
            headerFont ??= new Font(Font.FontFamily, 8F, FontStyle.Bold);

            int x = Pad + LogicalToDeviceUnits(8);
            int textTop = row.Y + row.Height / 2 - LogicalToDeviceUnits(6);   // текст у нижній половині рядка: відступ між розділами
            int cy = textTop + (row.Height / 2 + LogicalToDeviceUnits(6)) / 2;

            var oldMode = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            DrawChevron(g, x + LogicalToDeviceUnits(5), cy, node.IsExpanded, isHot ? p.Text : p.TextMuted, small: true);
            g.SmoothingMode = oldMode;

            var textRect = new Rectangle(x + LogicalToDeviceUnits(16), textTop,
                Math.Max(0, ClientSize.Width - x - LogicalToDeviceUnits(16)), row.Height / 2 + LogicalToDeviceUnits(6));
            TextRenderer.DrawText(g, node.Text, headerFont, textRect, isHot ? p.Text : p.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }

        private void DrawChevron(Graphics g, int cx, int cy, bool expanded, Color color, bool small = false)
        {
            int s = LogicalToDeviceUnits(small ? 3 : 4);
            using var pen = new Pen(color, Math.Max(1.2f, LogicalToDeviceUnits(1) * 1.4f))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            if (expanded)
                g.DrawLines(pen, new[] { new Point(cx - s, cy - s / 2), new Point(cx, cy + s / 2), new Point(cx + s, cy - s / 2) });
            else
                g.DrawLines(pen, new[] { new Point(cx - s / 2, cy - s), new Point(cx + s / 2, cy), new Point(cx - s / 2, cy + s) });
        }

        private void DrawGlyph(Graphics g, string glyph, string fallback, Rectangle r, Color color)
        {
            string font = ToolbarIcons.GetFontName();
            glyphFont ??= new Font(font ?? "Segoe UI Symbol", 10.5F, FontStyle.Regular, GraphicsUnit.Point);

            TextRenderer.DrawText(g, font != null ? glyph : fallback, glyphFont, r, color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }

        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        // ---------- миша ----------

        protected override void OnBeforeSelect(TreeViewCancelEventArgs e)
        {
            if (e.Node?.Name == "hdr") e.Cancel = true;   // заголовки розділів не вибираються
            base.OnBeforeSelect(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            var n = HitRow(e.Y);
            if (n == hot) return;

            InvalidateRow(hot);
            hot = n;
            InvalidateRow(hot);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            InvalidateRow(hot);
            hot = null;
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            InvalidateRow(SelectedNode);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            InvalidateRow(SelectedNode);
        }

        private void InvalidateRow(TreeNode n)
        {
            if (n == null || n.Bounds.IsEmpty) return;
            Invalidate(RowRect(n));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                var n = HitRow(e.Y);
                if (n != null)
                {
                    bool onChevron = n.Nodes.Count > 0 && ChevronHit(n).Contains(e.Location);
                    if (n.Name == "hdr" || onChevron)
                    {
                        n.Toggle();
                        return;   // виділення не змінюємо
                    }
                }
            }
            base.OnMouseDown(e);
        }

        // Подвійний клік по заголовку/шеврону не повинен розкривати вузол ще раз
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_LBUTTONDBLCLK)
            {
                int y = unchecked((short)((long)m.LParam >> 16));
                int x = unchecked((short)(long)m.LParam);
                var n = HitRow(y);

                if (n != null && (n.Name == "hdr" || (n.Nodes.Count > 0 && ChevronHit(n).Contains(x, y))))
                {
                    m.Result = IntPtr.Zero;
                    return;
                }
            }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                headerFont?.Dispose();
                glyphFont?.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // Шапка дерева: заголовок та кнопки «згорнути все / оновити / закрити»
    internal sealed class TreeHeader : Control
    {
        private static readonly string[] Glyphs = { "\uE70E", "\uE72C", "\uE711" };
        private static readonly string[] Fallback = { "▲", "⟳", "✕" };
        private static readonly string[] Tips = { "Згорнути все", "Оновити дерево", "Закрити дерево" };

        private readonly ToolTip tip = new();
        private Font iconFont;
        private Font titleFont;
        private int hover = -1;

        public event Action CollapseAllClicked;
        public event Action RefreshClicked;
        public event Action CloseClicked;

        public TreeHeader()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);

            Height = LogicalToDeviceUnits(38);
            Font = new Font("Segoe UI", 9F);
            Cursor = Cursors.Default;
        }

        private Rectangle Btn(int i)
        {
            int s = LogicalToDeviceUnits(26);
            int gap = LogicalToDeviceUnits(2);
            int right = Width - LogicalToDeviceUnits(8);
            return new Rectangle(right - (3 - i) * s - (2 - i) * gap, (Height - s) / 2, s, s);
        }

        private int HitTest(Point pt)
        {
            for (int i = 0; i < 3; i++)
                if (Btn(i).Contains(pt)) return i;
            return -1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Surface);

            titleFont ??= new Font("Segoe UI", 8.5F, FontStyle.Bold);
            TextRenderer.DrawText(g, "ПАПКИ", titleFont,
                new Rectangle(LogicalToDeviceUnits(14), 0, Width / 2, Height), p.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            string fontName = ToolbarIcons.GetFontName();
            iconFont ??= new Font(fontName ?? "Segoe UI Symbol", 10F, FontStyle.Regular, GraphicsUnit.Point);

            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            for (int i = 0; i < 3; i++)
            {
                var r = Btn(i);

                if (i == hover)
                {
                    using var path = new GraphicsPath();
                    int d = LogicalToDeviceUnits(10);
                    path.AddArc(r.X, r.Y, d, d, 180, 90);
                    path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                    path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                    path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                    path.CloseFigure();
                    using var b = new SolidBrush(p.Hover);
                    g.FillPath(b, path);
                }

                TextRenderer.DrawText(g, fontName != null ? Glyphs[i] : Fallback[i], iconFont, r,
                    i == hover ? p.Text : p.TextMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }

            g.SmoothingMode = old;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = HitTest(e.Location);
            if (h == hover) return;

            hover = h;
            Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();

            if (h >= 0) tip.Show(Tips[h], this, Btn(h).Left, Height + 2, 3000);
            else tip.Hide(this);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != -1) { hover = -1; Invalidate(); }
            tip.Hide(this);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            switch (HitTest(e.Location))
            {
                case 0: CollapseAllClicked?.Invoke(); break;
                case 1: RefreshClicked?.Invoke(); break;
                case 2: CloseClicked?.Invoke(); break;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                tip.Dispose();
                iconFont?.Dispose();
                titleFont?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}