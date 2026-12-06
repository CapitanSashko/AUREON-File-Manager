using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Runtime.CompilerServices;
using Renci.SshNet;

namespace Explorer
{
    public partial class Form1 : Form
    {
        private bool _filling;
        private static readonly string[] ColumnTitles = { "Ім'я", "Розш.", "Розмір", "Змінено", "Права", "Власник" };

        private PanelState left, right, active;
        private bool previewVisible = true;
        private bool treeLoaded = false;
        private bool isNavigatingFromTree = false;
        private bool showHidden = false;
        private string pendingNotice;

        private readonly HashSet<string> markedPaths = new(StringComparer.OrdinalIgnoreCase);

        private System.Windows.Forms.Timer filterTimer;
        private PanelState pendingFilterPanel;

        private TextBox previewText;
        private PictureBox previewImage;
        private Label previewInfo;
        private ListView previewList;
        private PreviewHeaderBar previewBar;
        private PropertyList previewProps;
        private CancellationTokenSource previewCts;
        private int previewVersion;
        private FunctionBar keyBar;
        private ListView dropHotList;     // список, в котором подсвечена папка-цель перетаскивания
        private int dropHotIndex = -1;
        private bool refreshingDrives;
        private DateTime lastDrivesRefreshUtc;
        private System.Windows.Forms.Timer driveDebounceTimer;
        private readonly Dictionary<string, long> folderSizes = new(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource sizeCts;
        private SearchForm searchForm;

        private const string FavoritesNodeText = "ОБРАНЕ";
        private const string QuickAccessText = "ШВИДКИЙ ДОСТУП";
        private const string ComputerText = "ЦЕЙ КОМП'ЮТЕР";
        public int Ordinal = -1;        // позиция записи в центральном каталоге; -1 — неявная папка

        private TreeHeader treeHeader;
        private readonly List<string> recentFolders = new();
        private System.Windows.Forms.Timer noticeTimer;

        private readonly string favoritesPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AureonFM", "bookmarks.json");

        public Form1()
        {
            InitializeComponent();
        }

        private void Form1_Load(object sender, EventArgs e)
        {

            string icoPath = Path.Combine(AppContext.BaseDirectory, "icon.ico");
            if (File.Exists(icoPath))
                this.Icon = new Icon(icoPath);

            using (var stream = typeof(Form1).Assembly.GetManifestResourceStream("Explorer.icon.ico"))
            {
                if (stream != null)
                    this.Icon = new Icon(stream);
                else
                    this.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? this.Icon;
            }

            var session = SessionStore.Load();

            if (session != null && !AppSettings.Current.RestoreSession)
            {
                session.Left = new PanelSession();
                session.Right = new PanelSession();
            }

            ThemeMode mode = ThemeMode.Aureon;
            Color? accent = null;
            if (session != null)
            {
                Enum.TryParse(session.Theme, true, out mode);
                accent = ParseAccent(session.Accent);
            }
            AppTheme.SetAccent(accent);
            AppTheme.SetMode(mode);

            SetupListView(listViewLeft);
            SetupListView(listViewRight);
            UiHelpers.ApplyExplorerTheme(treeView);
            ThemedViews.AttachTree(treeView);

            if (session != null) ApplyWindowSession(session);

            left = new PanelState
            {
                ListView = listViewLeft,
                PathBox = pathBoxLeft,
                FilterBox = filterLeft,
                Host = panelLeft,
                Tabs = tabControlLeft,
                CurrentPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            right = new PanelState
            {
                ListView = listViewRight,
                PathBox = pathBoxRight,
                FilterBox = filterRight,
                Host = panelRight,
                Tabs = tabControlRight,
                CurrentPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };

            left.Bar = AttachBreadcrumb(left, tabPageLeft, pathBoxLeft);
            right.Bar = AttachBreadcrumb(right, tabPageRight, pathBoxRight);

            tabPageLeft.Tag = new TabUi { ListView = listViewLeft, PathBox = pathBoxLeft, FilterBox = filterLeft, Bar = left.Bar };
            tabPageRight.Tag = new TabUi { ListView = listViewRight, PathBox = pathBoxRight, FilterBox = filterRight, Bar = right.Bar };

            tabControlLeft.IsActivePanel = () => left.IsActive;
            tabControlLeft.CloseRequested += idx => CloseTabAt(left, idx);
            tabControlRight.IsActivePanel = () => right.IsActive;
            tabControlRight.CloseRequested += idx => CloseTabAt(right, idx);

            left.Drives = CreateDriveBar(left);
            right.Drives = CreateDriveBar(right);
            panelLeft.Controls.Add(left.Drives);
            panelRight.Controls.Add(right.Drives);

            keyBar = new FunctionBar { Dock = DockStyle.Bottom };
            keyBar.KeyClicked += OnFunctionKey;
            Controls.Add(keyBar);
            KeyDown += (s, ev) => keyBar.SetModifiers(ev.Modifiers);
            KeyUp += (s, ev) => keyBar.SetModifiers(ev.Modifiers);
            Deactivate += (s, ev) => keyBar.SetModifiers(Keys.None);
            InitTransfers();
            InitTerminal();
            InitSettings();
            InitHotkeys();
            InitFullMenus();
            InitDevices();


            left.TabPaths.Add(left.CurrentPath);
            left.CurrentTabIndex = 0;
            tabPageLeft.Text = GetShortName(left.CurrentPath);

            right.TabPaths.Add(right.CurrentPath);
            right.CurrentTabIndex = 0;
            tabPageRight.Text = GetShortName(right.CurrentPath);

            InitPreviewControls();

            filterTimer = new System.Windows.Forms.Timer { Interval = 250 };
            filterTimer.Tick += (s, ev) =>
            {
                filterTimer.Stop();
                if (pendingFilterPanel != null)
                {
                    FillList(pendingFilterPanel);
                    pendingFilterPanel = null;
                }
            };

            LoadBookmarksIntoMenu();

            BuildTitleBar();
            BuildThemeMenu();
            InitConnections();

            ThemeManager.Apply(this);

            ApplyMainColors();
            ApplyToolbarIcons();
            AppTheme.Changed += OnThemeChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemPrefChanged;

            left.Watcher = CreateWatcher(left);
            right.Watcher = CreateWatcher(right);

            if (session != null)
            {
                showHidden = session.ShowHidden;
                RestorePanel(left, session.Left, left.CurrentPath);
                RestorePanel(right, session.Right, right.CurrentPath);
            }
            else
            {
                Navigate(left, left.CurrentPath);
                Navigate(right, right.CurrentPath);
            }

            SetActive(session?.ActivePanel == "right" ? right : left);
            active.ListView.Focus();

            if (session != null && session.TreeVisible && !panelTree.Visible)
                ToggleTree();

            RefreshDrives();

            if (session != null)
                BeginInvoke(new Action(() => ApplyLayoutSession(session)));
        }

        private static Color? ParseAccent(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            try { return ColorTranslator.FromHtml(s); }
            catch { return null; }
        }

        private static string GetShortName(string path)
        {
            try
            {
                if (Vfs.IsVirtual(path)) return Vfs.LastName(path);

                var name = new DirectoryInfo(path).Name;
                return string.IsNullOrEmpty(name) ? path : name;
            }
            catch { return path; }
        }

        #region Оболонка (диски, хлібні крихти, F-клавіші, іконки)

        private BreadcrumbBar AttachBreadcrumb(PanelState p, TabPage page, TextBox pathBox)
        {
            var bar = new BreadcrumbBar { Dock = DockStyle.Top, Height = pathBox.Height };
            bar.IsActivePanel = () => p.IsActive;
            bar.FullPath = pathBox.Text;

            bar.PathClicked += path =>
            {
                SetActive(p);
                Navigate(p, path);
                p.ListView.Focus();
            };
            bar.EditRequested += () => BeginPathEdit(p, bar, pathBox);

            pathBox.TextChanged += (s, e) => bar.FullPath = pathBox.Text;
            pathBox.Leave += (s, e) => EndPathEdit(p, bar, pathBox);
            pathBox.Visible = false;

            page.Controls.Add(bar);
            return bar;
        }

        private void BeginPathEdit(PanelState p, BreadcrumbBar bar, TextBox pathBox)
        {
            SetActive(p);
            pathBox.Text = p.CurrentPath;
            bar.Visible = false;
            pathBox.Visible = true;
            pathBox.Focus();
            pathBox.SelectAll();
        }

        private void EndPathEdit(PanelState p, BreadcrumbBar bar, TextBox pathBox)
        {
            if (!pathBox.Visible) return;

            pathBox.Text = p.CurrentPath;
            pathBox.Visible = false;
            bar.Visible = true;
        }

        private void StartPathEdit(PanelState p)
        {
            if (p?.Bar != null)
                BeginPathEdit(p, p.Bar, p.PathBox);
        }

        private DriveBar CreateDriveBar(PanelState p)
        {
            var bar = new DriveBar { Dock = DockStyle.Top };
            bar.IsActivePanel = () => p.IsActive;
            bar.DriveClicked += root =>
            {
                SetActive(p);
                Navigate(p, root);
                p.ListView.Focus();
            };
            return bar;
        }

        private void ScheduleRefreshDrives()
        {
            if (IsDisposed || left == null) return;
            if (driveDebounceTimer == null)
            {
                driveDebounceTimer = new System.Windows.Forms.Timer { Interval = 350 };
                driveDebounceTimer.Tick += (s, e) =>
                {
                    driveDebounceTimer.Stop();
                    RefreshDrives(force: true);
                };
            }
            driveDebounceTimer.Stop();
            driveDebounceTimer.Start();
        }

        private async void RefreshDrives(bool force = false)
        {
            if (refreshingDrives) return;
            if (!force && (DateTime.UtcNow - lastDrivesRefreshUtc).TotalSeconds < 2.0) return;

            refreshingDrives = true;
            try
            {
                var list = await Task.Run(() => DriveBar.ReadDrives(600));
                if (IsDisposed) return;

                lastDrivesRefreshUtc = DateTime.UtcNow;
                left?.Drives?.SetDrives(list);
                right?.Drives?.SetDrives(list);

                if (treeLoaded && panelTree.Visible)
                    RefreshTree();
            }
            catch { }
            finally { refreshingDrives = false; }
        }

        private void ShowDriveMenu(PanelState p)
        {
            var bar = p?.Drives;
            if (bar == null) return;

            var menu = new ContextMenuStrip();
            menu.Closed += (s, e) => BeginInvoke(new Action(menu.Dispose));

            foreach (var d in bar.Drives)
            {
                string root = d.Root;
                string text = d.Ready
                    ? $"{root.TrimEnd('\\')}   {d.Label}   —   вільно {FormatSize(d.Free)} з {FormatSize(d.Total)}"
                    : $"{root.TrimEnd('\\')}   (не готовий)";

                var item = new ToolStripMenuItem(text)
                {
                    Enabled = d.Ready,
                    Checked = string.Equals(root, bar.CurrentRoot, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += (s, e) =>
                {
                    SetActive(p);
                    Navigate(p, root);
                    p.ListView.Focus();
                };
                menu.Items.Add(item);
            }

            if (menu.Items.Count == 0)
                menu.Items.Add(new ToolStripMenuItem("(дисків не знайдено)") { Enabled = false });

            menu.Show(bar.PointToScreen(new Point(0, bar.Height)));
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (left != null) RefreshDrives();
        }

        private void OnFunctionKey(int n, Keys mods)
        {
            bool shift = (mods & Keys.Shift) != 0;
            bool alt = (mods & Keys.Alt) != 0;

            if (alt)
            {
                switch (n)
                {
                    case 1: ShowDriveMenu(left); break;
                    case 2: ShowDriveMenu(right); break;
                    case 5: _ = PackSelectedAsync(); break;
                    case 6: ShowMultiRename(); break;
                    case 7: ShowSearch(); break;
                    case 9: _ = UnpackSelectedAsync(); break;
                }
                return;
            }

            switch (n)
            {
                case 1: ShowHelp(); break;
                case 2: RenameSelected(); break;
                case 3: ViewSelected(); break;
                case 4: if (shift) CreateFile(); else EditSelected(); break;
                case 5: _ = CopySelectedAsync(); break;
                case 6: if (shift) RenameSelected(); else _ = MoveSelectedAsync(); break;
                case 7: CreateFolder(); break;
                case 8: _ = DeleteSelectedAsync(); break;
                case 9: OpenTerminalHere(); break;
                case 10: Close(); break;
            }

        }

        private void ShowHelp() => HelpDialog.Show(this);

        private void ApplyToolbarIcons()
        {
            ToolbarIcons.Apply(toolStrip1, new (ToolStripItem, string, string, string)[]
            {
                (btnTreeToggle,    "\uE8FD", "Дерево",          "Дерево папок (Alt+Shift+←)"),
                (btnView,          "\uE890", "Перегляд (F3)",   "Перегляд файлу (F3)"),
                (btnEdit,          "\uE70F", "Правка (F4)",     "Редагування файлу (F4)"),
                (btnCopy,          "\uE8C8", "Копіювати (F5)",  "Копіювати в іншу панель (F5)"),
                (btnMove,          "\uE8DE", "Перемістити (F6)","Перемістити в іншу панель (F6)"),
                (btnNewFolder,     "\uE8F4", "Нова папка (F7)", "Створити папку (F7)"),
                (btnDelete,        "\uE74D", "Видалити (F8)",   "Видалити у кошик (F8)"),
                (btnTogglePreview, "\uE8A1", "Панель перегляду","Панель перегляду (Ctrl+P)"),
                (btnNewTab,        "\uE710", "Нова вкладка",    "Нова вкладка (Ctrl+T)"),
                (btnCloseTab,      "\uE711", "Закрити вкладку", "Закрити вкладку (Ctrl+W)"),
                (btnRefresh,       "\uE72C", "Оновити",         "Оновити (Ctrl+R)")
            });
            ApplyToolbarTips();
        }

        #endregion

        #region Вікно без системної шапки (AUREON Chrome)

        private TitleBar titleBar;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= WinChrome.WS_THICKFRAME | WinChrome.WS_MINIMIZEBOX |
                            WinChrome.WS_MAXIMIZEBOX | WinChrome.WS_SYSMENU;
                cp.ClassStyle |= WinChrome.CS_DBLCLKS;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            WinChrome.ApplyDwmStyle(Handle);
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WinChrome.WM_NCCALCSIZE when m.WParam != IntPtr.Zero:
                    m.Result = IntPtr.Zero;
                    return;

                case WinChrome.WM_GETMINMAXINFO:
                    base.WndProc(ref m);
                    WinChrome.FixMaximizedBounds(this, m.LParam);
                    return;

                case WinChrome.WM_NCHITTEST:
                    base.WndProc(ref m);
                    int ht = WinChrome.HitTest(this, titleBar, m.LParam);
                    if (ht != 0) m.Result = (IntPtr)ht;
                    return;
            }

            base.WndProc(ref m);

            const int WM_DEVICECHANGE = 0x0219;
            if (m.Msg == WM_DEVICECHANGE && left != null)
                ScheduleRefreshDrives();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ApplyFrame();
            titleBar?.Invalidate();
            Invalidate();   // перемалювати рамку
        }

        // 4 px відступу = зона зміни розміру: її обробляє сама форма, а не дочірні елементи
        private void ApplyFrame()
        {
            var pad = WindowState == FormWindowState.Maximized ? Padding.Empty : new Padding(4);
            if (Padding != pad) Padding = pad;
        }

        // Тонка рамка-акцент по краю вікна (у розгорнутому стані немає)
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (WindowState == FormWindowState.Maximized) return;

            var p = AppTheme.Current;
            using var pen = new Pen(Palette.Mix(p.Border, p.Accent, p.IsDark ? 0.40 : 0.20));
            e.Graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }

        private void BuildTitleBar()
        {
            titleBar = new TitleBar(Icon);
            titleBar.HostMenu(menuStrip1);
            Controls.Add(titleBar);
        }

        #endregion


        #region Пошук, масове перейменування, порівняння панелей

        // Ctrl+Shift+K: глибоке порівняння та синхронізація папок двох панелей (диск і/або сервер)
        private void ShowSync()
        {
            string Root(string path) => Vfs.IsSftp(path) ? path : Vfs.IsVirtual(path) ? Vfs.LocalFolder(path) : path;

            using var dlg = new SyncForm(Root(left.CurrentPath), Root(right.CurrentPath));
            dlg.ShowDialog(this);
            RefreshBoth();
        }

        // Alt+F7: одне вікно пошуку; повторний виклик повертає фокус існуючому
        private void ShowSearch()
        {
            if (searchForm != null && !searchForm.IsDisposed)
            {
                searchForm.Activate();
                return;
            } 

            // починаємо з папки під курсором, інакше з поточної
            var entry = GetCurrentEntry();
            string start = entry != null && entry.IsDirectory && !entry.IsParent
                ? entry.FullPath
                : active.CurrentPath;

            // ZIP-архив ищем в его обычной папке; сервер SFTP ищем прямо на сервере
            if (Vfs.IsVirtual(start) && !Vfs.IsSftp(start)) start = Vfs.LocalFolder(start);

            searchForm = new SearchForm(start, GoToFile);
            searchForm.Show(this);
        }

        // Показує знайдений елемент в активній панелі
        private void GoToFile(string fullPath)
        {
            string clean = Vfs.IsVirtual(fullPath) ? fullPath : fullPath.TrimEnd('\\', '/');

            string dir = Vfs.IsVirtual(clean) ? Vfs.Parent(clean) : Path.GetDirectoryName(clean);
            if (dir == null) return;

            Navigate(active, dir, true, Vfs.LastName(clean));
            Activate();
            active.ListView.Focus();
        }

        // Alt+F6: масове перейменування виділених або позначених елементів
        private void ShowMultiRename()
        {
            if (!RequireLocalStrict()) return;
            var items = GetMarkedOrCurrent();
            if (items.Count == 0)
            {
                ShowInfo("Нічого не вибрано.");
                return;
            }

            using var dlg = new MultiRenameForm(items);
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            foreach (var old in dlg.RenamedOld)
                markedPaths.Remove(old);

            RefreshBoth();
            ShowNotice($"Перейменовано: {dlg.RenamedOld.Count}");
        }

        // Ctrl+K: позначає відмінності між папками двох панелей.
        // Позначаються файли, яких немає в іншій панелі, і новіші версії; різні за розміром при однаковому часі — з обох боків.
        private void ComparePanels()
        {
            if (string.Equals(left.CurrentPath, right.CurrentPath, StringComparison.OrdinalIgnoreCase))
            {
                ShowNotice("Обидві панелі показують одну й ту саму папку.");
                return;
            }

            if (left.Loading || right.Loading)
            {
                ShowNotice("Зачекайте завершення завантаження папок.");
                return;
            }

            var a = left.Entries.Where(e => !e.IsParent)
                .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var b = right.Entries.Where(e => !e.IsParent)
                .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            markedPaths.Clear();
            int onlyLeft = 0, onlyRight = 0, different = 0;

            foreach (var kv in a)
            {
                var ea = kv.Value;

                if (!b.TryGetValue(kv.Key, out var eb))
                {
                    markedPaths.Add(ea.FullPath);
                    onlyLeft++;
                    continue;
                }

                // файл проти папки з тим самим іменем — позначаємо обидва
                if (ea.IsDirectory != eb.IsDirectory)
                {
                    markedPaths.Add(ea.FullPath);
                    markedPaths.Add(eb.FullPath);
                    different++;
                    continue;
                }

                if (ea.IsDirectory) continue;   // спільні папки не порівнюємо

                double dt = (ea.Modified - eb.Modified).TotalSeconds;
                bool sameTime = Math.Abs(dt) <= 2;

                if (sameTime && ea.Size == eb.Size) continue;

                different++;
                if (sameTime) { markedPaths.Add(ea.FullPath); markedPaths.Add(eb.FullPath); }
                else if (dt > 0) markedPaths.Add(ea.FullPath);
                else markedPaths.Add(eb.FullPath);
            }

            foreach (var kv in b)
            {
                if (a.ContainsKey(kv.Key)) continue;
                markedPaths.Add(kv.Value.FullPath);
                onlyRight++;
            }

            // перемальовуємо списки з кешу, диск не читаємо
            foreach (var p in new[] { left, right })
                FillList(p, GetFocusedName(p), p.ListView.FocusedItem?.Index ?? 0);

            int total = onlyLeft + onlyRight + different;
            ShowNotice(total == 0
                ? "Папки однакові."
                : $"Відмінностей: {total} · лише зліва: {onlyLeft} · лише справа: {onlyRight} · різних: {different}. " +
                  "Позначене можна скопіювати (F5).", 8000);
        }

        #endregion




        #region SFTP

        private ToolStripMenuItem connectionsMenu;

        // Вызывается один раз при запуске (после BuildThemeMenu)
        private void InitConnections()
        {
            SftpManager.AskHostKey = msg => (bool)Invoke(new Func<bool>(() =>
                Dialogs.Show(this, msg, "Перевірка ключа сервера",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes));

            SftpManager.AskSecret = (msg, caption) => (string)Invoke(new Func<string>(() =>
                SecretPromptDialog.Ask(this, caption, msg)));

            connectionsMenu = new ToolStripMenuItem("Підключення");
            int idx = menuStrip1.Items.IndexOf(viewMenu);
            menuStrip1.Items.Insert(idx < 0 ? menuStrip1.Items.Count : idx, connectionsMenu);

            RebuildConnectionsMenu();

            SftpStore.Changed += () =>
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new Action(() =>
                {
                    RebuildConnectionsMenu();
                    RefreshTree();
                }));
            };
        }

