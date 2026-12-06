using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Explorer
{
    internal static class PickerDialogs
    {
        // Возвращает выбранную папку или null
        public static string PickFolder(IWin32Window owner, string title, string startPath)
        {
            using var dlg = new FolderPickerDialog(title, startPath);
            owner ??= Form.ActiveForm;

            var r = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
            return r == DialogResult.OK ? dlg.SelectedPath : null;
        }

        // Возвращает выбранный цвет или null
        public static Color? PickColor(IWin32Window owner, Color initial)
        {
            using var dlg = new ColorPickerDialog(initial);
            owner ??= Form.ActiveForm;

            var r = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
            return r == DialogResult.OK ? dlg.Picked : null;
        }
    }

    // Основа диалогов AUREON: окно без рамки, тень, скругление, своя шапка, перетаскивание
    internal class AureonDialogBase : Form
    {
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int v, int size);

        private string caption = "";

        protected int TitleHeight => LogicalToDeviceUnits(40);

        public string Caption
        {
            get => caption;
            set { caption = value ?? ""; Invalidate(); }
        }

        protected AureonDialogBase()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            KeyPreview = true;
            DoubleBuffered = true;
            Font = new Font("Segoe UI", 9.5F);
            Padding = new Padding(1, TitleHeight, 1, 1);   // дочерние элементы лежат под шапкой
        }

        protected void ApplyAureonTheme()
        {
            ThemeManager.Apply(this);
            var p = AppTheme.Current;
            BackColor = Palette.Mix(p.Border, p.Accent, p.IsDark ? 0.45 : 0.25);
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

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && e.Y < TitleHeight)
            {
                ReleaseCapture();
                SendMessage(Handle, 0x00A1, (IntPtr)2, IntPtr.Zero);   // HTCAPTION
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Window);

            int titleH = TitleHeight;
            using (var tb = new SolidBrush(p.Menu))
                g.FillRectangle(tb, 1, 1, Width - 2, titleH - 1);
            using (var line = new Pen(p.Border))
                g.DrawLine(line, 1, titleH, Width - 2, titleH);

            int pad = LogicalToDeviceUnits(18);
            int dot = LogicalToDeviceUnits(8);
            using (var ab = new SolidBrush(p.Accent))
            {
                var old = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillEllipse(ab, pad, (titleH - dot) / 2, dot, dot);
                g.SmoothingMode = old;
            }

            using (var bold = new Font(Font, FontStyle.Bold))
                TextRenderer.DrawText(g, caption, bold,
                    new Rectangle(pad + dot + LogicalToDeviceUnits(10), 0, Width - pad * 2, titleH), p.Text,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            using var border = new Pen(Palette.Mix(p.Border, p.Accent, p.IsDark ? 0.45 : 0.25));
            g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        }
    }

    // ===================== Выбор папки =====================
    internal sealed class FolderPickerDialog : AureonDialogBase
    {
        private readonly ThemedTreeView tree = new() { HasHeaders = false, Dock = DockStyle.Fill };
        private readonly Label lblPath = new() { AutoEllipsis = true };
        private readonly Button btnOk = new() { Text = "Вибрати", Enabled = false };
        private readonly Button btnCancel = new() { Text = "Скасувати", DialogResult = DialogResult.Cancel };
        private readonly Button btnNew = new() { Text = "Нова папка" };
        private readonly string startPath;

        public string SelectedPath { get; private set; }

        public FolderPickerDialog(string title, string startPath)
        {
            Caption = string.IsNullOrWhiteSpace(title) ? "Виберіть папку" : title;
            this.startPath = startPath;
            ClientSize = new Size(LogicalToDeviceUnits(520), LogicalToDeviceUnits(540));

            tree.ImageList = FileIcons.Images;
            tree.ItemHeight = tree.LogicalToDeviceUnits(28);
            tree.BeforeExpand += (s, e) => LoadChildren(e.Node);
            tree.AfterSelect += (s, e) => UpdateSelection();

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(96) };
            int w = ClientSize.Width - 2;
            int pad = LogicalToDeviceUnits(16);

            lblPath.SetBounds(pad, LogicalToDeviceUnits(12), w - pad * 2, LogicalToDeviceUnits(22));

            int bh = LogicalToDeviceUnits(32), by = LogicalToDeviceUnits(48), bw = LogicalToDeviceUnits(110);
            btnNew.SetBounds(pad, by, bw, bh);
            btnCancel.SetBounds(w - pad - bw, by, bw, bh);
            btnOk.SetBounds(w - pad - bw * 2 - LogicalToDeviceUnits(8), by, bw, bh);
            bottom.Controls.AddRange(new Control[] { lblPath, btnNew, btnOk, btnCancel });

            btnOk.Click += (s, e) => Accept();
            btnNew.Click += (s, e) => CreateFolder();
            CancelButton = btnCancel;

            Controls.Add(tree);
            Controls.Add(bottom);

            LoadRoots();
            ApplyAureonTheme();
            StylePrimary(btnOk);
        }

        private static void StylePrimary(Button b)
        {
            var p = AppTheme.Current;
            double luma = 0.299 * p.Accent.R + 0.587 * p.Accent.G + 0.114 * p.Accent.B;
            b.BackColor = p.Accent;
            b.ForeColor = luma > 150 ? Color.Black : Color.White;
            b.FlatAppearance.BorderColor = p.Accent;
            b.FlatAppearance.MouseOverBackColor = Palette.Mix(p.Accent, Color.White, 0.18);
            b.FlatAppearance.MouseDownBackColor = Palette.Mix(p.Accent, Color.Black, 0.18);
        }

        private static TreeNode MakeNode(string label, string path, string kind, string iconKey)
        {
            var node = new TreeNode(label) { Tag = path, Name = kind, ImageKey = iconKey, SelectedImageKey = iconKey };
            node.Nodes.Add(new TreeNode("...") { Tag = null });   // заглушка: подпапки читаются при раскрытии
            return node;
        }

        private void LoadRoots()
        {
            FileIcons.GetKey(new FileEntry { Name = "x", IsDirectory = true });

            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var places = new[]
            {
                ("Робочий стіл", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
                ("Документи", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
                ("Завантаження", Path.Combine(profile, "Downloads"))
            };

            foreach (var (label, path) in places)
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                    tree.Nodes.Add(MakeNode(label, path, "qa", FileIcons.GetPathKey(path)));

            foreach (var d in DriveBar.ReadDrives())
            {
                if (!d.Ready) continue;
                string name = string.IsNullOrWhiteSpace(d.Label) ? "Диск" : d.Label;
                string icon = d.Type == DriveType.Network ? "<dir>" : FileIcons.GetPathKey(d.Root);
                tree.Nodes.Add(MakeNode($"{name} ({d.Root.TrimEnd('\\')})", d.Root, "drive", icon));
            }
        }

        private void LoadChildren(TreeNode node)
        {
            if (node.Nodes.Count != 1 || node.Nodes[0].Tag != null) return;

            node.Nodes.Clear();
            if (node.Tag is not string path) return;

            try
            {
                var opts = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
                };

                foreach (var dir in Directory.EnumerateDirectories(path, "*", opts)
                                              .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
                    node.Nodes.Add(MakeNode(Path.GetFileName(dir), dir, "", "<dir>"));
            }
            catch { }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            SelectPath(startPath);
            tree.Focus();
        }

        // Раскрывает дерево до стартовой папки
        private void SelectPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;

            string full = Path.GetFullPath(path);
            string root = (Path.GetPathRoot(full) ?? "").TrimEnd('\\');

            var node = tree.Nodes.Cast<TreeNode>().FirstOrDefault(n =>
                n.Name == "drive" && string.Equals((n.Tag as string)?.TrimEnd('\\'), root, StringComparison.OrdinalIgnoreCase));
            if (node == null) return;

            string rest = full.TrimEnd('\\').Length > root.Length ? full.TrimEnd('\\').Substring(root.Length).Trim('\\') : "";
            foreach (var part in rest.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                LoadChildren(node);
                node.Expand();

                var next = node.Nodes.Cast<TreeNode>().FirstOrDefault(n =>
                    string.Equals(n.Text, part, StringComparison.OrdinalIgnoreCase));
                if (next == null) break;
                node = next;
            }

            tree.SelectedNode = node;
            node.EnsureVisible();
        }

        private void UpdateSelection()
        {
            string path = tree.SelectedNode?.Tag as string;
            lblPath.Text = path ?? "";
            btnOk.Enabled = path != null;
            btnNew.Enabled = path != null;
        }

        private void CreateFolder()
        {
            if (tree.SelectedNode?.Tag is not string parent) return;

            string name = Form1.Prompt.ShowDialog("Ім'я нової папки:", "Нова папка", "Нова папка");
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;

            try { Directory.CreateDirectory(Path.Combine(parent, name)); }
            catch (Exception ex)
            {
                Dialogs.Show(this, ex.Message, "Помилка", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var node = tree.SelectedNode;
            node.Nodes.Clear();
            node.Nodes.Add(new TreeNode("...") { Tag = null });
            LoadChildren(node);
            node.Expand();

            var created = node.Nodes.Cast<TreeNode>().FirstOrDefault(n =>
                string.Equals(n.Text, name, StringComparison.OrdinalIgnoreCase));
            if (created != null) tree.SelectedNode = created;
        }

        private void Accept()
        {
            if (tree.SelectedNode?.Tag is not string path) return;

            SelectedPath = path;
            DialogResult = DialogResult.OK;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            if (e.KeyCode == Keys.Enter) { Accept(); e.Handled = true; e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; e.Handled = true; }
        }
    }

    // ===================== Выбор цвета =====================

    // Ползунок канала с градиентом на дорожке
    internal sealed class ColorSlider : Control
    {
        private int val;

        public Color Start { get; set; } = Color.Black;
        public Color End { get; set; } = Color.White;
        public event Action ValueChanged;

        public int Value
        {
            get => val;
            set
            {
                int v = Math.Clamp(value, 0, 255);
                if (v == val) return;
                val = v;
                Invalidate();
                ValueChanged?.Invoke();
            }
        }

        public ColorSlider()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            Height = LogicalToDeviceUnits(28);
            Cursor = Cursors.Hand;
        }

        private int Pad => LogicalToDeviceUnits(10);

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(Parent?.BackColor ?? p.Window);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int trackH = LogicalToDeviceUnits(10);
            var track = new Rectangle(Pad, (Height - trackH) / 2, Width - Pad * 2, trackH);

            using (var path = RoundRect(track, trackH / 2))
            using (var br = new LinearGradientBrush(track, Start, End, 0f))
            {
                g.FillPath(br, path);
                using var pen = new Pen(p.Border);
                g.DrawPath(pen, path);
            }

            int d = LogicalToDeviceUnits(18);
            int cx = track.X + (int)(track.Width * (val / 255.0));
            var thumb = new Rectangle(cx - d / 2, (Height - d) / 2, d, d);
            using (var fill = new SolidBrush(Color.White))
                g.FillEllipse(fill, thumb);
            using (var pen = new Pen(Color.FromArgb(120, 0, 0, 0), 1.5f))
                g.DrawEllipse(pen, thumb);
        }

        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = Math.Max(1, radius * 2);
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private void SetFromX(int x)
        {
            int w = Math.Max(1, Width - Pad * 2);
            Value = (int)Math.Round(Math.Clamp((x - Pad) / (double)w, 0, 1) * 255);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) SetFromX(e.X);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (e.Button == MouseButtons.Left) SetFromX(e.X);
        }
    }

    // Сетка готовых цветов
    internal sealed class SwatchGrid : Control
    {
        private static readonly Color[] Colors =
        {
            Color.FromArgb(0, 229, 255), Color.FromArgb(56, 139, 253), Color.FromArgb(167, 112, 255), Color.FromArgb(255, 94, 160),
            Color.FromArgb(255, 82, 82), Color.FromArgb(255, 160, 40), Color.FromArgb(255, 214, 10), Color.FromArgb(46, 230, 140),
            Color.FromArgb(0, 120, 212), Color.FromArgb(16, 124, 16), Color.FromArgb(0, 183, 195), Color.FromArgb(138, 43, 226),
            Color.FromArgb(232, 17, 35), Color.FromArgb(255, 140, 0), Color.FromArgb(186, 186, 186), Color.FromArgb(255, 255, 255)
        };

        private int hover = -1;
        public event Action<Color> ColorPicked;

        public SwatchGrid()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            Cursor = Cursors.Hand;
        }

        private Rectangle Cell(int i)
        {
            int s = LogicalToDeviceUnits(30), gap = LogicalToDeviceUnits(8);
            int perRow = 8;
            return new Rectangle((i % perRow) * (s + gap), (i / perRow) * (s + gap), s, s);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(Parent?.BackColor ?? p.Window);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            for (int i = 0; i < Colors.Length; i++)
            {
                var r = Cell(i);
                using var b = new SolidBrush(Colors[i]);
                g.FillEllipse(b, r);
                using var pen = new Pen(i == hover ? p.Text : p.Border, i == hover ? 2f : 1f);
                g.DrawEllipse(pen, r);
            }
        }

        private int HitTest(Point pt)
        {
            for (int i = 0; i < Colors.Length; i++)
                if (Cell(i).Contains(pt)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = HitTest(e.Location);
            if (h != hover) { hover = h; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != -1) { hover = -1; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int h = HitTest(e.Location);
            if (e.Button == MouseButtons.Left && h >= 0) ColorPicked?.Invoke(Colors[h]);
        }
    }

    internal sealed class ColorPickerDialog : AureonDialogBase
    {
        private static readonly Regex HexRx = new(@"^#?[0-9A-Fa-f]{6}$", RegexOptions.Compiled);

        private readonly Panel swatch = new();
        private readonly TextBox hex = new();
        private readonly ColorSlider sliderR = new(), sliderG = new(), sliderB = new();
        private readonly Label lblR = new(), lblG = new(), lblB = new();
        private readonly SwatchGrid grid = new();
        private readonly Button btnOk = new() { Text = "Вибрати", DialogResult = DialogResult.OK };
        private readonly Button btnCancel = new() { Text = "Скасувати", DialogResult = DialogResult.Cancel };

        private Color current;
        private bool updating;

        public Color Picked => current;

        public ColorPickerDialog(Color initial)
        {
            Caption = "Акцентний колір";
            ClientSize = new Size(LogicalToDeviceUnits(470), LogicalToDeviceUnits(430));

            int pad = LogicalToDeviceUnits(22);
            int top = TitleHeight + LogicalToDeviceUnits(18);

            swatch.SetBounds(pad, top, LogicalToDeviceUnits(118), LogicalToDeviceUnits(74));

            var lblHex = new Label { Text = "HEX", AutoSize = true, Left = pad + LogicalToDeviceUnits(136), Top = top };
            hex.SetBounds(pad + LogicalToDeviceUnits(136), top + LogicalToDeviceUnits(24), LogicalToDeviceUnits(130), LogicalToDeviceUnits(26));
            hex.Font = new Font("Consolas", 11F);
            hex.BorderStyle = BorderStyle.FixedSingle;
            hex.MaxLength = 7;
            hex.TextChanged += (s, e) =>
            {
                if (updating || !HexRx.IsMatch(hex.Text.Trim())) return;
                SetColor(ColorTranslator.FromHtml(hex.Text.Trim().StartsWith('#') ? hex.Text.Trim() : "#" + hex.Text.Trim()), skipHex: true);
            };

            int rowY = top + LogicalToDeviceUnits(96);
            int rowStep = LogicalToDeviceUnits(40);
            AddRow("R", sliderR, lblR, rowY, pad);
            AddRow("G", sliderG, lblG, rowY + rowStep, pad);
            AddRow("B", sliderB, lblB, rowY + rowStep * 2, pad);

            foreach (var sl in new[] { sliderR, sliderG, sliderB })
                sl.ValueChanged += OnSliderChanged;

            var lblPresets = new Label { Text = "Готові кольори", AutoSize = true, Left = pad, Top = rowY + rowStep * 3 + LogicalToDeviceUnits(4) };
            grid.SetBounds(pad, lblPresets.Top + LogicalToDeviceUnits(26), ClientSize.Width - pad * 2, LogicalToDeviceUnits(80));
            grid.ColorPicked += c => SetColor(c);

            int bw = LogicalToDeviceUnits(110), bh = LogicalToDeviceUnits(32);
            int by = ClientSize.Height - LogicalToDeviceUnits(52);
            btnCancel.SetBounds(ClientSize.Width - pad - bw, by, bw, bh);
            btnOk.SetBounds(ClientSize.Width - pad - bw * 2 - LogicalToDeviceUnits(8), by, bw, bh);
            AcceptButton = btnOk;
            CancelButton = btnCancel;

            Controls.AddRange(new Control[] { swatch, lblHex, hex, lblPresets, grid, btnOk, btnCancel });

            ApplyAureonTheme();
            StylePrimaryButton();
            SetColor(initial);
        }

        private void AddRow(string letter, ColorSlider slider, Label value, int y, int pad)
        {
            var lbl = new Label { Text = letter, AutoSize = true, Left = pad, Top = y + LogicalToDeviceUnits(4) };
            slider.SetBounds(pad + LogicalToDeviceUnits(26), y, ClientSize.Width - pad * 2 - LogicalToDeviceUnits(26) - LogicalToDeviceUnits(46), LogicalToDeviceUnits(28));
            value.SetBounds(ClientSize.Width - pad - LogicalToDeviceUnits(40), y + LogicalToDeviceUnits(4), LogicalToDeviceUnits(40), LogicalToDeviceUnits(20));
            value.TextAlign = ContentAlignment.MiddleRight;
            Controls.Add(lbl);
            Controls.Add(slider);
            Controls.Add(value);
        }

        private void StylePrimaryButton()
        {
            var p = AppTheme.Current;
            double luma = 0.299 * p.Accent.R + 0.587 * p.Accent.G + 0.114 * p.Accent.B;
            btnOk.BackColor = p.Accent;
            btnOk.ForeColor = luma > 150 ? Color.Black : Color.White;
            btnOk.FlatAppearance.BorderColor = p.Accent;
            btnOk.FlatAppearance.MouseOverBackColor = Palette.Mix(p.Accent, Color.White, 0.18);
            btnOk.FlatAppearance.MouseDownBackColor = Palette.Mix(p.Accent, Color.Black, 0.18);
        }

        private void OnSliderChanged()
        {
            if (updating) return;
            SetColor(Color.FromArgb(sliderR.Value, sliderG.Value, sliderB.Value), skipSliders: true);
        }

        private void SetColor(Color c, bool skipHex = false, bool skipSliders = false)
        {
            if (updating) return;
            updating = true;
            try
            {
                current = Color.FromArgb(c.R, c.G, c.B);

                if (!skipSliders)
                {
                    sliderR.Value = c.R;
                    sliderG.Value = c.G;
                    sliderB.Value = c.B;
                }

                sliderR.Start = Color.FromArgb(0, c.G, c.B); sliderR.End = Color.FromArgb(255, c.G, c.B);
                sliderG.Start = Color.FromArgb(c.R, 0, c.B); sliderG.End = Color.FromArgb(c.R, 255, c.B);
                sliderB.Start = Color.FromArgb(c.R, c.G, 0); sliderB.End = Color.FromArgb(c.R, c.G, 255);
                sliderR.Invalidate(); sliderG.Invalidate(); sliderB.Invalidate();

                if (!skipHex) hex.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                lblR.Text = c.R.ToString();
                lblG.Text = c.G.ToString();
                lblB.Text = c.B.ToString();

                swatch.BackColor = current;
            }
            finally { updating = false; }
        }
    }
}