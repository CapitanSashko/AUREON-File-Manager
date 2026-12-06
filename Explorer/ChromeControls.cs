﻿using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace Explorer
{
    // ===================== Панель дисків =====================
    internal sealed class DriveBar : Control
    {
        internal sealed class DriveSnapshot
        {
            public string Root = "";
            public string Label = "";
            public DriveType Type;
            public bool Ready;
            public long Total;
            public long Free;
        }

        private const int ItemWidth = 58;
        private const int ItemGap = 4;

        private List<DriveSnapshot> drives = new();
        private string currentRoot = "";
        private int hover = -1;
        private readonly ToolTip tip = new();

        public Func<bool> IsActivePanel { get; set; }
        public event Action<string> DriveClicked;

        public IReadOnlyList<DriveSnapshot> Drives => drives;
        public string CurrentRoot => currentRoot;

        public DriveBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);   // клік не відбирає фокус у списку файлів

            Height = LogicalToDeviceUnits(34);
            Cursor = Cursors.Hand;
            Font = new Font("Segoe UI", 9F);
        }

        // Викликати у фоновому потоці: кожен диск опитується окремо з таймаутом,
        // щоб один завислий мережевий диск не блокував решту
        public static List<DriveSnapshot> ReadDrives(int perDriveTimeoutMs = 600)
        {
            DriveInfo[] raw;
            try { raw = DriveInfo.GetDrives(); }
            catch { return new List<DriveSnapshot>(); }

            var tasks = raw.Select(d => System.Threading.Tasks.Task.Run(() =>
            {
                var s = new DriveSnapshot { Root = d.Name, Type = d.DriveType };
                try
                {
                    s.Ready = d.IsReady;
                    if (s.Ready)
                    {
                        s.Label = d.VolumeLabel;
                        s.Total = d.TotalSize;
                        s.Free = d.AvailableFreeSpace;
                    }
                }
                catch { s.Ready = false; }
                return s;
            })).ToArray();

            var list = new List<DriveSnapshot>(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                if (tasks[i].Wait(perDriveTimeoutMs) && tasks[i].IsCompletedSuccessfully)
                    list.Add(tasks[i].Result);
                else
                    list.Add(new DriveSnapshot { Root = raw[i].Name, Type = raw[i].DriveType, Ready = false });
            }
            return list;
        }

        public void SetDrives(List<DriveSnapshot> list)
        {
            drives = list ?? new List<DriveSnapshot>();
            Invalidate();
        }

        public void SetCurrent(string root)
        {
            root ??= "";
            if (string.Equals(currentRoot, root, StringComparison.OrdinalIgnoreCase)) return;
            currentRoot = root;
            Invalidate();
        }

        private Rectangle ItemRect(int i)
        {
            int w = LogicalToDeviceUnits(ItemWidth);
            int gap = LogicalToDeviceUnits(ItemGap);
            int padV = LogicalToDeviceUnits(4);
            return new Rectangle(gap + i * (w + gap), padV, w, Height - padV * 2);
        }

        private int HitTest(Point pt)
        {
            for (int i = 0; i < drives.Count; i++)
                if (ItemRect(i).Contains(pt)) return i;
            return -1;
        }

        private static string TypeName(DriveType t) => t switch
        {
            DriveType.Fixed => "Локальний диск",
            DriveType.Removable => "Знімний диск",
            DriveType.Network => "Мережевий диск",
            DriveType.CDRom => "Оптичний диск",
            DriveType.Ram => "RAM-диск",
            _ => "Диск"
        };

        private static string Describe(DriveSnapshot d)
        {
            string name = string.IsNullOrEmpty(d.Label) ? TypeName(d.Type) : d.Label;
            if (!d.Ready) return $"{d.Root}  {name}\nДиск не готовий";
            return $"{d.Root}  {name}\n{TypeName(d.Type)}\n" +
                   $"Вільно {FileOperations.FormatSize(d.Free)} з {FileOperations.FormatSize(d.Total)}";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Surface);

            bool panelActive = IsActivePanel?.Invoke() == true;

            for (int i = 0; i < drives.Count; i++)
            {
                var d = drives[i];
                var r = ItemRect(i);
                bool current = string.Equals(d.Root, currentRoot, StringComparison.OrdinalIgnoreCase);

                using (var back = new SolidBrush(current ? p.Content : i == hover ? p.Hover : p.TabInactive))
                    g.FillRectangle(back, r);

                if (current)
                {
                    using var accent = new SolidBrush(panelActive ? p.Accent : p.Border);
                    g.FillRectangle(accent, r.X, r.Bottom - 2, r.Width, 2);
                }

                var textRect = new Rectangle(r.X, r.Y + 1, r.Width, r.Height - LogicalToDeviceUnits(10));
                TextRenderer.DrawText(g, d.Root.TrimEnd('\\'), Font, textRect,
                    d.Ready ? p.Text : p.TextMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

                // Смужка зайнятого місця
                if (d.Ready && d.Total > 0)
                {
                    int bx = r.X + LogicalToDeviceUnits(8);
                    int bw = r.Width - LogicalToDeviceUnits(16);
                    int by = r.Bottom - LogicalToDeviceUnits(7);
                    int bh = LogicalToDeviceUnits(2);

                    double used = 1.0 - (double)d.Free / d.Total;
                    using (var track = new SolidBrush(p.Border))
                        g.FillRectangle(track, bx, by, bw, bh);
                    using (var fill = new SolidBrush(used > 0.9 ? Color.FromArgb(220, 80, 70) : p.Accent))
                        g.FillRectangle(fill, bx, by, (int)(bw * Math.Clamp(used, 0, 1)), bh);
                }
            }

            using var bottomLine = new Pen(p.Border);
            g.DrawLine(bottomLine, 0, Height - 1, Width, Height - 1);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = HitTest(e.Location);
            if (idx == hover) return;

            hover = idx;
            Invalidate();

            if (idx >= 0)
                tip.Show(Describe(drives[idx]), this, ItemRect(idx).Left, Height + 2, 6000);
            else
                tip.Hide(this);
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

            int idx = HitTest(e.Location);
            if (idx >= 0) DriveClicked?.Invoke(drives[idx].Root);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) tip.Dispose();
            base.Dispose(disposing);
        }
    }

    // ===================== Хлібні крихти =====================
    internal sealed class BreadcrumbBar : Control
    {
        private sealed class Seg
        {
            public string Text = "";
            public string Path = "";
            public Rectangle Bounds;
            public Rectangle Sep;
        }

        private const int SepWidth = 14;
        private const int Pad = 6;

        private readonly List<Seg> all = new();
        private int firstShown;
        private Rectangle ellipsis = Rectangle.Empty;
        private (int Kind, int Index) hot = (0, -1);   // 1 — сегмент, 2 — роздільник, 3 — «…»
        private string path = "";

        public Func<bool> IsActivePanel { get; set; }
        public event Action<string> PathClicked;
        public event Action EditRequested;

        public BreadcrumbBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);

            Font = new Font("Segoe UI", 9.5F);
            Height = LogicalToDeviceUnits(28);
            Cursor = Cursors.IBeam;
        }

        public string FullPath
        {
            get => path;
            set
            {
                string v = value ?? "";
                if (v == path) return;
                path = v;
                Rebuild();
                LayoutSegments();
                Invalidate();
            }
        }

        private void Rebuild()
        {
            all.Clear();
            string p = path.Trim();
            if (p.Length == 0) return;

            try
            {
                if (SftpPath.TryParse(p, out string sName, out string sRemote))
                {
                    all.Add(new Seg { Text = sName, Path = SftpPath.Compose(sName, "/") });

                    string curRemote = "";
                    foreach (var part in sRemote.Split('/', StringSplitOptions.RemoveEmptyEntries))
                    {
                        curRemote += "/" + part;
                        all.Add(new Seg { Text = part, Path = SftpPath.Compose(sName, curRemote) });
                    }
                    return;
                }

                // Архів: звичайні папки до нього + сам архів + шлях усередині
                if (Vfs.TrySplit(p, out string archive, out string inner))
                {
                    string root = Path.GetPathRoot(archive) ?? "";
                    string rootText = root.TrimEnd('\\', '/');
                    all.Add(new Seg { Text = rootText.Length == 0 ? root : rootText, Path = root });

                    string cur = root;
                    var dirs = archive.Substring(root.Length).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < dirs.Length; i++)
                    {
                        cur = Path.Combine(cur, dirs[i]);
                        bool isArchive = i == dirs.Length - 1;
                        all.Add(new Seg { Text = dirs[i], Path = isArchive ? Vfs.Root(archive) : cur });
                    }

                    string innerCur = "";
                    foreach (var part in inner.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        innerCur = innerCur.Length == 0 ? part : innerCur + "\\" + part;
                        all.Add(new Seg { Text = part, Path = Vfs.Compose(archive, innerCur) });
                    }
                    return;
                }

                string localRoot = Path.GetPathRoot(p) ?? "";
                if (localRoot.Length == 0)
                {
                    all.Add(new Seg { Text = p, Path = p });
                    return;
                }

                string rt = localRoot.TrimEnd('\\', '/');
                all.Add(new Seg { Text = rt.Length == 0 ? localRoot : rt, Path = localRoot });

                string current = localRoot;
                foreach (var part in p.Substring(localRoot.Length)
                             .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, part);
                    all.Add(new Seg { Text = part, Path = current });
                }
            }
            catch
            {
                all.Clear();
                all.Add(new Seg { Text = p, Path = p });
            }
        }

        // Розкладка: з кінця шляху, скільки поміститься; решта ховається за «…»
        private void LayoutSegments()
        {
            ellipsis = Rectangle.Empty;
            firstShown = 0;
            foreach (var s in all) { s.Bounds = Rectangle.Empty; s.Sep = Rectangle.Empty; }
            if (all.Count == 0 || Width <= 0) return;

            int pad = LogicalToDeviceUnits(Pad);
            int sep = LogicalToDeviceUnits(SepWidth);
            int ellW = LogicalToDeviceUnits(24);
            int avail = Width - 2 * pad;

            int[] w = all.Select(s =>
                TextRenderer.MeasureText(s.Text, Font, new Size(int.MaxValue, Height),
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + LogicalToDeviceUnits(10)).ToArray();

            int used = 0, first = all.Count;
            for (int i = all.Count - 1; i >= 0; i--)
            {
                int need = w[i] + sep;
                int reserve = i > 0 ? ellW : 0;
                if (first < all.Count && used + need + reserve > avail) break;   // останній сегмент показуємо завжди
                used += need;
                first = i;
            }
            firstShown = first;

            int x = pad;
            if (first > 0)
            {
                ellipsis = new Rectangle(x, 3, ellW - 2, Height - 6);
                x += ellW;
            }

            for (int i = first; i < all.Count; i++)
            {
                all[i].Bounds = new Rectangle(x, 3, w[i], Height - 6);
                x += w[i];
                all[i].Sep = new Rectangle(x, 3, sep, Height - 6);
                x += sep;
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutSegments();
            Invalidate();
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            LayoutSegments();
            Invalidate();
        }

        private const TextFormatFlags CenterFlags =
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            bool active = IsActivePanel?.Invoke() == true;

            g.Clear(active ? p.InputActive : p.Input);
            using (var pen = new Pen(p.Border))
                g.DrawLine(pen, 0, Height - 1, Width, Height - 1);

            if (ellipsis != Rectangle.Empty)
            {
                if (hot.Kind == 3) FillHot(g, ellipsis);
                TextRenderer.DrawText(g, "…", Font, ellipsis, p.Text, CenterFlags);
            }

            for (int i = firstShown; i < all.Count; i++)
            {
                var s = all[i];
                bool last = i == all.Count - 1;

                if (hot.Kind == 1 && hot.Index == i) FillHot(g, s.Bounds);
                TextRenderer.DrawText(g, s.Text, Font, s.Bounds, last ? p.Text : p.TextMuted, CenterFlags);

                if (hot.Kind == 2 && hot.Index == i) FillHot(g, s.Sep);
                TextRenderer.DrawText(g, "›", Font, s.Sep, p.TextMuted, CenterFlags);
            }
        }

        private static void FillHot(Graphics g, Rectangle r)
        {
            using var b = new SolidBrush(AppTheme.Current.Hover);
            g.FillRectangle(b, r);
        }

        private (int Kind, int Index) HitTest(Point pt)
        {
            if (ellipsis != Rectangle.Empty && ellipsis.Contains(pt)) return (3, -1);

            for (int i = firstShown; i < all.Count; i++)
            {
                if (all[i].Bounds.Contains(pt)) return (1, i);
                if (all[i].Sep.Contains(pt)) return (2, i);
            }
            return (0, -1);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var h = HitTest(e.Location);
            Cursor = h.Kind == 0 ? Cursors.IBeam : Cursors.Hand;

            if (h != hot)
            {
                hot = h;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hot != (0, -1))
            {
                hot = (0, -1);
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            var h = HitTest(e.Location);
            switch (h.Kind)
            {
                case 1:
                    PathClicked?.Invoke(all[h.Index].Path);
                    break;

                case 2:
                    {
                        var seg = all[h.Index];
                        string next = h.Index + 1 < all.Count ? all[h.Index + 1].Text : null;
                        ShowChildren(seg.Path, next, PointToScreen(new Point(seg.Sep.Left, Height)));
                        break;
                    }

                case 3:
                    ShowHiddenParents(PointToScreen(new Point(ellipsis.Left, Height)));
                    break;

                default:
                    EditRequested?.Invoke();   // клік по порожньому місцю — редагування шляху
                    break;
            }
        }

        // Підпапки вибраного рівня; поточна відмічена галочкою
        private void ShowChildren(string folder, string highlight, Point screenPos)
        {
            var menu = new ContextMenuStrip();
            menu.Closed += (s, e) => BeginInvoke(new Action(menu.Dispose));

            try
            {
                IEnumerable<string> names;

                if (Vfs.IsVirtual(folder))
                {
                    names = Vfs.List(folder, true, CancellationToken.None)
                        .Where(x => x.IsDirectory)
                        .Select(x => x.Name)
                        .Take(300)
                        .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase);
                }
                else
                {
                    var opts = new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
                    };

                    names = new DirectoryInfo(folder).EnumerateDirectories("*", opts)
                        .Select(d => d.Name)
                        .Take(300)
                        .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase);
                }

                foreach (var name in names)
                {
                    string full = Vfs.Combine(folder, name);

                    var item = new ToolStripMenuItem(name)
                    {
                        Checked = string.Equals(name, highlight, StringComparison.OrdinalIgnoreCase)
                    };
                    item.Click += (s, e) => PathClicked?.Invoke(full);
                    menu.Items.Add(item);
                }
            }
            catch { }

            if (menu.Items.Count == 0)
                menu.Items.Add(new ToolStripMenuItem("(підпапок немає)") { Enabled = false });

            menu.Show(screenPos);
        }

        private void ShowHiddenParents(Point screenPos)
        {
            var menu = new ContextMenuStrip();
            menu.Closed += (s, e) => BeginInvoke(new Action(menu.Dispose));

            for (int i = 0; i < firstShown; i++)
            {
                string full = all[i].Path;
                var item = new ToolStripMenuItem(all[i].Text);
                item.Click += (s, e) => PathClicked?.Invoke(full);
                menu.Items.Add(item);
            }

            menu.Show(screenPos);
        }
    }

    // ===================== Смуга F-клавіш (стиль Far) =====================
    internal sealed class FunctionBar : Control
    {
        private static readonly string[] Normal =
            { "Довідка", "Перейм.", "Перегляд", "Правка", "Копіюв.", "Перенос", "Папка", "Видал.", "Термінал", "Вихід" };
        private static readonly string[] WithShift =
            { "", "", "", "Новий файл", "", "Перейм.", "", "Назавжди", "", "" };
        private static readonly string[] WithAlt =
    { "Диск ліво", "Диск право", "", "", "В ZIP", "Масов. імена", "Пошук", "", "Розпак.", "" };

        private Keys mods = Keys.None;
        private int hover = -1;

        // (номер F-клавіші 1..10, модифікатори на момент кліку)
        public event Action<int, Keys> KeyClicked;

        public FunctionBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);

            Font = new Font("Segoe UI", 9F);
            Height = LogicalToDeviceUnits(28);
            Cursor = Cursors.Hand;
        }

        public void SetModifiers(Keys m)
        {
            m &= Keys.Shift | Keys.Alt;
            if (m == mods) return;
            mods = m;
            Invalidate();
        }

        private string[] Labels =>
            (mods & Keys.Alt) != 0 ? WithAlt :
            (mods & Keys.Shift) != 0 ? WithShift : Normal;

        private Rectangle Cell(int i)
        {
            int w = Width / 10;
            return new Rectangle(i * w, 0, i == 9 ? Width - 9 * w : w, Height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Toolbar);

            var labels = Labels;
            using var numFont = new Font(Font, FontStyle.Bold);
            using var line = new Pen(p.Border);

            for (int i = 0; i < 10; i++)
            {
                var r = Cell(i);
                bool has = labels[i].Length > 0;

                if (has && i == hover)
                {
                    using var hb = new SolidBrush(p.Hover);
                    g.FillRectangle(hb, r);
                }

                var numRect = new Rectangle(r.X + LogicalToDeviceUnits(8), r.Y, LogicalToDeviceUnits(20), r.Height);
                TextRenderer.DrawText(g, (i + 1).ToString(), numFont, numRect,
                    has ? p.Accent : p.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

                var textRect = new Rectangle(r.X + LogicalToDeviceUnits(26), r.Y, r.Width - LogicalToDeviceUnits(30), r.Height);
                TextRenderer.DrawText(g, labels[i], Font, textRect, p.Text,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

                if (i < 9)
                    g.DrawLine(line, r.Right - 1, 6, r.Right - 1, Height - 6);
            }

            g.DrawLine(line, 0, 0, Width, 0);
        }

        private int HitTest(Point pt)
        {
            for (int i = 0; i < 10; i++)
                if (Cell(i).Contains(pt)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = HitTest(e.Location);
            if (idx != hover) { hover = idx; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != -1) { hover = -1; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            int idx = HitTest(e.Location);
            if (idx >= 0 && Labels[idx].Length > 0)
                KeyClicked?.Invoke(idx + 1, ModifierKeys);
        }
    }

    // ===================== Іконки панелі інструментів =====================
    internal static class ToolbarIcons
    {
        private static string fontName;
        private static bool fontChecked;

        internal static string GetFontName()
        {
            if (fontChecked) return fontName;
            fontChecked = true;

            using var fc = new InstalledFontCollection();
            var names = fc.Families.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            fontName = names.Contains("Segoe Fluent Icons") ? "Segoe Fluent Icons"
                     : names.Contains("Segoe MDL2 Assets") ? "Segoe MDL2 Assets"
                     : null;
            return fontName;
        }

        public static Bitmap Render(string glyph, int size, Color color)
        {
            var bmp = new Bitmap(size, size);
            string font = GetFontName();
            if (font == null) return bmp;   // немає шрифту значків — прозорий значок, лишається текст

            using var g = Graphics.FromImage(bmp);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            using var f = new Font(font, size * 0.88f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var b = new SolidBrush(color);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(glyph, f, b, new RectangleF(0, 0, size, size), sf);
            return bmp;
        }

        // map: (елемент, гліф, текст, підказка)
        public static void Apply(ToolStrip strip, params (ToolStripItem Item, string Glyph, string Text, string Tip)[] map)
        {
            int size = strip.LogicalToDeviceUnits(16);
            strip.ImageScalingSize = new Size(size, size);
            var color = AppTheme.Current.Text;

            foreach (var (item, glyph, text, tip) in map)
            {
                var old = item.Image;
                item.Image = Render(glyph, size, color);
                old?.Dispose();

                item.DisplayStyle = ToolStripItemDisplayStyle.ImageAndText;
                item.TextImageRelation = TextImageRelation.ImageBeforeText;
                item.ImageScaling = ToolStripItemImageScaling.None;
                item.Text = text;
                item.ToolTipText = tip;
                item.Margin = new Padding(0, 0, 4, 0);
            }
        }
    }

    // ===================== Довідка =====================
    internal static class HelpDialog
    {
        private const string FixedText =
@"ФІКСОВАНІ КЛАВІШІ
  Enter                      відкрити файл / увійти в папку
  Esc                        скасувати (фільтр, діалоги, пошук)

ПЕРЕГЛЯДАЧ (F3)
  F2                         перенос рядків
  F3 / Shift+F3              знайти далі / назад
  F4                         текст ⇄ hex
  F6                         довантажити наступну частину
  F8                         змінити кодування
  Ctrl+F / Ctrl+G            пошук / перейти до рядка (зміщення)
  Esc                        закрити

РЕДАКТОР (F4)
  Ctrl+S / Ctrl+Shift+S      зберегти / зберегти як…
  Ctrl+F / Ctrl+H            пошук / заміна (F3, Shift+F3 — далі, назад)
  Ctrl+G                     перейти до рядка
  Ctrl+R                     перечитати файл
  Ctrl+W / Ctrl+Tab          закрити вкладку / наступна вкладка
  Ctrl+коліщатко             масштаб
  Ctrl+Shift+[ / ]           згорнути блок / розгорнути всі

SSH-ТЕРМІНАЛ (усі клавіші належать серверу)
  Ctrl+Shift+C / V           копіювати / вставити
  Shift+PgUp / PgDn          прокрутка історії
  Ctrl+коліщатко             масштаб шрифту
  Ctrl+`                     показати / сховати панель

МИША
  Shift+ПКМ                  повне меню Windows
  Подвійний клік по межі панелі — стандартна ширина";

        private static string Build()
        {
            var sb = new StringBuilder();

            foreach (var grp in Hotkeys.All.GroupBy(d => d.Category))
            {
                sb.AppendLine(grp.Key.ToUpperInvariant());

                foreach (var d in grp)
                {
                    var keys = Hotkeys.KeysOf(d.Id);
                    if (keys.Length == 0) continue;

                    string text = string.Join(", ", keys.Select(Hotkeys.Describe));
                    sb.AppendLine("  " + text.PadRight(26) + " " + d.Title);
                }
                sb.AppendLine();
            }

            sb.AppendLine("Гарячі клавіші змінюються в Параметри → Гарячі клавіші (Ctrl+,).");
            sb.AppendLine();
            sb.Append(FixedText);

            return sb.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
        }

        public static void Show(IWin32Window owner)
        {
            using var form = new Form
            {
                Text = "Довідка — гарячі клавіші",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false,
                MinimizeBox = false,
                ShowInTaskbar = false,
                ClientSize = new Size(700, 640)
            };

            var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12) };
            var box = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 10F),
                Text = Build()
            };

            host.Controls.Add(box);
            form.Controls.Add(host);
            form.Shown += (s, e) => box.Select(0, 0);

            ThemeManager.Apply(form);
            form.ShowDialog(owner);
        }
    }
}