        private void RebuildConnectionsMenu()
        {
            connectionsMenu.DropDownItems.Clear();

            var add = new ToolStripMenuItem("Нове підключення SFTP…");
            add.Click += (s, e) => EditConnection(null);
            connectionsMenu.DropDownItems.Add(add);

            var addDev = new ToolStripMenuItem("Новий пристрій (MikroTik, Cisco, Linux…)…");
            addDev.Click += (s, e) => EditConnection(null, preferDevice: true);
            connectionsMenu.DropDownItems.Add(addDev);

            var sys = new ToolStripMenuItem("Syslog-сервер…");
            sys.Click += (s, e) => ShowSyslog();
            connectionsMenu.DropDownItems.Add(sys);

            var cmd = new ToolStripMenuItem("Виконати команду на пристрої…") { ShortcutKeyDisplayString = "Ctrl+Shift+R" };
            cmd.Click += (s, e) => _ = RunDeviceCommandAsync();
            connectionsMenu.DropDownItems.Add(cmd);

            var list = SftpStore.All();
            if (list.Count == 0) return;

            connectionsMenu.DropDownItems.Add(new ToolStripSeparator());

            foreach (var c in list)
            {
                string cn = c.Name;
                var item = new ToolStripMenuItem(cn) { ToolTipText = $"{c.User}@{c.Host}:{c.Port}" };
                item.Click += (s, e) => _ = ConnectAsync(cn);
                connectionsMenu.DropDownItems.Add(item);
            }

            var term = new ToolStripMenuItem("SSH-термінал");
            foreach (var c in list)
            {
                string cn = c.Name;
                var t1 = new ToolStripMenuItem(cn);
                t1.Click += (s, e) => OpenSshTerminal(cn, string.IsNullOrWhiteSpace(SftpStore.Find(cn)?.StartPath) ? "" : SftpStore.Find(cn).StartPath);
                term.DropDownItems.Add(t1);
            }
            connectionsMenu.DropDownItems.Add(term);

            connectionsMenu.DropDownItems.Add(new ToolStripSeparator());

            var edit = new ToolStripMenuItem("Змінити підключення");
            var del = new ToolStripMenuItem("Видалити підключення");
            foreach (var c in list)
            {
                string cn = c.Name;

                var e1 = new ToolStripMenuItem(cn);
                e1.Click += (s, e) => EditConnection(SftpStore.Find(cn));
                edit.DropDownItems.Add(e1);

                var d1 = new ToolStripMenuItem(cn);
                d1.Click += (s, e) =>
                {
                    if (Dialogs.Show(this, $"Видалити підключення «{cn}»?\nЗбережені пароль і ключ будуть забуті.",
                            "Підключення", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        SftpStore.Remove(cn);
                };
                del.DropDownItems.Add(d1);
            }
            connectionsMenu.DropDownItems.Add(edit);
            connectionsMenu.DropDownItems.Add(del);

            var off = new ToolStripMenuItem("Від'єднати всі");
            off.Click += (s, e) =>
            {
                SftpManager.DisconnectAll();
                ShowNotice("Усі підключення закрито.");
            };
            connectionsMenu.DropDownItems.Add(new ToolStripSeparator());
            connectionsMenu.DropDownItems.Add(off);
        }

        private void EditConnection(SftpConnection existing, bool preferDevice = false)
        {
            using var dlg = new ConnectionEditDialog(existing, preferDevice);
            if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Result != null)
                SftpStore.AddOrUpdate(dlg.OriginalName, dlg.Result);
        }

        // Підключається у фоні й відкриває початкову папку в активній панелі
        private async Task ConnectAsync(string name)
        {
            var conn = SftpStore.Find(name);
            if (conn == null) return;
            if (!string.IsNullOrEmpty(conn.Profile)) { await ConnectDeviceAsync(name); return; }

            ShowNotice($"Підключення до «{name}»…", 60000);

            string start;
            try
            {
                start = await Task.Run(() => SftpManager.WithShared(name,
                    c => string.IsNullOrWhiteSpace(conn.StartPath) ? c.WorkingDirectory : conn.StartPath));
            }
            catch (OperationCanceledException) { noticeTimer?.Stop(); UpdateStatus(); return; }
            catch (Exception ex)
            {
                noticeTimer?.Stop();
                UpdateStatus();
                ShowError($"Не вдалося підключитися до «{name}»:\n{ex.Message}");
                return;
            }

            noticeTimer?.Stop();
            UpdateStatus();

            Navigate(active, SftpPath.Compose(name, SftpPath.NormalizeRemote(start)));
            active.ListView.Focus();
        }

        // Секція «ПІДКЛЮЧЕННЯ» в дереві
        private void AddConnectionsSection()
        {
            var list = SftpStore.All();
            if (list.Count == 0) return;

            var hdr = new TreeNode("ПІДКЛЮЧЕННЯ") { Name = "hdr" };
            foreach (var c in list)
            {
                hdr.Nodes.Add(new TreeNode(c.Name)
                {
                    Name = "conn",
                    Tag = (string.IsNullOrEmpty(c.Profile) ? SftpPath.Prefix : DevicePath.Prefix) + c.Name,
                    ToolTipText = $"{c.User}@{c.Host}:{c.Port}"
                });
            }
            treeView.Nodes.Add(hdr);
        }

        #endregion


        #region Черга передач

        private TransferQueue transfers;
        private TransferPanel transferPanel;


        private TerminalDock terminalDock;

        // Вызывается из Form1_Load после InitTransfers()
        private void InitTerminal()
        {
            terminalDock = new TerminalDock(() => Math.Max(200, ClientSize.Height - 260));
            terminalDock.FocusLeft += () => active?.ListView.Focus();
            Controls.Add(terminalDock);

            // панель лежит над передачами и строкой статуса
            Controls.SetChildIndex(terminalDock, Controls.GetChildIndex(transferPanel));
        }

        // Ctrl+`
        private void ToggleTerminal()
        {
            if (terminalDock == null) return;

            if (!terminalDock.HasSessions)
            {
                // нет сессий: если панель на сервере — открываем терминал на нём
                if (Vfs.IsSftp(active.CurrentPath) &&
                    SftpPath.TryParse(active.CurrentPath, out var conn, out var remote))
                    OpenSshTerminal(conn, remote);
                else
                    ShowNotice("Відкрийте панель на сервері SFTP і натисніть F9 (або виберіть Підключення → SSH-термінал).", 6000);
                return;
            }

            terminalDock.Toggle();
        }

        private void OpenSshTerminal(string connection, string remotePath)
        {
            if (SftpStore.Find(connection) == null)
            {
                ShowError($"Підключення «{connection}» не знайдено.");
                return;
            }

            terminalDock.Open(connection, remotePath);
        }

        // Один раз при запуску (після створення рядка F-клавіш)
        private void InitTransfers()
        {
            transfers = new TransferQueue(this);

            transferPanel = new TransferPanel(transfers) { Dock = DockStyle.Bottom, Visible = false };
            transferPanel.JobClicked += ShowJobReport;
            Controls.Add(transferPanel);

            // панель лежить безпосередньо над рядком статусу
            Controls.SetChildIndex(transferPanel, Controls.GetChildIndex(statusStrip1));

            // повторний запуск завдання: оновити панелі та показати підсумок
            transfers.RetryCompleted += (job, report) => FinishOperation(report, job.Title);

            var item = new ToolStripMenuItem("Панель передач") { ShortcutKeyDisplayString = "Ctrl+J" };
            item.Click += (s, e) => ToggleTransfers();
            viewMenu.DropDownItems.Insert(Math.Min(3, viewMenu.DropDownItems.Count), item);

        }

        private void ToggleTransfers()
        {
            if (transfers == null || transfers.Jobs.Count == 0)
            {
                ShowNotice("Зараз немає передач.");
                return;
            }
            transferPanel.Toggle();
        }

        // Клік по завданню з помилками/пропусками: докладний звіт
        private void ShowJobReport(TransferJob job)
        {
            var r = job.Report;
            if (r == null) return;

            string head = $"{job.Title}: виконано {r.Ok}" +
                          (r.Skipped > 0 ? $", пропущено {r.Skipped}" : "") +
                          (r.Failed > 0 ? $", помилок {r.Failed}" : "") +
                          (r.Cancelled ? " (скасовано)" : "");

            string details = string.Join("\n", r.Errors.Take(15).Select(x => "• " + x));
            if (r.Errors.Count > 15) details += $"\n… і ще {r.Errors.Count - 15}";

            Dialogs.Show(this, details.Length > 0 ? head + "\n\n" + details : head, "Звіт про передачу",
                MessageBoxButtons.OK, r.Failed > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }

        #endregion

        #region Налаштування

        private void InitSettings()
        {
            AppSettings.Changed += ApplySettings;

            viewMenu.DropDownItems.Add(new ToolStripSeparator());

            var st = new ToolStripMenuItem("Параметри…") { ShortcutKeyDisplayString = "Ctrl+," };
            st.Click += (s, e) => ShowSettings();
            viewMenu.DropDownItems.Add(st);

            var ex = new ToolStripMenuItem("Експорт налаштувань…");
            ex.Click += (s, e) => ExportSettings();
            viewMenu.DropDownItems.Add(ex);

            var im = new ToolStripMenuItem("Імпорт налаштувань…");
            im.Click += (s, e) => ImportSettings();
            viewMenu.DropDownItems.Add(im);

            ApplySettings();
        }

        // Застосовує налаштування до вікна, що працює
        private void ApplySettings()
        {
            var s = AppSettings.Current;

            toolStrip1.Visible = s.ShowToolbar;
            if (keyBar != null) keyBar.Visible = s.ShowFunctionBar;

            float size = (float)s.ListFontSize;
            foreach (var p in new[] { left, right })
            {
                if (p == null) continue;
                foreach (TabPage pg in p.Tabs.TabPages)
                    if (pg.Tag is TabUi ui) ui.ListView.Font = new Font("Segoe UI", size);
            }

            if (transfers != null && transfers.MaxParallel != s.ParallelTransfers)
                transfers.MaxParallel = s.ParallelTransfers;

            TrimRecent();
        }

        private void TrimRecent()
        {
            int max = AppSettings.Current.RecentCount;
            if (recentFolders.Count > max)
                recentFolders.RemoveRange(max, recentFolders.Count - max);
        }

        private void ShowSettings()
        {
            var actions = new SettingsActions(
                ClearRecent: () =>
                {
                    recentFolders.Clear();
                    ShowNotice("Список недавніх папок очищено.");
                },
                CleanTemp: () =>
                {
                    CleanAllTemp();
                    ShowNotice("Тимчасові файли очищено (те, що не використовується).");
                },
                ForgetSecrets: ForgetSavedSecrets,
                Export: ExportSettings,
                Import: ImportSettings);

            using var dlg = new SettingsDialog(AppSettings.Current.Clone(), AppTheme.Mode, AppTheme.AccentOverride, actions);
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            AppSettings.Replace(dlg.Result);
            AppTheme.SetAccent(dlg.Accent);
            AppTheme.SetMode(dlg.Mode);
        }

        private static void CleanAllTemp()
        {
            Vfs.CleanupTemp(true);

            string root = Path.Combine(Path.GetTempPath(), "AureonFM");
            foreach (var name in new[] { "stage", "sync" })
            {
                try { Directory.Delete(Path.Combine(root, name), true); } catch { }
            }
        }

        private void ForgetSavedSecrets()
        {
            var list = SftpStore.All().Where(c => c.PasswordEnc.Length > 0 || c.PassphraseEnc.Length > 0).ToList();
            if (list.Count == 0)
            {
                ShowNotice("Збережених паролів немає.");
                return;
            }

            if (Dialogs.Show(this,
                    $"Забути збережені паролі та passphrase для підключень: {list.Count}?\nПри наступному підключенні їх запитають знову.",
                    "Паролі", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            foreach (var c in list)
            {
                var copy = c.Clone();
                copy.PasswordEnc = "";
                copy.PassphraseEnc = "";
                SftpStore.AddOrUpdate(c.Name, copy);
            }

            ShowNotice("Збережені паролі забуто.");
        }

        // ---------- експорт / імпорт ----------

        private static string AccentHex(Color? c) => c is Color a ? $"#{a.R:X2}{a.G:X2}{a.B:X2}" : "";

        private void ExportSettings()
        {
            using var dlg = new SaveFileDialog
            {
                Title = "Експорт налаштувань",
                Filter = "Налаштування AUREON FM (*.json)|*.json",
                FileName = "aureonfm-settings.json",
                OverwritePrompt = true
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            var bundle = new SettingsBundle
            {
                Exported = DateTime.Now.ToString("s"),
                Settings = AppSettings.Current.Clone(),
                Theme = AppTheme.Mode.ToString(),
                Accent = AccentHex(AppTheme.AccentOverride),
                Bookmarks = LoadBookmarks().Select(b => new BundleBookmark { Name = b.Name, Path = b.Path }).ToList(),
                Connections = SftpStore.All().Select(c => new BundleConnection
                {
                    Name = c.Name,
                    Host = c.Host,
                    Port = c.Port,
                    User = c.User,
                    Auth = c.Auth,
                    KeyPath = c.KeyPath,
                    StartPath = c.StartPath,
                    Jump = c.Jump,
                    Profile = c.Profile
                }).ToList()
            };

            try
            {
                BundleIO.Write(dlg.FileName, bundle);
                Dialogs.Show(this,
                    $"Налаштування збережено.\n\nОбране: {bundle.Bookmarks.Count}, підключень: {bundle.Connections.Count}.\n" +
                    "Паролі, passphrase та відбитки ключів серверів у файл не потрапляють.",
                    "Експорт", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { ShowError("Не вдалося зберегти файл:\n" + ex.Message); }
        }

        // true — щось імпортовано
        private bool ImportSettings()
        {
            using var open = new OpenFileDialog
            {
                Title = "Імпорт налаштувань",
                Filter = "Налаштування AUREON FM (*.json)|*.json|Усі файли|*.*",
                CheckFileExists = true
            };
            if (open.ShowDialog(this) != DialogResult.OK) return false;

            SettingsBundle b;
            try { b = BundleIO.Read(open.FileName); }
            catch (Exception ex) { ShowError("Не вдалося прочитати файл налаштувань:\n" + ex.Message); return false; }

            using var dlg = new ImportDialog(b);
            if (dlg.ShowDialog(this) != DialogResult.OK) return false;

            var done = new List<string>();

            if (dlg.ImportSettings)
            {
                AppSettings.Replace(b.Settings);

                Color? accent = null;
                try { if (!string.IsNullOrWhiteSpace(b.Accent)) accent = ColorTranslator.FromHtml(b.Accent); } catch { }
                AppTheme.SetAccent(accent);
                if (Enum.TryParse(b.Theme, true, out ThemeMode tm)) AppTheme.SetMode(tm);

                done.Add("налаштування й тема");
            }

            if (dlg.ImportBookmarks && b.Bookmarks.Count > 0)
            {
                var cur = LoadBookmarks();
                var known = new HashSet<string>(cur.Select(x => x.Path), StringComparer.OrdinalIgnoreCase);
                int added = 0;

                foreach (var bm in b.Bookmarks)
                {
                    if (!known.Add(bm.Path)) continue;
                    cur.Add(new Bookmark { Name = string.IsNullOrWhiteSpace(bm.Name) ? GetShortName(bm.Path) : bm.Name, Path = bm.Path });
                    added++;
                }

                if (added > 0)
                {
                    SaveBookmarks(cur);
                    LoadBookmarksIntoMenu();
                    if (treeLoaded) { treeView.BeginUpdate(); LoadBookmarksIntoTree(); treeView.EndUpdate(); }
                }
                done.Add($"обране (+{added})");
            }

            if (dlg.ImportConnections && b.Connections.Count > 0)
            {
                int imported = ImportConnections(b.Connections, dlg.Overwrite);
                done.Add($"підключення (+{imported})");
            }

            ApplySettings();
            Dialogs.Show(this,
                done.Count > 0 ? "Імпортовано: " + string.Join(", ", done) + "." : "Нічого не імпортовано.",
                "Імпорт", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return done.Count > 0;
        }

        private int ImportConnections(List<BundleConnection> incoming, bool overwrite)
        {
            var existing = SftpStore.All();
            var finalJump = existing.ToDictionary(c => c.Name, c => c.Jump ?? "", StringComparer.OrdinalIgnoreCase);
            var toWrite = new List<SftpConnection>();

            foreach (var bc in incoming)
            {
                var old = SftpStore.Find(bc.Name);
                if (old != null && !overwrite) continue;

                var c = new SftpConnection
                {
                    Name = bc.Name,
                    Host = bc.Host,
                    Port = bc.Port,
                    User = bc.User,
                    Auth = bc.Auth,
                    KeyPath = bc.KeyPath,
                    StartPath = bc.StartPath,
                    Jump = bc.Jump,
                    Profile = bc.Profile
                };

                // секрети та відбиток зберігаємо лише якщо це те саме підключення
                if (old != null && old.Host == c.Host && old.Port == c.Port && old.User == c.User)
                {
                    c.PasswordEnc = old.PasswordEnc;
                    c.PassphraseEnc = old.PassphraseEnc;
                    c.HostKey = old.HostKey;
                }

                finalJump[c.Name] = c.Jump ?? "";
                toWrite.Add(c);
            }

            // jump-host має існувати й не утворювати цикл
            foreach (var c in toWrite)
            {
                string j = c.Jump ?? "";
                bool bad = j.Length > 0 && !finalJump.ContainsKey(j);

                for (int guard = 0; !bad && j.Length > 0 && guard < 6; guard++)
                {
                    if (string.Equals(j, c.Name, StringComparison.OrdinalIgnoreCase)) bad = true;
                    else j = finalJump.TryGetValue(j, out var next) ? next : "";
                }

                if (bad) c.Jump = "";
            }

            foreach (var c in toWrite)
                SftpStore.AddOrUpdate(SftpStore.Find(c.Name)?.Name ?? c.Name, c);

            return toWrite.Count;
        }

        #endregion

        #region Інструменти (перегляд, розміри папок, контрольні суми)


        private async Task ExtractAsync(List<string> items, string destDir)
        {
            try { Directory.CreateDirectory(destDir); }
            catch (Exception ex) { ShowError(ex.Message); return; }

            var report = await RunToLocal(items, destDir);
            FinishOperation(report, Vfs.IsSftp(items.FirstOrDefault()) ? "Завантажено" : "Розпаковано");
        }

        // Ctrl+PgDn: відкрити архів як папку
        private void EnterArchive()
        {
            var entry = GetCurrentEntry();
            if (entry == null || entry.IsDirectory || Vfs.IsVirtual(entry.FullPath)) return;

            if (!Vfs.IsZipContainer(entry.FullPath))
            {
                ShowNotice("Це не архів ZIP.");
                return;
            }

            Navigate(active, Vfs.Root(entry.FullPath));
        }

        // Alt+F5: створити ZIP із вибраного
        private async Task PackSelectedAsync()
        {
            if (Vfs.IsVirtual(active.CurrentPath))
            {
                ShowNotice("Архівувати можна лише файли зі звичайних папок.");
                return;
            }

            var items = GetMarkedOrCurrent();
            if (items.Count == 0) { ShowInfo("Нічого не вибрано."); return; }

            // за замовчуванням архів створюється в іншій панелі
            string destDir = Vfs.IsVirtual(Inactive.CurrentPath) ? active.CurrentPath : Inactive.CurrentPath;

            string first = items[0].TrimEnd('\\', '/');
            string baseName = items.Count == 1
                ? (Directory.Exists(first) ? Path.GetFileName(first) : Path.GetFileNameWithoutExtension(first))
                : Path.GetFileName(active.CurrentPath.TrimEnd('\\', '/'));
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "Архів";

            string name = Prompt.ShowDialog($"Створити ZIP-архів у:\n{destDir}\n\nІм'я файлу:",
                "Додати в ZIP", baseName + ".zip");
            if (string.IsNullOrWhiteSpace(name)) return;

            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) name += ".zip";
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                ShowError("Недопустиме ім'я файлу.");
                return;
            }

            string zipPath = Path.Combine(destDir, name);
            if (File.Exists(zipPath) &&
                Dialogs.Show(this, $"Файл «{name}» уже існує. Замінити?", "Додати в ZIP",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            var report = await RunOperation("Архівація", ops => ops.PackAsync(items, zipPath));
            FinishOperation(report, "Додано до архіву");
        }

        // Alt+F9: розпакувати вибрані ZIP (кожен — у папку «ім'я архіву») в іншу панель
        private async Task UnpackSelectedAsync()
        {
            var items = GetMarkedOrCurrent();
            if (items.Count == 0) { ShowInfo("Нічого не вибрано."); return; }

            string baseDest = Vfs.IsVirtual(Inactive.CurrentPath) ? Vfs.LocalFolder(active.CurrentPath) : Inactive.CurrentPath;

            // усередині архіву Alt+F9 — те саме, що копіювання
            if (Vfs.IsVirtual(active.CurrentPath))
            {
                await ExtractAsync(items, baseDest);
                return;
            }

            var zips = items.Where(Vfs.IsZipContainer).ToList();
            if (zips.Count == 0) { ShowNotice("Виберіть архів (ZIP)."); return; }

            foreach (var zip in zips)
            {
                List<string> children;
                try
                {
                    children = await Task.Run(() =>
                        Vfs.List(Vfs.Root(zip), true, CancellationToken.None).Select(e => e.FullPath).ToList());
                }
                catch (Exception ex)
                {
                    ShowError($"Не вдалося прочитати архів «{Path.GetFileName(zip)}»:\n{ex.Message}");
                    continue;
                }

                if (children.Count == 0)
                {
                    ShowNotice($"Архів «{Path.GetFileName(zip)}» порожній.");
                    continue;
                }

                await ExtractAsync(children, Path.Combine(baseDest, Path.GetFileNameWithoutExtension(zip)));
            }
        }

        // Раньше блокировал изменения внутри архива; теперь они поддерживаются, оставлен для совместимости
        private bool RequireLocal() => true;

        // Для операций, которые работают только со звичайними папками
        private bool RequireLocalStrict()
        {
            if (!Vfs.IsVirtual(active.CurrentPath)) return true;

            ShowNotice("Ця команда працює лише у звичайних папках.", 5000);
            return false;
        }

        private void AddRecent(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            string norm = path.TrimEnd('\\', '/');
            recentFolders.RemoveAll(r => string.Equals(r.TrimEnd('\\', '/'), norm, StringComparison.OrdinalIgnoreCase));
            recentFolders.Insert(0, path);

            TrimRecent();
        }

        // Ctrl+Q
        private void ShowQuickJump()
        {
            var entries = new List<QuickJumpDialog.Entry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Add(string title, string path, string tag)
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                if (!seen.Add(path.TrimEnd('\\', '/'))) return;
                entries.Add(new QuickJumpDialog.Entry(title, path, tag));
            }

            foreach (var p in new[] { left, right })
                foreach (var tp in p.TabPaths)
                    Add(GetShortName(tp), tp, p == left ? "Вкладка ←" : "Вкладка →");

            foreach (var r in recentFolders)
                Add(GetShortName(r), r, "Недавня");

            foreach (var bm in LoadBookmarks())
                Add(bm.Name, bm.Path, "Обране");

            foreach (var (label, path) in QuickAccessPlaces())
                Add(label, path, "Швидкий доступ");

            var drives = left?.Drives?.Drives;
            if (drives != null)
                foreach (var d in drives)
                    if (d.Ready) Add(DriveDisplayName(d), d.Root, "Диск");

            foreach (var c in SftpStore.All())
                Add(c.Name,
                    (string.IsNullOrEmpty(c.Profile) ? SftpPath.Prefix : DevicePath.Prefix) + c.Name + "/",
                    string.IsNullOrEmpty(c.Profile) ? "SFTP" : "Пристрій");

            using var dlg = new QuickJumpDialog(entries);

            if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedPath))
            {
                Navigate(active, dlg.SelectedPath);
                active.ListView.Focus();
            }
        }

        // F3 — вбудований переглядач (F4 лишається за зовнішнім редактором)
        private void ViewSelected()
        {
            if (Vfs.IsDevice(GetCurrentPath() ?? "")) { _ = ViewDeviceAsync(GetCurrentPath()); return; }

            var path = GetCurrentFile();
            if (path == null) return;

            try { new ViewerForm(path).Show(this); }
            catch (Exception ex) { ShowError(ex.Message); }
        }

        // Ctrl+Shift+H
        private void ShowHashes()
        {
            var path = GetCurrentFile();
            if (path == null) return;

            try
            {
                using var dlg = new HashDialog(path);
                dlg.ShowDialog(this);
            }
            catch (Exception ex) { ShowError(ex.Message); }
        }

        // Пробіл: рахує розмір виділених/позначених папок у фоні й показує його в колонці «Розмір»
        private async Task CalcFolderSizesAsync()
        {
            var dirs = GetMarkedOrCurrent().Where(Directory.Exists).ToList();
            if (dirs.Count == 0)
            {
                ShowNotice("Для підрахунку розміру виберіть папку.");
                return;
            }

            sizeCts?.Cancel();
            var cts = sizeCts = new CancellationTokenSource();

            try
            {
                foreach (var dir in dirs)
                {
                    ShowNotice($"Підрахунок розміру: «{Path.GetFileName(dir)}»…", 600000);

                    long size = await Task.Run(() => DirectorySize(dir, cts.Token), cts.Token);
                    folderSizes[dir] = size;
                    UpdateSizeCells(dir, size);
                }

                noticeTimer?.Stop();
                UpdateStatus();   // повертаємо звичайний рядок статусу
            }
            catch (OperationCanceledException) { }
        }

        private static long DirectorySize(string dir, CancellationToken ct)
        {
            long sum = 0;
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint   // посилання не обходимо
            };

            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", opts))
            {
                ct.ThrowIfCancellationRequested();
                sum += f.Length;
            }
            return sum;
        }

        // Размер уже в folderSizes: строку нужно только перерисовать (CreateItem его подхватит)
        private void UpdateSizeCells(string dir, long size)
        {
            foreach (var p in new[] { left, right })
            {
                var rows = Rows(p.ListView);
                for (int i = 0; i < rows.Count; i++)
                {
                    if (rows[i].IsDirectory &&
                        string.Equals(rows[i].FullPath, dir, StringComparison.OrdinalIgnoreCase))
                    {
                        p.ListView.RedrawItems(i, i, false);
                        break;
                    }
                }
            }
        }

        #endregion

        #region Оформлення

        private void ApplyMainColors()
        {
            var c = AppTheme.Current;

            splitMain.BackColor = c.Splitter;
            panelLeft.BackColor = c.Surface;
            panelRight.BackColor = c.Surface;
            panelTree.BackColor = c.Border;
            treeView.BackColor = c.Surface;

            // Тонка розділювальна лінія зліва від панелі перегляду
            panelPreview.BackColor = c.Border;
            previewContent.BackColor = c.Content;
            previewHeader.BackColor = c.Header;
            previewHeader.ForeColor = c.Text;
            previewText.BackColor = c.Content;
            previewList.BackColor = c.Content;

            HighlightPanel(left);
            HighlightPanel(right);
            ApplyFrame();
            titleBar?.Invalidate();
        }

        private void OnThemeChanged()
        {
            ThemeManager.Apply(this);
            ApplyMainColors();
            ApplyToolbarIcons();

            foreach (var p in new[] { left, right })
                FillList(p, GetFocusedName(p), p.ListView.FocusedItem?.Index ?? 0);

            Invalidate(true);
        }

        private void SystemPrefChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
        {
            if (AppTheme.Mode != ThemeMode.System || IsDisposed || !IsHandleCreated) return;
            BeginInvoke(new Action(AppTheme.Refresh));
        }

        private void BuildThemeMenu()
        {
            var root = new ToolStripMenuItem("Тема оформлення");

            var modes = new (string Title, ThemeMode Mode)[]
            {
                ("AUREON", ThemeMode.Aureon),
                ("Темна", ThemeMode.Dark),
                ("Світла", ThemeMode.Light),
                ("Як у системі", ThemeMode.System)
            };

            foreach (var (title, mode) in modes)
            {
                var item = new ToolStripMenuItem(title) { Tag = mode, Checked = AppTheme.Mode == mode };
                item.Click += (s, e) =>
                {
                    AppTheme.SetMode(mode);
                    foreach (ToolStripMenuItem other in root.DropDownItems)
                        other.Checked = (ThemeMode)other.Tag == AppTheme.Mode;
                };
                root.DropDownItems.Add(item);
            }

            var accentRoot = new ToolStripMenuItem("Акцентний колір");

            var defaultItem = new ToolStripMenuItem("За замовчуванням теми") { Tag = "default" };
            defaultItem.Click += (s, e) =>
            {
                AppTheme.SetAccent(null);
                UpdateAccentChecks(accentRoot);
            };
            accentRoot.DropDownItems.Add(defaultItem);
            accentRoot.DropDownItems.Add(new ToolStripSeparator());

            foreach (var (name, color) in AppTheme.AccentPresets)
            {
                var item = new ToolStripMenuItem(name) { Tag = color, Image = MakeSwatch(color) };
                item.Click += (s, e) =>
                {
                    AppTheme.SetAccent(color);
                    UpdateAccentChecks(accentRoot);
                };
                accentRoot.DropDownItems.Add(item);
            }

            accentRoot.DropDownItems.Add(new ToolStripSeparator());

            var custom = new ToolStripMenuItem("Свій колір…");
            custom.Click += (s, e) =>
            {
                var c = PickerDialogs.PickColor(this, AppTheme.Current.Accent);
                if (c.HasValue)
                {
                    AppTheme.SetAccent(c.Value);
                    UpdateAccentChecks(accentRoot);
                }
            };
            accentRoot.DropDownItems.Add(custom);

            UpdateAccentChecks(accentRoot);

            viewMenu.DropDownItems.Add(new ToolStripSeparator());
            viewMenu.DropDownItems.Add(root);
            viewMenu.DropDownItems.Add(accentRoot);
            viewMenu.DropDownOpening += (s, e) =>
            {
                foreach (ToolStripMenuItem other in root.DropDownItems)
                    other.Checked = (ThemeMode)other.Tag == AppTheme.Mode;
                UpdateAccentChecks(accentRoot);
            };
        }

        private static void UpdateAccentChecks(ToolStripMenuItem accentRoot)
        {
            foreach (ToolStripItem it in accentRoot.DropDownItems)
            {
                if (it is not ToolStripMenuItem mi) continue;

                if (mi.Tag is Color c)
                    mi.Checked = AppTheme.AccentOverride is Color a && a.ToArgb() == c.ToArgb();
                else if (mi.Tag is string s && s == "default")
                    mi.Checked = AppTheme.AccentOverride == null;
            }
        }

        private static Bitmap MakeSwatch(Color c)
        {
            var bmp = new Bitmap(16, 16);
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var b = new SolidBrush(c);
            g.FillEllipse(b, 1, 1, 13, 13);
            return bmp;
        }

        #endregion

        #region Сесія

        private void ApplyWindowSession(SessionData s)
        {
            try
            {
                if (s.Width >= MinimumSize.Width && s.Height >= MinimumSize.Height)
                {
                    var rect = new Rectangle(s.X, s.Y, s.Width, s.Height);

                    if (Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(rect)))
                    {
                        StartPosition = FormStartPosition.Manual;
                        Bounds = rect;
                    }
                }

                if (s.Maximized) WindowState = FormWindowState.Maximized;

                previewVisible = s.PreviewVisible;
                panelPreview.Visible = previewVisible;
                if (s.Recent != null)
                    recentFolders.AddRange(s.Recent.Where(r => !string.IsNullOrWhiteSpace(r)).Take(AppSettings.Current.RecentCount));
            }
            catch { }
        }

        private void ApplyLayoutSession(SessionData s)
        {
            try
            {
                if (s.PreviewWidth >= 150) panelPreview.Width = Math.Min(s.PreviewWidth, Math.Max(150, ClientSize.Width / 2));
                if (s.TreeWidth >= 120) panelTree.Width = Math.Min(s.TreeWidth, Math.Max(120, ClientSize.Width / 3));

                int total = splitMain.Width - splitMain.SplitterWidth;
                int dist = (int)(total * Math.Clamp(s.SplitRatio, 0.15, 0.85));
                int max = Math.Max(splitMain.Panel1MinSize, splitMain.Width - splitMain.Panel2MinSize - splitMain.SplitterWidth);
                splitMain.SplitterDistance = Math.Clamp(dist, splitMain.Panel1MinSize, max);
            }
            catch { }
        }

        private void RestorePanel(PanelState p, PanelSession s, string defaultPath)
        {
            p.SortColumn = Math.Clamp(s?.SortColumn ?? 0, 0, 5);
            p.SortAscending = s?.SortAscending ?? true;

            var paths = (s?.Tabs ?? new List<string>())
                .Select(ResolveExistingPath)
                .Where(x => x != null)
                .Take(20)
                .ToList();
            if (paths.Count == 0) paths.Add(defaultPath);

            Navigate(p, paths[0]);
            for (int i = 1; i < paths.Count; i++)
            {
                NewTab(p);
                Navigate(p, paths[i], addHistory: false);
            }

            int sel = Math.Clamp(s?.SelectedTab ?? 0, 0, p.Tabs.TabPages.Count - 1);
            if (p.Tabs.SelectedIndex != sel)
                p.Tabs.SelectedIndex = sel;
        }

        private static string ResolveExistingPath(string path)
        {
            if (Vfs.IsSftp(path) || Vfs.IsDevice(path)) return null;
            if (string.IsNullOrWhiteSpace(path)) return null;

            var probe = ProbeDirectory(path);
            if (probe == true) return path;
            if (probe == null) return null;

            return FindExistingParent(path);
        }

        private void SaveSession()
        {
            try
            {
                var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;

                SessionStore.Save(new SessionData
                {
                    X = b.X,
                    Y = b.Y,
                    Width = b.Width,
                    Height = b.Height,
                    Maximized = WindowState == FormWindowState.Maximized,
                    SplitRatio = splitMain.SplitterDistance / (double)Math.Max(1, splitMain.Width - splitMain.SplitterWidth),
                    PreviewWidth = panelPreview.Width,
                    TreeWidth = panelTree.Width,
                    PreviewVisible = previewVisible,
                    TreeVisible = panelTree.Visible,
                    ShowHidden = showHidden,
                    ActivePanel = active == right ? "right" : "left",
                    Left = CapturePanel(left),
                    Right = CapturePanel(right),
                    Theme = AppTheme.Mode.ToString(),
                    Accent = AppTheme.AccentOverride is Color acc ? $"#{acc.R:X2}{acc.G:X2}{acc.B:X2}" : "",
                    Recent = recentFolders.ToList(),
                });
            }
            catch { }
        }

        private static PanelSession CapturePanel(PanelState p) => new()
        {
            Tabs = p.TabPaths.ToList(),
            SelectedTab = Math.Max(0, p.Tabs.SelectedIndex),
            SortColumn = p.SortColumn,
            SortAscending = p.SortAscending
        };

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!EditorManager.ConfirmCloseAll()) { e.Cancel = true; return; }


            if (transfers != null && transfers.ActiveCount > 0 &&
                Dialogs.Show(this,
                    $"Виконується або очікує передач: {transfers.ActiveCount}.\nСкасувати їх і вийти з програми?\n\nНедописані файли буде видалено.",
                    "Вихід", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                e.Cancel = true;
                return;
            }

            if (terminalDock != null && terminalDock.HasLiveSessions &&
               Dialogs.Show(this, "Відкриті сесії SSH-терміналу буде закрито. Продовжити вихід?",
                   "Вихід", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                e.Cancel = true;
                return;
            }

            base.OnFormClosing(e);

            if (!e.Cancel)
            {
                transfers?.CancelAllAndWait(4000);
                SaveSession();
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            SyslogServer.Stop();
            terminalDock?.CloseAll();
            RemoteEditSession.DisposeAll();
            SftpManager.DisconnectAll();
            if (AppSettings.Current.CleanTempOnExit) Vfs.CleanupTemp(true);
            AppTheme.Changed -= OnThemeChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemPrefChanged;

            foreach (var p in new[] { left, right })
            {
                if (p == null) continue;
                p.LoadCts?.Cancel();
                p.Watcher?.Dispose();
                p.Watcher = null;
            }
            driveDebounceTimer?.Dispose();
            base.OnFormClosed(e);
        }

        #endregion

        #region Активна панель

        private void SetActive(PanelState p)
        {
            if (p == null) return;
            if (active == p)
            {
                HighlightPanel(left);
                HighlightPanel(right);
                return;
            }

            active = p;
            left.IsActive = p == left;
            right.IsActive = p == right;

            HighlightPanel(left);
            HighlightPanel(right);
            UpdateStatus();
            HighlightTreeNode(p.CurrentPath);
        }

        private void HighlightPanel(PanelState p)
        {
            var c = AppTheme.Current;
            p.ListView.BackColor = p.IsActive ? c.ContentActive : c.Content;
            p.PathBox.BackColor = p.IsActive ? c.InputActive : c.Input;
            p.PathBox.ForeColor = c.Text;

            p.Tabs.Invalidate();
            p.Bar?.Invalidate();
            p.Drives?.Invalidate();
        }

        private PanelState Inactive => active == left ? right : left;

        private PanelState GetPanelForControl(Control c)
        {
            if (c == null) return left;
            if (c == listViewLeft || c == pathBoxLeft || c == filterLeft) return left;
            if (c == listViewRight || c == pathBoxRight || c == filterRight) return right;
            var parent = c;
            while (parent != null)
            {
                if (parent == tabPageLeft || parent == tabControlLeft) return left;
                if (parent == tabPageRight || parent == tabControlRight) return right;
                parent = parent.Parent;
            }
            return left;
        }

        #endregion

        #region Вкладки

        private void NewTab(PanelState p)
        {
            if (p == null) return;

            string startPath = p.CurrentPath;
            p.TabPaths.Add(startPath);

            var page = new TabPage(GetShortName(startPath));

            var lv = new ListView { Dock = DockStyle.Fill };
            SetupListView(lv);
            lv.DoubleClick += ListView_DoubleClick;
            lv.KeyDown += ListView_KeyDown;
            lv.SelectedIndexChanged += ListView_SelectedIndexChanged;
            lv.ColumnClick += ListView_ColumnClick;
            lv.ItemDrag += ListView_ItemDrag;
            lv.DragEnter += ListView_DragEnter;
            lv.DragDrop += ListView_DragDrop;
            lv.Enter += (s, e) => SetActive(p);
            lv.MouseDown += (s, e) => SetActive(p);

            var pb = new TextBox
            {
                Dock = DockStyle.Top,
                Font = new Font("Consolas", 9.5F),
                BorderStyle = BorderStyle.FixedSingle,
                Text = startPath
            };
            pb.KeyDown += PathBox_KeyDown;

            var fb = new TextBox
            {
                Dock = DockStyle.Top,
                Font = new Font("Segoe UI", 9.5F),
                BorderStyle = BorderStyle.FixedSingle,
                PlaceholderText = "Фільтр (Esc — приховати)…",
                Visible = false
            };
            fb.KeyDown += FilterBox_KeyDown;
            fb.TextChanged += Filter_TextChanged;

            page.Controls.Add(lv);
            page.Controls.Add(fb);
            page.Controls.Add(pb);

            var bar = AttachBreadcrumb(p, page, pb);
            page.Tag = new TabUi { ListView = lv, PathBox = pb, FilterBox = fb, Bar = bar };

            ThemeManager.Apply(page);

            p.Tabs.TabPages.Add(page);
            p.Tabs.SelectedTab = page;
            lv.Focus();
        }

        private void CloseCurrentTab(PanelState p)
        {
            if (p == null) return;
            CloseTabAt(p, p.Tabs.SelectedIndex);
        }

        private void CloseTabAt(PanelState p, int idx)
        {
            if (p == null) return;

            if (p.Tabs.TabPages.Count <= 1)
            {
                ShowNotice("Не можна закрити останню вкладку.");
                return;
            }

            if (idx < 0 || idx >= p.TabPaths.Count || idx >= p.Tabs.TabPages.Count) return;

            var page = p.Tabs.TabPages[idx];

            p.TabPaths.RemoveAt(idx);
            p.Tabs.TabPages.RemoveAt(idx);

            if (p.CurrentTabIndex >= p.TabPaths.Count)
                p.CurrentTabIndex = p.TabPaths.Count - 1;

            OnTabChanged(p);
            page.Dispose();
        }

        private void OnTabChanged(PanelState p)
        {
            if (p == null || p.Tabs.TabPages.Count == 0) return;

            int idx = p.Tabs.SelectedIndex;
            if (idx < 0 || idx >= p.TabPaths.Count) return;

            if (p.Tabs.TabPages[idx].Tag is not TabUi ui) return;

            p.ListView = ui.ListView;
            p.PathBox = ui.PathBox;
            p.FilterBox = ui.FilterBox;
            p.Bar = ui.Bar;
            p.CurrentTabIndex = idx;
            p.CurrentPath = p.TabPaths[idx];

            SetActive(p);
            LoadFiles(p);
        }

        #endregion


        #region Модель списка (VirtualMode)

        // Строки, которые сейчас показывает список (с учётом фильтра и сортировки, вместе со строкой «..»)
        private static readonly ConditionalWeakTable<ListView, List<FileEntry>> viewRows = new();

        private static List<FileEntry> Rows(ListView lv) => viewRows.GetOrCreateValue(lv);

        private static FileEntry EntryAt(ListView lv, int index)
        {
            var rows = Rows(lv);
            return index >= 0 && index < rows.Count ? rows[index] : null;
        }

        private static List<FileEntry> SelectedEntries(ListView lv)
        {
            var rows = Rows(lv);
            var list = new List<FileEntry>(lv.SelectedIndices.Count);
            foreach (int i in lv.SelectedIndices)
                if (i >= 0 && i < rows.Count) list.Add(rows[i]);
            return list;
        }

        // Элементы создаются только для видимых строк
        private void ListView_RetrieveVirtualItem(object sender, RetrieveVirtualItemEventArgs e)
        {
            var rows = Rows((ListView)sender);

            if (e.ItemIndex >= 0 && e.ItemIndex < rows.Count)
            {
                e.Item = CreateItem(rows[e.ItemIndex]);
                return;
            }

            var empty = new ListViewItem("");
            empty.SubItems.Add("");
            empty.SubItems.Add("");
            empty.SubItems.Add("");
            e.Item = empty;
        }

        // Быстрый поиск набором букв
        private void ListView_SearchForVirtualItem(object sender, SearchForVirtualItemEventArgs e)
        {
            var rows = Rows((ListView)sender);
            if (!e.IsTextSearch || rows.Count == 0) return;

            int start = Math.Max(0, e.StartIndex);
            for (int k = 0; k < rows.Count; k++)
            {
                int i = (start + k) % rows.Count;
                if (rows[i].Name.StartsWith(e.Text, StringComparison.CurrentCultureIgnoreCase))
                {
                    e.Index = i;
                    return;
                }
            }
        }

        // Подсветка папки-цели при перетаскивании рисуется поверх строки (после ThemedViews)
        private void ListView_DrawDropOverlay(object sender, DrawListViewSubItemEventArgs e)
        {
            if (dropHotList == null || !ReferenceEquals(sender, dropHotList) || e.ItemIndex != dropHotIndex) return;

            var lv = (ListView)sender;
            Rectangle cell = e.Bounds;
            if (e.ColumnIndex == 0)
            {
                var row = e.Item.GetBounds(ItemBoundsPortion.Entire);
                cell = new Rectangle(row.Left, row.Top, lv.Columns[0].Width, row.Height);
            }

            using var b = new SolidBrush(Color.FromArgb(80, AppTheme.Current.Accent));
            e.Graphics.FillRectangle(b, cell);
        }

        #endregion

        #region Навігація

        private void Navigate(PanelState p, string path, bool addHistory = true, string selectName = null)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            if (Vfs.IsVirtual(path))
                path = Vfs.Normalize(path.Trim());
            else
            {
                path = path.Trim().TrimEnd('\\', '/');
                if (path.Length == 2 && path[1] == ':') path += "\\";
            }

            if (ProbeDirectory(path) == false)
            {
                Dialogs.Show($"Шлях недоступний:\n{path}", "Помилка",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string oldPath = p.CurrentPath;
            bool changed = !string.Equals(oldPath, path, StringComparison.OrdinalIgnoreCase);

            p.CurrentPath = path;
            AddRecent(path);
            p.PathBox.Text = path;

            if (p.CurrentTabIndex >= 0 && p.CurrentTabIndex < p.TabPaths.Count)
            {
                p.TabPaths[p.CurrentTabIndex] = path;
                p.Tabs.TabPages[p.CurrentTabIndex].Text = GetShortName(path);
            }

            if (p.FilterBox.Text.Length > 0)
                p.FilterBox.Text = "";
            p.FilterBox.Visible = false;

            LoadFiles(p, selectName);

            if (addHistory && changed)
            {
                if (p.Back.Count == 0 && !string.IsNullOrEmpty(oldPath))
                    p.Back.Push(oldPath);

                p.Back.Push(path);
                p.Forward.Clear();
            }

            if (p == active)
                HighlightTreeNode(path);
        }

        private static bool? ProbeDirectory(string path, int timeoutMs = 800)
        {
            try
            {
                var task = Task.Run(() => Vfs.IsVirtual(path) ? Vfs.DirectoryExists(path) : Directory.Exists(path));
                return task.Wait(timeoutMs) ? task.Result : null;
            }
            catch { return false; }
        }

        private void LoadFiles(PanelState p, string selectName = null, int fallbackIndex = 0,
                               ISet<string> keepSelected = null)
        {
            _ = LoadFilesAsync(p, selectName, fallbackIndex, keepSelected);
        }

        private async Task LoadFilesAsync(PanelState p, string selectName, int fallbackIndex, ISet<string> keepSelected)
        {
            p.LoadCts?.Cancel();
            var cts = new CancellationTokenSource();
            p.LoadCts = cts;
            int version = ++p.LoadVersion;

            string path = p.CurrentPath;
            bool hidden = showHidden;
            p.Loading = true;

            if (!string.Equals(p.WatchedPath, path, StringComparison.OrdinalIgnoreCase))
            {
                p.WatchedPath = path;
                p.Watcher?.Watch(Vfs.IsVirtual(path) ? null : path);
                p.Drives?.SetCurrent(Vfs.IsSftp(path) || Vfs.IsDevice(path) ? "" : Path.GetPathRoot(Vfs.LocalFolder(path)));
            }

            _ = ShowLoadingHintAsync(p, version);

            LoadResult result;
            try
            {
                result = await Task.Run(() => ReadDirectory(path, hidden, cts.Token), cts.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { result = new LoadResult { Error = ex.Message }; }

            if (version != p.LoadVersion || IsDisposed) return;

            p.Loading = false;
            p.ListView.Cursor = Cursors.Default;

            if (result.Missing)
            {
                string fallback = result.FallbackPath ??
                                  Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

                if (!string.Equals(fallback, path, StringComparison.OrdinalIgnoreCase))
                {
                    pendingNotice = $"Папка «{Shorten(path)}» недоступна — відкрито «{Shorten(fallback)}»";
                    Navigate(p, fallback, addHistory: false);
                }
                return;
            }

            if (keepSelected != null && result.Error == null && SameEntries(p.Entries, result.Entries))
                return;

            p.Entries = result.Entries;
            FillList(p, selectName, fallbackIndex, keepSelected);

            if (result.Error != null)
                ShowNotice($"«{Shorten(path)}»: {result.Error}", 6000);
            else if (pendingNotice != null)
            {
                ShowNotice(pendingNotice, 6000);
                pendingNotice = null;
            }
        }

        private async Task ShowLoadingHintAsync(PanelState p, int version)
        {
            await Task.Delay(250);
            if (IsDisposed || !p.Loading || p.LoadVersion != version) return;

            p.ListView.Cursor = Cursors.AppStarting;
            if (p == active) statusLabel.Text = "Завантаження…";
        }

        private sealed class LoadResult
        {
            public List<FileEntry> Entries = new();
            public bool Missing;
            public string FallbackPath;
            public string Error;
        }


        // Чтение папки внутри архива (выполняется в фоновом потоке)
        // Чтение папки внутри архива или на сервере (выполняется в фоновом потоке)
        private static LoadResult ReadVirtualDirectory(string path, bool includeHidden, CancellationToken ct)
        {
            var result = new LoadResult();

            if (Vfs.IsDevice(path))
            {
                try { result.Entries = Vfs.List(path, includeHidden, ct); }
                catch (OperationCanceledException) { throw; }
                catch (DirectoryNotFoundException)
                {
                    string cur = Vfs.Parent(path);
                    while (cur != null && !Vfs.DirectoryExists(cur)) cur = Vfs.Parent(cur);

                    result.Missing = cur != null;
                    result.FallbackPath = cur;
                    if (cur == null) result.Error = "вузол пристрою недоступний";
                }
                catch (Exception ex) { result.Error = ex.Message; }

                return result;
            }

            if (Vfs.IsSftp(path))
            {
                try { result.Entries = Vfs.List(path, includeHidden, ct); }
                catch (OperationCanceledException) { throw; }
                catch (DirectoryNotFoundException)
                {
                    // папки на сервере больше нет — ищем ближайшую существующую (не более 6 шагов)
                    string cur = Vfs.Parent(path);
                    for (int i = 0; i < 6 && cur != null && !Vfs.DirectoryExists(cur); i++)
                        cur = Vfs.Parent(cur);

                    result.Missing = cur != null;
                    result.FallbackPath = cur;
                    if (cur == null) result.Error = "папка недоступна на сервері";
                }
                catch (Exception ex) { result.Error = ex.Message; }

                return result;
            }

            Vfs.TrySplit(path, out var archive, out _);

            try
            {
                if (!File.Exists(archive))
                {
                    result.Missing = true;
                    result.FallbackPath = FindExistingParent(archive);
                    return result;
                }

                result.Entries = Vfs.List(path, includeHidden, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (DirectoryNotFoundException)
            {
                // внутренней папки больше нет — поднимаемся к ближайшей существующей
                string cur = Vfs.Parent(path);
                while (Vfs.IsVirtual(cur) && !Vfs.DirectoryExists(cur))
                    cur = Vfs.Parent(cur);

                result.Missing = true;
                result.FallbackPath = cur;
            }
            catch (Exception ex) { result.Error = "архів: " + ex.Message; }

            return result;
        }

        private static LoadResult ReadDirectory(string path, bool includeHidden, CancellationToken ct)
        {
            if (Vfs.IsVirtual(path))
                return ReadVirtualDirectory(path, includeHidden, ct);
            var result = new LoadResult();

            if (!Directory.Exists(path))
            {
                result.Missing = true;
                result.FallbackPath = FindExistingParent(path);
                return result;
            }

            var entries = new List<FileEntry>();
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false,
                AttributesToSkip = includeHidden ? 0 : FileAttributes.Hidden | FileAttributes.System
            };

            try
            {
                var di = new DirectoryInfo(path);

                foreach (var d in di.EnumerateDirectories("*", opts))
                {
                    ct.ThrowIfCancellationRequested();
                    entries.Add(new FileEntry
                    {
                        Name = d.Name,
                        FullPath = d.FullName,
                        IsDirectory = true,
                        IsLink = d.Attributes.HasFlag(FileAttributes.ReparsePoint),
                        Modified = SafeTime(() => d.LastWriteTime)
                    });
                }

                foreach (var f in di.EnumerateFiles("*", opts))
                {
                    ct.ThrowIfCancellationRequested();
                    entries.Add(new FileEntry
                    {
                        Name = f.Name,
                        FullPath = f.FullName,
                        IsDirectory = false,
                        Size = SafeLen(() => f.Length),
                        Modified = SafeTime(() => f.LastWriteTime)
                    });
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (DirectoryNotFoundException)
            {
                result.Missing = true;
                result.FallbackPath = FindExistingParent(path);
                return result;
            }
            catch (UnauthorizedAccessException) { result.Error = "немає доступу до папки"; }
            catch (Exception ex) { result.Error = ex.Message; }

            result.Entries = entries;
            return result;
        }

        private static string FindExistingParent(string path)
        {
            try
            {
                string cur = Path.TrimEndingDirectorySeparator(path);
                while (!string.IsNullOrEmpty(cur))
                {
                    string parent = Directory.GetParent(cur)?.FullName;
                    if (parent == null) break;
                    if (Directory.Exists(parent)) return parent;
                    cur = parent;
                }
            }
            catch { }
            return null;
        }

        private static bool SameEntries(List<FileEntry> a, List<FileEntry> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;

            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].Name != b[i].Name || a[i].IsDirectory != b[i].IsDirectory ||
                    a[i].Size != b[i].Size || a[i].Modified != b[i].Modified)
                    return false;
            }
            return true;
        }

        private FolderWatcher CreateWatcher(PanelState p)
        {
            var w = new FolderWatcher(700);
            w.Changed += () => QuietRefresh(p);
            return w;
        }

        // Оновлення «за кадром»: зберігає виділення, фокус і прокрутку
        private void QuietRefresh(PanelState p)
        {
            if (p == null || IsDisposed) return;

            if (p.Loading || p.ListView.LabelEdit)
            {
                p.Watcher?.Kick();
                return;
            }

            var lv = p.ListView;
            var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var en in SelectedEntries(lv))
                if (!en.IsParent) selected.Add(en.Name);

            LoadFiles(p, GetFocusedName(p), lv.FocusedItem?.Index ?? 0, selected);
        }

        // Фильтр + сортировка + передача строк в виртуальный список (диск не читаем)
        // Фильтр + сортировка + передача строк в виртуальный список (диск не читаем)
        private void FillList(PanelState p, string selectName = null, int fallbackIndex = 0,
                              ISet<string> keepSelected = null)
        {
            if (p.Loading) return;

            var lv = p.ListView;
            string filter = p.FilterBox.Text.Trim();

            var view = (filter.Length == 0
                    ? p.Entries
                    : p.Entries.Where(e => e.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase)))
                .ToList();

            view.Sort(new FileEntryComparer(p.SortColumn, p.SortAscending));

            p.DirCount = view.Count(e => e.IsDirectory);
            p.FileCount = view.Count - p.DirCount;

            // рядок ".." для переходу нагору (коли фільтр порожній)
            if (filter.Length == 0)
            {
                string parent = GetParentPath(p.CurrentPath);
                if (parent != null)
                    view.Insert(0, new FileEntry { Name = "..", FullPath = parent, IsDirectory = true, IsParent = true });
            }

            int idx = 0;
            if (selectName != null)
            {
                idx = view.FindIndex(e => string.Equals(e.Name, selectName, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) idx = Math.Min(Math.Max(fallbackIndex, 0), view.Count - 1);
            }
            if (idx < 0) idx = 0;

            int topIndex = keepSelected != null ? UiHelpers.TopIndex(lv) : -1;

            _filling = true;
            lv.BeginUpdate();
            try
            {
                lv.SelectedIndices.Clear();

                var rows = Rows(lv);
                rows.Clear();
                rows.AddRange(view);

                lv.VirtualListSize = view.Count;   // <--- ОБЯЗАТЕЛЬНО для VirtualMode

                EnsureRemoteColumns(lv, Vfs.IsSftp(p.CurrentPath));
                lv.Invalidate();
                UpdateSortHeaders(p);

                if (view.Count > 0)
                {
                    bool anySelected = false;
                    if (keepSelected != null && keepSelected.Count > 0)
                    {
                        for (int i = 0; i < view.Count; i++)
                        {
                            if (!view[i].IsParent && keepSelected.Contains(view[i].Name))
                            {
                                lv.SelectedIndices.Add(i);
                                anySelected = true;
                            }
                        }
                    }
                    if (!anySelected) lv.SelectedIndices.Add(idx);

                    lv.Items[idx].Focused = true;

                    if (keepSelected == null || topIndex < 0)
                        lv.EnsureVisible(idx);
                    else
                        UiHelpers.SetTopIndex(lv, Math.Min(topIndex, view.Count - 1));
                }
            }
            finally
            {
                lv.EndUpdate();
                _filling = false;
            }

            UpdateStatus();

            if (p == active)
            {
                UpdatePreview(GetCurrentPath());

                if (keepSelected == null && !p.FilterBox.Focused && !p.PathBox.Focused)
                    lv.Focus();
            }
        }

        private ListViewItem CreateItem(FileEntry e)
        {
            string sizeText = e.IsParent ? ""
                : e.IsDirectory ? (folderSizes.TryGetValue(e.FullPath, out long fs) ? FormatSize(fs) : "<DIR>")
                : FormatSize(e.Size);

            var item = new ListViewItem(e.Name, FileIcons.GetKey(e)) { Tag = e };
            item.SubItems.Add(e.Extension);
            item.SubItems.Add(sizeText);
            item.SubItems.Add(e.IsParent || e.Modified == DateTime.MinValue
                ? "" : e.Modified.ToString("dd.MM.yyyy HH:mm"));
            item.SubItems.Add(e.Perms ?? "");     // лише для SFTP; у звичайних списках колонок немає
            item.SubItems.Add(e.Owner ?? "");

            if (markedPaths.Contains(e.FullPath))
                item.BackColor = PanelState.MarkedColor;

            return item;
        }



        private static string GetFocusedName(PanelState p)
            => (p.ListView.FocusedItem?.Tag as FileEntry)?.Name;

        private static string GetParentPath(string path)
        {
            try
            {
                if (Vfs.IsVirtual(path)) return Vfs.Parent(path);
                return Directory.GetParent(Path.TrimEndingDirectorySeparator(path))?.FullName;
            }
            catch { return null; }
        }

        private static DateTime SafeTime(Func<DateTime> getter)
        {
            try { return getter(); }
            catch { return DateTime.MinValue; }
        }

        private static long SafeLen(Func<long> getter)
        {
            try { return getter(); }
            catch { return 0; }
        }

        // Колонка імені займає вільне місце
        private static void FitNameColumn(ListView lv)
        {
            if (lv.Columns.Count < 4) return;

            int others = 0;
            for (int i = 1; i < lv.Columns.Count; i++) others += lv.Columns[i].Width;

            lv.Columns[0].Width = Math.Max(120, lv.ClientSize.Width - others - SystemInformation.VerticalScrollBarWidth);
        }

        // Для папок на сервері SFTP додаємо колонки «Права» та «Власник»; для звичайних — прибираємо
        private void EnsureRemoteColumns(ListView lv, bool remote)
        {
            var cols = lv.Columns;

            if (remote && cols.Count == 4)
            {
                cols.Add(ColumnTitles[4], LogicalToDeviceUnits(100));
                cols.Add(ColumnTitles[5], LogicalToDeviceUnits(120));
            }
            else if (!remote && cols.Count > 4)
            {
                while (cols.Count > 4) cols.RemoveAt(cols.Count - 1);
            }
            else return;

            FitNameColumn(lv);
        }

        private void UpdateSortHeaders(PanelState p)
        {
            var cols = p.ListView.Columns;
            for (int i = 0; i < cols.Count && i < ColumnTitles.Length; i++)
                cols[i].Text = ColumnTitles[i] + (i == p.SortColumn ? (p.SortAscending ? "  ▲" : "  ▼") : "");
        }

        private void SetupListView(ListView lv)
        {
            lv.BeginUpdate();
            lv.View = View.Details;
            lv.VirtualMode = true;          // элементы создаются по требованию (быстро для огромных папок)
            lv.FullRowSelect = true;
            lv.HideSelection = false;
            lv.MultiSelect = true;
            lv.AllowDrop = true;
            lv.BorderStyle = BorderStyle.None;
            lv.Font = new Font("Segoe UI", (float)AppSettings.Current.ListFontSize);
            lv.SmallImageList = FileIcons.Images;

            lv.Columns.Clear();
            lv.Columns.Add(ColumnTitles[0], 280);
            lv.Columns.Add(ColumnTitles[1], 60);
            lv.Columns.Add(ColumnTitles[2], 90, HorizontalAlignment.Right);
            lv.Columns.Add(ColumnTitles[3], 130);
            lv.EndUpdate();

            UiHelpers.EnableDoubleBuffer(lv);
            UiHelpers.ApplyExplorerTheme(lv);
            ThemedViews.Attach(lv);

            lv.RetrieveVirtualItem += ListView_RetrieveVirtualItem;
            lv.SearchForVirtualItem += ListView_SearchForVirtualItem;
            lv.VirtualItemsSelectionRangeChanged += (s, e) => ListView_SelectedIndexChanged(s, EventArgs.Empty);
            lv.DrawSubItem += ListView_DrawDropOverlay;   // подписка после ThemedViews: рисуется поверх

            lv.LabelEdit = false;
            lv.AfterLabelEdit += ListView_AfterLabelEdit;
            lv.MouseUp += ListView_MouseUp;
            lv.DragOver += ListView_DragOver;
            lv.DragLeave += ListView_DragLeave;

            lv.Resize += (s, e) => FitNameColumn(lv);
        }

        private static string SafeDate(Func<DateTime> getter)
        {
            try { return getter().ToString("dd.MM.yyyy HH:mm"); }
            catch { return "—"; }
        }

        private static string FormatSize(long bytes)
        {
            string[] sizes = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
            double len = bytes;
            int order = 0;
            while (len >= 1024 && order < sizes.Length - 1) { order++; len /= 1024; }
            return $"{len:0.##} {sizes[order]}";
        }

        private void GoUp(PanelState p)
        {
            try
            {
                string cur = p.CurrentPath;
                string parent = GetParentPath(cur);
                if (parent == null) return;

                // выходя из папки (или архива), ставим курсор на неё
                string select = Vfs.IsVirtual(cur)
                    ? Vfs.LastName(cur)
                    : Path.GetFileName(Path.TrimEndingDirectorySeparator(cur));

                Navigate(p, parent, selectName: select);
            }
            catch { }
        }

        private void GoBack()
        {
            if (active == null || active.Back.Count <= 1) return;
            active.Forward.Push(active.Back.Pop());
            var prev = active.Back.Peek();
            Navigate(active, prev, addHistory: false);
        }

        private void GoForward()
        {
            if (active == null || active.Forward.Count == 0) return;
            var next = active.Forward.Pop();
            Navigate(active, next, addHistory: false);
        }

        #endregion

        #region Пристрої та Syslog

        private void InitDevices()
        {
            // приймач syslog: за налаштуванням стартує разом із програмою
            if (AppSettings.Current.SyslogAutoStart)
            {
                try { SyslogServer.Start(); }
                catch (Exception ex) { ShowNotice("Не вдалося запустити syslog: " + ex.Message, 7000); }
            }

            Task.Run(SyslogServer.PurgeOld);
        }

        private void ShowSyslog()
        {
            SyslogForm.ShowWindow(this, dir =>
            {
                Navigate(active, dir);
                active.ListView.Focus();
            });
        }

        // Ім'я пристрою/підключення, з яким працює активна панель
        private string CurrentConnectionName()
        {
            string p = active.CurrentPath;
            if (DevicePath.TryParse(p, out var dn, out _)) return dn;
            if (SftpPath.TryParse(p, out var sn, out _)) return sn;
            return null;
        }

        private async Task ConnectDeviceAsync(string name)
        {
            ShowNotice($"Підключення до «{name}»…", 60000);

            try { await Task.Run(() => SftpManager.WithSharedSsh(name, ssh => 0)); }
            catch (OperationCanceledException) { noticeTimer?.Stop(); UpdateStatus(); return; }
            catch (Exception ex)
            {
                noticeTimer?.Stop();
                UpdateStatus();
                ShowError($"Не вдалося підключитися до «{name}»:\n{ex.Message}");
                return;
            }

            noticeTimer?.Stop();
            UpdateStatus();

            Navigate(active, DevicePath.Compose(name, ""));
            active.ListView.Focus();
        }

        // Enter на вузлі пристрою: звіт показується у вьюері, дія виконується після підтвердження
        private async Task OpenDeviceEntryAsync(FileEntry entry)
        {
            string kind = DeviceProvider.NodeKind(entry.FullPath);

            if (kind == "action")
            {
                string confirm = DeviceProvider.ConfirmText(entry.FullPath);
                if (Dialogs.Show(this, string.IsNullOrWhiteSpace(confirm) ? "Виконати дію на пристрої?" : confirm,
                        entry.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;

                ShowNotice("Виконання на пристрої…", 60000);
                try
                {
                    string output = await Task.Run(() => DeviceProvider.RunAction(entry.FullPath));
                    noticeTimer?.Stop();
                    UpdateStatus();

                    string shown = string.IsNullOrWhiteSpace(output) ? "Виконано (пристрій нічого не повернув)." : output.Trim();
                    if (shown.Length > 1800) shown = shown.Substring(0, 1800) + "\n…";
                    Dialogs.Show(this, shown, entry.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    RefreshBoth();
                }
                catch (Exception ex)
                {
                    noticeTimer?.Stop();
                    UpdateStatus();
                    ShowError(ex.Message);
                }
                return;
            }

            await ViewDeviceAsync(entry.FullPath);
        }

        private async Task ViewDeviceAsync(string path)
        {
            ShowNotice("Виконання команди на пристрої…", 60000);

            string temp;
            try { temp = await Task.Run(() => Vfs.ExtractToTemp(path)); }
            finally
            {
                noticeTimer?.Stop();
                UpdateStatus();
            }

            if (temp == null)
            {
                ShowError(DeviceProvider.TakeError() ?? "Не вдалося отримати дані з пристрою.");
                return;
            }

            try { new ViewerForm(temp).Show(this); }
            catch (Exception ex) { ShowError(ex.Message); }
        }

        // Ctrl+Shift+R: довільна команда на поточному пристрої
        private async Task RunDeviceCommandAsync()
        {
            string conn = CurrentConnectionName();
            if (conn == null)
            {
                ShowNotice("Відкрийте панель на пристрої або сервері (Підключення), щоб виконати команду.");
                return;
            }

            string cmd = Prompt.ShowDialog($"Команда для «{conn}» (виконується через SSH):", "Виконати на пристрої");
            if (string.IsNullOrWhiteSpace(cmd)) return;

            ShowNotice("Виконання…", 60000);
            string temp;
            try { temp = await Task.Run(() => DeviceProvider.RunToTemp(conn, cmd.Trim())); }
            catch (OperationCanceledException) { noticeTimer?.Stop(); UpdateStatus(); return; }
            catch (Exception ex)
            {
                noticeTimer?.Stop();
                UpdateStatus();
                ShowError(ex.Message);
                return;
            }

            noticeTimer?.Stop();
            UpdateStatus();
            new ViewerForm(temp).Show(this);
        }

        // Операції запису не застосовуються до віртуальних вузлів пристрою
        private bool RejectDevice()
        {
            if (!Vfs.IsDevice(active.CurrentPath)) return false;

            ShowNotice("У віртуальному каталозі пристрою зміни недоступні. Для справжніх файлів відкрийте «Файли (SFTP)».", 6000);
            return true;
        }

        #endregion

        #region Сортування

        private void ApplySort(PanelState p, int column, bool? ascending = null)
        {
            if (ascending.HasValue)
            {
                p.SortColumn = column;
                p.SortAscending = ascending.Value;
            }
            else if (p.SortColumn == column)
            {
                p.SortAscending = !p.SortAscending;
            }
            else
            {
                p.SortColumn = column;
                p.SortAscending = true;
            }

            FillList(p, GetFocusedName(p));
        }

        private ToolStripMenuItem BuildSortSubMenu(PanelState p)
        {
            var sortMenu = new ToolStripMenuItem("Сортування");
            int colCount = p.ListView.Columns.Count;

            for (int i = 0; i < colCount && i < ColumnTitles.Length; i++)
            {
                int col = i;
                string title = ColumnTitles[col] switch
                {
                    "Ім'я" => "За ім'ям",
                    "Розш." => "За типом (розширенням)",
                    "Розмір" => "За розміром",
                    "Змінено" => "За датою зміни",
                    "Права" => "За правами доступу",
                    "Власник" => "За власником",
                    _ => ColumnTitles[col]
                };

                var item = new ToolStripMenuItem(title)
                {
                    Checked = p.SortColumn == col
                };
                item.Click += (s, e) => ApplySort(p, col);
                sortMenu.DropDownItems.Add(item);
            }

            sortMenu.DropDownItems.Add(new ToolStripSeparator());

            var ascItem = new ToolStripMenuItem("За зростанням") { Checked = p.SortAscending };
            ascItem.Click += (s, e) => ApplySort(p, p.SortColumn, true);
            sortMenu.DropDownItems.Add(ascItem);

            var descItem = new ToolStripMenuItem("За спаданням") { Checked = !p.SortAscending };
            descItem.Click += (s, e) => ApplySort(p, p.SortColumn, false);
            sortMenu.DropDownItems.Add(descItem);

            return sortMenu;
        }

        private void ListView_ColumnClick(object sender, ColumnClickEventArgs e)
        {
            ApplySort(GetPanelForControl((Control)sender), e.Column);
        }

        #endregion

        #region Клавіатура

    

        private Control GetFocusedControl()
        {
            Control c = ActiveControl;
            while (c is ContainerControl cc && cc.ActiveControl != null)
                c = cc.ActiveControl;
            return c;
        }

        #region Гарячі клавіші

        private void Form1_KeyDown(object sender, KeyEventArgs e)
        {
            if (active == null) return;

            // триває перейменування «на місці» — усі клавіші належать полю вводу
            if (active.ListView.LabelEdit) return;

            var focused = GetFocusedControl();
            if (focused is TerminalView) return;   // у терміналі всі клавіші належать серверу

            // Esc у фільтрі очищає його (фіксована поведінка)
            if (e.KeyData == Keys.Escape && active.FilterBox.Focused)
            {
                active.FilterBox.Text = "";
                active.ListView.Focus();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            string id = Hotkeys.Lookup(e.KeyData);
            if (id == null) return;

            // у полі вводу клавіші редагування тексту лишаються за полем
            if (focused is TextBox && Hotkeys.PassesToTextBox(e.KeyData)) return;

            // команди зі списком (Insert, Delete, Пробіл…) — лише коли фокус у списку файлів
            var def = Hotkeys.Find(id);
            if (def.Scope == HotkeyScope.List && focused != active.ListView) return;

            e.Handled = true;
            e.SuppressKeyPress = true;
            ExecuteCommand(id);
        }

        private void ExecuteCommand(string id)
        {
            switch (id)
            {
                // навігація
                case "panel.switch": { var next = Inactive; SetActive(next); next.ListView.Focus(); break; }
                case "nav.up": GoUp(active); break;
                case "nav.back": GoBack(); break;
                case "nav.forward": GoForward(); break;
                case "nav.path": StartPathEdit(active); break;
                case "nav.drive.left": ShowDriveMenu(left); break;
                case "nav.drive.right": ShowDriveMenu(right); break;
                case "nav.quick": ShowQuickJump(); break;
                case "nav.refresh": RefreshBoth(); RefreshDrives(force: true); break;
                case "tab.new": NewTab(active); break;
                case "tab.close": CloseCurrentTab(active); break;
                case "filter.focus": active.FilterBox.Focus(); active.FilterBox.SelectAll(); break;

                // файли
                case "file.view": ViewSelected(); break;
                case "file.edit": EditSelected(); break;
                case "file.new": CreateFile(); break;
                case "file.copy": _ = CopySelectedAsync(); break;
                case "file.move": _ = MoveSelectedAsync(); break;
                case "file.mkdir": CreateFolder(); break;
                case "file.delete":
                case "file.delete.key": _ = DeleteSelectedAsync(); break;
                case "file.rename": RenameSelected(); break;
                case "file.props": ShowProperties(); break;
                case "file.context": ShowItemContextMenu(); break;
                case "file.terminal": OpenTerminalHere(); break;
                case "file.sizes": _ = CalcFolderSizesAsync(); break;
                case "file.hash": ShowHashes(); break;
                case "file.archive": EnterArchive(); break;
                case "file.pack": _ = PackSelectedAsync(); break;
                case "file.unpack": _ = UnpackSelectedAsync(); break;

                // позначення
                case "select.mark": ToggleMark(); break;
                case "select.all": MarkAll(); break;
                case "select.add": MarkByMask(true); break;
                case "select.sub": MarkByMask(false); break;
                case "select.invert": InvertMarks(); break;

                // буфер обміну
                case "clip.copy": CopyToClipboard(false); break;
                case "clip.cut": CopyToClipboard(true); break;
                case "clip.paste": _ = PasteFromClipboardAsync(); break;
                case "clip.copypath": CopyPathsToClipboard(); break;

                // інструменти
                case "tools.search": ShowSearch(); break;
                case "tools.multirename": ShowMultiRename(); break;
                case "tools.compare": ComparePanels(); break;
                case "tools.sync": ShowSync(); break;
                case "tools.devcmd": _ = RunDeviceCommandAsync(); break;
                case "tools.syslog": ShowSyslog(); break;

                // вигляд
                case "view.preview": TogglePreview(); break;
                case "view.hidden": ToggleHidden(); break;
                case "view.tree": ToggleTree(); break;
                case "view.fav": AddFavorite(); break;
                case "view.transfers": ToggleTransfers(); break;
                case "view.terminal": ToggleTerminal(); break;
                case "view.settings": ShowSettings(); break;
                case "view.help": ShowHelp(); break;
                case "app.exit": Close(); break;
            }
        }

        // Пункти меню без жорстких ShortcutKeys: підписи беруться з реєстру, клавіші обробляє Form1_KeyDown
        private void ApplyMenuHotkeys()
        {
            void Set(ToolStripMenuItem item, string text, string id)
            {
                if (item == null) return;
                item.ShortcutKeys = Keys.None;   // жорсткі клавіші з дизайнера зняті, щоб не заважали переназначенню
                item.Text = text;
                item.ShortcutKeyDisplayString = Hotkeys.Display(id);
            }

            Set(copyMenu, "Копіювати", "file.copy");
            Set(moveMenu, "Перемістити", "file.move");
            Set(deleteMenu, "Видалити у кошик", "file.delete");
            Set(folderMenu, "Папку", "file.mkdir");
            Set(addFavoriteMenu, "Додати поточну папку", "view.fav");
            Set(togglePreviewMenu, "Панель перегляду", "view.preview");
            Set(toggleTreeMenu, "Дерево", "view.tree");
            Set(toggleHiddenMenu, "Показати приховані", "view.hidden");
        }

        // Підказки кнопок панелі інструментів з актуальними клавішами
        private void ApplyToolbarTips()
        {
            void T(ToolStripItem item, string text, string id)
            {
                if (item != null) item.ToolTipText = Hotkeys.WithKey(text, id);
            }

            T(btnTreeToggle, "Дерево папок", "view.tree");
            T(btnView, "Перегляд", "file.view");
            T(btnEdit, "Редагування", "file.edit");
            T(btnCopy, "Копіювати в іншу панель", "file.copy");
            T(btnMove, "Перемістити в іншу панель", "file.move");
            T(btnNewFolder, "Створити папку", "file.mkdir");
            T(btnDelete, "Видалити", "file.delete");
            T(btnTogglePreview, "Панель перегляду", "view.preview");
            T(btnNewTab, "Нова вкладка", "tab.new");
            T(btnCloseTab, "Закрити вкладку", "tab.close");
            T(btnRefresh, "Оновити", "nav.refresh");
        }

        private void InitHotkeys()
        {
            Hotkeys.Changed += () =>
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new Action(() =>
                {
                    ApplyMenuHotkeys();
                    ApplyToolbarTips();
                    if (MainMenu != null) RefreshMenuShortcuts(MainMenu.Items);
                }));
            };

            ApplyMenuHotkeys();
            ApplyToolbarTips();
        }

        #endregion

        private void ListView_KeyDown(object sender, KeyEventArgs e)
        {
            var p = GetPanelForControl((Control)sender);
            SetActive(p);

            if (e.KeyCode == Keys.Back)
            {
                GoUp(p);
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Enter)
            {
                OpenSelected();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        private void PathBox_KeyDown(object sender, KeyEventArgs e)
        {
            var p = GetPanelForControl((Control)sender);

            if (e.KeyCode == Keys.Enter)
            {
                Navigate(p, p.PathBox.Text.Trim());
                p.ListView.Focus();
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Escape)
            {
                p.ListView.Focus();
                e.SuppressKeyPress = true;
            }
        }

        private void FilterBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                var p = GetPanelForControl((Control)sender);
                p.FilterBox.Text = "";
                p.FilterBox.Visible = false;
                p.ListView.Focus();
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Down)
            {
                var p = GetPanelForControl((Control)sender);
                p.ListView.Focus();
                if (p.ListView.VirtualListSize > 0) p.ListView.SelectedIndices.Add(0);
                e.SuppressKeyPress = true;
            }
        }

        private void Filter_TextChanged(object sender, EventArgs e)
        {
            pendingFilterPanel = GetPanelForControl((Control)sender);
            filterTimer.Stop();
            filterTimer.Start();
        }

        #endregion

        #region Відкриття / перегляд / редактор

        private void ListView_DoubleClick(object sender, EventArgs e)
        {
            SetActive(GetPanelForControl((Control)sender));
            OpenSelected();
        }

        private void ListView_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (_filling) return;

            var p = GetPanelForControl((Control)sender);
            if (p == active) UpdatePreview(GetCurrentPath());
            UpdateStatus();
        }

        private void OpenSelected()
        {
            var entry = GetCurrentEntry();
            if (entry == null) return;

            if (entry.IsParent)
            {
                GoUp(active);
                return;
            }

            if (entry.IsDirectory)
            {
                Navigate(active, entry.FullPath);
                return;
            }

            if (Vfs.IsDevice(entry.FullPath)) { _ = OpenDeviceEntryAsync(entry); return; }

            // символьная ссылка на папку на сервере
            if (entry.IsLink && Vfs.IsSftp(entry.FullPath) && Vfs.DirectoryExists(entry.FullPath))
            {
                Navigate(active, entry.FullPath);
                return;
            }

            // ZIP открывается как папка; остальные контейнеры — Ctrl+PgDn
            if (!Vfs.IsVirtual(entry.FullPath) && Vfs.IsZipFile(entry.FullPath))
            {
                Navigate(active, Vfs.Root(entry.FullPath));
                return;
            }

            string local = ResolveLocalFile(entry.FullPath);
            if (local == null) return;

            try { Process.Start(new ProcessStartInfo(local) { UseShellExecute = true }); }
            catch (Exception ex) { ShowError($"Не вдалося відкрити:\n{ex.Message}"); }
        }

        // Для файлу в архіві розпаковує його у тимчасову папку; для звичайного повертає шлях як є
        private string ResolveLocalFile(string path)
        {
            if (!Vfs.IsVirtual(path)) return path;

            var oldCursor = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                if (Vfs.IsSftp(path))
                {
                    var st = Vfs.Stat(path);
                    if (st != null && st.Size > AppSettings.Current.RemoteOpenLimitMB * 1024L * 1024)
                    {
                        ShowError($"Файл завеликий для відкриття «на льоту» ({FormatSize(st.Size)}).\nСкопіюйте його на диск (F5) і відкрийте локально.");
                        return null;
                    }
                }
                string temp = Vfs.ExtractToTemp(path);
                if (temp == null) ShowError("Не вдалося розпакувати файл з архіву.");
                return temp;
            }
            finally { Cursor = oldCursor; }
        }

        private FileEntry GetCurrentEntry()
        {
            var lv = active?.ListView;
            return lv != null && lv.SelectedIndices.Count > 0
                ? EntryAt(lv, lv.SelectedIndices[0])
                : null;
        }

        private string GetCurrentPath()
        {
            var entry = GetCurrentEntry();
            return entry == null || entry.IsParent ? null : entry.FullPath;
        }

        private string GetCurrentFile()
        {
            var p = GetCurrentPath();
            if (p == null) return null;

            if (Vfs.IsVirtual(p))
            {
                var e = GetCurrentEntry();
                if (e != null && e.IsDirectory)
                {
                    ShowError("Оберіть файл (не папку).");
                    return null;
                }
                return ResolveLocalFile(p);
            }

            if (Directory.Exists(p))
            {
                ShowError("Оберіть файл (не папку).");
                return null;
            }
            return p;
        }

        #endregion

        #region Позначення

        private void ToggleMark()
        {
            var lv = active.ListView;
            if (lv.SelectedIndices.Count == 0) return;

            foreach (int i in lv.SelectedIndices)
            {
                var entry = EntryAt(lv, i);
                if (entry == null || entry.IsParent) continue;

                if (!markedPaths.Remove(entry.FullPath))
                    markedPaths.Add(entry.FullPath);
            }

            // как в Far: после отметки переходим на следующую строку
            if (lv.SelectedIndices.Count == 1 && lv.FocusedItem != null)
            {
                int next = lv.FocusedItem.Index + 1;
                if (next < lv.VirtualListSize)
                {
                    lv.SelectedIndices.Clear();
                    lv.SelectedIndices.Add(next);
                    lv.Items[next].Focused = true;
                    lv.EnsureVisible(next);
                }
            }

            lv.Invalidate();
            UpdateStatus();
        }

        private List<string> GetMarkedOrCurrent()
        {
            string dir = active.CurrentPath;

            var marked = markedPaths
                .Where(p => Vfs.IsVirtual(p) || Vfs.IsVirtual(dir)
                    ? Vfs.IsVirtual(p) && Vfs.IsVirtual(dir) && Vfs.Same(Vfs.Parent(p), dir)
                    : string.Equals(Path.GetDirectoryName(p), Path.TrimEndingDirectorySeparator(dir),
                        StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (marked.Count > 0)
                return marked;

            return SelectedEntries(active.ListView)
                .Where(e => !e.IsParent)
                .Select(e => e.FullPath)
                .ToList();
        }

        #endregion

        #region Операції (async)

        // Запускає операцію з вікном прогресу, яке з'являється лише для довгих операцій
        private Task<OperationReport> RunOperation(string title, Func<FileOperations, Task<OperationReport>> work)
            => OperationRunner.RunAsync(this, title, work);

        private void FinishOperation(OperationReport r, string verb, bool clearMarks = true)
        {
            if (clearMarks) markedPaths.Clear();
            RefreshBoth();

            string text = $"{verb}: {r.Ok}";
            if (r.Skipped > 0) text += $", пропущено: {r.Skipped}";
            if (r.Failed > 0) text += $", помилок: {r.Failed}";
            if (r.Cancelled) text = "Скасовано. " + text;

            ShowNotice(text);

            if (r.Failed == 0) return;

            string details = string.Join(Environment.NewLine, r.Errors.Take(12).Select(x => "• " + x));
            if (r.Errors.Count > 12)
                details += Environment.NewLine + $"… і ще {r.Errors.Count - 12}";

            Dialogs.Show(this, text + Environment.NewLine + Environment.NewLine + details,
                "Звіт про помилки", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private Task CopySelectedAsync() => TransferAsync(false);


        private Task MoveSelectedAsync() => TransferAsync(true);

        // Загрузка элементов из архива/сервера в обычную папку (с прогрессом)
        private Task<OperationReport> RunToLocal(List<string> items, string destDir)
        {
            if (items.Count > 0 && Vfs.IsDevice(items[0]))
                return RunOperation("Експорт з пристрою", ops => ops.ExportDeviceAsync(items, destDir));

            bool remote = items.Count > 0 && Vfs.IsSftp(items[0]);
            return remote
                ? RunOperation("Завантаження з сервера", ops => ops.DownloadAsync(items, destDir))
                : RunOperation("Розпаковка", ops => ops.ExtractAsync(items, destDir));
        }

        // Видалення елементів в архіві/на сервері
        private Task<OperationReport> RunDeleteVirtual(List<string> items)
        {
            bool remote = items.Count > 0 && Vfs.IsSftp(items[0]);
            return remote
                ? RunOperation("Видалення на сервері", ops => ops.DeleteRemoteAsync(items))
                : RunOperation("Видалення з архіву", ops => ops.DeleteFromArchiveAsync(items));
        }

        private async Task TransferAsync(bool move)
        {
            var items = GetMarkedOrCurrent();
            if (items.Count == 0) { ShowInfo("Нічого не вибрано."); return; }

            string dest = Inactive.CurrentPath;
            bool srcV = Vfs.IsVirtual(active.CurrentPath);
            bool dstV = Vfs.IsVirtual(dest);

            if (Vfs.IsDevice(dest)) { ShowNotice("Запис у пристрій не підтримується (можна переглядати й експортувати).", 6000); return; }
            if (Vfs.IsDevice(active.CurrentPath)) move = false;   // дані пристрою лише копіюються

            if (!dstV && !Directory.Exists(dest)) { ShowError("Папка призначення недоступна."); return; }

            // ----- звичайна папка → звичайна папка -----
            if (!srcV && !dstV)
            {
                items = items.Where(src => !IsSameOrNested(src, dest)).ToList();
                if (items.Count == 0)
                {
                    ShowInfo(move ? "Нічого переміщувати (вже тут)." : "Нічого копіювати (вже тут).");
                    return;
                }

                var rep = await RunOperation(move ? "Переміщення" : "Копіювання",
                    ops => move ? ops.MoveAsync(items, dest) : ops.CopyAsync(items, dest));
                FinishOperation(rep, move ? "Переміщено" : "Скопійовано");
                return;
            }

            // ----- архів / сервер → звичайна папка -----
            if (srcV && !dstV)
            {
                var rep = await RunToLocal(items, dest);
                bool clean = rep.Failed == 0 && rep.Skipped == 0 && !rep.Cancelled && rep.Ok > 0;

                if (move && clean)
                {
                    var del = await RunDeleteVirtual(items);
                    FinishOperation(del, "Переміщено");
                }
                else
                {
                    FinishOperation(rep, move ? "Скопійовано (оригінали не видалено)" : "Скопійовано");
                }
                return;
            }

            // ----- звичайна папка → архів / сервер -----
            if (!srcV && dstV)
            {
                await AddIntoArchiveAsync(items, dest, move);
                return;
            }

            // ----- архів/сервер → архів/сервер: через тимчасову папку -----
            if (Vfs.Same(active.CurrentPath, dest))
            {
                ShowNotice("Обидві панелі показують одну й ту саму папку.");
                return;
            }

            string stage = Path.Combine(Path.GetTempPath(), "AureonFM", "stage", Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(stage);

                var ex = await RunToLocal(items, stage);
                if (ex.Failed > 0 || ex.Cancelled) { FinishOperation(ex, "Скопійовано"); return; }

                var staged = Directory.GetFileSystemEntries(stage).ToList();
                await AddIntoArchiveAsync(staged, dest, move: false);

                if (move)
                {
                    var del = await RunDeleteVirtual(items);
                    FinishOperation(del, "Переміщено");
                }
            }
            finally
            {
                try { Directory.Delete(stage, true); } catch { }
            }
        }

       
        // Додавання звичайних файлів і папок в архів ZIP або на сервер SFTP
        private async Task AddIntoArchiveAsync(List<string> localItems, string destVirtual, bool move)
        {
            if (Vfs.IsSftp(destVirtual))
            {
                var rep = await RunOperation(move ? "Переміщення на сервер" : "Вивантаження на сервер",
                    ops => ops.UploadAsync(localItems, destVirtual, move));
                FinishOperation(rep, move ? "Переміщено на сервер" : "Вивантажено на сервер");
                return;
            }

            if (!Vfs.TrySplit(destVirtual, out var archive, out var inner)) return;

            // сам архів у себе не додаємо
            string archiveFull = Path.GetFullPath(archive);
            localItems = localItems.Where(s =>
                !string.Equals(Path.GetFullPath(s.TrimEnd('\\', '/')), archiveFull, StringComparison.OrdinalIgnoreCase)).ToList();

            if (localItems.Count == 0) { ShowNotice("Нічого додавати."); return; }

            var report = await RunOperation(move ? "Переміщення в архів" : "Додавання в архів",
                ops => ops.AddToArchiveAsync(localItems, archive, inner, move));
            FinishOperation(report, move ? "Переміщено в архів" : "Додано в архів");
        }

        private async Task DeleteSelectedAsync()
        {
            if (RejectDevice()) return;
            var items = GetMarkedOrCurrent();
            if (items.Count == 0) { ShowInfo("Нічого не вибрано."); return; }

            // усередині архіву або на сервері (завжди безповоротно)
            if (Vfs.IsVirtual(active.CurrentPath))
            {
                bool remote = Vfs.IsSftp(active.CurrentPath);
                string warn = remote
                    ? $"Видалити НА СЕРВЕРІ {items.Count} елемент(ів)?\n\nЦе безповоротно: кошика на сервері немає."
                    : $"Видалити з архіву {items.Count} елемент(ів)?\n\nАрхів буде перезаписано, у кошик ці елементи не потрапляють.";

                if (Dialogs.Show(warn, "Підтвердження", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                    return;

                var rep = await RunDeleteVirtual(items);
                FinishOperation(rep, remote ? "Видалено на сервері" : "Видалено з архіву");
                return;
            }

            // локальні файли
            bool permanent = (ModifierKeys & Keys.Shift) != 0;
            string msg = permanent
                ? $"Видалити БЕЗПОВОРОТНО {items.Count} елемент(ів)?"
                : $"Перемістити у кошик {items.Count} елемент(ів)?";

            if ((permanent || AppSettings.Current.ConfirmRecycleDelete) &&
                Dialogs.Show(msg, "Підтвердження", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            var report = await RunOperation("Видалення", ops => ops.DeleteAsync(items, permanent));
            FinishOperation(report, permanent ? "Видалено" : "У кошик");
        }

        private void CreateFolder()
        {
            if (RejectDevice()) return;
            if (Vfs.IsVirtual(active.CurrentPath)) { _ = CreateInArchiveAsync(true); return; }

            string name = Prompt.ShowDialog("Ім'я нової папки:", "Створити папку (F7)");
            if (string.IsNullOrWhiteSpace(name)) return;

            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                ShowError("Недопустиме ім'я папки.");
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.Combine(active.CurrentPath, name.Trim()));
                LoadFiles(active, name.Trim());
            }
            catch (Exception ex) { ShowError(ex.Message); }
        }

        private void RefreshBoth()
        {
            folderSizes.Clear();   // розміри папок могли змінитись

            foreach (var p in new[] { left, right })
            {
                try { LoadFiles(p, GetFocusedName(p), p.ListView.FocusedItem?.Index ?? 0); }
                catch { }
            }
        }

        private static bool IsSameOrNested(string src, string dest)
        {
            try
            {
                string s = Path.GetFullPath(src).TrimEnd('\\');
                string d = Path.GetFullPath(dest).TrimEnd('\\');
                if (string.Equals(s, d, StringComparison.OrdinalIgnoreCase)) return true;
                if (d.StartsWith(s + "\\", StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
            catch { return true; }
        }

        #endregion

        #region Drag & Drop

        private void ListView_ItemDrag(object sender, ItemDragEventArgs e)
        {
            var lv = (ListView)sender;
            SetActive(GetPanelForControl(lv));

            var paths = SelectedEntries(lv)
                .Where(x => !x.IsParent)
                                .Select(x => Vfs.IsVirtual(x.FullPath) ? Vfs.ExtractAnyToTemp(x.FullPath) : x.FullPath)
                .Where(x => x != null)
                .ToArray();
            if (paths.Length == 0) return;

            // FileDrop — совместим с Проводником Windows (можно тянуть в обе стороны)
            var data = new DataObject(DataFormats.FileDrop, paths);
            var effect = lv.DoDragDrop(data, DragDropEffects.Copy | DragDropEffects.Move);

            ClearDropHot();
            if (effect != DragDropEffects.None)
                RefreshBoth();
        }

        private void ListView_DragEnter(object sender, DragEventArgs e) => UpdateDragFeedback((ListView)sender, e);

        private void ListView_DragOver(object sender, DragEventArgs e) => UpdateDragFeedback((ListView)sender, e);

        private void ListView_DragLeave(object sender, EventArgs e) => ClearDropHot();

        // Эффект (копировать/переместить), автопрокрутка у краёв и подсветка папки под курсором
        private void UpdateDragFeedback(ListView lv, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effect = DragDropEffects.None;
                SetDropHot(null, -1);
                return;
            }

            // Shift = переместить, иначе копировать
            bool shift = (e.KeyState & 4) != 0;
            var want = shift ? DragDropEffects.Move : DragDropEffects.Copy;
            e.Effect = (e.AllowedEffect & want) != 0 ? want : DragDropEffects.None;

            var pt = lv.PointToClient(new Point(e.X, e.Y));
            if (pt.Y < 44) UiHelpers.ScrollList(lv, -24);
            else if (pt.Y > lv.ClientSize.Height - 24) UiHelpers.ScrollList(lv, 24);

            SetDropHot(lv, GetDropFolderIndex(lv, e));
        }

        // Индекс папки (или «..») под курсором, способной принять файлы; иначе -1
        private int GetDropFolderIndex(ListView lv, DragEventArgs e)
        {
            var pt = lv.PointToClient(new Point(e.X, e.Y));
            var hit = lv.GetItemAt(pt.X, pt.Y);
            if (hit == null) return -1;

            var fe = EntryAt(lv, hit.Index);
            if (fe == null || !fe.IsDirectory) return -1;

            // папку, которую сами перетаскиваем, не подсвечиваем
            if (e.Data.GetData(DataFormats.FileDrop) is string[] dragged &&
                dragged.Any(d => string.Equals(d, fe.FullPath, StringComparison.OrdinalIgnoreCase)))
                return -1;

            return hit.Index;
        }

        private void SetDropHot(ListView lv, int index)
        {
            if (ReferenceEquals(lv, dropHotList) && index == dropHotIndex) return;

            ClearDropHot();
            if (lv == null || index < 0) return;

            dropHotList = lv;
            dropHotIndex = index;
            try { lv.RedrawItems(index, index, false); } catch { }
        }

        private void ClearDropHot()
        {
            if (dropHotList == null) return;

            var lv = dropHotList;
            int idx = dropHotIndex;
            dropHotList = null;
            dropHotIndex = -1;

            try { if (idx >= 0 && idx < lv.VirtualListSize) lv.RedrawItems(idx, idx, false); } catch { }
        }

        private void ListView_DragDrop(object sender, DragEventArgs e)
        {
            var lv = (ListView)sender;
            var folder = EntryAt(lv, GetDropFolderIndex(lv, e));
            ClearDropHot();

            if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Effect == DragDropEffects.None) return;

            // сброс на папку — в неё; иначе — в текущую папку панели
            string dest = folder != null ? folder.FullPath : GetPanelForControl(lv).CurrentPath;

            var srcs = ((string[])e.Data.GetData(DataFormats.FileDrop)).ToList();
            bool move = e.Effect == DragDropEffects.Move;

            // Откладываем запуск: не блокируем OLE-вызов источника (особенно Проводника)
            BeginInvoke(new Action(async () => await DropAsync(srcs, dest, move)));
        }

        private async Task DropAsync(List<string> srcs, string dest, bool move)
        {
            if (Vfs.IsDevice(dest))
            {
                ShowNotice("Запис у пристрій не підтримується.", 6000);
                return;
            }

            if (Vfs.IsVirtual(dest))
            {
                var local = srcs.Where(s => File.Exists(s) || Directory.Exists(s)).ToList();
                await AddIntoArchiveAsync(local, dest, move);
                return;
            }

            if (!Directory.Exists(dest)) { ShowError("Папка призначення недоступна."); return; }

            srcs = srcs.Where(s => !IsSameOrNested(s, dest)).ToList();

            // переместить файлы туда, где они уже лежат, — нечего делать
            if (move)
            {
                string destNorm = Path.TrimEndingDirectorySeparator(dest);
                srcs = srcs.Where(s => !string.Equals(
                    Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(s)), destNorm,
                    StringComparison.OrdinalIgnoreCase)).ToList();
            }

            if (srcs.Count == 0) return;

            var report = await RunOperation(move ? "Переміщення" : "Копіювання", ops =>
            {
                ops.DuplicateOnSamePath = true;   // копия в ту же папку → «назва (2)»
                return move ? ops.MoveAsync(srcs, dest) : ops.CopyAsync(srcs, dest);
            });

            FinishOperation(report, move ? "Переміщено" : "Скопійовано", clearMarks: move);
        }

        #endregion

        #region Перейменування, створення, буфер обміну

        private void RenameSelected()
        {
            if (RejectDevice()) return;
            if (!RequireLocal()) return;
            var lv = active.ListView;
            if (lv.SelectedIndices.Count == 0) return;

            int idx = lv.SelectedIndices[0];
            var entry = EntryAt(lv, idx);
            if (entry == null || entry.IsParent) return;

            lv.Focus();
            lv.LabelEdit = true;   // включаем лишь на время переименования
            lv.Items[idx].BeginEdit();

            int selLen = entry.IsDirectory
                ? entry.Name.Length
                : Path.GetFileNameWithoutExtension(entry.Name).Length;
            UiHelpers.SelectNameInLabelEdit(lv, selLen);
        }

        private void ListView_AfterLabelEdit(object sender, LabelEditEventArgs e)
        {
            var lv = (ListView)sender;
            var panel = GetPanelForControl(lv);
            var entry = EntryAt(lv, e.Item);

            // LabelEdit нельзя менять внутри события — выключаем после него
            BeginInvoke(new Action(() => lv.LabelEdit = false));

            if (e.Label == null || entry == null) return;   // отменено (Esc)

            e.CancelEdit = true;   // список перезагрузим сами
            string newName = e.Label.Trim();
            if (newName == entry.Name) return;

            BeginInvoke(new Action(() => ApplyRename(panel, entry, newName)));
        }

        private void ApplyRename(PanelState p, FileEntry entry, string newName)
        {
            if (Vfs.IsVirtual(entry.FullPath))
            {
                _ = RenameInArchiveAsync(p, entry, newName);
                return;
            }

            if (string.IsNullOrWhiteSpace(newName) || newName == "." || newName == ".." ||
                newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                ShowError("Недопустиме ім'я.");
                return;
            }

            string dir = Path.GetDirectoryName(entry.FullPath);
            string target = Path.Combine(dir, newName);
            bool caseOnly = string.Equals(entry.Name, newName, StringComparison.OrdinalIgnoreCase);

            if (!caseOnly && (File.Exists(target) || Directory.Exists(target)))
            {
                ShowError($"«{newName}» уже існує в цій папці.");
                return;
            }

            try
            {
                string from = entry.FullPath;

                if (caseOnly)
                {
                    string temp = Path.Combine(dir, newName + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
                    if (entry.IsDirectory) { Directory.Move(from, temp); Directory.Move(temp, target); }
                    else { File.Move(from, temp); File.Move(temp, target); }
                }
                else
                {
                    if (entry.IsDirectory) Directory.Move(from, target);
                    else File.Move(from, target);
                }
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
                return;
            }

            if (markedPaths.Remove(entry.FullPath))
                markedPaths.Add(target);

            LoadFiles(p, newName);

            var other = p == left ? right : left;
            if (string.Equals(other.CurrentPath, p.CurrentPath, StringComparison.OrdinalIgnoreCase))
                LoadFiles(other, GetFocusedName(other), other.ListView.FocusedItem?.Index ?? 0);
        }

        private async Task RenameInArchiveAsync(PanelState p, FileEntry entry, string newName)
        {
            if (string.IsNullOrWhiteSpace(newName) || newName == "." || newName == ".." ||
                newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                ShowError("Недопустиме ім'я.");
                return;
            }

            var oldCursor = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                await Task.Run(() =>
                {
                    if (Vfs.IsSftp(entry.FullPath)) SftpProvider.Rename(entry.FullPath, newName);
                    else ArchiveTools.Rename(entry.FullPath, newName);
                });
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
                return;
            }
            finally { Cursor = oldCursor; }

            markedPaths.Remove(entry.FullPath);
            LoadFiles(p, newName);

            var other = p == left ? right : left;
            if (Vfs.Same(other.CurrentPath, p.CurrentPath))
                LoadFiles(other, GetFocusedName(other), other.ListView.FocusedItem?.Index ?? 0);
        }

        private void CreateFile()
        {
            if (RejectDevice()) return;
            if (Vfs.IsVirtual(active.CurrentPath)) { _ = CreateInArchiveAsync(false); return; }

            string name = Prompt.ShowDialog("Ім'я нового файлу:", "Створити файл (Shift+F4)", "Новий файл.txt");
            if (string.IsNullOrWhiteSpace(name)) return;

            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                ShowError("Недопустиме ім'я файлу.");
                return;
            }

            string path = Path.Combine(active.CurrentPath, name);
            if (File.Exists(path) || Directory.Exists(path))
            {
                ShowError($"«{name}» уже існує в цій папці.");
                return;
            }

            try
            {
                using (File.Create(path)) { }
                LoadFiles(active, name);
            }
            catch (Exception ex) { ShowError(ex.Message); }
        }

        // F7 / Shift+F4 всередині архіву
        // F7 / Shift+F4 всередині архіву або на сервері
        private async Task CreateInArchiveAsync(bool folder)
        {
            string cur = active.CurrentPath;

            string name = folder
                ? Prompt.ShowDialog("Ім'я нової папки:", "Створити папку (F7)")
                : Prompt.ShowDialog("Ім'я нового файлу:", "Створити файл (Shift+F4)", "Новий файл.txt");
            if (string.IsNullOrWhiteSpace(name)) return;

            name = name.Trim();
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                ShowError("Недопустиме ім'я.");
                return;
            }

            var oldCursor = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                await Task.Run(() =>
                {
                    if (Vfs.IsSftp(cur))
                    {
                        SftpProvider.Create(Vfs.Combine(cur, name), folder);
                        return;
                    }

                    if (!Vfs.TrySplit(cur, out var archive, out var inner)) return;
                    string target = inner.Length == 0 ? name : inner + "\\" + name;

                    if (folder) ArchiveTools.CreateFolder(archive, target);
                    else ArchiveTools.CreateFile(archive, target);
                });
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
                return;
            }
            finally { Cursor = oldCursor; }

            LoadFiles(active, name);
        }

        private void CopyToClipboard(bool cut)
        {
            var items = GetMarkedOrCurrent();
            if (Vfs.IsVirtual(active.CurrentPath))
            {
                cut = false;   // из архива можно только копировать
                items = items.Select(Vfs.ExtractAnyToTemp).Where(x => x != null).ToList();
            }
            if (items.Count == 0) return;

            try
            {
                var data = new DataObject();
                data.SetData(DataFormats.FileDrop, items.ToArray());
                data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(cut ? 2 : 1)));
                Clipboard.SetDataObject(data, true);

                ShowNotice(cut
                    ? $"Вирізано в буфер: {items.Count}"
                    : $"Скопійовано в буфер: {items.Count}");
            }
            catch (Exception ex) { ShowError("Буфер обміну недоступний:\n" + ex.Message); }
        }

        private async Task PasteFromClipboardAsync()
        {


            if (!RequireLocal()) return;
            IDataObject data;
            try { data = Clipboard.GetDataObject(); }
            catch (Exception ex) { ShowError("Буфер обміну недоступний:\n" + ex.Message); return; }

            if (data == null || !data.GetDataPresent(DataFormats.FileDrop))
            {
                ShowNotice("У буфері обміну немає файлів.");
                return;
            }

            var srcs = ((string[])data.GetData(DataFormats.FileDrop)).ToList();

            bool move = false;
            if (data.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4)
            {
                ms.Position = 0;
                move = (new BinaryReader(ms).ReadInt32() & 2) != 0;
            }

            string dest = active.CurrentPath;

            if (Vfs.IsVirtual(dest))
            {
                var local = srcs.Where(s => File.Exists(s) || Directory.Exists(s)).ToList();
                if (local.Count > 0)
                {
                    await AddIntoArchiveAsync(local, dest, move);
                    if (move) { try { Clipboard.Clear(); } catch { } }
                }
                return;
            }

            if (!Directory.Exists(dest)) { ShowError("Папка призначення недоступна."); return; }

            srcs = srcs.Where(s => (File.Exists(s) || Directory.Exists(s)) && !IsSameOrNested(s, dest)).ToList();

            if (move)
            {
                string destNorm = Path.TrimEndingDirectorySeparator(dest);
                srcs = srcs.Where(s => !string.Equals(
                    Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(s)), destNorm,
                    StringComparison.OrdinalIgnoreCase)).ToList();
            }

            if (srcs.Count == 0) { ShowNotice("Нічого вставляти."); return; }

            var report = await RunOperation(move ? "Переміщення" : "Копіювання", ops =>
            {
                ops.DuplicateOnSamePath = true;
                return move ? ops.MoveAsync(srcs, dest) : ops.CopyAsync(srcs, dest);
            });

            if (move) { try { Clipboard.Clear(); } catch { } }
            FinishOperation(report, move ? "Переміщено" : "Скопійовано");
        }

        private void CopyPathsToClipboard()
        {
            var items = GetMarkedOrCurrent();
            if (Vfs.IsVirtual(active.CurrentPath))
            {
                items = items.Select(Vfs.ExtractAnyToTemp).Where(x => x != null).ToList();
            }
            if (items.Count == 0) return;

            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, items));
                ShowNotice(items.Count == 1 ? "Шлях скопійовано" : $"Скопійовано шляхів: {items.Count}");
            }
            catch (Exception ex) { ShowError("Буфер обміну недоступний:\n" + ex.Message); }
        }

        private void ApplyMarks(Func<FileEntry, bool, bool> decide)
        {
            var lv = active.ListView;

            foreach (var entry in Rows(lv))
            {
                if (entry.IsParent) continue;

                bool was = markedPaths.Contains(entry.FullPath);
                bool now = decide(entry, was);
                if (now == was) continue;

                if (now) markedPaths.Add(entry.FullPath);
                else markedPaths.Remove(entry.FullPath);
            }

            lv.Invalidate();   // цвет строки задаёт CreateItem по markedPaths
            UpdateStatus();
        }

        private void MarkAll() => ApplyMarks((e, was) => true);

        private void InvertMarks() => ApplyMarks((e, was) => !was);

        private void MarkByMask(bool mark)
        {
            string mask = Prompt.ShowDialog(
                mark ? "Позначити за маскою (наприклад *.jpg;*.png):" : "Зняти позначення за маскою:",
                mark ? "Позначити (+)" : "Зняти позначення (−)",
                "*.*");
            if (string.IsNullOrWhiteSpace(mask)) return;

            var masks = UiHelpers.ParseMasks(mask);
            ApplyMarks((e, was) => UiHelpers.MatchesMask(e.Name, masks) ? mark : was);
        }

        private void ListView_MouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;

            var lv = (ListView)sender;
            SetActive(GetPanelForControl(lv));

            var hit = lv.GetItemAt(e.X, e.Y);
            if (hit != null && !lv.SelectedIndices.Contains(hit.Index))
            {
                lv.SelectedIndices.Clear();
                lv.SelectedIndices.Add(hit.Index);
                lv.Items[hit.Index].Focused = true;
            }

            ShowContextMenu(lv.PointToScreen(e.Location), hit != null);
        }


        // Меню по клавише Menu / Shift+F10
        private void ShowItemContextMenu()
        {
            var lv = active.ListView;
            int idx = lv.FocusedItem?.Index ?? (lv.SelectedIndices.Count > 0 ? lv.SelectedIndices[0] : -1);

            Point pt;
            if (idx >= 0)
            {
                var r = lv.GetItemRect(idx);
                pt = lv.PointToScreen(new Point(r.Left + 24, r.Bottom));
            }
            else pt = lv.PointToScreen(new Point(10, 10));

            ShowContextMenu(pt, idx >= 0);
        }

        private static ToolStripMenuItem AddMenuItem(ContextMenuStrip menu, string text, string shortcut,
      Action action, bool enabled = true)
        {
            string display = !string.IsNullOrEmpty(shortcut) && shortcut.Contains('.') && Hotkeys.Find(shortcut) != null
                ? Hotkeys.Display(shortcut)
                : shortcut;

            var item = new ToolStripMenuItem(text) { Enabled = enabled, ShortcutKeyDisplayString = display };
            item.Click += (s, e) => action();
            menu.Items.Add(item);
            return item;
        }

        private void ShowContextMenu(Point screenPos, bool onItem)
        {
            var entry = GetCurrentEntry();
            bool hasItem = onItem && entry != null && !entry.IsParent;

            if (hasItem && (ModifierKeys & Keys.Shift) != 0)
            {
                ShowShellMenu(screenPos);
                return;
            }

            bool canPaste = false;
            try { canPaste = Clipboard.ContainsFileDropList(); } catch { }

            var menu = new ContextMenuStrip();
            menu.Closed += (s, e) => BeginInvoke(new Action(menu.Dispose));

            if (hasItem)
            {
                AddMenuItem(menu, "Відкрити", "Enter", OpenSelected);
                if (!entry.IsDirectory)
                {
                    AddMenuItem(menu, "Відкрити за допомогою…", "", OpenWith);
                    AddMenuItem(menu, "Редагувати", "file.edit", EditSelected);
                    AddMenuItem(menu, "Редагувати у Блокноті", "", EditInNotepad);
                }
                menu.Items.Add(new ToolStripSeparator());

                AddMenuItem(menu, "Вирізати", "clip.cut", () => CopyToClipboard(true));
                AddMenuItem(menu, "Копіювати", "clip.copy", () => CopyToClipboard(false));
                AddMenuItem(menu, "Вставити", "clip.paste", () => { _ = PasteFromClipboardAsync(); }, canPaste);
                AddMenuItem(menu, "Копіювати шлях", "clip.copypath", CopyPathsToClipboard);
                menu.Items.Add(new ToolStripSeparator());

                AddMenuItem(menu, "Копіювати в іншу панель", "file.copy", () => { _ = CopySelectedAsync(); });
                AddMenuItem(menu, "Перемістити в іншу панель", "file.move", () => { _ = MoveSelectedAsync(); });
                AddMenuItem(menu, "Масове перейменування…", "tools.multirename", ShowMultiRename);
                AddMenuItem(menu, "Перейменувати", "file.rename", RenameSelected);
                AddMenuItem(menu, "Видалити", "file.delete.key", () => { _ = DeleteSelectedAsync(); });
                menu.Items.Add(new ToolStripSeparator());

                if (entry.IsDirectory)
                    AddMenuItem(menu, "Розмір папки", "file.sizes", () => { _ = CalcFolderSizesAsync(); });
                else
                    AddMenuItem(menu, "Контрольні суми…", "file.hash", ShowHashes);
                if (!entry.IsDirectory && !Vfs.IsVirtual(entry.FullPath) && Vfs.IsZipContainer(entry.FullPath))
                {
                    AddMenuItem(menu, "Відкрити як архів", "file.archive", EnterArchive);
                    AddMenuItem(menu, "Розпакувати…", "file.unpack", () => { _ = UnpackSelectedAsync(); });
                }
                AddMenuItem(menu, "Додати в ZIP…", "file.pack", () => { _ = PackSelectedAsync(); },
                    !Vfs.IsVirtual(active.CurrentPath));
                AddMenuItem(menu, "Відкрити термінал тут", "file.terminal", OpenTerminalHere);
                AddMenuItem(menu, "Властивості", "file.props", ShowProperties);
                AddMenuItem(menu, "Більше параметрів Windows…", "Shift+ПКМ", () => ShowShellMenu(screenPos));
            }
            else
            {
                AddMenuItem(menu, "Вставити", "clip.paste", () => { _ = PasteFromClipboardAsync(); }, canPaste);
                menu.Items.Add(new ToolStripSeparator());
                AddMenuItem(menu, "Створити папку", "file.mkdir", CreateFolder);
                AddMenuItem(menu, "Створити файл", "file.new", CreateFile);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(BuildSortSubMenu(active));
                menu.Items.Add(new ToolStripSeparator());
                AddMenuItem(menu, "Пошук файлів…", "tools.search", ShowSearch);
                AddMenuItem(menu, "Порівняти панелі", "tools.compare", ComparePanels);
                AddMenuItem(menu, "Синхронізація папок…", "tools.sync", ShowSync);
                AddMenuItem(menu, "Оновити", "nav.refresh", RefreshBoth);
                AddMenuItem(menu, "Відкрити термінал тут", "file.terminal", OpenTerminalHere);
                AddMenuItem(menu, "Властивості папки", "file.props", ShowProperties);
            }

            menu.Show(screenPos);
        }


        // Стара поведінка F4: Блокнот (для файлів із сервера зміни автоматично повертаються на сервер)
        // F4: редактор за налаштуванням (вбудований / Блокнот / інша програма)
        private void EditSelected()
        {
            var s = AppSettings.Current;

            if (s.EditorKind == "notepad") { EditInExternal("notepad.exe", "\"{file}\""); return; }
            if (s.EditorKind == "custom" && !string.IsNullOrWhiteSpace(s.CustomEditor))
            {
                EditInExternal(s.CustomEditor, s.CustomEditorArgs);
                return;
            }

            var entry = GetCurrentEntry();
            string path = GetCurrentPath();

            if (entry == null || path == null || entry.IsParent) return;
            if (entry.IsDirectory)
            {
                ShowError("Оберіть файл (не папку).");
                return;
            }

            EditorManager.Open(this, path);
        }

        private void EditInNotepad() => EditInExternal("notepad.exe", "\"{file}\"");

        // Зовнішній редактор; для файлів із сервера зміни після збереження повертаються на сервер
        private void EditInExternal(string exe, string argsTemplate)
        {
            string virtualPath = GetCurrentPath();
            var path = GetCurrentFile();
            if (path == null) return;

            try
            {
                string args = (string.IsNullOrWhiteSpace(argsTemplate) ? "\"{file}\"" : argsTemplate).Replace("{file}", path);
                Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true });

                if (virtualPath != null && Vfs.IsSftp(virtualPath))
                {
                    RemoteEditSession.Start(path, virtualPath, msg =>
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke(new Action(() => ShowNotice(msg, 5000)));
                    });
                    ShowNotice("Файл відкрито. Зміни автоматично зберігатимуться на сервері.", 5000);
                }
            }
            catch (Exception ex) { ShowError($"Не вдалося запустити редактор «{exe}»:\n{ex.Message}"); }
        }

