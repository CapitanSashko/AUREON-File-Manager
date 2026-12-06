using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Explorer
{
    // Замінник MessageBox у стилі теми: ті самі виклики, Dialogs.Show(...)
    internal static class Dialogs
    {
        public static DialogResult Show(string text) =>
            Show(null, text, "", MessageBoxButtons.OK, MessageBoxIcon.None);

        public static DialogResult Show(string text, string caption) =>
            Show(null, text, caption, MessageBoxButtons.OK, MessageBoxIcon.None);

        public static DialogResult Show(string text, string caption, MessageBoxButtons buttons) =>
            Show(null, text, caption, buttons, MessageBoxIcon.None);

        public static DialogResult Show(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon) =>
            Show(null, text, caption, buttons, icon);

        public static DialogResult Show(IWin32Window owner, string text) =>
            Show(owner, text, "", MessageBoxButtons.OK, MessageBoxIcon.None);

        public static DialogResult Show(IWin32Window owner, string text, string caption) =>
            Show(owner, text, caption, MessageBoxButtons.OK, MessageBoxIcon.None);

        public static DialogResult Show(IWin32Window owner, string text, string caption, MessageBoxButtons buttons) =>
            Show(owner, text, caption, buttons, MessageBoxIcon.None);

        public static DialogResult Show(IWin32Window owner, string text, string caption,
                                        MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            using var dlg = new AureonMessageBox(text, caption, buttons, icon);
            owner ??= Form.ActiveForm;

            var r = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
            return r == DialogResult.None ? DialogResult.Cancel : r;
        }
    }

    internal sealed class AureonMessageBox : Form
    {
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int v, int size);

        private const int TitleH = 40;
        private const int Pad = 22;

        private readonly string caption;
        private readonly string message;
        private readonly MessageBoxIcon icon;
        private readonly Rectangle textRect;
        private readonly Rectangle iconRect;
        private readonly Button primary;

        public AureonMessageBox(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            message = text ?? "";
            this.caption = string.IsNullOrWhiteSpace(caption) ? "AUREON FM" : caption;
            this.icon = icon;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            KeyPreview = true;
            DoubleBuffered = true;
            Font = new Font("Segoe UI", 9.5F);

            bool hasIcon = icon != MessageBoxIcon.None;
            int iconBox = hasIcon ? LogicalToDeviceUnits(36) : 0;
            int gap = hasIcon ? LogicalToDeviceUnits(16) : 0;
            int pad = LogicalToDeviceUnits(Pad);
            int maxText = LogicalToDeviceUnits(460);

            var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            var sz = TextRenderer.MeasureText(message, Font, new Size(maxText, int.MaxValue), flags);

            int textW = Math.Max(LogicalToDeviceUnits(220), sz.Width);
            int contentH = Math.Max(sz.Height, iconBox);
            int titleH = LogicalToDeviceUnits(TitleH);
            int btnAreaH = LogicalToDeviceUnits(64);

            int width = Math.Max(LogicalToDeviceUnits(400), pad * 2 + iconBox + gap + textW);
            ClientSize = new Size(width, titleH + LogicalToDeviceUnits(18) + contentH + LogicalToDeviceUnits(8) + btnAreaH);

            iconRect = new Rectangle(pad, titleH + LogicalToDeviceUnits(18), iconBox, iconBox);
            textRect = new Rectangle(pad + iconBox + gap, titleH + LogicalToDeviceUnits(18), textW, sz.Height);

            // ----- кнопки -----
            var defs = ButtonsFor(buttons);
            int bw = LogicalToDeviceUnits(100), bh = LogicalToDeviceUnits(32), bgap = LogicalToDeviceUnits(8);
            int x = ClientSize.Width - pad;
            int y = ClientSize.Height - btnAreaH + (btnAreaH - bh) / 2 - LogicalToDeviceUnits(2);

            Button cancelBtn = null;
            for (int i = defs.Length - 1; i >= 0; i--)
            {
                var (label, result) = defs[i];
                x -= bw;

                var b = new Button { Text = label, Left = x, Top = y, Width = bw, Height = bh, DialogResult = result };
                Controls.Add(b);
                x -= bgap;

                if (i == 0) primary = b;
                if (result == DialogResult.Cancel || result == DialogResult.No) cancelBtn ??= b;
            }

            AcceptButton = primary;
            CancelButton = cancelBtn ?? (defs.Length == 1 ? primary : null);

            ThemeManager.Apply(this);
            StylePrimary();
            BackColor = Palette.Mix(AppTheme.Current.Border, AppTheme.Current.Accent, AppTheme.Current.IsDark ? 0.45 : 0.25);
        }

        private static (string Label, DialogResult Result)[] ButtonsFor(MessageBoxButtons b) => b switch
        {
            MessageBoxButtons.OKCancel => new[] { ("ОК", DialogResult.OK), ("Скасувати", DialogResult.Cancel) },
            MessageBoxButtons.YesNo => new[] { ("Так", DialogResult.Yes), ("Ні", DialogResult.No) },
            MessageBoxButtons.YesNoCancel => new[] { ("Так", DialogResult.Yes), ("Ні", DialogResult.No), ("Скасувати", DialogResult.Cancel) },
            MessageBoxButtons.RetryCancel => new[] { ("Повторити", DialogResult.Retry), ("Скасувати", DialogResult.Cancel) },
            MessageBoxButtons.AbortRetryIgnore => new[] { ("Перервати", DialogResult.Abort), ("Повторити", DialogResult.Retry), ("Пропустити", DialogResult.Ignore) },
            _ => new[] { ("ОК", DialogResult.OK) }
        };

        // Головна кнопка — кольору акценту
        private void StylePrimary()
        {
            if (primary == null) return;
            var p = AppTheme.Current;

            double luma = 0.299 * p.Accent.R + 0.587 * p.Accent.G + 0.114 * p.Accent.B;
            primary.BackColor = p.Accent;
            primary.ForeColor = luma > 150 ? Color.Black : Color.White;
            primary.FlatAppearance.BorderColor = p.Accent;
            primary.FlatAppearance.MouseOverBackColor = Palette.Mix(p.Accent, Color.White, 0.18);
            primary.FlatAppearance.MouseDownBackColor = Palette.Mix(p.Accent, Color.Black, 0.18);
        }

        // Тінь і закруглені кути
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ClassStyle |= 0x20000;   // CS_DROPSHADOW
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int round = 2;   // DWMWCP_ROUND
                DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
            }
            catch { }
        }

        // Перетягування за заголовок
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && e.Y < LogicalToDeviceUnits(TitleH))
            {
                ReleaseCapture();
                SendMessage(Handle, 0x00A1, (IntPtr)2, IntPtr.Zero);   // WM_NCLBUTTONDOWN, HTCAPTION
            }
        }

        private (string Glyph, Color Color) IconStyle()
        {
            var p = AppTheme.Current;
            return icon switch
            {
                MessageBoxIcon.Error => ("✕", Color.FromArgb(255, 90, 90)),
                MessageBoxIcon.Warning => ("!", Color.FromArgb(255, 190, 60)),
                MessageBoxIcon.Question => ("?", p.Accent),
                _ => ("i", p.Accent)
            };
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Window);

            int titleH = LogicalToDeviceUnits(TitleH);
            using (var tb = new SolidBrush(p.Menu))
                g.FillRectangle(tb, 1, 1, Width - 2, titleH - 1);
            using (var line = new Pen(p.Border))
                g.DrawLine(line, 1, titleH, Width - 2, titleH);

            // заголовок: акцентна крапка + текст
            int dot = LogicalToDeviceUnits(8);
            using (var ab = new SolidBrush(p.Accent))
            {
                var old = g.SmoothingMode;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.FillEllipse(ab, LogicalToDeviceUnits(Pad), (titleH - dot) / 2, dot, dot);
                g.SmoothingMode = old;
            }
            using (var bold = new Font(Font, FontStyle.Bold))
                TextRenderer.DrawText(g, caption, bold,
                    new Rectangle(LogicalToDeviceUnits(Pad) + dot + LogicalToDeviceUnits(10), 0, Width - 60, titleH), p.Text,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            // значок типу повідомлення
            if (icon != MessageBoxIcon.None)
            {
                var (glyph, color) = IconStyle();
                var old = g.SmoothingMode;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

                using (var fill = new SolidBrush(Palette.Mix(p.Window, color, 0.18)))
                    g.FillEllipse(fill, iconRect);
                using (var pen = new Pen(color, 1.5f))
                    g.DrawEllipse(pen, Rectangle.Inflate(iconRect, -1, -1));
                g.SmoothingMode = old;

                using var gf = new Font("Segoe UI", 13F, FontStyle.Bold);
                TextRenderer.DrawText(g, glyph, gf, iconRect, color,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            TextRenderer.DrawText(g, message, Font, textRect, p.Text,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak |
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            using var border = new Pen(Palette.Mix(p.Border, p.Accent, p.IsDark ? 0.45 : 0.25));
            g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        }
    }

    // Швидкий перехід (Ctrl+Q): пошук по недавніх папках, вкладках, обраному та дисках
    internal sealed class QuickJumpDialog : Form
    {
        internal sealed record Entry(string Title, string Path, string Tag);

        private readonly List<Entry> all;
        private List<Entry> view = new();
        private readonly TextBox search = new();
        private readonly ListBox list = new();
        private bool accepted;

        public string SelectedPath { get; private set; }

        public QuickJumpDialog(IEnumerable<Entry> entries)
        {
            all = entries.ToList();

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            KeyPreview = true;
            Padding = new Padding(1);
            ClientSize = new Size(LogicalToDeviceUnits(680), LogicalToDeviceUnits(480));
            Font = new Font("Segoe UI", 9.5F);

            var head = new Panel
            {
                Dock = DockStyle.Top,
                Height = LogicalToDeviceUnits(56),
                Padding = new Padding(LogicalToDeviceUnits(18), LogicalToDeviceUnits(16), LogicalToDeviceUnits(18), LogicalToDeviceUnits(8))
            };

            search.Dock = DockStyle.Fill;
            search.BorderStyle = BorderStyle.None;
            search.Font = new Font("Segoe UI", 12.5F);
            search.PlaceholderText = "Куди перейти? Частина назви або шляху…";
            search.TextChanged += (s, e) => ApplyFilter();
            head.Controls.Add(search);

            list.Dock = DockStyle.Fill;
            list.BorderStyle = BorderStyle.None;
            list.DrawMode = DrawMode.OwnerDrawFixed;
            list.IntegralHeight = false;
            list.ItemHeight = LogicalToDeviceUnits(46);
            list.DrawItem += DrawEntry;
            list.MouseDoubleClick += (s, e) => Accept();

            Controls.Add(list);
            Controls.Add(head);

            ThemeManager.Apply(this);
            var p = AppTheme.Current;
            list.BackColor = p.Content;
            search.BackColor = p.Surface;
            head.BackColor = p.Surface;
            BackColor = Palette.Mix(p.Border, p.Accent, p.IsDark ? 0.45 : 0.25);

            ApplyFilter();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ClassStyle |= 0x20000;   // CS_DROPSHADOW
                return cp;
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            search.Focus();
        }

        // Як у пошуку: зникає, коли втрачає фокус
        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (!accepted && Visible && IsHandleCreated) Close();
        }

        private void ApplyFilter()
        {
            var terms = search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            IEnumerable<Entry> q = all;

            if (terms.Length > 0)
            {
                q = all.Where(en => terms.All(t =>
                            en.Title.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                            en.Path.Contains(t, StringComparison.OrdinalIgnoreCase)))
                       .OrderBy(en => terms.All(t => en.Title.Contains(t, StringComparison.OrdinalIgnoreCase)) ? 0 : 1);
            }

            view = q.Take(200).ToList();

            list.BeginUpdate();
            list.Items.Clear();
            foreach (var en in view) list.Items.Add(en.Title);
            list.EndUpdate();

            if (view.Count > 0) list.SelectedIndex = 0;
        }

        private void DrawEntry(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= view.Count) return;

            var p = AppTheme.Current;
            var g = e.Graphics;
            var en = view[e.Index];
            bool sel = (e.State & DrawItemState.Selected) != 0;

            using (var b = new SolidBrush(sel ? Palette.Mix(p.Content, p.Accent, p.IsDark ? 0.26 : 0.18) : p.Content))
                g.FillRectangle(b, e.Bounds);

            if (sel)
            {
                using var ab = new SolidBrush(p.Accent);
                g.FillRectangle(ab, e.Bounds.X, e.Bounds.Y + 6, 3, e.Bounds.Height - 12);
            }

            // значок папки
            string key = FileIcons.GetKey(new FileEntry { Name = "f", IsDirectory = true });
            int idx = FileIcons.Images.Images.IndexOfKey(key);
            int ix = e.Bounds.X + LogicalToDeviceUnits(18);
            if (idx >= 0)
                FileIcons.Images.Draw(g, ix, e.Bounds.Y + (e.Bounds.Height - FileIcons.Images.ImageSize.Height) / 2, idx);

            int tx = ix + FileIcons.Images.ImageSize.Width + LogicalToDeviceUnits(12);
            int tagW = LogicalToDeviceUnits(110);
            int right = e.Bounds.Right - LogicalToDeviceUnits(16);

            using (var bold = new Font(Font, FontStyle.Bold))
                TextRenderer.DrawText(g, en.Title, bold,
                    new Rectangle(tx, e.Bounds.Y + 5, right - tagW - tx, e.Bounds.Height / 2 - 2), p.Text,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            using (var small = new Font("Segoe UI", 8.5F))
            {
                TextRenderer.DrawText(g, en.Path, small,
                    new Rectangle(tx, e.Bounds.Y + e.Bounds.Height / 2, right - tx, e.Bounds.Height / 2 - 4), p.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.PathEllipsis |
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

                TextRenderer.DrawText(g, en.Tag, small,
                    new Rectangle(right - tagW, e.Bounds.Y + 5, tagW, e.Bounds.Height / 2 - 2), p.Accent,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }

        private void Move(int delta)
        {
            if (view.Count == 0) return;
            list.SelectedIndex = Math.Clamp(list.SelectedIndex + delta, 0, view.Count - 1);
        }

        private void Accept()
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= view.Count) return;

            SelectedPath = view[list.SelectedIndex].Path;
            accepted = true;
            DialogResult = DialogResult.OK;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            switch (e.KeyCode)
            {
                case Keys.Down: Move(1); break;
                case Keys.Up: Move(-1); break;
                case Keys.PageDown: Move(8); break;
                case Keys.PageUp: Move(-8); break;
                case Keys.Enter: Accept(); break;
                case Keys.Escape: Close(); break;
                default: return;
            }

            e.Handled = true;
            e.SuppressKeyPress = true;
        }
    }
}