using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Explorer
{
    // Живий перегляд syslog з фільтрами
    internal sealed class SyslogForm : Form
    {
        private static SyslogForm instance;

        public static void ShowWindow(Form owner, Action<string> openFolder)
        {
            if (instance == null || instance.IsDisposed)
            {
                instance = new SyslogForm(openFolder) { Icon = owner?.Icon };
                instance.Show(owner);
            }
            else
            {
                if (instance.WindowState == FormWindowState.Minimized) instance.WindowState = FormWindowState.Normal;
                instance.Activate();
            }
        }

        private readonly Action<string> openFolder;
        private readonly ToolStrip strip = new() { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripButton btnToggle = new();
        private readonly ToolStripButton btnPause = new("Пауза") { CheckOnClick = true };
        private readonly ToolStripButton btnAuto = new("Автопрокрутка") { CheckOnClick = true, Checked = true };
        private readonly ToolStripLabel lblState = new();
        private readonly Panel filters = new() { Dock = DockStyle.Top, Height = 42 };
        private readonly ComboBox cmbHost = new() { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox cmbSev = new() { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox txtFilter = new();
        private readonly CheckBox chkRegex = new() { Text = "Regex", AutoSize = true };
        private readonly Label lblCount = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleRight };
        private readonly ListView list = new();
        private readonly StatusStrip status = new() { SizingGrip = false };
        private readonly ToolStripStatusLabel lblInfo = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly System.Windows.Forms.Timer timer = new() { Interval = 250 };
        private readonly ConcurrentQueue<SyslogMessage> pending = new();
        private readonly List<SyslogMessage> all = new();
        private readonly List<string> hostKeys = new();
        private List<SyslogMessage> view = new();
        private Regex rx;
        private bool frozen;

        private SyslogForm(Action<string> openFolder)
        {
            this.openFolder = openFolder;

            Text = "Syslog — AUREON FM";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(1180, 640);
            MinimumSize = new Size(760, 420);

            BuildUi();
            ThemeManager.Apply(this);
            AppTheme.Changed += OnTheme;

            all.AddRange(SyslogServer.Snapshot());
            foreach (var m in all) AddHost(m);
            Rebuild();
            UpdateState();

            SyslogServer.MessageReceived += OnMessage;
            SyslogServer.StateChanged += OnStateChanged;
            timer.Tick += (s, e) => Drain();
            timer.Start();
        }

        private void OnMessage(SyslogMessage m) => pending.Enqueue(m);

        private void OnStateChanged()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(new Action(UpdateState)); } catch { }
        }

        private void OnTheme()
        {
            ThemeManager.Apply(this);
            list.Invalidate();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            AppTheme.Changed -= OnTheme;
            SyslogServer.MessageReceived -= OnMessage;
            SyslogServer.StateChanged -= OnStateChanged;
            base.OnFormClosed(e);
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
            btnToggle.Click += (s, e) => ToggleServer();
            btnPause.Click += (s, e) => SetFrozen(btnPause.Checked);

            strip.Items.AddRange(new ToolStripItem[]
            {
                btnToggle, lblState, new ToolStripSeparator(),
                btnPause, btnAuto,
                Btn("Очистити", "Очистити перегляд (файли логів не змінюються)", ClearView),
                new ToolStripSeparator(),
                Btn("Тека логів", "Відкрити теку з файлами логів у файловій панелі", () => OpenLogFolder()),
                Btn("Зберегти вид…", "Зберегти показані рядки у файл", ExportView),
                Btn("Налаштування…", "Порт, інтерфейс, тека та термін зберігання", ShowSettings)
            });

            // ----- фільтри -----
            filters.Controls.Add(new Label { Text = "Джерело:", Left = 12, Top = 12, AutoSize = true });
            cmbHost.SetBounds(78, 8, 230, 24);
            cmbHost.Items.Add("Усі джерела");
            cmbHost.SelectedIndex = 0;

            filters.Controls.Add(new Label { Text = "Рівень:", Left = 322, Top = 12, AutoSize = true });
            cmbSev.SetBounds(376, 8, 190, 24);
            cmbSev.Items.AddRange(new object[]
            {
                "Усі рівні", "Помилки й гірше", "Попередження й гірше", "Увага й гірше", "Інформація й гірше"
            });
            cmbSev.SelectedIndex = 0;

            filters.Controls.Add(new Label { Text = "Текст:", Left = 580, Top = 12, AutoSize = true });
            txtFilter.SetBounds(628, 8, 260, 24);
            txtFilter.PlaceholderText = "підрядок або регулярний вираз";
            chkRegex.Location = new Point(896, 10);
            lblCount.SetBounds(960, 10, 210, 22);
            lblCount.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            filters.Controls.AddRange(new Control[] { cmbHost, cmbSev, txtFilter, chkRegex, lblCount });

            cmbHost.SelectedIndexChanged += (s, e) => Rebuild();
            cmbSev.SelectedIndexChanged += (s, e) => Rebuild();
            txtFilter.TextChanged += (s, e) => Rebuild();
            chkRegex.CheckedChanged += (s, e) => Rebuild();

            // ----- список -----
            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.VirtualMode = true;
            list.FullRowSelect = true;
            list.MultiSelect = true;
            list.HideSelection = false;
            list.BorderStyle = BorderStyle.None;
            list.Font = new Font("Consolas", 9.5F);
            list.Columns.Add("Час", 110);
            list.Columns.Add("Джерело", 190);
            list.Columns.Add("Рівень", 80);
            list.Columns.Add("Тег", 170);
            list.Columns.Add("Повідомлення", 600);
            UiHelpers.EnableDoubleBuffer(list);
            ThemedViews.Attach(list);

            list.RetrieveVirtualItem += OnRetrieve;
            list.DoubleClick += (s, e) => ShowDetails();
            list.KeyDown += (s, e) =>
            {
                if (e.Control && e.KeyCode == Keys.C) { CopySelected(); e.Handled = true; e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Enter) { ShowDetails(); e.Handled = true; e.SuppressKeyPress = true; }
            };
            list.Resize += (s, e) =>
            {
                int others = 0;
                for (int i = 0; i < list.Columns.Count - 1; i++) others += list.Columns[i].Width;
                list.Columns[list.Columns.Count - 1].Width = Math.Max(200, list.ClientSize.Width - others - SystemInformation.VerticalScrollBarWidth);
            };

            status.Items.Add(lblInfo);

            Controls.Add(list);
            Controls.Add(status);
            Controls.Add(filters);
            Controls.Add(strip);
        }

        // ---------- керування сервером ----------

        private void ToggleServer()
        {
            try
            {
                if (SyslogServer.Running) SyslogServer.Stop();
                else SyslogServer.Start();
            }
            catch (Exception ex)
            {
                Dialogs.Show(this,
                    $"Не вдалося запустити приймач syslog:\n{ex.Message}\n\nПорт {AppSettings.Current.SyslogPort} може бути зайнятий іншою програмою. Змініть порт у «Налаштуваннях».",
                    "Syslog", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            UpdateState();
        }

        private void UpdateState()
        {
            bool run = SyslogServer.Running;
            btnToggle.Text = run ? "■ Зупинити" : "▶ Запустити";
            lblState.Text = run ? $"  ● працює: {SyslogServer.Endpoint}" : "  ○ зупинено";
            lblState.ForeColor = run ? Color.FromArgb(46, 200, 120) : AppTheme.Current.TextMuted;
            lblInfo.Text = $"Файли логів: {SyslogServer.LogDir}  ·  отримано за сеанс: {SyslogServer.TotalReceived:N0}";
        }

        private void ShowSettings()
        {
            bool was = SyslogServer.Running;
            using var dlg = new SyslogSettingsDialog(AppSettings.Current.Clone());
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            AppSettings.Replace(dlg.Result);

            if (was)
            {
                SyslogServer.Stop();
                try { SyslogServer.Start(); }
                catch (Exception ex)
                {
                    Dialogs.Show(this, "Не вдалося перезапустити приймач: " + ex.Message, "Syslog",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            UpdateState();
        }

        private void OpenLogFolder()
        {
            try { Directory.CreateDirectory(SyslogServer.LogDir); } catch { }
            openFolder?.Invoke(SyslogServer.LogDir);
        }

        // ---------- дані та фільтри ----------

        private void AddHost(SyslogMessage m)
        {
            if (hostKeys.Contains(m.Source) || hostKeys.Count >= 600) return;

            hostKeys.Add(m.Source);
            hostKeys.Sort(StringComparer.OrdinalIgnoreCase);

            string selected = cmbHost.SelectedIndex > 0 ? hostKeys.ElementAtOrDefault(cmbHost.SelectedIndex - 1) : null;
            cmbHost.SelectedIndexChanged -= HostChanged;
            cmbHost.Items.Clear();
            cmbHost.Items.Add("Усі джерела");
            foreach (var h in hostKeys) cmbHost.Items.Add(h);
            cmbHost.SelectedIndex = selected == null ? 0 : Math.Max(0, hostKeys.IndexOf(selected) + 1);
            cmbHost.SelectedIndexChanged += HostChanged;
        }

        private void HostChanged(object s, EventArgs e) => Rebuild();

        private bool Matches(SyslogMessage m)
        {
            if (cmbHost.SelectedIndex > 0 && !string.Equals(m.Source, hostKeys.ElementAtOrDefault(cmbHost.SelectedIndex - 1), StringComparison.OrdinalIgnoreCase))
                return false;

            int maxSev = cmbSev.SelectedIndex switch { 1 => 3, 2 => 4, 3 => 5, 4 => 6, _ => 7 };
            if (m.Severity > maxSev) return false;

            string f = txtFilter.Text;
            if (f.Length == 0) return true;

            string hay = m.Host + " " + m.Tag + " " + m.Text;
            return rx != null ? rx.IsMatch(hay) : hay.Contains(f, StringComparison.OrdinalIgnoreCase);
        }

        private void Rebuild()
        {
            rx = null;
            if (chkRegex.Checked && txtFilter.Text.Length > 0)
            {
                try { rx = new Regex(txtFilter.Text, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
                catch (ArgumentException) { rx = null; }
            }

            view = all.Where(Matches).ToList();
            list.SelectedIndices.Clear();
            list.VirtualListSize = view.Count;
            list.Invalidate();
            UpdateCount();
            ScrollToEnd();
        }

        private void UpdateCount() => lblCount.Text = $"Показано {view.Count:N0} з {all.Count:N0}";

        private void ScrollToEnd()
        {
            if (btnAuto.Checked && !frozen && view.Count > 0)
            {
                try { list.EnsureVisible(view.Count - 1); } catch { }
            }
        }

        private void SetFrozen(bool on)
        {
            frozen = on;
            if (!on) Rebuild();
        }

        private void ClearView()
        {
            all.Clear();
            while (pending.TryDequeue(out _)) { }
            SyslogServer.ClearBuffer();
            Rebuild();
        }

        // Нові повідомлення пакетом: не частіше чотирьох разів на секунду
        private void Drain()
        {
            int n = 0;
            bool added = false;
            var rebuiltHosts = false;

            while (n < 5000 && pending.TryDequeue(out var m))
            {
                n++;
                all.Add(m);

                int before = hostKeys.Count;
                if (!hostKeys.Contains(m.Source)) { AddHost(m); rebuiltHosts = true; }

                if (!frozen && Matches(m)) { view.Add(m); added = true; }
            }

            if (all.Count > 55000)
            {
                all.RemoveRange(0, all.Count - 50000);
                Rebuild();
                return;
            }

            if (added || rebuiltHosts)
            {
                list.VirtualListSize = view.Count;
                list.Invalidate();
                UpdateCount();
                ScrollToEnd();
            }

            if (n > 0) UpdateState();
        }

        // ---------- відображення ----------

        private void OnRetrieve(object s, RetrieveVirtualItemEventArgs e)
        {
            if (e.ItemIndex < 0 || e.ItemIndex >= view.Count)
            {
                var empty = new ListViewItem("");
                for (int i = 0; i < 4; i++) empty.SubItems.Add("");
                e.Item = empty;
                return;
            }

            var m = view[e.ItemIndex];
            bool today = m.Received.Date == DateTime.Today;

            var item = new ListViewItem(m.Received.ToString(today ? "HH:mm:ss" : "dd.MM HH:mm:ss"));
            item.SubItems.Add(m.Source == m.Host ? m.Source : $"{m.Host} ({m.Source})");
            item.SubItems.Add(SyslogServer.SeverityNames[Math.Clamp(m.Severity, 0, 7)]);
            item.SubItems.Add(m.Tag);
            item.SubItems.Add(m.Text);

            var p = AppTheme.Current;
            if (m.Severity <= 3) item.BackColor = Palette.Mix(p.Content, Color.FromArgb(220, 60, 60), 0.18);
            else if (m.Severity == 4) item.BackColor = Palette.Mix(p.Content, Color.FromArgb(240, 170, 40), 0.14);

            e.Item = item;
        }

        private SyslogMessage Selected() =>
            list.SelectedIndices.Count > 0 && list.SelectedIndices[0] < view.Count ? view[list.SelectedIndices[0]] : null;

        private void ShowDetails()
        {
            var m = Selected();
            if (m == null) return;

            string text =
                $"Отримано: {m.Received:dd.MM.yyyy HH:mm:ss}\nДжерело: {m.Source}\nХост: {m.Host}\n" +
                $"Категорія: {SyslogServer.FacilityNames[Math.Clamp(m.Facility, 0, 23)]}\n" +
                $"Рівень: {SyslogServer.SeverityNames[Math.Clamp(m.Severity, 0, 7)]}\nТег: {m.Tag}\n\n{m.Text}";

            Dialogs.Show(this, text, "Повідомлення syslog", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void CopySelected()
        {
            var lines = list.SelectedIndices.Cast<int>().Where(i => i < view.Count).Select(i => SyslogServer.FormatLine(view[i]));
            string text = string.Join(Environment.NewLine, lines);
            if (text.Length == 0) return;

            try { Clipboard.SetText(text); } catch { }
        }

        private void ExportView()
        {
            using var dlg = new SaveFileDialog
            {
                Title = "Зберегти вид",
                Filter = "Текстовий файл (*.log)|*.log|Усі файли|*.*",
                FileName = $"syslog-{DateTime.Now:yyyyMMdd-HHmm}.log"
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            try
            {
                File.WriteAllLines(dlg.FileName, view.Select(SyslogServer.FormatLine), new UTF8Encoding(false));
                lblInfo.Text = $"Збережено рядків: {view.Count:N0} → {dlg.FileName}";
            }
            catch (Exception ex) { Dialogs.Show(this, ex.Message, "Syslog", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }
    }

    internal sealed class SyslogSettingsDialog : AureonDialogBase
    {
        private readonly AppSettingsData data;
        private readonly NumericUpDown numPort = new() { Minimum = 1, Maximum = 65535 };
        private readonly ComboBox cmbBind = new() { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly NumericUpDown numDays = new() { Minimum = 0, Maximum = 3650 };
        private readonly TextBox txtDir = new();
        private readonly CheckBox chkAuto = new() { Text = "Запускати приймач разом із програмою", AutoSize = true };
        private readonly Button btnBrowse = new() { Text = "…" };
        private readonly Button btnOk = new() { Text = "Зберегти" };
        private readonly Button btnCancel = new() { Text = "Скасувати", DialogResult = DialogResult.Cancel };

        public AppSettingsData Result { get; private set; }

        private int S(int v) => LogicalToDeviceUnits(v);

        public SyslogSettingsDialog(AppSettingsData settings)
        {
            data = settings;
            Caption = "Налаштування syslog";
            ClientSize = new Size(S(540), S(430));

            int pad = S(24);
            int y = TitleHeight + S(18);

            void Row(string label, Control c, int w)
            {
                Controls.Add(new Label { Text = label, Left = pad, Top = y + S(4), Width = S(190), Height = S(22) });
                c.SetBounds(S(230), y, S(w), S(26));
                Controls.Add(c);
                y += S(40);
            }

            numPort.Value = Math.Clamp(data.SyslogPort, 1, 65535);
            Row("Порт (UDP і TCP)", numPort, 100);

            cmbBind.Items.AddRange(new object[] { "Усі інтерфейси", "Лише цей комп'ютер (localhost)" });
            cmbBind.SelectedIndex = data.SyslogLocalOnly ? 1 : 0;
            Row("Слухати на", cmbBind, 260);

            numDays.Value = Math.Clamp(data.SyslogRetentionDays, 0, 3650);
            Row("Зберігати логи, днів (0 — завжди)", numDays, 100);

            txtDir.Text = data.SyslogDir;
            txtDir.PlaceholderText = "за замовчуванням: %AppData%\\TwopanePlus\\syslog";
            txtDir.BorderStyle = BorderStyle.FixedSingle;
            Row("Тека логів", txtDir, 240);
            btnBrowse.SetBounds(S(476), y - S(40), S(34), S(28));
            btnBrowse.Click += (s, e) =>
            {
                string d = PickerDialogs.PickFolder(this, "Тека для логів syslog", txtDir.Text);
                if (d != null) txtDir.Text = d;
            };
            Controls.Add(btnBrowse);

            chkAuto.Checked = data.SyslogAutoStart;
            chkAuto.Location = new Point(pad, y);
            Controls.Add(chkAuto);
            y += S(40);

            var note = new Label
            {
                Text = "Syslog не має автентифікації, а адресу відправника UDP можна підробити. У недовіреній мережі слухайте лише localhost " +
                       "або обмежте доступ брандмауером. Порти нижче 1024 на Windows не потребують прав адміністратора, " +
                       "але брандмауер запитає дозвіл під час першого запуску.",
                Left = pad,
                Top = y,
                Width = ClientSize.Width - pad * 2,
                Height = S(90)
            };
            Controls.Add(note);

            int bw = S(120), bh = S(32), by = ClientSize.Height - S(52);
            btnCancel.SetBounds(ClientSize.Width - pad - bw, by, bw, bh);
            btnOk.SetBounds(ClientSize.Width - pad - bw * 2 - S(8), by, bw, bh);
            btnOk.Click += (s, e) =>
            {
                var d = data.Clone();
                d.SyslogPort = (int)numPort.Value;
                d.SyslogLocalOnly = cmbBind.SelectedIndex == 1;
                d.SyslogRetentionDays = (int)numDays.Value;
                d.SyslogDir = txtDir.Text.Trim();
                d.SyslogAutoStart = chkAuto.Checked;
                Result = d;
                DialogResult = DialogResult.OK;
            };
            Controls.Add(btnOk);
            Controls.Add(btnCancel);
            AcceptButton = btnOk;
            CancelButton = btnCancel;

            ApplyAureonTheme();

            var p = AppTheme.Current;
            note.ForeColor = p.TextMuted;
            double luma = 0.299 * p.Accent.R + 0.587 * p.Accent.G + 0.114 * p.Accent.B;
            btnOk.BackColor = p.Accent;
            btnOk.ForeColor = luma > 150 ? Color.Black : Color.White;
            btnOk.FlatAppearance.BorderColor = p.Accent;
        }
    }
}