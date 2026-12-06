using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace Explorer
{
    // Действия, которыми диалог управляет через главное окно
    internal sealed record SettingsActions(
        Action ClearRecent, Action CleanTemp, Action ForgetSecrets, Action Export, Func<bool> Import);

    // ===================== Параметри =====================
    internal sealed class SettingsDialog : AureonDialogBase
    {

        private readonly Dictionary<string, string> hk;          // робоча копія змін гарячих клавіш
        private TextBox txtHkSearch;
        private ListView lvHk;
        private Label lblHkInfo;
        private static readonly ThemeMode[] Modes = { ThemeMode.Aureon, ThemeMode.Dark, ThemeMode.Light, ThemeMode.System };

        private readonly AppSettingsData data;
        private readonly SettingsActions actions;
        private ThemeMode mode;
        private Color? accent;

        private readonly ListBox cats = new();
        private readonly Panel sidebar = new(), host = new(), bottom = new();
        private readonly List<Panel> pages = new();
        private readonly List<Label> hints = new();
        private readonly Label lblError = new();
        private readonly Button btnSave = new() { Text = "Зберегти" };
        private readonly Button btnCancel = new() { Text = "Скасувати", DialogResult = DialogResult.Cancel };

        private ComboBox cmbEditor, cmbTheme, cmbFont;
        private TextBox txtCustom, txtArgs;
        private Button btnBrowse;
        private CheckBox chkWrap, chkHighlight, chkWhitespace, chkAutoClose, chkBackup,
                         chkRestore, chkConfirm, chkTemp, chkToolbar, chkFkeys, chkPaste;
        private NumericUpDown numRecent, numList, numEdSize, numTermSize, numScroll, numParallel, numRemove, numResume, numRemoteLimit;
        private Panel swatch;
        private Label lblAccent;

        public AppSettingsData Result { get; private set; }
        public ThemeMode Mode => mode;
        public Color? Accent => accent;

        private int S(int v) => LogicalToDeviceUnits(v);

        public SettingsDialog(AppSettingsData settings, ThemeMode mode, Color? accent, SettingsActions actions)
        {
            data = settings;
            hk = new Dictionary<string, string>(settings.HotkeyOverrides ?? new Dictionary<string, string>());
            this.mode = mode;
            this.accent = accent;
            this.actions = actions;

            Caption = "Параметри";
            ClientSize = new Size(S(820), S(600));

            sidebar.Dock = DockStyle.Left;
            sidebar.Width = S(200);

            cats.Dock = DockStyle.Fill;
            cats.BorderStyle = BorderStyle.None;
            cats.DrawMode = DrawMode.OwnerDrawFixed;
            cats.IntegralHeight = false;
            cats.ItemHeight = S(42);
            cats.Items.AddRange(new object[] { "Загальні", "Вигляд", "Редактор", "Термінал", "Передачі та сервери", "Гарячі клавіші", "Перенесення" });
            cats.DrawItem += DrawCategory;
            cats.SelectedIndexChanged += (s, e) => ShowPage(cats.SelectedIndex);
            sidebar.Controls.Add(cats);

            bottom.Dock = DockStyle.Bottom;
            bottom.Height = S(64);

            lblError.SetBounds(S(20), S(20), S(420), S(24));
            lblError.ForeColor = Color.FromArgb(255, 90, 90);
            bottom.Controls.Add(lblError);

            int bw = S(120), bh = S(32);
            btnCancel.SetBounds(ClientSize.Width - S(22) - bw, S(16), bw, bh);
            btnSave.SetBounds(ClientSize.Width - S(22) - bw * 2 - S(8), S(16), bw, bh);
            btnSave.Click += (s, e) => Save();
            bottom.Controls.Add(btnSave);
            bottom.Controls.Add(btnCancel);

            host.Dock = DockStyle.Fill;

            // порядок додавання: Fill першим, решта стають зовнішніми
            Controls.Add(host);
            Controls.Add(sidebar);
            Controls.Add(bottom);

            AcceptButton = btnSave;
            CancelButton = btnCancel;

            BuildGeneral();
            BuildAppearance();
            BuildEditor();
            BuildTerminal();
            BuildTransfers();
            BuildHotkeys();
            BuildPortability();

            ApplyAureonTheme();
            Restyle();
            cats.SelectedIndex = 0;
        }

        // ---------- допоміжне для побудови ----------

        private Panel NewPage()
        {
            var p = new Panel
            {
                Dock = DockStyle.Fill,
                Visible = false,
                AutoScroll = true,
                Padding = new Padding(S(26), S(18), S(20), S(12))
            };
            host.Controls.Add(p);
            pages.Add(p);
            return p;
        }

        private void Heading(Panel pg, string text, ref int y)
        {
            pg.Controls.Add(new Label
            {
                Text = text,
                AutoSize = true,
                Left = 0,
                Top = y,
                Font = new Font("Segoe UI Semibold", 12F)
            });
            y += S(40);
        }

        private void Field(Panel pg, string label, Control c, ref int y, int width = 220, int x = 300)
        {
            pg.Controls.Add(new Label
            {
                Text = label,
                Left = 0,
                Top = y + S(4),
                Width = S(x) - S(12),
                Height = S(22),
                AutoEllipsis = true
            });
            c.SetBounds(S(x), y, S(width), S(26));
            pg.Controls.Add(c);
            y += S(38);
        }

        private CheckBox Check(Panel pg, string text, bool value, ref int y)
        {
            var c = new CheckBox { Text = text, Checked = value, AutoSize = true, Left = 0, Top = y };
            pg.Controls.Add(c);
            y += S(32);
            return c;
        }

        private Button ActionButton(Panel pg, string text, Action act, ref int y, int width = 300)
        {
            var b = new Button { Text = text, Left = 0, Top = y, Width = S(width), Height = S(32) };
            b.Click += (s, e) => act();
            pg.Controls.Add(b);
            y += S(44);
            return b;
        }

        private void Hint(Panel pg, string text, ref int y, int lines = 2)
        {
            var l = new Label
            {
                Text = text,
                Left = 0,
                Top = y,
                Width = S(540),
                Height = S(20 * lines)
            };
            hints.Add(l);
            pg.Controls.Add(l);
            y += S(20 * lines + 10);
        }

        private static NumericUpDown Num(decimal min, decimal max, decimal value, int decimals = 0, decimal inc = 1) =>
            new() { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), DecimalPlaces = decimals, Increment = inc };

        // ---------- сторінки ----------

        private void BuildHotkeys()
        {
            var pg = NewPage();
            pg.AutoScroll = false;

            int y = 0;
            Heading(pg, "Гарячі клавіші", ref y);

            txtHkSearch = new TextBox { PlaceholderText = "Пошук за назвою команди, розділом або клавішею…", BorderStyle = BorderStyle.FixedSingle };
            txtHkSearch.SetBounds(0, y, S(560), S(26));
            txtHkSearch.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            txtHkSearch.TextChanged += (s, e) => FillHotkeys();
            pg.Controls.Add(txtHkSearch);
            y += S(36);

            lvHk = new ListView
            {
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = false,
                HideSelection = false,
                BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 9.5F)
            };
            lvHk.Columns.Add("Команда", S(260));
            lvHk.Columns.Add("Розділ", S(100));
            lvHk.Columns.Add("Клавіші", S(190));
            lvHk.SetBounds(0, y, S(560), S(284));
            lvHk.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            UiHelpers.EnableDoubleBuffer(lvHk);
            ThemedViews.Attach(lvHk);
            lvHk.DoubleClick += (s, e) => HkAssign(false);
            pg.Controls.Add(lvHk);

            int by = y + S(294);
            void Btn(string text, int x, int w, Action act)
            {
                var b = new Button { Text = text, Left = S(x), Top = by, Width = S(w), Height = S(30), Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
                b.Click += (s, e) => act();
                pg.Controls.Add(b);
            }

            Btn("Призначити…", 0, 110, () => HkAssign(false));
            Btn("Додати…", 116, 90, () => HkAssign(true));
            Btn("Очистити", 212, 90, HkClear);
            Btn("Скинути", 308, 90, HkReset);
            Btn("Скинути все…", 404, 120, HkResetAll);

            lblHkInfo = new Label
            {
                Left = 0,
                Top = by + S(36),
                Width = S(560),
                Height = S(40),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            hints.Add(lblHkInfo);
            pg.Controls.Add(lblHkInfo);
            lblHkInfo.Text = "● — змінено. Enter, Esc, клавіші редактора, просмотрщика й SSH-терміналу не змінюються. " +
                             "Нова клавіша — з Ctrl або Alt (або F-клавіша, Delete, Insert, Space тощо).";

            FillHotkeys();
        }

        private CommandDef CurrentHk() => lvHk.SelectedItems.Count > 0 ? lvHk.SelectedItems[0].Tag as CommandDef : null;

        private void FillHotkeys(string keepId = null)
        {
            var eff = Hotkeys.Effective(hk);
            string q = txtHkSearch.Text.Trim();
            keepId ??= CurrentHk()?.Id;

            lvHk.BeginUpdate();
            try
            {
                lvHk.Items.Clear();
                foreach (var d in Hotkeys.All)
                {
                    string keys = string.Join(", ", eff[d.Id].Select(Hotkeys.Describe));

                    if (q.Length > 0 &&
                        !d.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase) &&
                        !d.Category.Contains(q, StringComparison.CurrentCultureIgnoreCase) &&
                        !keys.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                        continue;

                    var item = new ListViewItem((hk.ContainsKey(d.Id) ? "● " : "") + d.Title) { Tag = d };
                    item.SubItems.Add(d.Category);
                    item.SubItems.Add(keys.Length == 0 ? "— не призначено —" : keys);
                    lvHk.Items.Add(item);

                    if (d.Id == keepId) { item.Selected = true; item.EnsureVisible(); }
                }
            }
            finally { lvHk.EndUpdate(); }
        }

        private void HkAssign(bool add)
        {
            var def = CurrentHk();
            if (def == null) { lblHkInfo.Text = "Спочатку виберіть команду в списку."; return; }

            Keys key;
            using (var dlg = new KeyCaptureDialog(def.Title))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                key = dlg.Captured;
            }

            var eff = Hotkeys.Effective(hk);

            // клавіша вже належить іншій команді
            string owner = eff.FirstOrDefault(kv => kv.Key != def.Id && kv.Value.Contains(key)).Key;
            if (owner != null)
            {
                var od = Hotkeys.Find(owner);
                if (Dialogs.Show(this,
                        $"Клавішу {Hotkeys.Describe(key)} уже призначено команді «{od.Title}».\n\nЗабрати її в тієї команди й призначити тут?",
                        "Конфлікт клавіш", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                    return;

                Hotkeys.SetKeys(hk, owner, eff[owner].Where(k => k != key).ToArray());
                eff = Hotkeys.Effective(hk);
            }

            var next = add ? eff[def.Id].Concat(new[] { key }).Distinct().ToArray() : new[] { key };
            Hotkeys.SetKeys(hk, def.Id, next);

            lblHkInfo.Text = $"«{def.Title}»: {string.Join(", ", Hotkeys.Effective(hk)[def.Id].Select(Hotkeys.Describe))}.";
            FillHotkeys(def.Id);
        }

        private void HkClear()
        {
            var def = CurrentHk();
            if (def == null) return;

            Hotkeys.SetKeys(hk, def.Id, Array.Empty<Keys>());
            FillHotkeys(def.Id);
        }

        private void HkReset()
        {
            var def = CurrentHk();
            if (def == null) return;

            var eff = Hotkeys.Effective(hk);
            int taken = 0;

            // стандартні клавіші могли бути віддані іншим командам — повертаємо їх сюди
            foreach (var k in def.Defaults)
            {
                string owner = eff.FirstOrDefault(kv => kv.Key != def.Id && kv.Value.Contains(k)).Key;
                if (owner == null) continue;

                Hotkeys.SetKeys(hk, owner, eff[owner].Where(x => x != k).ToArray());
                eff = Hotkeys.Effective(hk);
                taken++;
            }

            hk.Remove(def.Id);
            lblHkInfo.Text = taken > 0
                ? $"Скинуто. Клавіші ({taken}) забрано в інших команд, яким їх було віддано."
                : "Скинуто до стандартних клавіш.";
            FillHotkeys(def.Id);
        }

        private void HkResetAll()
        {
            if (hk.Count == 0) { lblHkInfo.Text = "Усі клавіші вже стандартні."; return; }

            if (Dialogs.Show(this, "Скинути ВСІ гарячі клавіші до стандартних?", "Гарячі клавіші",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            hk.Clear();
            lblHkInfo.Text = "Усі клавіші скинуто.";
            FillHotkeys();
        }


        private void BuildGeneral()
        {
            var pg = NewPage();
            int y = 0;
            Heading(pg, "Загальні", ref y);

            cmbEditor = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            cmbEditor.Items.AddRange(new object[] { "Вбудований редактор", "Блокнот", "Інша програма" });
            cmbEditor.SelectedIndex = data.EditorKind == "notepad" ? 1 : data.EditorKind == "custom" ? 2 : 0;
            Field(pg, "Редактор за F4", cmbEditor, ref y, 240);

            txtCustom = new TextBox { Text = data.CustomEditor, BorderStyle = BorderStyle.FixedSingle };
            Field(pg, "Програма", txtCustom, ref y, 260);

            btnBrowse = new Button { Text = "…", Left = S(300) + S(268), Top = y - S(38), Width = S(34), Height = S(28) };
            btnBrowse.Click += (s, e) =>
            {
                using var dlg = new OpenFileDialog { Title = "Редактор", Filter = "Програми (*.exe)|*.exe|Усі файли|*.*" };
                if (dlg.ShowDialog(this) == DialogResult.OK) txtCustom.Text = dlg.FileName;
            };
            pg.Controls.Add(btnBrowse);

            txtArgs = new TextBox { Text = data.CustomEditorArgs, BorderStyle = BorderStyle.FixedSingle };
            Field(pg, "Аргументи", txtArgs, ref y, 260);

            Hint(pg, "{file} — шлях до файлу. Для файлів із сервера зміни після збереження повертаються на сервер автоматично.", ref y);

            void EnableCustom()
            {
                bool c = cmbEditor.SelectedIndex == 2;
                txtCustom.Enabled = txtArgs.Enabled = btnBrowse.Enabled = c;
            }
            cmbEditor.SelectedIndexChanged += (s, e) => EnableCustom();
            EnableCustom();

            chkRestore = Check(pg, "Відновлювати вкладки й папки при запуску", data.RestoreSession, ref y);
            chkConfirm = Check(pg, "Підтверджувати видалення в кошик", data.ConfirmRecycleDelete, ref y);
            chkTemp = Check(pg, "Очищати тимчасові файли (архіви, сервери) при виході", data.CleanTempOnExit, ref y);

            numRecent = Num(5, 200, data.RecentCount);
            Field(pg, "Недавніх папок у Ctrl+Q", numRecent, ref y, 90);

            y += S(6);
            ActionButton(pg, "Очистити список недавніх папок", () => { actions.ClearRecent(); }, ref y);
            ActionButton(pg, "Очистити тимчасові файли зараз", () => { actions.CleanTemp(); }, ref y);
        }

        private void BuildAppearance()
        {
            var pg = NewPage();
            int y = 0;
            Heading(pg, "Вигляд", ref y);

            cmbTheme = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            cmbTheme.Items.AddRange(new object[] { "AUREON", "Темна", "Світла", "Як у системі" });
            cmbTheme.SelectedIndex = Math.Max(0, Array.IndexOf(Modes, mode));
            cmbTheme.SelectedIndexChanged += (s, e) => mode = Modes[Math.Max(0, cmbTheme.SelectedIndex)];
            Field(pg, "Тема оформлення", cmbTheme, ref y, 200);

            // акцентний колір
            pg.Controls.Add(new Label { Text = "Акцентний колір", Left = 0, Top = y + S(4), Width = S(288), Height = S(22) });
            swatch = new Panel { Left = S(300), Top = y, Width = S(28), Height = S(28) };
            pg.Controls.Add(swatch);

            var btnPick = new Button { Text = "Змінити…", Left = S(340), Top = y - S(1), Width = S(110), Height = S(30) };
            btnPick.Click += (s, e) =>
            {
                var c = PickerDialogs.PickColor(this, accent ?? AppTheme.Current.Accent);
                if (c.HasValue) { accent = c.Value; UpdateAccentView(); }
            };
            var btnDef = new Button { Text = "За темою", Left = S(458), Top = y - S(1), Width = S(110), Height = S(30) };
            btnDef.Click += (s, e) => { accent = null; UpdateAccentView(); };
            pg.Controls.Add(btnPick);
            pg.Controls.Add(btnDef);

            lblAccent = new Label { Left = S(300), Top = y + S(34), Width = S(300), Height = S(20) };
            hints.Add(lblAccent);
            pg.Controls.Add(lblAccent);
            y += S(64);

            numList = Num(8, 16, (decimal)data.ListFontSize, 1, 0.5m);
            Field(pg, "Розмір шрифту списків файлів", numList, ref y, 90);

            chkToolbar = Check(pg, "Показувати панель інструментів", data.ShowToolbar, ref y);
            chkFkeys = Check(pg, "Показувати рядок F-клавіш внизу", data.ShowFunctionBar, ref y);

            Hint(pg, "Тема й колір застосовуються після «Зберегти». Розмір шрифту діє на всі вкладки відразу.", ref y);
        }

        private void BuildEditor()
        {
            var pg = NewPage();
            int y = 0;
            Heading(pg, "Редактор (F4)", ref y);

            cmbFont = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            var fonts = MonospaceFonts();
            if (!fonts.Contains(data.EditorFont, StringComparer.OrdinalIgnoreCase)) fonts.Insert(0, data.EditorFont);
            foreach (var f in fonts) cmbFont.Items.Add(f);
            cmbFont.SelectedItem = fonts.First(f => string.Equals(f, data.EditorFont, StringComparison.OrdinalIgnoreCase));
            Field(pg, "Шрифт (лише моноширинні)", cmbFont, ref y, 260);

            numEdSize = Num(8, 28, (decimal)data.EditorFontSize, 1, 0.5m);
            Field(pg, "Розмір шрифту", numEdSize, ref y, 90);

            chkWrap = Check(pg, "Переносити рядки за замовчуванням", data.EditorWordWrap, ref y);
            chkHighlight = Check(pg, "Підсвічувати синтаксис і парні дужки", data.EditorHighlight, ref y);
            chkWhitespace = Check(pg, "Показувати пробіли й табуляції", data.EditorShowWhitespace, ref y);
            chkAutoClose = Check(pg, "Автоматично закривати дужки й лапки", data.EditorAutoClose, ref y);
            chkBackup = Check(pg, "Резервна копія «ім'я.bak» на сервері при першому збереженні", data.EditorBackupRemote, ref y);

            Hint(pg, "Параметри застосовуються до відкритих вкладок одразу. Власні мови підсвічування — у теці " +
                     "%AppData%\\TwopanePlus\\syntax (кнопка мови в рядку стану редактора).", ref y, 3);
        }

        private void BuildTerminal()
        {
            var pg = NewPage();
            int y = 0;
            Heading(pg, "Термінал SSH", ref y);

            numTermSize = Num(7, 28, (decimal)data.TerminalFontSize, 1, 0.5m);
            Field(pg, "Розмір шрифту", numTermSize, ref y, 90);

            numScroll = Num(500, 50000, data.TerminalScrollback, 0, 500);
            Field(pg, "Глибина історії, рядків", numScroll, ref y, 110);

            chkPaste = Check(pg, "Питати підтвердження при вставці кількох рядків", data.TerminalConfirmMultiPaste, ref y);

            Hint(pg, "Розмір шрифту діє для нових сесій; історія — для нових і для вже відкритих при наступному переповненні. " +
                     "У самому терміналі розмір змінюється Ctrl+коліщатко.", ref y, 3);
        }

        private void BuildTransfers()
        {
            var pg = NewPage();
            int y = 0;
            Heading(pg, "Передачі та сервери", ref y);

            numParallel = Num(1, 3, data.ParallelTransfers);
            Field(pg, "Передач одночасно", numParallel, ref y, 80);

            numRemove = Num(0, 3600, data.AutoRemoveSeconds);
            Field(pg, "Прибирати успішні через, с (0 — ніколи)", numRemove, ref y, 100);

            numResume = Num(1, 4096, data.ResumeThresholdMB);
            Field(pg, "Докачувати файли від, МБ", numResume, ref y, 100);

            numRemoteLimit = Num(1, 500, data.RemoteOpenLimitMB);
            Field(pg, "Макс. розмір файлу з сервера для відкриття, МБ", numRemoteLimit, ref y, 100);

            Hint(pg, "Більші файли з сервера відкривайте копіюванням на диск (F5).", ref y);

            y += S(6);
            ActionButton(pg, "Забути збережені паролі та passphrase…", () => { actions.ForgetSecrets(); }, ref y, 340);
        }

        private void BuildPortability()
        {
            var pg = NewPage();
            int y = 0;
            Heading(pg, "Перенесення налаштувань", ref y);

            Hint(pg, "Експорт зберігає налаштування, тему, обране та список підключень SFTP в один файл — " +
                     "щоб перенести програму на інший комп'ютер або зробити копію.", ref y, 3);

            ActionButton(pg, "Експортувати налаштування…", () => { actions.Export(); }, ref y, 300);
            ActionButton(pg, "Імпортувати налаштування…", () =>
            {
                if (actions.Import()) DialogResult = DialogResult.Abort;   // імпорт уже застосований
            }, ref y, 300);

            Hint(pg, "Паролі, passphrase та відбитки ключів серверів НЕ експортуються: паролі прив'язані до вашої облікової " +
                     "записи Windows, а відбитки безпечніше підтвердити заново під час першого підключення.", ref y, 4);
            Hint(pg, "Експорт і імпорт діють на вже збережені налаштування (незбережені зміни в цьому вікні не враховуються).", ref y, 2);
        }

        // ---------- допоміжне ----------

        private static List<string> MonospaceFonts()
        {
            var list = new List<string>();
            using var bmp = new Bitmap(1, 1);
            using var g = Graphics.FromImage(bmp);

            foreach (var fam in FontFamily.Families)
            {
                try
                {
                    if (!fam.IsStyleAvailable(FontStyle.Regular)) continue;

                    using var f = new Font(fam, 12f);
                    var flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
                    int w1 = TextRenderer.MeasureText(g, "iiiiii", f, new Size(int.MaxValue, int.MaxValue), flags).Width;
                    int w2 = TextRenderer.MeasureText(g, "WWWWWW", f, new Size(int.MaxValue, int.MaxValue), flags).Width;
                    if (w1 > 0 && w1 == w2) list.Add(fam.Name);
                }
                catch { }
            }

            if (list.Count == 0) list.Add("Consolas");
            return list.OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private void ShowPage(int index)
        {
            for (int i = 0; i < pages.Count; i++) pages[i].Visible = i == index;
            lblError.Text = "";
        }

        private void UpdateAccentView()
        {
            var shown = accent ?? AppTheme.Current.Accent;
            swatch.BackColor = shown;
            lblAccent.Text = accent.HasValue ? $"#{shown.R:X2}{shown.G:X2}{shown.B:X2}" : "колір самої теми";
        }

        private void Restyle()
        {
            var p = AppTheme.Current;

            sidebar.BackColor = p.Menu;
            cats.BackColor = p.Menu;
            foreach (var h in hints) h.ForeColor = p.TextMuted;

            double luma = 0.299 * p.Accent.R + 0.587 * p.Accent.G + 0.114 * p.Accent.B;
            btnSave.BackColor = p.Accent;
            btnSave.ForeColor = luma > 150 ? Color.Black : Color.White;
            btnSave.FlatAppearance.BorderColor = p.Accent;
            btnSave.FlatAppearance.MouseOverBackColor = Palette.Mix(p.Accent, Color.White, 0.18);
            btnSave.FlatAppearance.MouseDownBackColor = Palette.Mix(p.Accent, Color.Black, 0.18);

            UpdateAccentView();
        }

        private void DrawCategory(object s, DrawItemEventArgs e)
        {
            if (e.Index < 0) return;

            var p = AppTheme.Current;
            var g = e.Graphics;
            bool sel = (e.State & DrawItemState.Selected) != 0;

            using (var b = new SolidBrush(sel ? Palette.Mix(p.Menu, p.Accent, 0.22) : p.Menu))
                g.FillRectangle(b, e.Bounds);

            if (sel)
            {
                using var ab = new SolidBrush(p.Accent);
                g.FillRectangle(ab, e.Bounds.X, e.Bounds.Y + 8, 3, e.Bounds.Height - 16);
            }

            TextRenderer.DrawText(g, cats.Items[e.Index].ToString(), Font,
                new Rectangle(e.Bounds.X + S(20), e.Bounds.Y, e.Bounds.Width - S(24), e.Bounds.Height),
                sel ? p.Text : p.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }

        // ---------- збереження ----------

        private void Save()
        {
            if (cmbEditor.SelectedIndex == 2 && !File.Exists(txtCustom.Text.Trim()))
            {
                cats.SelectedIndex = 0;
                lblError.Text = "Вкажіть існуючий файл програми для редактора.";
                return;
            }

            var d = data.Clone();
            d.EditorKind = cmbEditor.SelectedIndex switch { 1 => "notepad", 2 => "custom", _ => "internal" };
            d.CustomEditor = txtCustom.Text.Trim();
            d.CustomEditorArgs = txtArgs.Text;
            d.RestoreSession = chkRestore.Checked;
            d.ConfirmRecycleDelete = chkConfirm.Checked;
            d.CleanTempOnExit = chkTemp.Checked;
            d.RecentCount = (int)numRecent.Value;

            d.ListFontSize = (double)numList.Value;
            d.ShowToolbar = chkToolbar.Checked;
            d.ShowFunctionBar = chkFkeys.Checked;

            d.EditorFont = cmbFont.SelectedItem?.ToString() ?? "Consolas";
            d.EditorFontSize = (double)numEdSize.Value;
            d.EditorWordWrap = chkWrap.Checked;
            d.EditorHighlight = chkHighlight.Checked;
            d.EditorShowWhitespace = chkWhitespace.Checked;
            d.EditorAutoClose = chkAutoClose.Checked;
            d.EditorBackupRemote = chkBackup.Checked;

            d.TerminalFontSize = (double)numTermSize.Value;
            d.TerminalScrollback = (int)numScroll.Value;
            d.TerminalConfirmMultiPaste = chkPaste.Checked;

            d.ParallelTransfers = (int)numParallel.Value;
            d.AutoRemoveSeconds = (int)numRemove.Value;
            d.ResumeThresholdMB = (int)numResume.Value;
            d.RemoteOpenLimitMB = (int)numRemoteLimit.Value;

            Result = d;
            d.HotkeyOverrides = new Dictionary<string, string>(hk);
            DialogResult = DialogResult.OK;
        }
    }

    // ===================== Імпорт: що застосувати =====================
    internal sealed class ImportDialog : AureonDialogBase
    {
        private readonly CheckBox chkSettings = new() { AutoSize = true, Checked = true };
        private readonly CheckBox chkBookmarks = new() { AutoSize = true, Checked = true };
        private readonly CheckBox chkConnections = new() { AutoSize = true, Checked = true };
        private readonly CheckBox chkOverwrite = new() { AutoSize = true, Text = "Замінити підключення з тими самими назвами" };
        private readonly Button btnOk = new() { Text = "Імпортувати", DialogResult = DialogResult.OK };
        private readonly Button btnCancel = new() { Text = "Скасувати", DialogResult = DialogResult.Cancel };
        private readonly List<Label> hints = new();

        public bool ImportSettings => chkSettings.Checked;
        public bool ImportBookmarks => chkBookmarks.Checked;
        public bool ImportConnections => chkConnections.Checked;
        public bool Overwrite => chkOverwrite.Checked;

        private int S(int v) => LogicalToDeviceUnits(v);

        public ImportDialog(SettingsBundle b)
        {
            Caption = "Імпорт налаштувань";
            ClientSize = new Size(S(540), S(380));

            int pad = S(24);
            int y = TitleHeight + S(18);

            string when = DateTime.TryParse(b.Exported, out var dt) ? dt.ToString("dd.MM.yyyy HH:mm") : "невідомо";
            var info = new Label { Text = $"Файл створено: {when}", Left = pad, Top = y, Width = ClientSize.Width - pad * 2, Height = S(22) };
            hints.Add(info);
            Controls.Add(info);
            y += S(36);

            chkSettings.Text = "Налаштування програми, тема й акцентний колір";
            chkBookmarks.Text = $"Обране: {b.Bookmarks.Count} папок (додаються до наявних)";
            chkConnections.Text = $"Підключення SFTP: {b.Connections.Count}";

            foreach (var c in new[] { chkSettings, chkBookmarks, chkConnections })
            {
                c.Left = pad;
                c.Top = y;
                Controls.Add(c);
                y += S(32);
            }

            chkBookmarks.Enabled = b.Bookmarks.Count > 0;
            chkConnections.Enabled = b.Connections.Count > 0;
            chkBookmarks.Checked = b.Bookmarks.Count > 0;
            chkConnections.Checked = b.Connections.Count > 0;

            chkOverwrite.Left = pad + S(24);
            chkOverwrite.Top = y;
            Controls.Add(chkOverwrite);
            chkConnections.CheckedChanged += (s, e) => chkOverwrite.Enabled = chkConnections.Checked;
            y += S(40);

            var note = new Label
            {
                Text = "Паролі та відбитки ключів серверів у файлі відсутні: пароль запитають, а ключ сервера потрібно буде підтвердити " +
                       "під час першого підключення.",
                Left = pad,
                Top = y,
                Width = ClientSize.Width - pad * 2,
                Height = S(60)
            };
            hints.Add(note);
            Controls.Add(note);

            int bw = S(120), bh = S(32);
            int by = ClientSize.Height - S(52);
            btnCancel.SetBounds(ClientSize.Width - pad - bw, by, bw, bh);
            btnOk.SetBounds(ClientSize.Width - pad - bw * 2 - S(8), by, bw, bh);
            Controls.Add(btnOk);
            Controls.Add(btnCancel);
            AcceptButton = btnOk;
            CancelButton = btnCancel;

            ApplyAureonTheme();

            var p = AppTheme.Current;
            foreach (var h in hints) h.ForeColor = p.TextMuted;
            double luma = 0.299 * p.Accent.R + 0.587 * p.Accent.G + 0.114 * p.Accent.B;
            btnOk.BackColor = p.Accent;
            btnOk.ForeColor = luma > 150 ? Color.Black : Color.White;
            btnOk.FlatAppearance.BorderColor = p.Accent;
        }
    }
}