        private void ShowShellMenu(Point screenPos)
        {
            var paths = GetMarkedOrCurrent();
            if (paths.Count == 0) return;

            try { ShellContextMenu.Show(this, paths, screenPos, (ModifierKeys & Keys.Shift) != 0); }
            catch (Exception ex) { ShowError("Не вдалося показати меню Windows:\n" + ex.Message); }

            RefreshBoth();
        }

        private void ShowProperties()
        {
            if (Vfs.IsSftp(active.CurrentPath))
            {
                _ = ShowRemotePropertiesAsync();
                return;
            }

            var items = GetMarkedOrCurrent();
            string path = items.Count > 0 ? items[0] : active.CurrentPath;

            try { ShellInterop.ShowProperties(path, Handle); }
            catch (Exception ex) { ShowError("Не вдалося відкрити властивості:\n" + ex.Message); }
        }

        // Alt+Enter на сервері: права, власник, група
        private async Task ShowRemotePropertiesAsync()
        {
            var paths = GetMarkedOrCurrent();
            if (paths.Count == 0) { ShowInfo("Нічого не вибрано."); return; }

            // дані беремо з поточного списку (там уже є права та власники)
            var rows = Rows(active.ListView);
            var entries = new List<FileEntry>();
            foreach (var p in paths)
            {
                var e = rows.FirstOrDefault(r => string.Equals(r.FullPath, p, StringComparison.OrdinalIgnoreCase))
                        ?? Vfs.Stat(p);
                if (e != null) entries.Add(e);
            }
            if (entries.Count == 0) return;

            if (!SftpPath.TryParse(entries[0].FullPath, out var conn, out _)) return;
            var (users, groups) = SftpProvider.GetIdMaps(conn);

            short? mode;
            int? uid, gid;
            bool recursive;
            int scope;

            using (var dlg = new RemotePropertiesDialog(entries, users, groups))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                mode = dlg.Mode;
                uid = dlg.Uid;
                gid = dlg.Gid;
                recursive = dlg.Recursive;
                scope = dlg.Scope;
            }

