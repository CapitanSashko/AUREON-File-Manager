﻿using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Explorer
{
    // ---------- модель документа ----------
    internal sealed class EditorDoc
    {
        public string Path = "";
        public bool ReadOnly;
        public int EncIndex;
        public bool Bom;
        public string Eol = "\r\n";
        public byte[] Raw = Array.Empty<byte>();     // байти, з яких відкрито / які збережено востаннє
        public byte[] FirstRaw;                      // початковий вміст (для резервної копії)
        public long BaseSize;
        public DateTime BaseTime;
        public bool BackupDone;

        public bool Remote => Vfs.IsSftp(Path);
        public string Name => Vfs.IsVirtual(Path) ? Vfs.LastName(Path) : System.IO.Path.GetFileName(Path);
    }


    // ---------- читання, кодування, запис ----------
    internal static class EditorIO
    {
        public const long MaxBytes = 5L * 1024 * 1024;

        public sealed class Loaded
        {
            public byte[] Bytes = Array.Empty<byte>();
            public long Size;
            public DateTime Time;
            public bool ReadOnly;
        }

        private static string TooBig(long len) =>
            $"Файл завеликий для редактора ({FileOperations.FormatSize(len)}, ліміт 5 МБ).\nДля великих файлів використовуйте перегляд (F3).";

        public static Loaded Read(string path)
        {
            if (Vfs.IsSftp(path))
            {
                SftpPath.TryParse(path, out var conn, out var remote);
                return SftpManager.WithShared(conn, c =>
                {
                    var f = c.Get(remote);
                    if (f.IsDirectory) throw new IOException("Це папка.");
                    if (f.Length > MaxBytes) throw new IOException(TooBig(f.Length));

                    using var ms = new MemoryStream();
                    c.DownloadFile(remote, ms);
                    return new Loaded { Bytes = ms.ToArray(), Size = f.Length, Time = f.LastWriteTime };
                });
            }

            string local = path;
            bool ro = false;
            if (Vfs.IsVirtual(path))
            {
                local = Vfs.ExtractToTemp(path, MaxBytes)
                        ?? throw new IOException("Не вдалося розпакувати файл з архіву (завеликий або пошкоджений).");
                ro = true;   // зміни в архів із редактора не повертаються
            }

            var fi = new FileInfo(local);
            if (!fi.Exists) throw new FileNotFoundException("Файл не знайдено.", local);
            if (fi.Length > MaxBytes) throw new IOException(TooBig(fi.Length));

            return new Loaded { Bytes = File.ReadAllBytes(local), Size = fi.Length, Time = fi.LastWriteTime, ReadOnly = ro };
        }

        public static (bool Exists, long Size, DateTime Time) Stat(string path)
        {
            try
            {
                if (Vfs.IsSftp(path))
                {
                    var e = Vfs.Stat(path);
                    return e == null ? (false, 0, default) : (true, e.Size, e.Modified);
                }

                var fi = new FileInfo(path);
                return fi.Exists ? (true, fi.Length, fi.LastWriteTime) : (false, 0, default);
            }
            catch { return (false, 0, default); }
        }

        public static string Decode(byte[] bytes, int encIndex, out bool bom)
        {
            int skip = ViewerEncodings.BomLength(encIndex, bytes, bytes.Length);
            bom = skip > 0;
            return ViewerEncodings.All[encIndex].Create().GetString(bytes, skip, bytes.Length - skip);
        }

        private static byte[] Preamble(int i) => i switch
        {
            0 => new byte[] { 0xEF, 0xBB, 0xBF },
            1 => new byte[] { 0xFF, 0xFE },
            2 => new byte[] { 0xFE, 0xFF },
            _ => Array.Empty<byte>()
        };

        // Кидає EncoderFallbackException, якщо в тексті є символи, яких немає в кодуванні
        public static byte[] Encode(string text, int encIndex, bool bom)
        {
            var enc = (Encoding)ViewerEncodings.All[encIndex].Create().Clone();
            enc.EncoderFallback = EncoderFallback.ExceptionFallback;

            byte[] body = enc.GetBytes(text);
            byte[] pre = bom ? Preamble(encIndex) : Array.Empty<byte>();
            return pre.Concat(body).ToArray();
        }

        // Кінці рядків за більшістю; без рядків — «рідний» для місця файлу
        public static string DetectEol(string raw, bool remote)
        {
            int crlf = 0, lf = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] != '\n') continue;
                if (i > 0 && raw[i - 1] == '\r') crlf++; else lf++;
            }

            if (crlf == 0 && lf == 0) return remote ? "\n" : "\r\n";
            return crlf >= lf ? "\r\n" : "\n";
        }

        public static string Normalize(string raw) => raw.Replace("\r\n", "\n").Replace('\r', '\n');

        public static void Write(EditorDoc doc, byte[] data)
        {
            if (doc.Remote)
            {
                SftpPath.TryParse(doc.Path, out var conn, out var remote);
                SftpManager.WithShared(conn, c =>
                {
                    // резервна копія початкового вмісту — один раз за сеанс (запис іде на місці, щоб зберегти власника та права)
                    if (AppSettings.Current.EditorBackupRemote && !doc.BackupDone && doc.FirstRaw != null && c.Exists(remote))
                    {
                        try
                        {
                            using var bs = new MemoryStream(doc.FirstRaw);
                            c.UploadFile(bs, remote + ".bak", true);
                        }
                        catch { /* немає права створити .bak — зберігаємо без нього */ }
                        doc.BackupDone = true;
                    }

                    using var ms = new MemoryStream(data);
                    c.UploadFile(ms, remote, true);
                    return 0;
                });
                return;
            }

            string path = doc.Path;
            string tmp = path + ".~" + Guid.NewGuid().ToString("N").Substring(0, 8);

            File.WriteAllBytes(tmp, data);
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null, true);   // зберігає атрибути й права файлу
                else File.Move(tmp, path);
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }
    }

    // ---------- вкладка редактора ----------
    internal sealed class EditorPane : Panel
    {
        public readonly CodeEditor Rtb = new();      // ім'я збережено для сумісності з EditorForm
        public EditorDoc Doc { get; }
        public bool ForceDirty;

        public event Action StateChanged;

        public bool Dirty => Rtb.Modified || ForceDirty;

        public EditorPane(EditorDoc doc)
        {
            Doc = doc;

            Rtb.Dock = DockStyle.Fill;
            Rtb.ReadOnly = doc.ReadOnly;
            Rtb.WordWrap = AppSettings.Current.EditorWordWrap;
            Rtb.Font = CreateFont();
            Controls.Add(Rtb);

            Rtb.ContentChanged += (s, e) => StateChanged?.Invoke();
            Rtb.SelectionChanged += (s, e) => StateChanged?.Invoke();
            Rtb.ContextMenuStrip = BuildMenu();
        }

        public static Font CreateFont()
        {
            var s = AppSettings.Current;
            return new Font(s.EditorFont, (float)s.EditorFontSize);
        }

        private ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            var miUndo = (ToolStripMenuItem)m.Items.Add("Скасувати", null, (s, e) => Rtb.Undo());
            var miRedo = (ToolStripMenuItem)m.Items.Add("Повторити", null, (s, e) => Rtb.Redo());
            m.Items.Add(new ToolStripSeparator());
            var miCut = (ToolStripMenuItem)m.Items.Add("Вирізати", null, (s, e) => Rtb.Cut());
            var miCopy = (ToolStripMenuItem)m.Items.Add("Копіювати", null, (s, e) => Rtb.Copy());
            var miPaste = (ToolStripMenuItem)m.Items.Add("Вставити", null, (s, e) => Rtb.Paste());
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Виділити все", null, (s, e) => Rtb.SelectAll());
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Згорнути/розгорнути блок (Ctrl+Shift+[)", null, (s, e) => Rtb.ToggleFoldAtCaret());
            m.Items.Add("Згорнути всі блоки", null, (s, e) => Rtb.FoldAll());
            m.Items.Add("Розгорнути всі блоки (Ctrl+Shift+])", null, (s, e) => Rtb.UnfoldAll());

            m.Opening += (s, e) =>
            {
                bool sel = Rtb.SelectionLength > 0;
                miUndo.Enabled = Rtb.CanUndo;
                miRedo.Enabled = Rtb.CanRedo;
                miCut.Enabled = sel && !Rtb.ReadOnly;
                miCopy.Enabled = sel;
                miPaste.Enabled = !Rtb.ReadOnly;
            };
            return m;
        }

        public void ApplyColors()
        {
            BackColor = AppTheme.Current.Content;
            Rtb.ApplyTheme();
        }

        // Заміна тексту (завантаження / перечитування): історія скасування починається з нуля
        public void LoadText(string normalized)
        {
            Rtb.DocumentText = normalized;
            Rtb.ClearUndo();
            Rtb.Modified = false;
            ForceDirty = false;
            StateChanged?.Invoke();
        }

        // ---------- збереження ----------

        private byte[] EncodeOrAsk(IWin32Window owner)
        {
            string text = Rtb.Text.Replace("\n", Doc.Eol);
            try { return EditorIO.Encode(text, Doc.EncIndex, Doc.Bom); }
            catch (EncoderFallbackException)
            {
                string name = ViewerEncodings.All[Doc.EncIndex].Name;
                if (Dialogs.Show(owner,
                        $"У тексті є символи, яких немає в кодуванні «{name}».\nЗберегти файл у UTF-8?",
                        "Редактор", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                    return null;

                Doc.EncIndex = 0;
                Doc.Bom = false;
                return EditorIO.Encode(text, 0, false);
            }
        }

        // Файл змінили поза редактором — питаємо, чи перезаписувати
        private bool ConfirmOverwrite(IWin32Window owner, (bool Exists, long Size, DateTime Time) st)
        {
            if (!st.Exists) return true;
            if (st.Size == Doc.BaseSize && Math.Abs((st.Time - Doc.BaseTime).TotalSeconds) <= 2) return true;

            return Dialogs.Show(owner,
                $"Файл «{Doc.Name}» було змінено після відкриття (розмір чи дата інші).\n\n" +
                "Перезаписати його вашою версією?\n\n" +
                "Щоб зберегти окремо, виберіть «Ні» й скористайтесь «Зберегти як…».",
                "Конфлікт збереження", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
        }

        private void FinishSave(byte[] data, (bool Exists, long Size, DateTime Time) after)
        {
            Doc.Raw = data;
            Doc.BaseSize = after.Exists ? after.Size : data.Length;
            Doc.BaseTime = after.Exists ? after.Time : DateTime.Now;
            Rtb.Modified = false;
            ForceDirty = false;
            StateChanged?.Invoke();
        }

        public async Task<bool> SaveAsync(IWin32Window owner)
        {
            if (Doc.ReadOnly)
            {
                Dialogs.Show(owner, "Файл відкрито лише для читання (з архіву). Скористайтесь «Зберегти як…».",
                    "Редактор", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }

            var data = EncodeOrAsk(owner);
            if (data == null) return false;

            string path = Doc.Path;
            var st = await Task.Run(() => EditorIO.Stat(path));
            if (!ConfirmOverwrite(owner, st)) return false;

            try { await Task.Run(() => EditorIO.Write(Doc, data)); }
            catch (Exception ex)
            {
                Dialogs.Show(owner, "Не вдалося зберегти файл:\n" + ex.Message, "Редактор",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }

            var after = await Task.Run(() => EditorIO.Stat(path));
            FinishSave(data, after);
            return true;
        }

        // Для виходу з програми (без await у UI-потоці)
        public bool SaveBlocking(IWin32Window owner)
        {
            if (Doc.ReadOnly) return false;

            var data = EncodeOrAsk(owner);
            if (data == null) return false;

            if (!ConfirmOverwrite(owner, EditorIO.Stat(Doc.Path))) return false;

            try { EditorIO.Write(Doc, data); }
            catch (Exception ex)
            {
                Dialogs.Show(owner, "Не вдалося зберегти файл:\n" + ex.Message, "Редактор",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }

            FinishSave(data, EditorIO.Stat(Doc.Path));
            return true;
        }

        // «Зберегти як…» на локальний диск: документ далі працює з новим файлом
        public bool SaveAsLocal(IWin32Window owner, string newPath)
        {
            var data = EncodeOrAsk(owner);
            if (data == null) return false;

            try { File.WriteAllBytes(newPath, data); }
            catch (Exception ex)
            {
                Dialogs.Show(owner, "Не вдалося зберегти файл:\n" + ex.Message, "Редактор",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }

            Doc.Path = newPath;
            Doc.ReadOnly = false;
            Rtb.ReadOnly = false;
            Doc.FirstRaw = data;
            FinishSave(data, EditorIO.Stat(newPath));
            return true;
        }

    }

    // ---------- вікно редактора ----------
    internal sealed class EditorForm : Form
    {
        private readonly ThemedTabControl tabs = new() { Dock = DockStyle.Fill };
        private readonly ToolStrip strip = new() { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly Panel findPanel = new() { Dock = DockStyle.Top, Height = 72, Visible = false };
        private readonly TextBox findBox = new();
        private readonly TextBox replaceBox = new();
        private readonly CheckBox chkCase = new() { Text = "Регістр", AutoSize = true };
        private readonly CheckBox chkWord = new() { Text = "Слово", AutoSize = true };
        private readonly CheckBox chkRegex = new() { Text = "Regex", AutoSize = true };
        private readonly Label lblFind = new() { AutoSize = false };
        private readonly Label lblReplace = new() { Text = "Замінити:", AutoSize = true };
        private readonly Button btnReplace = new() { Text = "Замінити" };
        private readonly Button btnReplaceAll = new() { Text = "Усі" };
        private readonly StatusStrip status = new() { SizingGrip = false };
        private readonly ToolStripStatusLabel lblInfo = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly ToolStripStatusLabel lblPos = new();
        private readonly ToolStripDropDownButton ddEnc = new();
        private readonly ToolStripButton btnEol = new();
        private readonly ToolStripButton btnWrap = new("Перенос") { CheckOnClick = true };
        private readonly ToolStripButton btnBackup = new("Резервна копія .bak") { CheckOnClick = true, Checked = true };
        private bool closingConfirmed;
        private bool replaceVisible;

        public event Action<string> FileSaved;

        private EditorPane Cur => tabs.SelectedTab?.Tag as EditorPane;

        private IEnumerable<EditorPane> Panes() =>
            tabs.TabPages.Cast<TabPage>().Select(p => p.Tag as EditorPane).Where(p => p != null);

        private readonly ToolStripDropDownButton ddLang = new() { ToolTipText = "Мова підсвічування синтаксису" };

        // Кнопка вибору мови в рядку стану
        // Кнопка вибору мови та параметрів редактора в рядку стану
        private void InitLanguageMenu()
        {
            BuildLanguageMenu();
            ddLang.DropDownOpening += (s, e) => BuildLanguageMenu();
            status.Items.Insert(status.Items.IndexOf(btnEol), ddLang);
        }

        private void BuildLanguageMenu()
        {
            ddLang.DropDownItems.Clear();

            ToolStripMenuItem LangItem(SyntaxLanguage l)
            {
                var item = new ToolStripMenuItem(l.Name) { Checked = Cur != null && Cur.Rtb.Language == l };
                item.Click += (s, e) =>
                {
                    if (Cur == null) return;
                    Cur.Rtb.Language = l;
                    UpdateStatus();
                };
                return item;
            }

            foreach (var l in Syntax.All) ddLang.DropDownItems.Add(LangItem(l));

            var customLangs = Syntax.CustomLanguages();
            if (customLangs.Count > 0)
            {
                ddLang.DropDownItems.Add(new ToolStripSeparator());
                foreach (var l in customLangs) ddLang.DropDownItems.Add(LangItem(l));
            }

            ddLang.DropDownItems.Add(new ToolStripSeparator());

            ToolStripMenuItem Toggle(string text, bool value, Action<bool> set)
            {
                var item = new ToolStripMenuItem(text) { CheckOnClick = true, Checked = value };
                item.Click += (s, e) =>
                {
                    set(item.Checked);
                    AppSettings.Save();
                    foreach (var pane in Panes()) pane.Rtb.Invalidate();
                };
                return item;
            }

            var st = AppSettings.Current;
            ddLang.DropDownItems.Add(Toggle("Підсвічувати синтаксис", st.EditorHighlight, v => st.EditorHighlight = v));
            ddLang.DropDownItems.Add(Toggle("Показувати пробіли й табуляції", st.EditorShowWhitespace, v => st.EditorShowWhitespace = v));
            ddLang.DropDownItems.Add(Toggle("Автозакриття дужок і лапок", st.EditorAutoClose, v => st.EditorAutoClose = v));

            ddLang.DropDownItems.Add(new ToolStripSeparator());

            var fold = new ToolStripMenuItem("Згорнути всі блоки");
            fold.Click += (s, e) => Cur?.Rtb.FoldAll();
            ddLang.DropDownItems.Add(fold);

            var unfold = new ToolStripMenuItem("Розгорнути всі блоки");
            unfold.Click += (s, e) => Cur?.Rtb.UnfoldAll();
            ddLang.DropDownItems.Add(unfold);

            ddLang.DropDownItems.Add(new ToolStripSeparator());

            var open = new ToolStripMenuItem("Власні мови: відкрити теку…");
            open.Click += (s, e) =>
            {
                try
                {
                    Directory.CreateDirectory(Syntax.CustomDirectory);
                    System.Diagnostics.Process.Start("explorer.exe", Syntax.CustomDirectory);
                }
                catch (Exception ex) { Dialogs.Show(this, ex.Message, "Редактор", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };
            ddLang.DropDownItems.Add(open);
        }

        public EditorForm()
        {
            Text = "Редактор — AUREON FM";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(1000, 680);
            MinimumSize = new Size(640, 420);
            KeyPreview = true;

            BuildUi();
            InitLanguageMenu();
            ThemeManager.Apply(this);
            StyleExtras();
            AppTheme.Changed += OnThemeChanged;
            AppSettings.Changed += OnSettingsChanged;
        }

        // ---------- інтерфейс ----------

        private ToolStripButton Btn(string text, string tip, Action act)
        {
            var b = new ToolStripButton(text) { ToolTipText = tip };
            b.Click += (s, e) => act();
            return b;
        }

        private void BuildUi()
        {
            strip.Items.AddRange(new ToolStripItem[]
            {
                Btn("Зберегти", "Зберегти (Ctrl+S)", () => _ = SaveCurrentAsync()),
                Btn("Зберегти як…", "Зберегти як… (Ctrl+Shift+S)", SaveAs),
                Btn("Перечитати", "Перечитати з диска/сервера (Ctrl+R)", () => _ = ReloadAsync(Cur, false)),
                new ToolStripSeparator(),
                Btn("Знайти", "Пошук (Ctrl+F)", () => ShowFind(false)),
                Btn("Замінити", "Пошук і заміна (Ctrl+H)", () => ShowFind(true)),
                Btn("До рядка", "Перейти до рядка (Ctrl+G)", GoToLine),
                new ToolStripSeparator(),
                btnWrap,
                btnBackup
            });

            btnWrap.ToolTipText = "Перенос рядків";
            btnWrap.Click += (s, e) => { if (Cur != null) Cur.Rtb.WordWrap = btnWrap.Checked; };
            btnBackup.ToolTipText = "Для файлів на сервері: зберігати копію початкового вмісту як «ім'я.bak» при першому збереженні";
            btnBackup.Click += (s, e) => { AppSettings.Current.EditorBackupRemote = btnBackup.Checked; AppSettings.Save(); };

            // ----- панель пошуку -----
            findPanel.Controls.Add(new Label { Text = "Знайти:", Left = 12, Top = 11, AutoSize = true });
            findBox.SetBounds(86, 7, 280, 24);
            findBox.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { FindNext(e.Shift); e.SuppressKeyPress = true; }
            };

            var up = new Button { Text = "▲", Left = 372, Top = 6, Width = 32, Height = 26 };
            var down = new Button { Text = "▼", Left = 406, Top = 6, Width = 32, Height = 26 };
            up.Click += (s, e) => FindNext(true);
            down.Click += (s, e) => FindNext(false);

            chkCase.Location = new Point(448, 10);
            chkWord.Location = new Point(520, 10);
            chkRegex.Location = new Point(586, 10);
            lblFind.SetBounds(650, 11, 330, 20);

            lblReplace.Location = new Point(12, 43);
            replaceBox.SetBounds(86, 39, 280, 24);
            btnReplace.SetBounds(372, 38, 90, 26);
            btnReplaceAll.SetBounds(466, 38, 60, 26);
            btnReplace.Click += (s, e) => ReplaceCurrent();
            btnReplaceAll.Click += (s, e) => ReplaceAll();

            findPanel.Controls.AddRange(new Control[]
            {
                findBox, up, down, chkCase, chkWord, chkRegex, lblFind, lblReplace, replaceBox, btnReplace, btnReplaceAll
            });

            // ----- вкладки -----
            tabs.IsActivePanel = () => true;
            tabs.CloseRequested += idx => _ = CloseTabAsync(idx);
            tabs.SelectedIndexChanged += (s, e) => { SyncToolbarState(); UpdateStatus(); Cur?.Rtb.Focus(); };

            // ----- рядок стану -----
            ddEnc.ToolTipText = "Кодування файлу";
            for (int i = 0; i < ViewerEncodings.All.Length; i++)
            {
                int idx = i;
                var item = new ToolStripMenuItem(ViewerEncodings.All[i].Name);
                item.Click += (s, e) => ChangeEncoding(idx);
                ddEnc.DropDownItems.Add(item);
            }
            ddEnc.DropDownItems.Add(new ToolStripSeparator());
            var bom = new ToolStripMenuItem("Записувати BOM") { CheckOnClick = true };
            bom.Click += (s, e) =>
            {
                if (Cur == null) return;
                Cur.Doc.Bom = bom.Checked;
                Cur.ForceDirty = true;
                UpdateStatus();
            };
            ddEnc.DropDownItems.Add(bom);
            ddEnc.DropDownOpening += (s, e) =>
            {
                if (Cur == null) return;
                for (int i = 0; i < ViewerEncodings.All.Length; i++)
                    ((ToolStripMenuItem)ddEnc.DropDownItems[i]).Checked = i == Cur.Doc.EncIndex;
                bom.Checked = Cur.Doc.Bom;
            };

            btnEol.ToolTipText = "Кінці рядків (клік перемикає CRLF ⇄ LF)";
            btnEol.Click += (s, e) =>
            {
                if (Cur == null || Cur.Doc.ReadOnly) return;
                Cur.Doc.Eol = Cur.Doc.Eol == "\r\n" ? "\n" : "\r\n";
                Cur.ForceDirty = true;
                UpdateStatus();
            };

            status.Items.AddRange(new ToolStripItem[] { lblInfo, lblPos, btnEol, ddEnc });

            // порядок додавання важливий: останній стає найзовнішнім
            Controls.Add(tabs);
            Controls.Add(findPanel);
            Controls.Add(status);
            Controls.Add(strip);
        }

        private void StyleExtras()
        {
            foreach (var pane in Panes()) pane.ApplyColors();
            lblFind.ForeColor = AppTheme.Current.TextMuted;
        }

        private void OnThemeChanged()
        {
            ThemeManager.Apply(this);
            StyleExtras();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            AppTheme.Changed -= OnThemeChanged;
            AppSettings.Changed -= OnSettingsChanged;
            base.OnFormClosed(e);

        }

        private void OnSettingsChanged()
        {
            foreach (var pane in Panes())
            {
                pane.Rtb.Font = EditorPane.CreateFont();
                pane.Rtb.Invalidate();
            }
        }

        // ---------- відкриття ----------

        private void SetBusy(string text) => lblInfo.Text = text;

        public async Task OpenAsync(string path)
        {
            // файл уже відкритий — просто показуємо вкладку
            foreach (TabPage pg in tabs.TabPages)
            {
                if (pg.Tag is EditorPane existing &&
                    (Vfs.IsVirtual(path) ? Vfs.Same(existing.Doc.Path, path)
                        : string.Equals(existing.Doc.Path, path, StringComparison.OrdinalIgnoreCase)))
                {
                    tabs.SelectedTab = pg;
                    Activate();
                    return;
                }
            }

            SetBusy("Відкриття файлу…");
            EditorIO.Loaded loaded;
            try { loaded = await Task.Run(() => EditorIO.Read(path)); }
            catch (Exception ex)
            {
                SetBusy("");
                Dialogs.Show(this, ex.Message, "Редактор", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                if (tabs.TabCount == 0) Close();
                return;
            }

            int sample = Math.Min(loaded.Bytes.Length, 65536);
            int ei = sample == 0 ? 0 : ViewerEncodings.Detect(loaded.Bytes, sample);
            bool utf16 = ei == 1 || ei == 2;

            if (!utf16 && Array.IndexOf(loaded.Bytes, (byte)0, 0, sample) >= 0)
            {
                SetBusy("");
                Dialogs.Show(this, "Схоже, це двійковий файл. Для перегляду використовуйте F3 (режим hex).",
                    "Редактор", MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (tabs.TabCount == 0) Close();
                return;
            }

            string raw = EditorIO.Decode(loaded.Bytes, ei, out bool bom);

            var doc = new EditorDoc
            {
                Path = path,
                ReadOnly = loaded.ReadOnly,
                EncIndex = ei,
                Bom = bom,
                Eol = EditorIO.DetectEol(raw, Vfs.IsSftp(path)),
                Raw = loaded.Bytes,
                FirstRaw = loaded.Bytes,
                BaseSize = loaded.Size,
                BaseTime = loaded.Time
            };

            var pane = new EditorPane(doc) { Dock = DockStyle.Fill };
            var page = new TabPage(doc.Name) { Tag = pane };
            page.Controls.Add(pane);

            pane.StateChanged += () => { if (pane == Cur) UpdateStatus(); UpdateTabText(pane); };

            ThemeManager.Apply(page);
            pane.ApplyColors();
            pane.LoadText(EditorIO.Normalize(raw));
            pane.Rtb.Language = Syntax.Detect(doc.Name, raw);

            tabs.TabPages.Add(page);
            tabs.SelectedTab = page;

            SetBusy("");
            SyncToolbarState();
            UpdateStatus();
            pane.Rtb.Focus();
            Activate();
        }

        private void UpdateTabText(EditorPane pane)
        {
            foreach (TabPage pg in tabs.TabPages)
            {
                if (pg.Tag != pane) continue;

                string text = pane.Doc.Name + (pane.Dirty ? " ●" : "");
                if (pg.Text != text) { pg.Text = text; tabs.Invalidate(); }
            }
        }

        private void SyncToolbarState()
        {
            var pane = Cur;
            btnWrap.Checked = pane != null && pane.Rtb.WordWrap;
            btnBackup.Checked = AppSettings.Current.EditorBackupRemote;
        }

        private void UpdateStatus()
        {
            var pane = Cur;
            if (pane == null)
            {
                lblInfo.Text = lblPos.Text = ddEnc.Text = btnEol.Text = ddLang.Text = "";
                Text = "Редактор — AUREON FM";
                return;
            }

            var rtb = pane.Rtb;

            lblPos.Text = $"Рядок {rtb.CaretLine + 1}, стовпець {rtb.CaretColumn + 1}" +
                          (rtb.SelectionLength > 0 ? $"  ·  виділено {rtb.SelectionLength}" : "") +
                          $"  ·  рядків: {rtb.LineCount}";

            ddLang.Text = rtb.Language.Name;
            ddEnc.Text = ViewerEncodings.All[pane.Doc.EncIndex].Name.Split(' ')[0] + (pane.Doc.Bom ? " (BOM)" : "");
            btnEol.Text = pane.Doc.Eol == "\r\n" ? "CRLF" : "LF";

            string where = pane.Doc.Path;
            if (pane.Doc.ReadOnly) where += "  [лише читання]";
            lblInfo.Text = where;

            Text = $"{pane.Doc.Name}{(pane.Dirty ? " ●" : "")} — Редактор AUREON FM";
        }

        // ---------- збереження та закриття ----------

        private async Task SaveCurrentAsync()
        {
            var pane = Cur;
            if (pane == null) return;

            lblInfo.Text = "Збереження…";
            bool ok = await pane.SaveAsync(this);
            UpdateStatus();
            UpdateTabText(pane);

            if (ok)
            {
                lblInfo.Text = $"Збережено: {pane.Doc.Path}";
                FileSaved?.Invoke(pane.Doc.Path);
            }
        }

        private void SaveAs()
        {
            var pane = Cur;
            if (pane == null) return;

            using var dlg = new SaveFileDialog
            {
                FileName = pane.Doc.Name,
                OverwritePrompt = true,
                Title = "Зберегти як (на локальний диск)"
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            if (pane.SaveAsLocal(this, dlg.FileName))
            {
                UpdateTabText(pane);
                UpdateStatus();
                FileSaved?.Invoke(pane.Doc.Path);
            }
        }

        private async Task ReloadAsync(EditorPane pane, bool silent)
        {
            if (pane == null) return;

            if (!silent && pane.Dirty &&
                Dialogs.Show(this, "Незбережені зміни буде втрачено. Перечитати файл?", "Редактор",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;

            EditorIO.Loaded loaded;
            try { loaded = await Task.Run(() => EditorIO.Read(pane.Doc.Path)); }
            catch (Exception ex)
            {
                Dialogs.Show(this, ex.Message, "Редактор", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string raw = EditorIO.Decode(loaded.Bytes, pane.Doc.EncIndex, out bool bom);
            pane.Doc.Bom = bom;
            pane.Doc.Raw = loaded.Bytes;
            pane.Doc.FirstRaw = loaded.Bytes;
            pane.Doc.BackupDone = false;
            pane.Doc.BaseSize = loaded.Size;
            pane.Doc.BaseTime = loaded.Time;
            pane.Doc.Eol = EditorIO.DetectEol(raw, pane.Doc.Remote);
            pane.LoadText(EditorIO.Normalize(raw));

            UpdateStatus();
            pane.Rtb.Language = Syntax.Detect(pane.Doc.Name, pane.Rtb.DocumentText);
            UpdateTabText(pane);
            if (silent) lblInfo.Text = "Файл оновлено з диска.";
        }

        private async Task<bool> CloseTabAsync(int index)
        {
            if (index < 0 || index >= tabs.TabCount) return false;

            var page = tabs.TabPages[index];
            if (page.Tag is EditorPane pane && pane.Dirty)
            {
                var r = Dialogs.Show(this, $"Зберегти зміни у файлі «{pane.Doc.Name}»?", "Редактор",
                    MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);

                if (r == DialogResult.Cancel) return false;
                if (r == DialogResult.Yes)
                {
                    tabs.SelectedTab = page;
                    if (!await pane.SaveAsync(this)) return false;
                    FileSaved?.Invoke(pane.Doc.Path);
                }
            }

            tabs.TabPages.Remove(page);
            page.Dispose();

            if (tabs.TabCount == 0) { closingConfirmed = true; Close(); }
            return true;
        }

        // Для виходу з усієї програми: синхронне питання по кожному зміненому файлу
        public bool ConfirmCloseBlocking()
        {
            foreach (var pane in Panes().Where(p => p.Dirty).ToList())
            {
                var r = Dialogs.Show(this, $"Зберегти зміни у файлі «{pane.Doc.Name}»?", "Редактор",
                    MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);

                if (r == DialogResult.Cancel) return false;
                if (r == DialogResult.Yes)
                {
                    if (!pane.SaveBlocking(this)) return false;
                    FileSaved?.Invoke(pane.Doc.Path);
                }
            }

            closingConfirmed = true;
            return true;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!closingConfirmed && Panes().Any(p => p.Dirty))
            {
                e.Cancel = true;
                _ = ConfirmAndCloseAsync();
                return;
            }
            base.OnFormClosing(e);
        }

        private async Task ConfirmAndCloseAsync()
        {
            foreach (var pane in Panes().Where(p => p.Dirty).ToList())
            {
                var page = tabs.TabPages.Cast<TabPage>().First(pg => pg.Tag == pane);
                tabs.SelectedTab = page;

                var r = Dialogs.Show(this, $"Зберегти зміни у файлі «{pane.Doc.Name}»?", "Редактор",
                    MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);

                if (r == DialogResult.Cancel) return;
                if (r == DialogResult.Yes)
                {
                    if (!await pane.SaveAsync(this)) return;
                    FileSaved?.Invoke(pane.Doc.Path);
                }
            }

            closingConfirmed = true;
            Close();
        }

        // Повернулись у вікно: незмінений локальний файл підхоплює зміни з диска
        protected override async void OnActivated(EventArgs e)
        {
            base.OnActivated(e);

            var pane = Cur;
            if (pane == null || pane.Dirty || pane.Doc.Remote || pane.Doc.ReadOnly) return;

            string path = pane.Doc.Path;
            var st = await Task.Run(() => EditorIO.Stat(path));

            if (IsDisposed || pane != Cur || pane.Dirty) return;

            if (st.Exists && (st.Size != pane.Doc.BaseSize || Math.Abs((st.Time - pane.Doc.BaseTime).TotalSeconds) > 2))
                await ReloadAsync(pane, true);
        }

        // ---------- кодування ----------

        private void ChangeEncoding(int index)
        {
            var pane = Cur;
            if (pane == null || index == pane.Doc.EncIndex) return;

            if (!pane.Dirty)
            {
                // перечитуємо ті самі байти в іншому кодуванні
                string raw = EditorIO.Decode(pane.Doc.Raw, index, out bool bom);
                pane.Doc.EncIndex = index;
                pane.Doc.Bom = bom;
                pane.LoadText(EditorIO.Normalize(raw));
            }
            else
            {
                if (Dialogs.Show(this,
                        "Є незбережені зміни. Змінити кодування лише для збереження?\n(Текст на екрані не зміниться.)",
                        "Кодування", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;

                pane.Doc.EncIndex = index;
                pane.ForceDirty = true;
            }

            UpdateStatus();
            UpdateTabText(pane);
        }

        // ---------- пошук і заміна ----------

        private void ShowFind(bool withReplace)
        {
            var pane = Cur;
            if (pane == null) return;

            replaceVisible = withReplace;
            findPanel.Visible = true;
            findPanel.Height = withReplace ? 72 : 40;
            lblReplace.Visible = replaceBox.Visible = btnReplace.Visible = btnReplaceAll.Visible = withReplace;

            string sel = pane.Rtb.SelectedText;
            if (sel.Length > 0 && !sel.Contains('\n')) findBox.Text = sel;

            lblFind.Text = "";
            findBox.Focus();
            findBox.SelectAll();
        }

        private void HideFind()
        {
            findPanel.Visible = false;
            Cur?.Rtb.Focus();
        }

        private Regex BuildRegex()
        {
            string pat = chkRegex.Checked ? findBox.Text : Regex.Escape(findBox.Text);
            if (chkWord.Checked) pat = @"\b(?:" + pat + @")\b";

            var opts = RegexOptions.CultureInvariant | RegexOptions.Multiline;
            if (!chkCase.Checked) opts |= RegexOptions.IgnoreCase;
            return new Regex(pat, opts);
        }

        private Regex TryBuildRegex()
        {
            if (findBox.Text.Length == 0) return null;
            try { return BuildRegex(); }
            catch (ArgumentException ex)
            {
                lblFind.Text = "Помилка виразу: " + ex.Message;
                return null;
            }
        }

        private static Match NextNonEmpty(Regex rx, string text, int from)
        {
            var m = rx.Match(text, Math.Clamp(from, 0, text.Length));
            while (m.Success && m.Length == 0)
            {
                if (m.Index >= text.Length) return Match.Empty;
                m = rx.Match(text, m.Index + 1);
            }
            return m;
        }

        private bool FindNext(bool backwards)
        {
            var pane = Cur;
            var rx = TryBuildRegex();
            if (pane == null || rx == null) return false;

            var rtb = pane.Rtb;
            string text = rtb.DocumentText;
            Match m = Match.Empty;
            bool wrapped = false;

            if (!backwards)
            {
                m = NextNonEmpty(rx, text, rtb.SelectionStart + rtb.SelectionLength);
                if (!m.Success) { m = NextNonEmpty(rx, text, 0); wrapped = m.Success; }
            }
            else
            {
                int limit = rtb.SelectionStart;
                Match last = Match.Empty, any = Match.Empty;

                foreach (Match x in rx.Matches(text))
                {
                    if (x.Length == 0) continue;
                    any = x;
                    if (x.Index + x.Length <= limit) last = x; else break;
                }

                m = last.Success ? last : any;
                wrapped = !last.Success && any.Success;
            }

            if (!m.Success)
            {
                lblFind.Text = "Не знайдено";
                return false;
            }

            rtb.Select(m.Index, m.Length);
            rtb.ScrollToCaret();
            lblFind.Text = wrapped ? "Пошук продовжено з початку/кінця" : "";
            return true;
        }

        private void ReplaceCurrent()
        {
            var pane = Cur;
            var rx = TryBuildRegex();
            if (pane == null || rx == null || pane.Rtb.ReadOnly) return;

            var rtb = pane.Rtb;
            if (rtb.SelectionLength > 0)
            {
                string sel = rtb.SelectedText;
                var m = rx.Match(sel);
                if (m.Success && m.Index == 0 && m.Length == sel.Length)
                    rtb.SelectedText = chkRegex.Checked ? rx.Replace(sel, replaceBox.Text, 1) : replaceBox.Text;
            }

            FindNext(false);
        }

        private void ReplaceAll()
        {
            var pane = Cur;
            var rx = TryBuildRegex();
            if (pane == null || rx == null || pane.Rtb.ReadOnly) return;

            var rtb = pane.Rtb;
            string text = rtb.DocumentText;
            var matches = rx.Matches(text).Cast<Match>().Where(m => m.Length > 0).ToList();

            if (matches.Count == 0) { lblFind.Text = "Не знайдено"; return; }

            string Repl(Match m) => chkRegex.Checked ? m.Result(replaceBox.Text) : replaceBox.Text;

            var items = matches.Select(m => (m.Index, m.Length, Repl(m))).ToList();
            rtb.ReplaceRanges(items);

            lblFind.Text = $"Замінено: {matches.Count} (Ctrl+Z скасовує всі заміни разом)";
        }

        private void GoToLine()
        {
            var pane = Cur;
            if (pane == null) return;

            var rtb = pane.Rtb;
            string s = Form1.Prompt.ShowDialog($"Номер рядка (1–{rtb.LineCount}):", "Перейти до рядка",
                (rtb.CaretLine + 1).ToString());
            if (!int.TryParse(s, out int line)) return;

            rtb.GoToLine(Math.Clamp(line, 1, rtb.LineCount) - 1);
            rtb.Focus();
        }

        // ---------- клавіші ----------

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            switch (e.KeyData)
            {
                case Keys.Control | Keys.S: _ = SaveCurrentAsync(); break;
                case Keys.Control | Keys.Shift | Keys.S: SaveAs(); break;
                case Keys.Control | Keys.F: ShowFind(false); break;
                case Keys.Control | Keys.H: ShowFind(true); break;
                case Keys.Control | Keys.G: GoToLine(); break;
                case Keys.Control | Keys.R: _ = ReloadAsync(Cur, false); break;
                case Keys.Control | Keys.W: _ = CloseTabAsync(tabs.SelectedIndex); break;
                case Keys.F3: FindNext(false); break;
                case Keys.Shift | Keys.F3: FindNext(true); break;
                case Keys.Control | Keys.Tab:
                    if (tabs.TabCount > 1) tabs.SelectedIndex = (tabs.SelectedIndex + 1) % tabs.TabCount;
                    break;
                case Keys.Control | Keys.Shift | Keys.Tab:
                    if (tabs.TabCount > 1) tabs.SelectedIndex = (tabs.SelectedIndex + tabs.TabCount - 1) % tabs.TabCount;
                    break;
                case Keys.Escape:
                    if (findPanel.Visible) HideFind();
                    else return;
                    break;
                default: return;
            }

            e.Handled = true;
            e.SuppressKeyPress = true;
        }
    }

    // ---------- доступ із головного вікна ----------
    internal static class EditorManager
    {
        private static EditorForm form;

        // Файл збережено (шлях звичайний або sftp://…): головне вікно оновлює панелі
        public static event Action<string> Saved;

        public static void Open(Form owner, string path)
        {
            if (form == null || form.IsDisposed)
            {
                form = new EditorForm();
                form.Icon = owner?.Icon;
                form.FileSaved += p => Saved?.Invoke(p);
                form.FormClosed += (s, e) => form = null;
                form.Show(owner);
            }
            else
            {
                if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
                form.Activate();
            }

            _ = form.OpenAsync(path);
        }

        // true — можна закривати програму (зміни збережено, відхилено або їх немає)
        public static bool ConfirmCloseAll() =>
            form == null || form.IsDisposed || form.ConfirmCloseBlocking();
    }
}