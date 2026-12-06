using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace Explorer
{
    // ===================== Кодування =====================
    internal static class ViewerEncodings
    {
        internal sealed record Item(string Name, Func<Encoding> Create);

        static ViewerEncodings()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);   // 1251, 866, KOI8-U
        }

        public static readonly Item[] All =
        {
            new("UTF-8", () => new UTF8Encoding(false)),
            new("UTF-16 LE", () => new UnicodeEncoding(false, false)),
            new("UTF-16 BE", () => new UnicodeEncoding(true, false)),
            new("Windows-1251 (кирилиця)", () => Encoding.GetEncoding(1251)),
            new("CP866 (DOS)", () => Encoding.GetEncoding(866)),
            new("KOI8-U", () => Encoding.GetEncoding(21866)),
            new("Windows-1252 (латиниця)", () => Encoding.GetEncoding(1252))
        };

        // Скільки байтів на початку файлу займає BOM для обраного кодування
        public static int BomLength(int index, byte[] s, int count)
        {
            if (index == 0 && count >= 3 && s[0] == 0xEF && s[1] == 0xBB && s[2] == 0xBF) return 3;
            if (index == 1 && count >= 2 && s[0] == 0xFF && s[1] == 0xFE) return 2;
            if (index == 2 && count >= 2 && s[0] == 0xFE && s[1] == 0xFF) return 2;
            return 0;
        }

        // Автовизначення: BOM → UTF-16 без BOM → валідний UTF-8 → найімовірніша кирилична кодова сторінка
        public static int Detect(byte[] s, int count)
        {
            if (count >= 3 && s[0] == 0xEF && s[1] == 0xBB && s[2] == 0xBF) return 0;
            if (count >= 2 && s[0] == 0xFF && s[1] == 0xFE) return 1;
            if (count >= 2 && s[0] == 0xFE && s[1] == 0xFF) return 2;

            if (count >= 4)
            {
                int evenZero = 0, oddZero = 0, pairs = count / 2;
                for (int i = 0; i + 1 < count; i += 2)
                {
                    if (s[i] == 0) evenZero++;
                    if (s[i + 1] == 0) oddZero++;
                }
                if (oddZero > pairs * 0.3 && evenZero < pairs * 0.05) return 1;
                if (evenZero > pairs * 0.3 && oddZero < pairs * 0.05) return 2;
            }

            if (IsValidUtf8(s, count)) return 0;

            int best = 6, bestScore = 0;
            foreach (int idx in new[] { 3, 4, 5 })
            {
                string str = All[idx].Create().GetString(s, 0, count);
                int score = str.Count(IsLowerCyrillic) - str.Count(c => c >= '\u2500' && c <= '\u259F') * 2;
                if (score > bestScore) { bestScore = score; best = idx; }
            }
            return best;
        }

        private static bool IsLowerCyrillic(char c) =>
            (c >= 'а' && c <= 'я') || c == 'ё' || c == 'і' || c == 'ї' || c == 'є' || c == 'ґ';

        private static bool IsValidUtf8(byte[] s, int count)
        {
            int len = count;

            // відкидаємо символ, обрізаний на межі зразка
            int back = 0;
            while (back < 3 && len - 1 - back >= 0 && (s[len - 1 - back] & 0xC0) == 0x80) back++;
            if (len - 1 - back >= 0 && s[len - 1 - back] >= 0xC0)
            {
                byte lead = s[len - 1 - back];
                int need = lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : 2;
                if (back + 1 < need) len -= back + 1;
            }

            try { new UTF8Encoding(false, true).GetCharCount(s, 0, len); return true; }
            catch { return false; }
        }
    }

    // ===================== Hex-вигляд (віртуальний: читає лише видиму частину) =====================
    internal sealed class HexView : Control
    {
        private const int BytesPerRow = 16;
        private const int OffsetChars = 10;

        private FileStream fs;
        private readonly VScrollBar bar = new() { Dock = DockStyle.Right };
        private long length;
        private long topRow;
        private long cursor;
        private int cursorLen = 1;
        private int charW = 8, rowH = 18;
        private double barScale = 1;

        private byte[] cache = Array.Empty<byte>();
        private long cacheStart = -1;

        public event Action<long> OffsetChanged;

        public long Length => length;
        public bool IsOpen => fs != null;
        public long CursorOffset => cursor;

        public HexView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = true;
            Font = new Font("Consolas", 10.5F);

            Controls.Add(bar);
            bar.Scroll += (s, e) => { topRow = BarToRow(); Invalidate(); };
            MeasureFont();
        }

        private void MeasureFont()
        {
            var flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            charW = Math.Max(1, TextRenderer.MeasureText("0000000000", Font,
                new Size(int.MaxValue, int.MaxValue), flags).Width / 10);
            rowH = Font.Height + 2;
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            MeasureFont();
            UpdateBar();
            Invalidate();
        }

        private int VisibleRows => Math.Max(1, ClientSize.Height / rowH);
        private long TotalRows => Math.Max(1, (length + BytesPerRow - 1) / BytesPerRow);
        private long MaxTop => Math.Max(0, TotalRows - VisibleRows);

        public void Open(string path)
        {
            fs?.Dispose();
            fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
            length = fs.Length;
            topRow = 0;
            cursor = 0;
            cursorLen = 1;
            cacheStart = -1;
            UpdateBar();
            Invalidate();
            OffsetChanged?.Invoke(0);
        }

        // ---------- прокрутка ----------

        private void UpdateBar()
        {
            long maxTop = MaxTop;
            barScale = maxTop > 1_000_000_000L ? maxTop / 1_000_000_000.0 : 1.0;   // дуже великі файли

            int large = Math.Max(1, VisibleRows - 1);
            bar.Minimum = 0;
            bar.SmallChange = 1;
            bar.LargeChange = large;
            bar.Maximum = (int)Math.Min(1_000_000_000L, maxTop) + large - 1;
            bar.Enabled = maxTop > 0;

            int v = (int)Math.Min(topRow / barScale, 1_000_000_000L);
            bar.Value = Math.Clamp(v, bar.Minimum, Math.Max(bar.Minimum, bar.Maximum - large + 1));
        }

        private long BarToRow() => Math.Clamp((long)(bar.Value * barScale), 0, MaxTop);

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (fs != null) UpdateBar();
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (fs == null) return;

            topRow = Math.Clamp(topRow - Math.Sign(e.Delta) * 3, 0, MaxTop);
            UpdateBar();
            Invalidate();
        }

        // ---------- курсор ----------

        public int ByteAt(long off)
        {
            if (fs == null || off < 0 || off >= length) return -1;
            try { fs.Seek(off, SeekOrigin.Begin); return fs.ReadByte(); }
            catch { return -1; }
        }

        // Перехід із центруванням (для пошуку та Ctrl+G)
        public void GoTo(long offset, int len = 1)
        {
            if (fs == null) return;

            cursor = Math.Clamp(offset, 0, Math.Max(0, length - 1));
            cursorLen = Math.Max(1, len);

            long row = cursor / BytesPerRow;
            if (row < topRow || row >= topRow + VisibleRows)
                topRow = Math.Clamp(row - VisibleRows / 3, 0, MaxTop);

            UpdateBar();
            Invalidate();
            OffsetChanged?.Invoke(cursor);
        }

        // Зсув курсора стрілками: прокручуємо мінімально
        private void MoveTo(long offset)
        {
            cursor = Math.Clamp(offset, 0, Math.Max(0, length - 1));
            cursorLen = 1;

            long row = cursor / BytesPerRow;
            if (row < topRow) topRow = row;
            else if (row >= topRow + VisibleRows) topRow = Math.Clamp(row - VisibleRows + 1, 0, MaxTop);

            UpdateBar();
            Invalidate();
            OffsetChanged?.Invoke(cursor);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Up:
                case Keys.Down:
                case Keys.Left:
                case Keys.Right:
                case Keys.PageUp:
                case Keys.PageDown:
                case Keys.Home:
                case Keys.End:
                    return true;
            }
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (fs == null) return;

            long page = (long)VisibleRows * BytesPerRow;
            long rowStart = cursor - cursor % BytesPerRow;

            switch (e.KeyCode)
            {
                case Keys.Down: MoveTo(cursor + BytesPerRow); break;
                case Keys.Up: MoveTo(cursor - BytesPerRow); break;
                case Keys.Right: MoveTo(cursor + 1); break;
                case Keys.Left: MoveTo(cursor - 1); break;
                case Keys.PageDown: MoveTo(cursor + page); break;
                case Keys.PageUp: MoveTo(cursor - page); break;
                case Keys.Home: MoveTo(e.Control ? 0 : rowStart); break;
                case Keys.End: MoveTo(e.Control ? length - 1 : Math.Min(length - 1, rowStart + BytesPerRow - 1)); break;
                default: return;
            }
            e.Handled = true;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (fs == null) return;

            int xHex = 8 + charW * OffsetChars;
            int xAscii = xHex + charW * (BytesPerRow * 3 + 1) + charW * 2;

            int col = -1;
            if (e.X >= xAscii) col = (e.X - xAscii) / charW;
            else if (e.X >= xHex)
            {
                int c = (e.X - xHex) / charW;
                col = (c >= 24 ? c - 1 : c) / 3;   // додатковий пробіл після 8-го байта
            }

            if (col < 0 || col >= BytesPerRow) return;

            long off = (topRow + e.Y / rowH) * BytesPerRow + col;
            if (off < length) MoveTo(off);
        }

        // ---------- малювання ----------

        private byte[] Read(long start, int count)
        {
            if (cacheStart == start && cache.Length == count) return cache;

            var buf = new byte[count];
            int got = 0;
            try
            {
                fs.Seek(start, SeekOrigin.Begin);
                while (got < count)
                {
                    int n = fs.Read(buf, got, count - got);
                    if (n <= 0) break;
                    got += n;
                }
            }
            catch { }

            if (got < count) Array.Resize(ref buf, got);
            cache = buf;
            cacheStart = start;
            return buf;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Content);

            if (fs == null || length == 0)
            {
                TextRenderer.DrawText(g, "(порожній файл)", Font, new Point(8, 6), p.TextMuted,
                    TextFormatFlags.NoPadding);
                return;
            }

            int rows = VisibleRows + 1;
            long start = topRow * BytesPerRow;
            int want = (int)Math.Min((long)rows * BytesPerRow, Math.Max(0, length - start));
            byte[] buf = Read(start, want);

            int xOff = 8;
            int xHex = xOff + charW * OffsetChars;
            int xAscii = xHex + charW * (BytesPerRow * 3 + 1) + charW * 2;
            var flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.Top;
            Color selColor = Palette.Mix(p.Content, p.Accent, 0.38);

            var hexSb = new StringBuilder(64);
            var ascSb = new StringBuilder(16);

            for (int r = 0; r < rows; r++)
            {
                int rowOff = r * BytesPerRow;
                if (rowOff >= buf.Length) break;

                long rowStart = start + rowOff;
                int n = Math.Min(BytesPerRow, buf.Length - rowOff);
                int y = r * rowH;

                // виділення курсора / знайденого фрагмента
                for (int i = 0; i < n; i++)
                {
                    long o = rowStart + i;
                    if (o < cursor || o >= cursor + cursorLen) continue;

                    using var sb = new SolidBrush(selColor);
                    g.FillRectangle(sb, xHex + charW * (i * 3 + (i >= 8 ? 1 : 0)) - 1, y, charW * 2 + 2, rowH);
                    g.FillRectangle(sb, xAscii + charW * i, y, charW, rowH);
                }

                hexSb.Clear();
                ascSb.Clear();
                for (int i = 0; i < BytesPerRow; i++)
                {
                    if (i == 8) hexSb.Append(' ');
                    if (i < n)
                    {
                        byte b = buf[rowOff + i];
                        hexSb.Append(b.ToString("X2")).Append(' ');
                        ascSb.Append(b >= 32 && b < 127 ? (char)b : '.');
                    }
                    else hexSb.Append("   ");
                }

                var pt = new Point(0, y + 1);
                TextRenderer.DrawText(g, rowStart.ToString("X8"), Font, new Point(xOff, pt.Y), p.TextMuted, flags);
                TextRenderer.DrawText(g, hexSb.ToString(), Font, new Point(xHex, pt.Y), p.Text, flags);
                TextRenderer.DrawText(g, ascSb.ToString(), Font, new Point(xAscii, pt.Y), p.TextMuted, flags);
            }
        }

        // ---------- пошук байтів ----------

        // Шукає pat, починаючи з from; якщо не знайдено — з початку файлу. -1 — немає.
        public long Find(byte[] pat, long from)
        {
            if (fs == null || pat == null || pat.Length == 0) return -1;

            long pos = Search(pat, Math.Max(0, from), length);
            if (pos < 0 && from > 0)
                pos = Search(pat, 0, Math.Min(length, from + pat.Length - 1));
            return pos;
        }

        private long Search(byte[] pat, long start, long end)
        {
            var buf = new byte[(1 << 20) + pat.Length];
            long pos = start;

            while (pos < end)
            {
                fs.Seek(pos, SeekOrigin.Begin);
                int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, end - pos));
                if (n < pat.Length) break;

                int i = new ReadOnlySpan<byte>(buf, 0, n).IndexOf(pat);
                if (i >= 0) return pos + i;

                pos += n - pat.Length + 1;   // перекриття, щоб не пропустити збіг на межі блоків
            }
            return -1;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) fs?.Dispose();
            base.Dispose(disposing);
        }
    }

    // ===================== Вікно перегляду =====================
    internal sealed class ViewerForm : Form
    {
        private const int ChunkBytes = 4 * 1024 * 1024;

        private readonly string path;
        private readonly long length;
        private readonly byte[] sample = new byte[65536];
        private readonly int sampleCount;

        private int encIndex;
        private bool hexMode;
        private Decoder decoder;
        private long textRead;      // абсолютне зміщення в файлі, до якого вже декодовано

        private readonly ToolStrip strip = new() { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripButton btnMode = new("Hex (F4)");
        private readonly ToolStripDropDownButton ddEnc = new("Кодування (F8)");
        private readonly ToolStripButton btnWrap = new("Перенос (F2)") { CheckOnClick = true };
        private readonly ToolStripButton btnMore = new("Ще (F6)");
        private readonly ToolStripTextBox findBox = new() { AutoSize = false, Width = 220 };
        private readonly ToolStripButton btnPrev = new("◀");
        private readonly ToolStripButton btnNext = new("▶");

        private readonly TextBox text = new();
        private readonly HexView hex = new();
        private readonly StatusStrip status = new();
        private readonly ToolStripStatusLabel info = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };

        public ViewerForm(string filePath)
        {
            path = filePath;
            var fi = new FileInfo(path);
            length = fi.Length;

            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                sampleCount = fs.Read(sample, 0, sample.Length);

            encIndex = ViewerEncodings.Detect(sample, sampleCount);

            Text = $"{fi.Name} — AUREON FM";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(980, 640);
            MinimumSize = new Size(560, 360);
            KeyPreview = true;

            BuildUi();
            ThemeManager.Apply(this);
            StyleStripControls();
            AppTheme.Changed += OnThemeChanged;

            LoadText();
        }

        private void BuildUi()
        {
            text.Multiline = true;
            text.ReadOnly = true;
            text.WordWrap = false;
            text.ScrollBars = ScrollBars.Both;
            text.HideSelection = false;
            text.BorderStyle = BorderStyle.None;
            text.Font = new Font("Consolas", 10.5F);
            text.MaxLength = int.MaxValue;
            text.Dock = DockStyle.Fill;

            hex.Dock = DockStyle.Fill;
            hex.Visible = false;
            hex.OffsetChanged += off => { if (hexMode) UpdateInfo(); };

            var content = new Panel { Dock = DockStyle.Fill };
            content.Controls.Add(text);
            content.Controls.Add(hex);

            for (int i = 0; i < ViewerEncodings.All.Length; i++)
            {
                int idx = i;
                var item = new ToolStripMenuItem(ViewerEncodings.All[i].Name);
                item.Click += (s, e) => SetEncoding(idx);
                ddEnc.DropDownItems.Add(item);
            }

            btnMode.Click += (s, e) => ToggleMode();
            btnWrap.Click += (s, e) => ApplyWrap();
            btnMore.Click += (s, e) => LoadMore();

            findBox.ToolTipText = "Пошук (Ctrl+F). У hex-режимі: текст або байти, напр. 4D 5A";
            findBox.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { FindNext(e.Shift); e.SuppressKeyPress = true; }
            };
            btnPrev.ToolTipText = "Знайти назад (Shift+F3)";
            btnPrev.Click += (s, e) => FindNext(true);
            btnNext.ToolTipText = "Знайти далі (F3)";
            btnNext.Click += (s, e) => FindNext(false);

            strip.Items.AddRange(new ToolStripItem[]
            {
                btnMode, new ToolStripSeparator(), ddEnc, btnWrap, btnMore,
                new ToolStripSeparator(), findBox, btnPrev, btnNext
            });

            status.SizingGrip = false;
            status.Items.Add(info);

            // порядок додавання важливий: останній стає найзовнішнім
            Controls.Add(content);
            Controls.Add(status);
            Controls.Add(strip);
        }

        // Поле пошуку в ToolStrip не фарбується через ThemeManager — задаємо кольори вручну
        private void StyleStripControls()
        {
            var p = AppTheme.Current;
            findBox.TextBox.BackColor = p.Input;
            findBox.TextBox.ForeColor = p.Text;
            findBox.BorderStyle = BorderStyle.FixedSingle;
        }

        private void OnThemeChanged()
        {
            ThemeManager.Apply(this);
            StyleStripControls();
            hex.Invalidate();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            AppTheme.Changed -= OnThemeChanged;
            base.OnFormClosed(e);
        }

        // ---------- клавіші ----------

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            switch (e.KeyData)
            {
                case Keys.Escape:
                    if (findBox.Focused) FocusContent(); else Close();
                    break;
                case Keys.F2:
                    btnWrap.Checked = !btnWrap.Checked;
                    ApplyWrap();
                    break;
                case Keys.F3: FindNext(false); break;
                case Keys.Shift | Keys.F3: FindNext(true); break;
                case Keys.F4: ToggleMode(); break;
                case Keys.F6: LoadMore(); break;
                case Keys.F8: SetEncoding((encIndex + 1) % ViewerEncodings.All.Length); break;
                case Keys.Control | Keys.F:
                    findBox.Focus();
                    findBox.SelectAll();
                    break;
                case Keys.Control | Keys.G: GoTo(); break;
                default: return;
            }

            e.Handled = true;
            e.SuppressKeyPress = true;
        }

        private void FocusContent()
        {
            if (hexMode) hex.Focus(); else text.Focus();
        }

        // ---------- режими ----------

        private void ToggleMode()
        {
            hexMode = !hexMode;

            if (hexMode)
            {
                if (!hex.IsOpen) hex.Open(path);
                text.Visible = false;
                hex.Visible = true;
                hex.Focus();
                btnMode.Text = "Текст (F4)";
            }
            else
            {
                hex.Visible = false;
                text.Visible = true;
                text.Focus();
                btnMode.Text = "Hex (F4)";
            }

            btnWrap.Enabled = !hexMode;
            UpdateInfo();
        }

        private void SetEncoding(int index)
        {
            encIndex = index;
            if (hexMode) UpdateEncChecks();
            else LoadText();
            UpdateInfo();
        }

        private void UpdateEncChecks()
        {
            for (int i = 0; i < ddEnc.DropDownItems.Count; i++)
                ((ToolStripMenuItem)ddEnc.DropDownItems[i]).Checked = i == encIndex;
        }

        private void ApplyWrap()
        {
            text.WordWrap = btnWrap.Checked;
            text.ScrollBars = btnWrap.Checked ? ScrollBars.Vertical : ScrollBars.Both;
        }

        // ---------- текст ----------

        private void LoadText()
        {
            var enc = ViewerEncodings.All[encIndex].Create();
            decoder = enc.GetDecoder();
            textRead = ViewerEncodings.BomLength(encIndex, sample, sampleCount);

            text.Clear();
            AppendChunk();
            text.Select(0, 0);

            UpdateEncChecks();
            UpdateInfo();
        }

        // Дочитує наступні ChunkBytes байтів файлу в текстове поле
        private bool AppendChunk()
        {
            if (textRead >= length) return false;

            try
            {
                var buf = new byte[ChunkBytes];
                int n;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    fs.Seek(textRead, SeekOrigin.Begin);
                    n = fs.Read(buf, 0, buf.Length);
                }

                if (n <= 0) { textRead = length; return false; }

                var chars = new char[decoder.GetCharCount(buf, 0, n, false)];
                int c = decoder.GetChars(buf, 0, n, chars, 0, false);

                // TextBox розуміє лише CRLF
                string s = new string(chars, 0, c).Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");

                textRead += n;
                if (text.TextLength == 0) text.Text = s;
                else text.AppendText(s);
                return true;
            }
            catch (Exception ex)
            {
                info.Text = "Помилка читання: " + ex.Message;
                textRead = length;
                return false;
            }
        }

        private void LoadMore()
        {
            if (hexMode) return;
            if (AppendChunk()) UpdateInfo();
        }

        private void UpdateInfo()
        {
            if (hexMode)
            {
                long off = hex.CursorOffset;
                string b = off < length ? $" · байт 0x{hex.ByteAt(off):X2}" : "";
                info.Text = $"HEX · {FileOperations.FormatSize(length)} · зміщення 0x{off:X} ({off:N0}){b}";
            }
            else
            {
                string part = textRead < length ? $" · показано {FileOperations.FormatSize(textRead)} (F6 — ще)" : "";
                info.Text = $"{ViewerEncodings.All[encIndex].Name} · {FileOperations.FormatSize(length)}{part}";
            }

            btnMore.Enabled = !hexMode && textRead < length;
        }

        // ---------- пошук ----------

        // Шаблон байтів: "4D 5A" (або "0x4D") — інакше null, і шукаємо як текст
        private static byte[] HexPattern(string q)
        {
            q = q.Trim();
            bool forced = q.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (forced) q = q.Substring(2);

            var parts = q.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || (parts.Length < 2 && !forced)) return null;

            var bytes = new List<byte>();
            foreach (var part in parts)
            {
                if (part.Length != 2 ||
                    !byte.TryParse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                    return null;
                bytes.Add(b);
            }
            return bytes.ToArray();
        }

        private void FindNext(bool backwards)
        {
            string q = findBox.Text;
            if (string.IsNullOrEmpty(q)) { findBox.Focus(); return; }

            if (hexMode)
            {
                byte[] pat = HexPattern(q) ?? ViewerEncodings.All[encIndex].Create().GetBytes(q);
                long pos = hex.Find(pat, hex.CursorOffset + 1);

                if (pos < 0) info.Text = "Не знайдено: " + q;
                else hex.GoTo(pos, pat.Length);
                return;
            }

            string all = text.Text;
            int idx;

            if (backwards)
            {
                int s = text.SelectionStart;
                idx = s > 0 ? all.LastIndexOf(q, s - 1, StringComparison.OrdinalIgnoreCase) : -1;
                if (idx < 0 && all.Length > 0)
                    idx = all.LastIndexOf(q, all.Length - 1, StringComparison.OrdinalIgnoreCase);   // з кінця
            }
            else
            {
                int s = text.SelectionStart + text.SelectionLength;
                idx = all.IndexOf(q, s, StringComparison.OrdinalIgnoreCase);

                // не знайшли в завантаженому — дочитуємо файл
                while (idx < 0 && AppendChunk())
                {
                    all = text.Text;
                    idx = all.IndexOf(q, s, StringComparison.OrdinalIgnoreCase);
                }

                if (idx < 0 && s > 0)
                    idx = all.IndexOf(q, 0, StringComparison.OrdinalIgnoreCase);   // з початку
            }

            if (idx < 0) { info.Text = "Не знайдено: " + q; return; }

            text.Select(idx, q.Length);
            text.ScrollToCaret();
            UpdateInfo();
        }

        private void GoTo()
        {
            if (hexMode)
            {
                string s = Form1.Prompt.ShowDialog("Перейти до зміщення (hex, напр. 1F40 або 0x1F40):", "Перейти", "0x");
                if (string.IsNullOrWhiteSpace(s)) return;

                s = s.Trim();
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);

                if (long.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long off) &&
                    off >= 0 && off < length)
                    hex.GoTo(off);
                else
                    info.Text = "Некоректне зміщення";
            }
            else
            {
                string s = Form1.Prompt.ShowDialog("Номер рядка:", "Перейти", "1");
                if (!int.TryParse(s, out int line) || line < 1) return;

                // дочитуємо файл, поки потрібного рядка немає
                while (text.GetFirstCharIndexFromLine(line - 1) < 0 && AppendChunk()) { }

                int idx = text.GetFirstCharIndexFromLine(line - 1);
                if (idx >= 0)
                {
                    text.Select(idx, 0);
                    text.ScrollToCaret();
                    UpdateInfo();
                }
                else info.Text = "У файлі менше рядків";
            }
        }
    }
}