            var items = entries.Select(e => e.FullPath).ToList();
            var report = await RunOperation("Зміна прав доступу",
                ops => ops.ChangeAttrsAsync(items, mode, uid, gid, recursive, scope));

            FinishOperation(report, "Змінено");
        }

        private void OpenWith()
        {
            var path = GetCurrentFile();
            if (path == null) return;

            try
            {
                Process.Start(new ProcessStartInfo("rundll32.exe", $"shell32.dll,OpenAs_RunDLL \"{path}\"")
                { UseShellExecute = false });
            }
            catch (Exception ex) { ShowError(ex.Message); }
        }

        // F9 / Ctrl+Shift+T: на сервере SFTP — вбудований SSH-термінал; на диску — зовнішній термінал Windows
        private void OpenTerminalHere()
        {
            if (DevicePath.TryParse(active.CurrentPath, out var devName, out _))
            {
                OpenSshTerminal(devName, "");
                return;
            }

            if (Vfs.IsSftp(active.CurrentPath))
            {
                string cur = active.CurrentPath;
                var entry = GetCurrentEntry();
                if (entry != null && entry.IsDirectory && !entry.IsParent && Vfs.IsSftp(entry.FullPath))
                    cur = entry.FullPath;

                if (SftpPath.TryParse(cur, out var conn, out var remote))
                {
                    OpenSshTerminal(conn, remote);
                    return;
                }
            }

            string dir = Vfs.LocalFolder(active.CurrentPath);
            var e2 = GetCurrentEntry();
            if (e2 != null && e2.IsDirectory && !e2.IsParent && !Vfs.IsVirtual(e2.FullPath))
                dir = e2.FullPath;

            // коренева папка («C:\») у лапках потребує подвоєного слеша
            string arg = dir.EndsWith("\\") ? dir + "\\" : dir;

            try
            {
                Process.Start(new ProcessStartInfo("wt.exe", $"-d \"{arg}\"") { UseShellExecute = true });
                return;
            }
            catch { /* Windows Terminal не встановлено — пробуємо cmd */ }

            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe") { WorkingDirectory = dir, UseShellExecute = true });
            }
            catch (Exception ex) { ShowError(ex.Message); }
        }

        #endregion

        #region Повні меню

        private MenuStrip MainMenu => MainMenuStrip ?? Controls.OfType<MenuStrip>().FirstOrDefault();

        private static string Clean(string s) => (s ?? "").Replace("&", "").Trim();

        private static ToolStripMenuItem FindTop(MenuStrip ms, string text) =>
            ms.Items.OfType<ToolStripMenuItem>().FirstOrDefault(i => Clean(i.Text) == text);

        private static bool HasItem(ToolStripMenuItem m, string text) =>
            m != null && m.DropDownItems.OfType<ToolStripMenuItem>().Any(i => Clean(i.Text) == text);

        // Пункт, що виконує команду з реєстру; клавіша показується з реєстру
        private ToolStripMenuItem Cmd(string text, string id)
        {
            var it = new ToolStripMenuItem(text) { Tag = id, ShortcutKeyDisplayString = Hotkeys.Display(id) };
            it.Click += (s, e) => RunMenuCommand(id);
            return it;
        }

        private ToolStripMenuItem Act(string text, Action action)
        {
            var it = new ToolStripMenuItem(text);
            it.Click += (s, e) => action();
            return it;
        }

        // Буфер обміну в полі вводу працює з текстом, а не з файлами
        private void RunMenuCommand(string id)
        {
            if (id.StartsWith("clip.") && GetFocusedControl() is TextBox tb)
            {
                switch (id)
                {
                    case "clip.copy": tb.Copy(); return;
                    case "clip.cut": tb.Cut(); return;
                    case "clip.paste": tb.Paste(); return;
                }
            }
            ExecuteCommand(id);
        }

        private static void RefreshMenuShortcuts(ToolStripItemCollection items)
        {
            foreach (ToolStripItem item in items)
            {
                if (item is not ToolStripMenuItem m) continue;

                if (m.Tag is string id && Hotkeys.Find(id) != null)
                    m.ShortcutKeyDisplayString = Hotkeys.Display(id);

                RefreshMenuShortcuts(m.DropDownItems);
            }
        }

        private void InitFullMenus()
        {
            var ms = MainMenu;
            if (ms == null) return;

            // ----- Файл -----
            var file = FindTop(ms, "Файл");
            if (file != null)
            {
                var d = file.DropDownItems;
                d.Add(new ToolStripSeparator());
                d.Add(Cmd("Перегляд", "file.view"));
                d.Add(Cmd("Редагувати", "file.edit"));
                d.Add(Act("Редагувати у Блокноті", EditInNotepad));
                d.Add(Cmd("Перейменувати", "file.rename"));
                d.Add(Cmd("Властивості / права на сервері", "file.props"));
                d.Add(Cmd("Контрольні суми…", "file.hash"));
                d.Add(Cmd("Підрахувати розмір папок", "file.sizes"));
                d.Add(new ToolStripSeparator());
                d.Add(Cmd("Вирізати", "clip.cut"));
                d.Add(Cmd("Копіювати в буфер обміну", "clip.copy"));
                d.Add(Cmd("Вставити з буфера обміну", "clip.paste"));
                d.Add(Cmd("Копіювати шлях", "clip.copypath"));
                d.Add(new ToolStripSeparator());

                var mark = new ToolStripMenuItem("Позначення");
                mark.DropDownItems.Add(Cmd("Позначити й перейти нижче", "select.mark"));
                mark.DropDownItems.Add(Cmd("Позначити все", "select.all"));
                mark.DropDownItems.Add(Cmd("Позначити за маскою…", "select.add"));
                mark.DropDownItems.Add(Cmd("Зняти позначення за маскою…", "select.sub"));
                mark.DropDownItems.Add(Cmd("Інвертувати позначення", "select.invert"));
                d.Add(mark);

                var zip = new ToolStripMenuItem("Архів ZIP");
                zip.DropDownItems.Add(Cmd("Відкрити архів як папку", "file.archive"));
                zip.DropDownItems.Add(Cmd("Додати вибране в ZIP…", "file.pack"));
                zip.DropDownItems.Add(Cmd("Розпакувати ZIP…", "file.unpack"));
                d.Add(zip);

                d.Add(new ToolStripSeparator());
                d.Add(Cmd("Відкрити термінал тут", "file.terminal"));

                if (!HasItem(file, "Вихід"))
                {
                    d.Add(new ToolStripSeparator());
                    d.Add(Cmd("Вихід", "app.exit"));
                }
            }

            // ----- Створити -----
            var create = FindTop(ms, "Створити");
            if (create != null)
            {
                var d = create.DropDownItems;
                d.Add(Cmd("Новий файл", "file.new"));
                d.Add(new ToolStripSeparator());
                d.Add(Cmd("Нова вкладка", "tab.new"));
                d.Add(Act("Нове підключення (SFTP / FTP / FTPS)…", () => EditConnection(null)));
                d.Add(Act("Новий пристрій (MikroTik, Cisco, Linux…)…", () => EditConnection(null, preferDevice: true)));
            }

            // ----- Перехід (новий) -----
            var go = new ToolStripMenuItem("Перехід");
            go.DropDownItems.Add(Cmd("Вгору", "nav.up"));
            go.DropDownItems.Add(Cmd("Назад", "nav.back"));
            go.DropDownItems.Add(Cmd("Вперед", "nav.forward"));
            go.DropDownItems.Add(Cmd("Редагувати шлях", "nav.path"));
            go.DropDownItems.Add(new ToolStripSeparator());
            go.DropDownItems.Add(Cmd("Диск ліворуч", "nav.drive.left"));
            go.DropDownItems.Add(Cmd("Диск праворуч", "nav.drive.right"));
            go.DropDownItems.Add(Cmd("Швидкий перехід…", "nav.quick"));
            go.DropDownItems.Add(new ToolStripSeparator());
            go.DropDownItems.Add(Cmd("Оновити", "nav.refresh"));
            go.DropDownItems.Add(Cmd("Фільтр списку", "filter.focus"));
            go.DropDownItems.Add(Cmd("Інша панель", "panel.switch"));
            go.DropDownItems.Add(new ToolStripSeparator());
            go.DropDownItems.Add(Cmd("Закрити вкладку", "tab.close"));

            int fav = ms.Items.IndexOf(FindTop(ms, "Обране"));
            ms.Items.Insert(fav >= 0 ? fav : ms.Items.Count, go);

            // ----- Сервіс (новий) -----
            var tools = new ToolStripMenuItem("Сервіс");
            tools.DropDownItems.Add(Cmd("Пошук файлів (диск, сервер)…", "tools.search"));
            tools.DropDownItems.Add(Cmd("Масове перейменування…", "tools.multirename"));
            tools.DropDownItems.Add(Cmd("Порівняти панелі (позначки)", "tools.compare"));
            tools.DropDownItems.Add(Cmd("Синхронізація папок…", "tools.sync"));
            tools.DropDownItems.Add(new ToolStripSeparator());
            tools.DropDownItems.Add(Cmd("Syslog-сервер…", "tools.syslog"));
            tools.DropDownItems.Add(Cmd("Виконати команду на пристрої…", "tools.devcmd"));
            tools.DropDownItems.Add(new ToolStripSeparator());
            tools.DropDownItems.Add(Cmd("Відкрити термінал тут", "file.terminal"));
            tools.DropDownItems.Add(Cmd("Панель терміналу", "view.terminal"));
            tools.DropDownItems.Add(Cmd("Панель передач", "view.transfers"));
            tools.DropDownItems.Add(new ToolStripSeparator());
            tools.DropDownItems.Add(Cmd("Параметри…", "view.settings"));

            int view = ms.Items.IndexOf(FindTop(ms, "Вигляд"));
            ms.Items.Insert(view >= 0 ? view : ms.Items.Count, tools);

            // ----- Вигляд: що ще не додано -----
            var viewTop = FindTop(ms, "Вигляд");
            if (viewTop != null && !HasItem(viewTop, "Панель терміналу"))
                viewTop.DropDownItems.Add(Cmd("Панель терміналу", "view.terminal"));

            // ----- Довідка (новий) -----
            var help = new ToolStripMenuItem("Довідка");
            help.DropDownItems.Add(Cmd("Гарячі клавіші та довідка", "view.help"));
            help.DropDownItems.Add(Act("Налаштувати гарячі клавіші…", ShowSettings));
            ms.Items.Add(help);
        }

        #endregion


        #region Прев'ю

        private void InitPreviewControls()
        {
            previewText = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Consolas", 9.5F),
                BorderStyle = BorderStyle.None,
                Visible = false
            };

            previewImage = new PictureBox
            {
                Dock = DockStyle.Fill,
                SizeMode = PictureBoxSizeMode.Zoom,
                Visible = false
            };

            previewInfo = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 9.5F),
                Visible = false
            };

            // вміст папки: той самий вигляд, що й у головних списках (значки, імена з розширеннями, розмір)
            previewList = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                HeaderStyle = ColumnHeaderStyle.None,
                FullRowSelect = true,
                MultiSelect = false,
                HideSelection = false,
                BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 9.5F),
                SmallImageList = FileIcons.Images,
                Visible = false
            };
            previewList.Columns.Add("Ім'я", 200);
            previewList.Columns.Add("Розмір", 90, HorizontalAlignment.Right);
            previewList.Resize += (s, e) =>
            {
                if (previewList.Columns.Count < 2) return;
                previewList.Columns[0].Width = Math.Max(80,
                    previewList.ClientSize.Width - previewList.Columns[1].Width - SystemInformation.VerticalScrollBarWidth);
            };
            previewList.DoubleClick += (s, e) => OpenPreviewItem();
            UiHelpers.EnableDoubleBuffer(previewList);
            ThemedViews.Attach(previewList);

            previewProps = new PropertyList { Dock = DockStyle.Fill, Visible = false };

            previewContent.Controls.Add(previewText);
            previewContent.Controls.Add(previewImage);
            previewContent.Controls.Add(previewInfo);
            previewContent.Controls.Add(previewList);
            previewContent.Controls.Add(previewProps);

            // нова шапка замість старого Label (він лишається прихованим)
            previewHeader.Visible = false;
            previewBar = new PreviewHeaderBar { Dock = DockStyle.Top };
            panelPreview.Controls.Add(previewBar);
            AddGrip(panelPreview, panelOnLeft: false, defaultWidth: 340,
    maxWidth: () => ClientSize.Width - (panelTree.Visible ? panelTree.Width : 0) - 420,
    background: () => AppTheme.Current.Content);

            ShowPreviewHint("Виберіть файл або папку, щоб побачити вміст");
        }

        private void TogglePreview()
        {
            previewVersion++;
            previewVisible = !previewVisible;
            panelPreview.Visible = previewVisible;

            if (previewVisible)
                UpdatePreview(GetCurrentPath());   // панель була прихована — наповнюємо заново
        }

        // ---------- дані перегляду (збираються у фоні) ----------

        private sealed class PreviewData
        {
            public int Kind;                 // 0 — нічого, 1 — папка, 2 — текст, 3 — зображення, 4 — інше
            public string Path = "";
            public string Name = "";
            public string Ext = "";
            public bool IsDir;
            public long Size;
            public DateTime Modified = DateTime.MinValue;
            public DateTime Created = DateTime.MinValue;
            public FileAttributes Attrs;

            public int Dirs, Files;
            public long FilesSize;
            public bool Truncated;           // у папці понад 5000 елементів — підрахунок обмежено
            public List<FileEntry> Entries = new();
            public int HiddenEntries;        // скільки елементів не показано в списку

            public string Text = "";
            public Bitmap Image;
            public Size ImageSize;
            public string Error;
        }

        private static readonly HashSet<string> PreviewTextExts = new(StringComparer.OrdinalIgnoreCase)
        {
            "txt","cs","md","json","xml","log","html","htm","css","js","ts","ini","cfg","conf","yml","yaml",
            "csv","tsv","sql","sh","bat","cmd","ps1","py","java","c","cpp","h","hpp","csproj","sln","props",
            "targets","config","toml","gitignore","reg","inf","vbs","php","rb","go","rs","kt","lua","tex","srt"
        };

        private static readonly HashSet<string> PreviewImageExts = new(StringComparer.OrdinalIgnoreCase)
        {
            "jpg","jpeg","png","bmp","gif","ico","tif","tiff"
        };

        // Евристика для файлів із невідомим розширенням: схоже на текст?
        private static bool LooksLikeText(byte[] b, int n)
        {
            if (n == 0) return false;

            int control = 0;
            for (int i = 0; i < n; i++)
            {
                byte c = b[i];
                if (c == 0) return false;
                if (c < 32 && c != 9 && c != 10 && c != 13 && c != 12 && c != 27) control++;
            }
            return control * 50 < n;   // менше 2 % керуючих символів
        }

        private static PreviewData BuildVirtualPreview(string path, bool includeHidden, CancellationToken ct)
        {
            var d = new PreviewData { Path = path, Name = Vfs.LastName(path) };

            var st = Vfs.Stat(path);
            if (st == null) return d;

            d.IsDir = st.IsDirectory;
            d.Size = st.Size;
            d.Modified = st.Modified;

            if (st.IsDirectory)
            {
                d.Kind = 1;

                List<FileEntry> all;
                try { all = Vfs.List(path, includeHidden, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { d.Error = ex.Message; all = new List<FileEntry>(); }

                foreach (var e in all)
                {
                    if (e.IsDirectory) d.Dirs++;
                    else { d.Files++; d.FilesSize += e.Size; }
                }

                all.Sort(new FileEntryComparer(0, true));
                d.Entries = all.Take(300).ToList();
                d.HiddenEntries = Math.Max(0, all.Count - d.Entries.Count);
                return d;
            }

            d.Ext = Path.GetExtension(d.Name).TrimStart('.').ToLowerInvariant();
            d.Kind = 4;

            // невеликі файли розпаковуємо у тимчасову папку й показуємо як звичайні
            long limit = Vfs.IsSftp(path) ? 2L * 1024 * 1024 : 20L * 1024 * 1024;   // с сервера не качаем лишнего
            if (st.Size <= limit)
            {
                string temp = Vfs.ExtractToTemp(path, limit);
                if (temp != null)
                {
                    var local = BuildPreview(temp, includeHidden, ct);
                    local.Path = path;
                    local.Name = d.Name;
                    return local;
                }
            }

            return d;
        }


        private static PreviewData BuildPreview(string path, bool includeHidden, CancellationToken ct)
        {
            if (Vfs.IsVirtual(path))
                return BuildVirtualPreview(path, includeHidden, ct);
            var d = new PreviewData { Path = path };
            d.Name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
            if (d.Name.Length == 0) d.Name = path;

            if (Directory.Exists(path))
            {
                d.Kind = 1;
                d.IsDir = true;

                var di = new DirectoryInfo(path);
                try { d.Modified = di.LastWriteTime; d.Created = di.CreationTime; } catch { }

                var all = new List<FileEntry>();
                var opts = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = includeHidden ? 0 : FileAttributes.Hidden | FileAttributes.System
                };

                try
                {
                    foreach (var fi in di.EnumerateFileSystemInfos("*", opts))
                    {
                        ct.ThrowIfCancellationRequested();

                        bool dir = (fi.Attributes & FileAttributes.Directory) != 0;
                        long len = dir ? 0 : SafeLen(() => ((FileInfo)fi).Length);

                        if (dir) d.Dirs++;
                        else { d.Files++; d.FilesSize += len; }

                        all.Add(new FileEntry
                        {
                            Name = fi.Name,
                            FullPath = fi.FullName,
                            IsDirectory = dir,
                            Size = len,
                            Modified = SafeTime(() => fi.LastWriteTime)
                        });

                        if (all.Count >= 5000) { d.Truncated = true; break; }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (UnauthorizedAccessException) { d.Error = "немає доступу до папки"; }
                catch (Exception ex) { d.Error = ex.Message; }

                all.Sort(new FileEntryComparer(0, true));   // папки зверху, природний порядок імен
                d.Entries = all.Take(300).ToList();
                d.HiddenEntries = Math.Max(0, all.Count - d.Entries.Count);
                return d;
            }

            if (!File.Exists(path)) return d;

            var file = new FileInfo(path);
            d.Ext = file.Extension.TrimStart('.').ToLowerInvariant();
            d.Size = SafeLen(() => file.Length);
            d.Modified = SafeTime(() => file.LastWriteTime);
            d.Created = SafeTime(() => file.CreationTime);
            try { d.Attrs = file.Attributes; } catch { }
            d.Kind = 4;

            try
            {
                // ----- зображення -----
                if (PreviewImageExts.Contains(d.Ext) && d.Size <= 50L * 1024 * 1024)
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var ms = new MemoryStream();
                    fs.CopyTo(ms);
                    ms.Position = 0;

                    using var img = Image.FromStream(ms, false, false);
                    d.ImageSize = img.Size;

                    // зменшуємо у фоні: величезні картинки не повинні гальмувати інтерфейс
                    const int max = 1200;
                    double scale = Math.Min(1.0, (double)max / Math.Max(img.Width, img.Height));
                    var bmp = new Bitmap(Math.Max(1, (int)(img.Width * scale)), Math.Max(1, (int)(img.Height * scale)));
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(img, 0, 0, bmp.Width, bmp.Height);
                    }

                    d.Image = bmp;
                    d.Kind = 3;
                    return d;
                }

                // ----- текст (за розширенням або за вмістом) -----
                if (d.Size > 0 && d.Size <= 200L * 1024 * 1024)
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var head = new byte[65536];
                    int n = fs.Read(head, 0, head.Length);

                    bool known = PreviewTextExts.Contains(d.Ext);
                    int ei = ViewerEncodings.Detect(head, n);
                    bool utf16 = ei == 1 || ei == 2;

                    if (known || utf16 || (d.Size <= 5L * 1024 * 1024 && LooksLikeText(head, n)))
                    {
                        var enc = ViewerEncodings.All[ei].Create();
                        int skip = ViewerEncodings.BomLength(ei, head, n);
                        string s = enc.GetString(head, skip, n - skip).Replace("\r\n", "\n").Replace('\r', '\n');

                        d.Text = string.Join("\r\n", s.Split('\n').Take(200));
                        if (d.Text.Length > 100_000) d.Text = d.Text.Substring(0, 100_000) + "\r\n… (обрізано)";
                        d.Kind = 2;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { d.Error = ex.Message; d.Kind = 4; }

            return d;
        }

        // ---------- показ ----------

        private async void UpdatePreview(string path)
        {
            previewCts?.Cancel();
            var cts = previewCts = new CancellationTokenSource();
            int version = ++previewVersion;

            if (previewBar == null || !panelPreview.Visible) return;

            if (string.IsNullOrEmpty(path))
            {
                ShowPreviewHint("Виберіть файл або папку, щоб побачити вміст");
                return;
            }

            // Шапку оновлюємо одразу, щоб було видно, що саме вибрано; вміст — з невеликою затримкою
            var entry = GetCurrentEntry();
            bool isDir = entry != null && string.Equals(entry.FullPath, path, StringComparison.OrdinalIgnoreCase)
                ? entry.IsDirectory
                : Directory.Exists(path);
            string name = Path.GetFileName(path.TrimEnd('\\', '/'));
            if (name.Length == 0) name = path;
            string key = isDir ? "<dir>"
                : FileIcons.HasPerFileIcon(path) ? path
                : (Path.GetExtension(name).Length > 1 ? Path.GetExtension(name).ToLowerInvariant() : "<file>");
            previewBar.Set(FileIcons.GetLarge(key, isDir), name, "Завантаження…");

            try
            {
                await Task.Delay(120, cts.Token);   // швидка прокрутка списку не навантажує диск

                bool hidden = showHidden;
                var data = await Task.Run(() => BuildPreview(path, hidden, cts.Token), cts.Token);

                if (version != previewVersion || IsDisposed)
                {
                    data.Image?.Dispose();
                    return;
                }

                ApplyPreview(data);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (version == previewVersion && !IsDisposed)
                    ShowPreviewHint("Помилка перегляду: " + ex.Message);
            }
        }

        private void HidePreviewContent()
        {
            previewText.Visible = false;
            previewImage.Visible = false;
            previewInfo.Visible = false;
            previewList.Visible = false;
            previewProps.Visible = false;

            if (previewImage.Image != null)
            {
                var old = previewImage.Image;
                previewImage.Image = null;
                old.Dispose();
            }
        }

        private void ShowPreviewHint(string text)
        {
            if (previewBar == null) return;

            previewContent.SuspendLayout();
            try
            {
                HidePreviewContent();
                previewBar.Set(null, "Перегляд", "");
                previewInfo.Text = text;
                previewInfo.Visible = true;
            }
            finally { previewContent.ResumeLayout(); }
        }

        private static string AttrText(FileAttributes a)
        {
            var parts = new List<string>();
            if ((a & FileAttributes.ReadOnly) != 0) parts.Add("лише читання");
            if ((a & FileAttributes.Hidden) != 0) parts.Add("прихований");
            if ((a & FileAttributes.System) != 0) parts.Add("системний");
            if ((a & FileAttributes.Archive) != 0) parts.Add("архівний");
            return parts.Count > 0 ? string.Join(", ", parts) : "—";
        }

        private void ApplyPreview(PreviewData d)
        {
            previewContent.SuspendLayout();
            try
            {
                HidePreviewContent();

                if (d.Kind == 0)
                {
                    ShowPreviewHint("Немає даних для перегляду");
                    return;
                }

                string typeKey = d.IsDir ? "<dir>" : (d.Ext.Length > 0 ? "." + d.Ext : "<file>");
                string iconKey = !d.IsDir && FileIcons.HasPerFileIcon(d.Path, d.Ext) ? d.Path : typeKey;
                var icon = FileIcons.GetLarge(iconKey, d.IsDir);
                string typeName = FileIcons.GetTypeName(typeKey, d.IsDir);
                string date = d.Modified == DateTime.MinValue ? "" : d.Modified.ToString("dd.MM.yyyy HH:mm");

                switch (d.Kind)
                {
                    case 1:   // папка
                        {
                            string sub = $"Папка · папок: {d.Dirs}{(d.Truncated ? "+" : "")} · файлів: {d.Files}{(d.Truncated ? "+" : "")}";
                            if (d.FilesSize > 0) sub += " · " + FormatSize(d.FilesSize);
                            if (d.Error != null) sub = "Папка · " + d.Error;
                            previewBar.Set(icon, d.Name, sub);

                            if (d.Entries.Count == 0)
                            {
                                previewInfo.Text = d.Error != null ? "Вміст недоступний" : "Папка порожня";
                                previewInfo.Visible = true;
                                break;
                            }

                            previewList.BeginUpdate();
                            try
                            {
                                previewList.Items.Clear();
                                foreach (var fe in d.Entries)
                                {
                                    var item = new ListViewItem(fe.Name, FileIcons.GetKey(fe)) { Tag = fe };
                                    item.SubItems.Add(fe.IsDirectory ? "" : FormatSize(fe.Size));
                                    previewList.Items.Add(item);
                                }

                                if (d.HiddenEntries > 0)
                                {
                                    var more = new ListViewItem($"… і ще {d.HiddenEntries}");
                                    more.SubItems.Add("");
                                    previewList.Items.Add(more);
                                }
                            }
                            finally { previewList.EndUpdate(); }

                            previewList.Visible = true;
                            break;
                        }

                    case 2:   // текст
                        previewBar.Set(icon, d.Name, $"{typeName} · {FormatSize(d.Size)} · {date}");
                        previewText.Text = d.Text;
                        previewText.Visible = true;
                        break;

                    case 3:   // зображення
                        previewBar.Set(icon, d.Name,
                            $"{typeName} · {d.ImageSize.Width}×{d.ImageSize.Height} · {FormatSize(d.Size)} · {date}");
                        previewImage.Image = d.Image;
                        previewImage.Visible = true;
                        break;

                    default:  // інше: таблиця властивостей
                        {
                            previewBar.Set(icon, d.Name, $"{typeName} · {FormatSize(d.Size)}");

                            var props = new List<(string, string)>
                            {
                                ("Тип", string.IsNullOrEmpty(typeName) ? "Файл" : typeName),
                                ("Розмір", $"{FormatSize(d.Size)} ({d.Size:N0} Б)"),
                                ("Змінено", date),
                                ("Створено", d.Created == DateTime.MinValue ? "" : d.Created.ToString("dd.MM.yyyy HH:mm")),
                                ("Атрибути", AttrText(d.Attrs)),
                                ("Шлях", d.Path)
                            };
                            if (d.Error != null) props.Add(("Примітка", d.Error));

                            previewProps.SetItems(props);
                            previewProps.Visible = true;
                            break;
                        }
                }
            }
            finally { previewContent.ResumeLayout(); }
        }

        // Подвійний клік по елементу перегляду папки: у папку або відкрити файл
        private void OpenPreviewItem()
        {
            if (previewList.SelectedItems.Count == 0) return;
            if (previewList.SelectedItems[0].Tag is not FileEntry fe) return;

            if (fe.IsDirectory)
            {
                Navigate(active, fe.FullPath);
                active.ListView.Focus();
                return;
            }

            try { Process.Start(new ProcessStartInfo(fe.FullPath) { UseShellExecute = true }); }
            catch (Exception ex) { ShowError(ex.Message); }
        }


       


        private void ToggleHidden()
        {
            showHidden = !showHidden;
            RefreshBoth();
            ShowNotice(showHidden ? "Приховані файли: показано" : "Приховані файли: приховано");
        }


        #endregion

        #region Дерево

        private void ToggleTree()
        {
            panelTree.Visible = !panelTree.Visible;

            if (panelTree.Visible && !treeLoaded)
            {
                SetupTree();
                LoadTree();
                treeLoaded = true;
            }

            if (panelTree.Visible)
                HighlightTreeNode(active?.CurrentPath);
        }

        // Разделитель для изменения ширины панели мышью
        private PanelGrip AddGrip(Panel panel, bool panelOnLeft, int defaultWidth, Func<int> maxWidth, Func<Color> background)
        {
            var grip = new PanelGrip(panel, panelOnLeft, defaultWidth)
            {
                MaxWidthProvider = maxWidth,
                Background = background
            };
            panel.Controls.Add(grip);   // добавляется последним: прилегает к самому краю панели
            return grip;
        }


        // Одноразове налаштування: шапка, значки, вільне місце дисків
        private void SetupTree()
        {
            if (treeHeader != null) return;

            panelTree.Padding = Padding.Empty;

            treeView.ImageList = FileIcons.Images;
            treeView.ItemHeight = treeView.LogicalToDeviceUnits(30);
            treeView.Indent = treeView.LogicalToDeviceUnits(16);
            treeView.DriveSpace = root =>
            {
                var snap = left?.Drives?.Drives.FirstOrDefault(d =>
                    string.Equals(d.Root, root, StringComparison.OrdinalIgnoreCase));
                return snap != null && snap.Ready && snap.Total > 0 ? (snap.Total, snap.Free) : null;
            };

            treeHeader = new TreeHeader { Dock = DockStyle.Top };
            treeHeader.CollapseAllClicked += CollapseTree;
            treeHeader.RefreshClicked += RefreshTree;
            treeHeader.CloseClicked += ToggleTree;
            panelTree.Controls.Add(treeHeader);   // додається останньою — лежить зверху
            AddGrip(panelTree, panelOnLeft: true, defaultWidth: 260,
    maxWidth: () => ClientSize.Width - (panelPreview.Visible ? panelPreview.Width : 0) - 420,
    background: () => AppTheme.Current.Surface);

            ApplyMainColors();
        }

        private static IEnumerable<(string Label, string Path)> QuickAccessPlaces()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            var places = new[]
            {
                ("Робочий стіл", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
                ("Завантаження", Path.Combine(profile, "Downloads")),
                ("Документи", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
                ("Зображення", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
                ("Музика", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)),
                ("Відео", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos))
            };

            foreach (var (label, path) in places)
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                    yield return (label, path);
        }

        private static string DriveDisplayName(DriveBar.DriveSnapshot d)
        {
            string name = !string.IsNullOrWhiteSpace(d.Label)
                ? d.Label
                : d.Type switch
                {
                    DriveType.Removable => "Знімний диск",
                    DriveType.Network => "Мережевий диск",
                    DriveType.CDRom => "Оптичний диск",
                    _ => "Локальний диск"
                };

            return $"{name} ({d.Root.TrimEnd('\\')})";
        }

        // kind: "qa" — швидкий доступ, "fav" — обране, "drive" — диск, "" — звичайна папка
        private TreeNode MakeFolderNode(string label, string path, string kind = "", string iconKey = null)
        {
            string key = iconKey ?? "<dir>";
            var node = new TreeNode(label)
            {
                Tag = path,
                Name = kind,
                ImageKey = key,
                SelectedImageKey = key
            };
            node.Nodes.Add(new TreeNode("...") { Tag = null });   // заглушка: підпапки читаються при розкритті
            return node;
        }

        private void LoadTree()
        {
            FileIcons.GetKey(new FileEntry { Name = "x", IsDirectory = true });   // гарантуємо значок папки

            treeView.BeginUpdate();
            treeView.Nodes.Clear();
            try
            {
                // --- Швидкий доступ ---
                var quick = new TreeNode(QuickAccessText) { Name = "hdr" };
                foreach (var (label, path) in QuickAccessPlaces())
                    quick.Nodes.Add(MakeFolderNode(label, path, "qa", FileIcons.GetPathKey(path)));
                if (quick.Nodes.Count > 0) treeView.Nodes.Add(quick);

                // --- Обране (вставляється після «Швидкого доступу») ---
                LoadBookmarksIntoTree();

                // --- Цей комп'ютер ---
                var pc = new TreeNode(ComputerText) { Name = "hdr" };
                var drives = left?.Drives?.Drives;
                if (drives != null && drives.Count > 0)
                {
                    foreach (var d in drives)
                    {
                        if (!d.Ready) continue;
                        string icon = d.Type == DriveType.Network ? "<dir>" : FileIcons.GetPathKey(d.Root);
                        pc.Nodes.Add(MakeFolderNode(DriveDisplayName(d), d.Root, "drive", icon));
                    }
                    if (pc.Nodes.Count > 0) treeView.Nodes.Add(pc);
                }
                else
                {
                    RefreshDrives(force: true);
                }
                AddConnectionsSection();

                foreach (TreeNode hdr in treeView.Nodes) hdr.Expand();
            }
            finally { treeView.EndUpdate(); }
        }

        private void RefreshTree()
        {
            if (!treeLoaded) return;
            LoadTree();
            HighlightTreeNode(active?.CurrentPath);
        }

        private void CollapseTree()
        {
            treeView.BeginUpdate();
            try
            {
                foreach (TreeNode hdr in treeView.Nodes)
                    foreach (TreeNode child in hdr.Nodes)
                        child.Collapse(false);
            }
            finally { treeView.EndUpdate(); }
        }

        private void EnsureChildrenLoaded(TreeNode node)
        {
            if (node.Nodes.Count != 1 || node.Nodes[0].Tag != null) return;

            node.Nodes.Clear();
            string path = node.Tag as string;
            if (string.IsNullOrEmpty(path)) return;

            try
            {
                var opts = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = showHidden ? 0 : FileAttributes.Hidden | FileAttributes.System
                };

                foreach (var dir in Directory.EnumerateDirectories(path, "*", opts)
                                              .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
                    node.Nodes.Add(MakeFolderNode(Path.GetFileName(dir), dir));
            }
            catch { }
        }

        private void TreeView_BeforeExpand(object sender, TreeViewCancelEventArgs e)
            => EnsureChildrenLoaded(e.Node);

        private void TreeView_AfterSelect(object sender, TreeViewEventArgs e)
        {
            if (isNavigatingFromTree) return;

            if (e.Node?.Name == "conn")
            {
                string tag = e.Node.Tag as string;
                string cn = SftpPath.TryParse(tag, out var sn, out _) ? sn
                          : DevicePath.TryParse(tag, out var dn, out _) ? dn : null;
                if (cn != null) { _ = ConnectAsync(cn); return; }
            }

            string path = e.Node?.Tag as string;
            if (!string.IsNullOrEmpty(path) && (Vfs.IsVirtual(path) || ProbeDirectory(path) == true))
                Navigate(active, path);
        }

        private void HighlightTreeNode(string path)
        {
            if (!panelTree.Visible || string.IsNullOrEmpty(path)) return;

            isNavigatingFromTree = true;
            try
            {
                foreach (TreeNode root in treeView.Nodes)
                    if (FindAndSelectNode(root, path)) break;
            }
            finally { isNavigatingFromTree = false; }
        }

        private bool FindAndSelectNode(TreeNode node, string path)
        {
            // розділ: шукаємо серед вкладених елементів
            if (node.Name == "hdr")
            {
                foreach (TreeNode child in node.Nodes)
                    if (FindAndSelectNode(child, path)) return true;
                return false;
            }

            string tag = node.Tag as string;
            if (string.IsNullOrEmpty(tag)) return false;

            if (string.Equals(tag.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                treeView.SelectedNode = node;
                node.EnsureVisible();
                return true;
            }

            string prefix = tag.TrimEnd('\\') + "\\";
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                EnsureChildrenLoaded(node);
                foreach (TreeNode child in node.Nodes)
                {
                    if (FindAndSelectNode(child, path))
                    {
                        node.Expand();
                        return true;
                    }
                }
            }
            return false;
        }

        #endregion

        #region Обране

        private void AddFavorite()
        {
            if (active == null) return;

            string current = active.CurrentPath;
            var list = LoadBookmarks();

            if (list.Any(b => string.Equals(b.Path, current, StringComparison.OrdinalIgnoreCase)))
            {
                ShowNotice("Ця папка вже в обраному.");
                return;
            }

            string name = Prompt.ShowDialog($"Додати в обране:\n{current}\n\nНазва (Enter = як у папки):", "Обране");
            if (name == null) return;
            if (string.IsNullOrWhiteSpace(name)) name = GetShortName(current);

            list.Add(new Bookmark { Name = name.Trim(), Path = current });
            SaveBookmarks(list);
            LoadBookmarksIntoMenu();
            if (treeLoaded) { treeView.BeginUpdate(); LoadBookmarksIntoTree(); treeView.EndUpdate(); }
            ShowNotice($"Додано в обране: {name.Trim()}");
        }

        private void LoadBookmarksIntoMenu()
        {
            // прибираємо все, крім першого пункту «Додати поточну папку»
            while (favoritesMenu.DropDownItems.Count > 1)
                favoritesMenu.DropDownItems.RemoveAt(1);

            var list = LoadBookmarks();
            if (list.Count == 0) return;

            favoritesMenu.DropDownItems.Add(new ToolStripSeparator());
            foreach (var bm in list)
            {
                var item = new ToolStripMenuItem($"{bm.Name}  —  {Shorten(bm.Path)}");
                item.Tag = bm.Path;
                item.Click += async (s, e) =>
                {
                    if (active == null) return;

                    if (Vfs.IsVirtual(bm.Path) || await SafeIo.DirectoryExistsAsync(bm.Path))
                        Navigate(active, bm.Path);
                    else
                        ShowNotice("Папка недоступна: " + bm.Path, 5000);
                };
                favoritesMenu.DropDownItems.Add(item);
            }

            favoritesMenu.DropDownItems.Add(new ToolStripSeparator());
            var clear = new ToolStripMenuItem("Очистити обране");
            clear.Click += (s, e) =>
            {
                if (Dialogs.Show("Видалити всі закладки?", "Обране",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    SaveBookmarks(new List<Bookmark>());
                    LoadBookmarksIntoMenu();
                    if (treeLoaded) { treeView.BeginUpdate(); LoadBookmarksIntoTree(); treeView.EndUpdate(); }
                }
            };
            favoritesMenu.DropDownItems.Add(clear);
        }

        private void LoadBookmarksIntoTree()
        {
            // прибираємо стару секцію «Обране», якщо вона є
            foreach (TreeNode n in treeView.Nodes)
            {
                if (n.Name == "hdr" && n.Text == FavoritesNodeText)
                {
                    treeView.Nodes.Remove(n);
                    break;
                }
            }

            var hdr = new TreeNode(FavoritesNodeText) { Name = "hdr" };
            foreach (var bm in LoadBookmarks())
            {
                if (!SafeIo.QuickExists(bm.Path)) continue;
                hdr.Nodes.Add(MakeFolderNode(bm.Name, bm.Path, "fav"));
            }
            if (hdr.Nodes.Count == 0) return;

            // після «Швидкого доступу»
            treeView.Nodes.Insert(Math.Min(1, treeView.Nodes.Count), hdr);
            hdr.Expand();
        }

        private List<Bookmark> LoadBookmarks()
        {
            try
            {
                if (!File.Exists(favoritesPath)) return new List<Bookmark>();
                var json = File.ReadAllText(favoritesPath);
                return JsonSerializer.Deserialize<List<Bookmark>>(json) ?? new List<Bookmark>();
            }
            catch { return new List<Bookmark>(); }
        }

        private void SaveBookmarks(List<Bookmark> list)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(favoritesPath)!);
                var json = JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(favoritesPath, json);
            }
            catch (Exception ex) { ShowError("Не вдалося зберегти обране:\n" + ex.Message); }
        }

        public class Bookmark
        {
            public string Name { get; set; } = "";
            public string Path { get; set; } = "";
        }

        #endregion

        #region Статус

        // Учитывает уже посчитанные размеры папок; свободное место берёт из кэша панели дисков
        private void UpdateStatus()
        {
            try
            {
                if (left == null || right == null || active == null) return;

                var sel = SelectedEntries(active.ListView).Where(e => !e.IsParent).ToList();

                long selSize = 0;
                bool partial = false;
                foreach (var e in sel)
                {
                    if (!e.IsDirectory) selSize += e.Size;
                    else if (folderSizes.TryGetValue(e.FullPath, out long fs)) selSize += fs;
                    else partial = true;   // размер папки ещё не посчитан
                }

                string sizeText = selSize > 0 || !partial
                    ? $" ({FormatSize(selSize)}{(partial ? "+" : "")})"
                    : "";
                string selText = sel.Count > 0 ? $"виділено {sel.Count}{sizeText}" : "нічого не виділено";

                string free = "";
                string root = Vfs.IsSftp(active.CurrentPath) || Vfs.IsDevice(active.CurrentPath)
                    ? ""
                    : Path.GetPathRoot(Vfs.LocalFolder(active.CurrentPath));
                var snap = active.Drives?.Drives.FirstOrDefault(d =>
                    string.Equals(d.Root, root, StringComparison.OrdinalIgnoreCase));
                if (snap != null && snap.Ready)
                    free = $"{FormatSize(snap.Free)} вільно";

                string target = Inactive?.CurrentPath ?? "";

                statusLabel.Text =
                    $"Папок: {active.DirCount} · файлів: {active.FileCount} · {selText} · " +
                    $"{markedPaths.Count} помічено · {free} · F5 → {Shorten(target)}";
            }
            catch { }
        }

        private static string Shorten(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length > 40 ? "…" + s.Substring(s.Length - 37) : s;
        }

        #endregion

        #region Допоміжне

        // Коротке повідомлення в рядку статусу (без модального вікна).
        // Через кілька секунд повертається звичайний статус.
        private void ShowNotice(string msg, int ms = 4000)
        {
            statusLabel.Text = msg;

            if (noticeTimer == null)
            {
                noticeTimer = new System.Windows.Forms.Timer();
                noticeTimer.Tick += (s, e) =>
                {
                    noticeTimer.Stop();
                    UpdateStatus();
                };
            }

            noticeTimer.Stop();
            noticeTimer.Interval = ms;
            noticeTimer.Start();
        }

        private void ShowInfo(string msg) =>
            Dialogs.Show(msg, "Інфо", MessageBoxButtons.OK, MessageBoxIcon.Information);

        private void ShowError(string msg) =>
            Dialogs.Show(msg, "Помилка", MessageBoxButtons.OK, MessageBoxIcon.Error);

        #endregion

        #region Діалог введення

        public static class Prompt
        {
            public static string ShowDialog(string text, string caption, string defaultText = "")
            {
                using var form = new Form
                {
                    Width = 460,
                    Height = 200,
                    FormBorderStyle = FormBorderStyle.FixedDialog,
                    Text = caption,
                    StartPosition = FormStartPosition.CenterParent,
                    MaximizeBox = false,
                    MinimizeBox = false
                };

                var label = new Label { Left = 15, Top = 18, Text = text, AutoSize = false, Width = 430, Height = 60 };
                var textBox = new TextBox { Left = 15, Top = 85, Width = 415, Text = defaultText ?? "" };
                var ok = new Button { Text = "ОК", Left = 250, Width = 85, Top = 125, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Скасувати", Left = 345, Width = 85, Top = 125, DialogResult = DialogResult.Cancel };

                form.Controls.AddRange(new Control[] { label, textBox, ok, cancel });
                form.AcceptButton = ok;
                form.CancelButton = cancel;
                form.Shown += (s, e) => { textBox.Focus(); textBox.SelectAll(); };

                ThemeManager.Apply(form);

                return form.ShowDialog() == DialogResult.OK ? textBox.Text.Trim() : null;
            }
        }

        #endregion

        private sealed class TabUi
        {
            public ListView ListView;
            public TextBox PathBox;
            public TextBox FilterBox;
            public BreadcrumbBar Bar;
        }
    }
}