using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Explorer
{
    // Власна шапка вікна: іконка, назва, головне меню та кнопки керування вікном.
    // Перетягування, подвійний клік і зміна розміру — нативні (через WM_NCHITTEST у формі).
    internal sealed class TitleBar : Control
    {
        private const int ButtonWidth = 46;
        private const string BrandMain = "AUREON ";
        private const string BrandSuffix = "FM";

        private readonly Icon icon;
        private MenuStrip menu;
        private int hover = -1;      // 0 — згорнути, 1 — розгорнути, 2 — закрити
        private int pressed = -1;
        private int brandRight;
        private int wordWidth1, wordWidth2;

        public TitleBar(Icon appIcon)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);

            icon = appIcon;
            Font = new Font("Segoe UI Semibold", 9.5F);
            Height = LogicalToDeviceUnits(38);
            Dock = DockStyle.Top;
            RecalcBrand();
        }

        // Вбудовує головне меню в шапку (праворуч від назви)
        public void HostMenu(MenuStrip m)
        {
            menu = m;
            Controls.Add(m);
            m.Dock = DockStyle.None;
            m.AutoSize = true;
            m.GripStyle = ToolStripGripStyle.Hidden;
            m.SizeChanged += (s, e) => PositionMenu();
            PositionMenu();
        }

        private void RecalcBrand()
        {
            var flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            wordWidth1 = TextRenderer.MeasureText(BrandMain, Font, new Size(int.MaxValue, Height), flags).Width;
            wordWidth2 = TextRenderer.MeasureText(BrandSuffix, Font, new Size(int.MaxValue, Height), flags).Width;

            int x = LogicalToDeviceUnits(12);
            if (icon != null) x += LogicalToDeviceUnits(18) + LogicalToDeviceUnits(8);
            brandRight = x + wordWidth1 + wordWidth2 + LogicalToDeviceUnits(16);
        }

        private void PositionMenu()
        {
            if (menu == null) return;
            menu.Location = new Point(brandRight, Math.Max(0, (Height - menu.Height) / 2));
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            RecalcBrand();
            PositionMenu();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            PositionMenu();
        }

        private Rectangle ButtonRect(int i)
        {
            int w = LogicalToDeviceUnits(ButtonWidth);
            return new Rectangle(Width - (3 - i) * w, 0, w, Height);
        }

        // Чи можна перетягувати вікно за цю точку (координати шапки)
        public bool IsDragArea(Point pt)
        {
            for (int i = 0; i < 3; i++)
                if (ButtonRect(i).Contains(pt)) return false;

            if (menu != null && menu.Bounds.Contains(pt)) return false;
            return true;
        }

        // Пропускаємо перевірку хіт-тесту в області перетягування до батьківської форми,
        // щоб система розпізнавала її як HTCAPTION (плавне перетягування, Snap, подвійний клік)
        protected override void WndProc(ref Message m)
        {
            const int WM_NCHITTEST = 0x0084;
            const int HTTRANSPARENT = -1;

            if (m.Msg == WM_NCHITTEST)
            {
                int x = unchecked((short)(long)m.LParam);
                int y = unchecked((short)((long)m.LParam >> 16));
                var pt = PointToClient(new Point(x, y));

                if (IsDragArea(pt))
                {
                    m.Result = (IntPtr)HTTRANSPARENT;
                    return;
                }
            }

            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Menu);

            // марка: іконка + AUREON FM
            int x = LogicalToDeviceUnits(12);
            if (icon != null)
            {
                int s = LogicalToDeviceUnits(18);
                g.DrawIcon(icon, new Rectangle(x, (Height - s) / 2, s, s));
                x += s + LogicalToDeviceUnits(8);
            }

            var flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            TextRenderer.DrawText(g, BrandMain, Font, new Rectangle(x, 0, wordWidth1, Height), p.Text, flags);
            x += wordWidth1;
            TextRenderer.DrawText(g, BrandSuffix, Font, new Rectangle(x, 0, wordWidth2, Height), p.Accent, flags);

            // кнопки керування вікном
            bool maximized = FindForm()?.WindowState == FormWindowState.Maximized;
            for (int i = 0; i < 3; i++)
            {
                var r = ButtonRect(i);
                bool isHover = hover == i;
                bool isDown = pressed == i && isHover;

                if (isHover || isDown)
                {
                    Color c = i == 2
                        ? Color.FromArgb(isDown ? 180 : 232, 17, 35)
                        : (isDown ? p.Pressed : p.Hover);
                    using var b = new SolidBrush(c);
                    g.FillRectangle(b, r);
                }

                DrawGlyph(g, i, r, (i == 2 && isHover) ? Color.White : p.Text, maximized);
            }

            using var line = new Pen(p.Border);
            g.DrawLine(line, 0, Height - 1, Width, Height - 1);
        }

        private void DrawGlyph(Graphics g, int index, Rectangle r, Color color, bool maximized)
        {
            int cx = r.X + r.Width / 2;
            int cy = r.Y + r.Height / 2;
            int s = LogicalToDeviceUnits(5);

            using var pen = new Pen(color, Math.Max(1f, LogicalToDeviceUnits(1)));

            switch (index)
            {
                case 0:   // згорнути
                    g.DrawLine(pen, cx - s, cy, cx + s, cy);
                    break;

                case 1:   // розгорнути / відновити
                    if (maximized)
                    {
                        int o = LogicalToDeviceUnits(2);
                        g.DrawRectangle(pen, cx - s, cy - s + o, 2 * s - o, 2 * s - o);
                        g.DrawLine(pen, cx - s + o, cy - s + o, cx - s + o, cy - s);
                        g.DrawLine(pen, cx - s + o, cy - s, cx + s, cy - s);
                        g.DrawLine(pen, cx + s, cy - s, cx + s, cy + s - o);
                        g.DrawLine(pen, cx + s, cy + s - o, cx + s - o, cy + s - o);
                    }
                    else
                        g.DrawRectangle(pen, cx - s, cy - s, 2 * s, 2 * s);
                    break;

                case 2:   // закрити
                    {
                        var old = g.SmoothingMode;
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        g.DrawLine(pen, cx - s, cy - s, cx + s, cy + s);
                        g.DrawLine(pen, cx - s, cy + s, cx + s, cy - s);
                        g.SmoothingMode = old;
                        break;
                    }
            }
        }

        private int HitButton(Point pt)
        {
            for (int i = 0; i < 3; i++)
                if (ButtonRect(i).Contains(pt)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = HitButton(e.Location);
            if (h != hover) { hover = h; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != -1 || pressed != -1) { hover = -1; pressed = -1; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            pressed = HitButton(e.Location);
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);

            int h = HitButton(e.Location);
            bool click = e.Button == MouseButtons.Left && h >= 0 && h == pressed;
            pressed = -1;
            hover = -1;
            Invalidate();

            if (!click) return;

            var form = FindForm();
            if (form == null) return;

            switch (h)
            {
                case 0: form.WindowState = FormWindowState.Minimized; break;
                case 1:
                    form.WindowState = form.WindowState == FormWindowState.Maximized
                        ? FormWindowState.Normal : FormWindowState.Maximized;
                    break;
                case 2: form.Close(); break;
            }
        }
    }

    // Допоміжне для вікна без системної рамки
    internal static class WinChrome
    {
        public const int WM_GETMINMAXINFO = 0x0024;
        public const int WM_NCCALCSIZE = 0x0083;
        public const int WM_NCHITTEST = 0x0084;

        public const int HTCLIENT = 1, HTCAPTION = 2;
        public const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14;
        public const int HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

        public const int WS_THICKFRAME = 0x00040000;
        public const int WS_MINIMIZEBOX = 0x00020000;
        public const int WS_MAXIMIZEBOX = 0x00010000;
        public const int WS_SYSMENU = 0x00080000;
        public const int CS_DBLCLKS = 0x0008;

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS { public int Left, Right, Top, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS margins);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        // Тінь навколо вікна без рамки та закруглені кути (Windows 11)
        public static void ApplyDwmStyle(IntPtr handle)
        {
            try
            {
                var m = new MARGINS { Left = 1, Right = 1, Top = 1, Bottom = 1 };
                DwmExtendFrameIntoClientArea(handle, ref m);

                int round = 2;   // DWMWCP_ROUND
                DwmSetWindowAttribute(handle, 33, ref round, sizeof(int));
            }
            catch { }
        }

        // Розгорнуте вікно не повинно закривати панель завдань
        public static void FixMaximizedBounds(Form f, IntPtr lParam)
        {
            try
            {
                var screen = Screen.FromHandle(f.Handle);
                var wa = screen.WorkingArea;
                var mon = screen.Bounds;

                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                mmi.ptMaxPosition.X = wa.Left - mon.Left;
                mmi.ptMaxPosition.Y = wa.Top - mon.Top;
                mmi.ptMaxSize.X = wa.Width;
                mmi.ptMaxSize.Y = wa.Height;
                Marshal.StructureToPtr(mmi, lParam, true);
            }
            catch { }
        }

        // Результат для WM_NCHITTEST: краї/кути — зміна розміру, порожня частина шапки — перетягування
        public static int HitTest(Form f, TitleBar bar, IntPtr lParam)
        {
            int x = unchecked((short)(long)lParam);
            int y = unchecked((short)((long)lParam >> 16));
            var pt = f.PointToClient(new Point(x, y));
            int g = f.LogicalToDeviceUnits(8);

            if (f.WindowState == FormWindowState.Normal)
            {
                bool l = pt.X < g, r = pt.X >= f.ClientSize.Width - g;
                bool t = pt.Y < g, b = pt.Y >= f.ClientSize.Height - g;

                if (t && l) return HTTOPLEFT;
                if (t && r) return HTTOPRIGHT;
                if (b && l) return HTBOTTOMLEFT;
                if (b && r) return HTBOTTOMRIGHT;
                if (l) return HTLEFT;
                if (r) return HTRIGHT;
                if (t) return HTTOP;
                if (b) return HTBOTTOM;
            }

            if (bar != null && bar.Visible)
            {
                var local = bar.PointToClient(new Point(x, y));
                if (bar.ClientRectangle.Contains(local) && bar.IsDragArea(local))
                    return HTCAPTION;
            }

            return 0;
        }
    }
}