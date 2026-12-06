using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Explorer
{
    internal enum SyncMode { UpdateLR, MirrorLR, UpdateRL, MirrorRL, TwoWay }
    internal enum SyncAction { None, CopyLR, CopyRL, DeleteLeft, DeleteRight }
    internal enum DiffState { Same, OnlyLeft, OnlyRight, LeftNewer, RightNewer, Different, TypeMismatch }

    // Глибоке порівняння та синхронізація двох папок
    internal sealed class SyncForm : Form
    {
        private const double TimeTolerance = 2.0;   // секунд (FAT округлює час до 2 с)

        // ---------- модель ----------

        private sealed class Node
        {
            public string FullPath = "";
            public bool IsDir;
            public long Size;
            public DateTime Modified;
        }

        private sealed class Row
        {
            public string Rel = "";
            public bool IsDir;
            public Node L, R;
            public DiffState State;
            public SyncAction Action;
            public SyncAction[] Allowed = { SyncAction.None };
            public long AggSize;      // для папок, що є лише з одного боку
            public int AggFiles;
        }

        private sealed class ScanStats { public int Skipped; }

        private sealed class ScanResult
        {
            public int Skipped;     // скільки папок не вдалося прочитати
            public List<Row> Rows = new();
            public Dictionary<string, Node> LMap = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, Node> RMap = new(StringComparer.OrdinalIgnoreCase);
            public List<string> LKeys = new();
            public List<string> RKeys = new();
        }

        // Імена, які виключаються з порівняння (точний збіг імені, * і ? дозволені)
        private sealed class NameMasks
        {
            private readonly List<Regex> rx = new();

            public NameMasks(string input)
            {
                foreach (var m in UiHelpers.ParseMasks(input ?? ""))
                {
                    if (m.Length == 0) continue;
                    string pattern = "^" + Regex.Escape(m).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                    rx.Add(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled));
                }
            }

            public bool IsMatch(string name)
            {
                foreach (var r in rx)
                    if (r.IsMatch(name)) return true;
                return false;
            }
        }

        // ---------- елементи керування ----------

        private readonly TextBox leftBox = new();
        private readonly TextBox rightBox = new();
        private readonly Button btnLeftBrowse = new() { Text = "…" };
        private readonly Button btnRightBrowse = new() { Text = "…" };
        private readonly ComboBox cmbMode = new() { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox cmbCompare = new() { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly CheckBox chkSub = new() { Text = "Підпапки", Checked = true, AutoSize = true };
        private readonly TextBox excludeBox = new() { Text = "Thumbs.db;desktop.ini;*.tmp" };
        private readonly CheckBox chkSame = new() { Text = "Показувати однакові", AutoSize = true };
        private readonly CheckBox chkRecycle = new() { Text = "Видаляти у кошик", Checked = true, AutoSize = true };
        private readonly Button btnCompare = new() { Text = "Порівняти" };
        private readonly Button btnStop = new() { Text = "Зупинити", Enabled = false };
        private readonly Button btnRight = new() { Text = "→ Вправо" };
        private readonly Button btnLeft = new() { Text = "← Вліво" };
        private readonly Button btnSkip = new() { Text = "Пропустити" };
        private readonly Button btnReset = new() { Text = "За режимом" };
        private readonly Button btnSync = new() { Text = "Синхронізувати", Enabled = false };
        private readonly Button btnClose = new() { Text = "Закрити", DialogResult = DialogResult.Cancel };
        private readonly ListView list = new();
        private readonly Label lblSummary = new();
        private readonly Label lblInfo = new();

        private ScanResult scan;
        private List<Row> view = new();
        private string lRoot = "", rRoot = "";
        private CancellationTokenSource cts;
        private bool running;

        public SyncForm(string leftPath, string rightPath)
        {
            Text = "Синхронізація папок — AUREON FM";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(1040, 700);
            MinimumSize = new Size(860, 520);
            KeyPreview = true;

            BuildUi(leftPath, rightPath);
            ThemeManager.Apply(this);
            StylePrimary();
            AppTheme.Changed += OnThemeChanged;
        }

        // ---------- інтерфейс ----------

        private static Label MakeLabel(string text, int x, int y) => new Label { Text = text, Left = x, Top = y, AutoSize = true };

        private static void Place(Control c, int x, int y, int w, int h, AnchorStyles anchor = AnchorStyles.Top | AnchorStyles.Left)
        {
            c.SetBounds(x, y, w, h);
            c.Anchor = anchor;
        }

        private void BuildUi(string leftPath, string rightPath)
        {
            var top = new Panel { Dock = DockStyle.Top, Height = 176 };
            const AnchorStyles TL = AnchorStyles.Top | AnchorStyles.Left;
            const AnchorStyles TLR = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            top.Controls.Add(MakeLabel("Ліворуч:", 12, 18));
            leftBox.Text = leftPath;
            Place(leftBox, 88, 14, 400, 24, TLR);
            Place(btnLeftBrowse, 494, 13, 34, 26, AnchorStyles.Top | AnchorStyles.Right);

            top.Controls.Add(MakeLabel("Праворуч:", 540, 18));
            rightBox.Text = rightPath;
            Place(rightBox, 620, 14, 360, 24, AnchorStyles.Top | AnchorStyles.Right);
            Place(btnRightBrowse, 986, 13, 34, 26, AnchorStyles.Top | AnchorStyles.Right);

            top.Controls.Add(MakeLabel("Режим:", 12, 54));
            cmbMode.Items.AddRange(new object[]
            {
                "Ліворуч → праворуч (оновити)",
                "Ліворуч → праворуч (дзеркало: видаляти зайве)",
                "Праворуч → ліворуч (оновити)",
                "Праворуч → ліворуч (дзеркало: видаляти зайве)",
                "Двостороння (новіші файли перемагають)"
            });
            cmbMode.SelectedIndex = 0;
            Place(cmbMode, 88, 50, 330, 24);

            top.Controls.Add(MakeLabel("Порівняння:", 436, 54));
            cmbCompare.Items.AddRange(new object[] { "За датою та розміром", "За вмістом (повільніше)", "Лише за розміром" });
            cmbCompare.SelectedIndex = 0;
            Place(cmbCompare, 520, 50, 230, 24);

            Place(chkSub, 770, 52, 100, 22);

            top.Controls.Add(MakeLabel("Виключити:", 12, 90));
            excludeBox.PlaceholderText = "імена або маски через ;";
            Place(excludeBox, 88, 86, 660, 24, TLR);

            Place(chkRecycle, 770, 88, 170, 22, AnchorStyles.Top | AnchorStyles.Right);

            Place(btnCompare, 12, 124, 110, 30);
            Place(btnStop, 128, 124, 110, 30);
            Place(chkSame, 258, 129, 190, 22);

            lblInfo.SetBounds(12, 158, 1000, 18);
            lblInfo.Anchor = TLR;
            top.Controls.AddRange(new Control[]
            {
                leftBox, btnLeftBrowse, rightBox, btnRightBrowse, cmbMode, cmbCompare, chkSub,
                excludeBox, chkRecycle, btnCompare, btnStop, chkSame, lblInfo
            });

            // ----- список (віртуальний) -----
            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.VirtualMode = true;
            list.FullRowSelect = true;
            list.MultiSelect = true;
            list.HideSelection = false;
            list.BorderStyle = BorderStyle.None;
            list.Font = new Font("Segoe UI", 9.5F);
            list.SmallImageList = FileIcons.Images;
            list.Columns.Add("Шлях", 330);
            list.Columns.Add("Ліворуч", 190);
            list.Columns.Add("Дія", 150);
            list.Columns.Add("Праворуч", 190);
            list.Columns.Add("Стан", 140);
            UiHelpers.EnableDoubleBuffer(list);
            ThemedViews.Attach(list);

            list.RetrieveVirtualItem += OnRetrieveItem;
            list.DoubleClick += (s, e) => CycleAction();
            list.KeyDown += OnListKeyDown;

            // ----- низ -----
            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 92 };
            lblSummary.SetBounds(12, 8, 1000, 22);
            lblSummary.Anchor = TLR;

            Place(btnRight, 12, 40, 110, 30);
            Place(btnLeft, 128, 40, 110, 30);
            Place(btnSkip, 244, 40, 120, 30);
            Place(btnReset, 370, 40, 120, 30);

            Place(btnSync, 758, 40, 150, 30, AnchorStyles.Top | AnchorStyles.Right);
            Place(btnClose, 914, 40, 110, 30, AnchorStyles.Top | AnchorStyles.Right);
            bottom.Controls.AddRange(new Control[] { lblSummary, btnRight, btnLeft, btnSkip, btnReset, btnSync, btnClose });
            CancelButton = btnClose;

            Controls.Add(list);
            Controls.Add(bottom);
            Controls.Add(top);

            btnLeftBrowse.Click += (s, e) => Browse(leftBox, "Ліва папка");
            btnRightBrowse.Click += (s, e) => Browse(rightBox, "Права папка");
            btnCompare.Click += (s, e) => StartCompare();
            btnStop.Click += (s, e) => cts?.Cancel();
            btnSync.Click += (s, e) => RunSync();
            btnRight.Click += (s, e) => SetAction(SyncAction.CopyLR);
            btnLeft.Click += (s, e) => SetAction(SyncAction.CopyRL);
            btnSkip.Click += (s, e) => SetAction(SyncAction.None);
            btnReset.Click += (s, e) => ResetActions();
            chkSame.CheckedChanged += (s, e) => ApplyFilter();
            cmbMode.SelectedIndexChanged += (s, e) => { if (scan != null) ResetActions(); };
        }

        private void StylePrimary()
        {
            var p = AppTheme.Current;
            double luma = 0.299 * p.Accent.R + 0.587 * p.Accent.G + 0.114 * p.Accent.B;
            btnSync.BackColor = p.Accent;
            btnSync.ForeColor = luma > 150 ? Color.Black : Color.White;
            btnSync.FlatAppearance.BorderColor = p.Accent;
            btnSync.FlatAppearance.MouseOverBackColor = Palette.Mix(p.Accent, Color.White, 0.18);
            btnSync.FlatAppearance.MouseDownBackColor = Palette.Mix(p.Accent, Color.Black, 0.18);
            lblInfo.ForeColor = p.TextMuted;
        }

        private void OnThemeChanged()
        {
            ThemeManager.Apply(this);
            StylePrimary();
            list.Invalidate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            cts?.Cancel();
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            AppTheme.Changed -= OnThemeChanged;
            base.OnFormClosed(e);
        }

        private void Browse(TextBox box, string title)
        {
            if (Vfs.IsSftp(box.Text))
            {
                lblInfo.Text = "Для сервера вкажіть шлях вручну у форматі sftp://підключення/папка.";
                return;
            }
            string dir = PickerDialogs.PickFolder(this, title, box.Text);
            if (dir != null) box.Text = dir;
        }

        private SyncMode CurrentMode => (SyncMode)cmbMode.SelectedIndex;

        // ---------- порівняння ----------

        private static bool RootExists(string path) =>
            SftpPath.TryParse(path, out _, out _) ? Vfs.DirectoryExists(path) : Directory.Exists(path);

        private static bool SamePlace(string a, string b)
        {
            if (SftpPath.TryParse(a, out _, out _) || SftpPath.TryParse(b, out _, out _))
                return Vfs.Same(a, b);

            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }

        // Шлях до елемента відносно кореня сторони (для сервера — шлях sftp://…)
        private static string TargetPath(string root, string rel)
        {
            if (SftpPath.TryParse(root, out var conn, out var remote))
                return SftpPath.Compose(conn, SftpPath.Join(remote, rel.Replace('\\', '/')));

            return Path.Combine(root, rel);
        }

        private async void StartCompare()
        {
            if (running) return;

            string l = leftBox.Text.Trim();
            string r = rightBox.Text.Trim();
            if (!SftpPath.TryParse(l, out _, out _)) l = l.TrimEnd('\\', '/');
            if (!SftpPath.TryParse(r, out _, out _)) r = r.TrimEnd('\\', '/');

            if (l.Length == 0 || r.Length == 0) { lblInfo.Text = "Вкажіть обидві папки."; return; }

            if ((Vfs.IsVirtual(l) && !Vfs.IsSftp(l)) || (Vfs.IsVirtual(r) && !Vfs.IsSftp(r)))
            {
                lblInfo.Text = "Архіви ZIP у синхронізації не підтримуються.";
                return;
            }

            running = true;
            SetBusy(true);
            lblInfo.Text = "Перевірка папок…";

            try
            {
                // перевірка в фоні: підключення до сервера може тривати (і питати пароль)
                bool ok = await Task.Run(() => RootExists(l) && RootExists(r));
                if (!ok) { lblInfo.Text = "Обидві папки мають існувати."; return; }

                if (SamePlace(l, r)) { lblInfo.Text = "Вибрано одну й ту саму папку."; return; }

                lRoot = l;
                rRoot = r;
                var exclude = new NameMasks(excludeBox.Text);
                bool recurse = chkSub.Checked;
                int cmpMode = cmbCompare.SelectedIndex;
                var mode = CurrentMode;

                string note = "";
                if (cmpMode == 1 && (Vfs.IsSftp(l) || Vfs.IsSftp(r)))
                {
                    cmpMode = 0;
                    note = " (порівняння за вмістом недоступне для серверів — використано дату та розмір)";
                }

                cts = new CancellationTokenSource();
                var token = cts.Token;
                var progress = new Progress<string>(s => { if (!IsDisposed) lblInfo.Text = s; });

                try
                {
                    var result = await Task.Run(() => Analyze(l, r, exclude, recurse, cmpMode, mode, token, progress), token);

                    scan = result;
                    ApplyFilter();

                    string warn = result.Skipped > 0
                        ? $" УВАГА: не вдалося прочитати папок: {result.Skipped}; видалення вимкнено."
                        : "";
                    lblInfo.Text = $"Готово: {result.Rows.Count:N0} відмінностей і збігів " +
                                   $"(ліворуч {result.LMap.Count:N0}, праворуч {result.RMap.Count:N0} елементів).{note}{warn}";
                }
                catch (OperationCanceledException) { lblInfo.Text = "Порівняння зупинено."; }
                catch (Exception ex) { lblInfo.Text = "Помилка: " + ex.Message; }
            }
            finally
            {
                running = false;
                SetBusy(false);
            }
        }

        private void SetBusy(bool busy)
        {
            btnCompare.Enabled = !busy;
            btnStop.Enabled = busy;
            btnSync.Enabled = !busy && scan != null;
        }

        // Виконується у фоновому потоці
        private static ScanResult Analyze(string lRoot, string rRoot, NameMasks exclude, bool recurse,
            int cmpMode, SyncMode mode, CancellationToken ct, IProgress<string> progress)
        {
            var stats = new ScanStats();
            var res = new ScanResult
            {
                LMap = Scan(lRoot, exclude, recurse, ct, progress, stats),
                RMap = Scan(rRoot, exclude, recurse, ct, progress, stats),
                Skipped = 0
            };
            res.Skipped = stats.Skipped;
            res.LKeys = res.LMap.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            res.RKeys = res.RMap.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

            var aggL = Aggregate(res.LMap);
            var aggR = Aggregate(res.RMap);

            var keys = new SortedSet<string>(res.LKeys.Concat(res.RKeys), StringComparer.OrdinalIgnoreCase);
            var collapsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int n = 0;

            foreach (var key in keys)
            {
                ct.ThrowIfCancellationRequested();
                if (IsUnderCollapsed(key, collapsed)) continue;

                res.LMap.TryGetValue(key, out var nl);
                res.RMap.TryGetValue(key, out var nr);

                var row = new Row { Rel = key, L = nl, R = nr, IsDir = (nl ?? nr).IsDir };

                if (nl != null && nr == null)
                {
                    row.State = DiffState.OnlyLeft;
                    if (nl.IsDir && aggL.TryGetValue(key, out var a)) { row.AggSize = a.Size; row.AggFiles = a.Files; }
                    if (nl.IsDir) collapsed.Add(key);
                }
                else if (nl == null)
                {
                    row.State = DiffState.OnlyRight;
                    if (nr.IsDir && aggR.TryGetValue(key, out var a)) { row.AggSize = a.Size; row.AggFiles = a.Files; }
                    if (nr.IsDir) collapsed.Add(key);
                }
                else if (nl.IsDir && nr.IsDir)
                {
                    continue;   // спільні папки: їхній вміст порівнюється окремими рядками
                }
                else if (nl.IsDir != nr.IsDir)
                {
                    row.State = DiffState.TypeMismatch;
                    row.IsDir = false;
                    collapsed.Add(key);
                }
                else
                {
                    double dt = (nl.Modified - nr.Modified).TotalSeconds;
                    bool sameTime = Math.Abs(dt) <= TimeTolerance;
                    DiffState newer = sameTime ? DiffState.Different : (dt > 0 ? DiffState.LeftNewer : DiffState.RightNewer);

                    if (cmpMode == 1)   // за вмістом
                    {
                        if (nl.Size != nr.Size) row.State = newer;
                        else
                        {
                            if (++n % 20 == 0) progress.Report($"Порівняння вмісту: {key}");
                            row.State = FilesEqual(nl.FullPath, nr.FullPath, ct) ? DiffState.Same : newer;
                        }
                    }
                    else if (cmpMode == 2)   // лише за розміром
                        row.State = nl.Size == nr.Size ? DiffState.Same : newer;
                    else                     // за датою та розміром
                        row.State = nl.Size == nr.Size && sameTime ? DiffState.Same : newer;
                }

                row.Allowed = AllowedFor(row.State);
                row.Action = DefaultAction(row.State, mode);

                // частина папок не прочиталась — видалення небезпечне
                if (res.Skipped > 0)
                {
                    row.Allowed = row.Allowed.Where(x => x != SyncAction.DeleteLeft && x != SyncAction.DeleteRight).ToArray();
                    if (!row.Allowed.Contains(row.Action)) row.Action = SyncAction.None;
                }

                res.Rows.Add(row);
            }

            return res;
        }

        private static Dictionary<string, Node> Scan(string root, NameMasks exclude, bool recurse,
            CancellationToken ct, IProgress<string> progress, ScanStats stats)
        {
            if (SftpPath.TryParse(root, out _, out _))
                return ScanRemote(root, exclude, recurse, ct, progress, stats);

            var map = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<string>();
            stack.Push(root);

            var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
            int count = 0;

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string dir = stack.Pop();

                try
                {
                    foreach (var fi in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", opts))
                    {
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;   // посилання не обходимо
                        if (exclude.IsMatch(fi.Name)) continue;

                        bool isDir = (fi.Attributes & FileAttributes.Directory) != 0;
                        string rel = Path.GetRelativePath(root, fi.FullName);

                        long size = 0;
                        if (!isDir) { try { size = ((FileInfo)fi).Length; } catch { } }

                        DateTime mod = DateTime.MinValue;
                        try { mod = fi.LastWriteTime; } catch { }

                        map[rel] = new Node { FullPath = fi.FullName, IsDir = isDir, Size = size, Modified = mod };

                        if (isDir && recurse) stack.Push(fi.FullName);
                        if (++count % 500 == 0) progress.Report($"Сканування: {root} — {count:N0} елементів…");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { stats.Skipped++; }   // недоступна папка: рахуємо, видалення буде вимкнено
            }

            return map;
        }

        // Сканування папки на сервері (окреме з'єднання, щоб не блокувати панелі)
        private static Dictionary<string, Node> ScanRemote(string rootVirtual, NameMasks exclude, bool recurse,
            CancellationToken ct, IProgress<string> progress, ScanStats stats)
        {
            var map = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
            if (!SftpPath.TryParse(rootVirtual, out var conn, out var remoteRoot)) return map;

            SftpClient client = null;
            try
            {
                client = SftpManager.CreateClient(conn);

                var stack = new Stack<(string Remote, string Rel)>();
                stack.Push((remoteRoot, ""));
                int count = 0;

                while (stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var (dir, rel) = stack.Pop();

                    try
                    {
                        foreach (var f in client.ListDirectory(dir))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (f.Name == "." || f.Name == "..") continue;
                            if (f.IsSymbolicLink) continue;          // посилання не обходимо
                            if (exclude.IsMatch(f.Name)) continue;

                            string childRel = rel.Length == 0 ? f.Name : rel + "\\" + f.Name;
                            string childRemote = SftpPath.Join(dir, f.Name);
                            bool isDir = f.IsDirectory;

                            map[childRel] = new Node
                            {
                                FullPath = SftpPath.Compose(conn, childRemote),
                                IsDir = isDir,
                                Size = isDir ? 0 : f.Length,
                                Modified = f.LastWriteTime
                            };

                            if (isDir && recurse) stack.Push((childRemote, childRel));
                            if (++count % 200 == 0) progress.Report($"Сканування: {rootVirtual} — {count:N0} елементів…");
                        }
                    }
                    // пропускаємо лише «немає доступу» / «папка зникла»; обрив зв'язку має зупинити порівняння,
                    // інакше неповний список призвів би до помилкових видалень
                    catch (SftpPermissionDeniedException) { stats.Skipped++; }
                    catch (SftpPathNotFoundException) { stats.Skipped++; }
                }
            }
            finally { SftpManager.Close(client); }

            return map;
        }

        // Сумарний розмір і кількість файлів для кожної папки
        private static Dictionary<string, (long Size, int Files)> Aggregate(Dictionary<string, Node> map)
        {
            var agg = new Dictionary<string, (long Size, int Files)>(StringComparer.OrdinalIgnoreCase);

            foreach (var kv in map)
            {
                if (kv.Value.IsDir) continue;

                int i = kv.Key.LastIndexOf('\\');
                while (i > 0)
                {
                    string parent = kv.Key.Substring(0, i);
                    agg.TryGetValue(parent, out var cur);
                    agg[parent] = (cur.Size + kv.Value.Size, cur.Files + 1);
                    i = parent.LastIndexOf('\\');
                }
            }
            return agg;
        }

        private static bool IsUnderCollapsed(string key, HashSet<string> collapsed)
        {
            if (collapsed.Count == 0) return false;

            int i = key.LastIndexOf('\\');
            while (i > 0)
            {
                string parent = key.Substring(0, i);
                if (collapsed.Contains(parent)) return true;
                i = parent.LastIndexOf('\\');
            }
            return false;
        }

        // Побайтове порівняння з раннім виходом
        private static bool FilesEqual(string a, string b, CancellationToken ct)
        {
            try
            {
                using var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
                using var fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

                var ba = new byte[1 << 20];
                var bb = new byte[1 << 20];

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int na = ReadBlock(fa, ba), nb = ReadBlock(fb, bb);
                    if (na != nb) return false;
                    if (na == 0) return true;
                    if (!ba.AsSpan(0, na).SequenceEqual(bb.AsSpan(0, nb))) return false;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { return false; }
        }

        private static int ReadBlock(Stream s, byte[] buf)
        {
            int total = 0;
            while (total < buf.Length)
            {
                int n = s.Read(buf, total, buf.Length - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        // ---------- дії ----------

        private static SyncAction[] AllowedFor(DiffState s) => s switch
        {
            DiffState.OnlyLeft => new[] { SyncAction.CopyLR, SyncAction.DeleteLeft, SyncAction.None },
            DiffState.OnlyRight => new[] { SyncAction.CopyRL, SyncAction.DeleteRight, SyncAction.None },
            DiffState.LeftNewer or DiffState.RightNewer or DiffState.Different
                => new[] { SyncAction.CopyLR, SyncAction.CopyRL, SyncAction.None },
            _ => new[] { SyncAction.None }
        };

        private static SyncAction DefaultAction(DiffState s, SyncMode mode)
        {
            switch (mode)
            {
                case SyncMode.UpdateLR:
                    return s switch
                    {
                        DiffState.OnlyLeft or DiffState.LeftNewer or DiffState.Different => SyncAction.CopyLR,
                        _ => SyncAction.None
                    };

                case SyncMode.MirrorLR:
                    return s switch
                    {
                        DiffState.OnlyLeft or DiffState.LeftNewer or DiffState.RightNewer or DiffState.Different => SyncAction.CopyLR,
                        DiffState.OnlyRight => SyncAction.DeleteRight,
                        _ => SyncAction.None
                    };

                case SyncMode.UpdateRL:
                    return s switch
                    {
                        DiffState.OnlyRight or DiffState.RightNewer or DiffState.Different => SyncAction.CopyRL,
                        _ => SyncAction.None
                    };

                case SyncMode.MirrorRL:
                    return s switch
                    {
                        DiffState.OnlyRight or DiffState.LeftNewer or DiffState.RightNewer or DiffState.Different => SyncAction.CopyRL,
                        DiffState.OnlyLeft => SyncAction.DeleteLeft,
                        _ => SyncAction.None
                    };

                default:   // двостороння: новіші перемагають, суперечності пропускаємо
                    return s switch
                    {
                        DiffState.OnlyLeft or DiffState.LeftNewer => SyncAction.CopyLR,
                        DiffState.OnlyRight or DiffState.RightNewer => SyncAction.CopyRL,
                        _ => SyncAction.None
                    };
            }
        }

        private void ResetActions()
        {
            if (scan == null) return;

            var mode = CurrentMode;
            foreach (var row in scan.Rows)
            {
                row.Action = DefaultAction(row.State, mode);

                if (scan.Skipped > 0 && (row.Action == SyncAction.DeleteLeft || row.Action == SyncAction.DeleteRight))
                    row.Action = SyncAction.None;
            }

            list.Invalidate();
            UpdateSummary();
        }

        private IEnumerable<Row> SelectedRows()
        {
            foreach (int i in list.SelectedIndices)
                if (i >= 0 && i < view.Count) yield return view[i];
        }

        private void SetAction(SyncAction a)
        {
            foreach (var row in SelectedRows())
                if (row.Allowed.Contains(a)) row.Action = a;

            list.Invalidate();
            UpdateSummary();
        }

        // Пробіл / подвійний клік: наступна допустима дія
        private void CycleAction()
        {
            foreach (var row in SelectedRows())
            {
                int i = Array.IndexOf(row.Allowed, row.Action);
                row.Action = row.Allowed[(i + 1) % row.Allowed.Length];
            }

            list.Invalidate();
            UpdateSummary();
        }

        private void OnListKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.KeyCode)
            {
                case Keys.Right: SetAction(SyncAction.CopyLR); break;
                case Keys.Left: SetAction(SyncAction.CopyRL); break;
                case Keys.Delete: SetAction(SyncAction.None); break;
                case Keys.Space: CycleAction(); break;
                default: return;
            }

            e.Handled = true;
            e.SuppressKeyPress = true;
        }

        // ---------- список ----------

        private void ApplyFilter()
        {
            view = scan == null
                ? new List<Row>()
                : scan.Rows.Where(r => chkSame.Checked || r.State != DiffState.Same).ToList();

            list.SelectedIndices.Clear();
            list.VirtualListSize = view.Count;
            list.Invalidate();
            UpdateSummary();
            SetBusy(running);
        }

        private static string StateText(DiffState s) => s switch
        {
            DiffState.Same => "однакові",
            DiffState.OnlyLeft => "лише ліворуч",
            DiffState.OnlyRight => "лише праворуч",
            DiffState.LeftNewer => "новіший ліворуч",
            DiffState.RightNewer => "новіший праворуч",
            DiffState.Different => "відрізняються",
            _ => "файл ↔ папка"
        };

        private static string ActionText(SyncAction a) => a switch
        {
            SyncAction.CopyLR => "→  копіювати",
            SyncAction.CopyRL => "←  копіювати",
            SyncAction.DeleteLeft => "✕  видалити ліворуч",
            SyncAction.DeleteRight => "видалити праворуч  ✕",
            _ => "—"
        };

        private static string Describe(Row row, Node n, bool left)
        {
            if (n == null) return "";
            if (row.IsDir) return $"{row.AggFiles:N0} файлів · {FileOperations.FormatSize(row.AggSize)}";
            return $"{FileOperations.FormatSize(n.Size)}  ·  {n.Modified:dd.MM.yyyy HH:mm}";
        }

        private void OnRetrieveItem(object sender, RetrieveVirtualItemEventArgs e)
        {
            if (e.ItemIndex < 0 || e.ItemIndex >= view.Count)
            {
                var empty = new ListViewItem("");
                for (int i = 0; i < 4; i++) empty.SubItems.Add("");
                e.Item = empty;
                return;
            }

            var row = view[e.ItemIndex];
            var fe = new FileEntry { Name = Path.GetFileName(row.Rel), IsDirectory = row.IsDir };

            var item = new ListViewItem(row.Rel, FileIcons.GetKey(fe)) { Tag = row };
            item.SubItems.Add(Describe(row, row.L, true));
            item.SubItems.Add(ActionText(row.Action));
            item.SubItems.Add(Describe(row, row.R, false));
            item.SubItems.Add(StateText(row.State));
            e.Item = item;
        }

        private void UpdateSummary()
        {
            if (scan == null) { lblSummary.Text = ""; return; }

            long lrBytes = 0, rlBytes = 0;
            int lr = 0, rl = 0, del = 0, same = 0, conflicts = 0;

            foreach (var row in scan.Rows)
            {
                if (row.State == DiffState.Same) same++;

                switch (row.Action)
                {
                    case SyncAction.CopyLR:
                        lr += row.IsDir ? row.AggFiles : 1;
                        lrBytes += row.IsDir ? row.AggSize : row.L?.Size ?? 0;
                        break;
                    case SyncAction.CopyRL:
                        rl += row.IsDir ? row.AggFiles : 1;
                        rlBytes += row.IsDir ? row.AggSize : row.R?.Size ?? 0;
                        break;
                    case SyncAction.DeleteLeft:
                    case SyncAction.DeleteRight:
                        del += row.IsDir ? Math.Max(1, row.AggFiles) : 1;
                        break;
                    default:
                        if (row.State != DiffState.Same) conflicts++;
                        break;
                }
            }

            lblSummary.Text =
                $"→ {lr:N0} ({FileOperations.FormatSize(lrBytes)})   ← {rl:N0} ({FileOperations.FormatSize(rlBytes)})   " +
                $"видалити: {del:N0}   пропущено: {conflicts:N0}   однакових: {same:N0}";

            btnSync.Enabled = !running && (lr + rl + del) > 0;
        }

        // ---------- виконання ----------

        private List<SyncStep> BuildSteps(List<Row> acts)
        {
            var steps = new List<SyncStep>();

            void AddCopy(Row row, bool toRight)
            {
                string dstRoot = toRight ? rRoot : lRoot;
                var srcMap = toRight ? scan.LMap : scan.RMap;
                var srcKeys = toRight ? scan.LKeys : scan.RKeys;

                if (!row.IsDir)
                {
                    var n = toRight ? row.L : row.R;
                    steps.Add(new SyncStep(SyncKind.Copy, n.FullPath, TargetPath(dstRoot, row.Rel), n.Size, n.Modified));
                    return;
                }

                steps.Add(new SyncStep(SyncKind.CreateDir, "", TargetPath(dstRoot, row.Rel), 0));

                // усі ключі з префіксом папки йдуть підряд у відсортованому списку
                string prefix = row.Rel + "\\";
                int i = srcKeys.BinarySearch(prefix, StringComparer.OrdinalIgnoreCase);
                if (i < 0) i = ~i;

                for (; i < srcKeys.Count && srcKeys[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase); i++)
                {
                    var node = srcMap[srcKeys[i]];
                    string target = TargetPath(dstRoot, srcKeys[i]);

                    if (node.IsDir) steps.Add(new SyncStep(SyncKind.CreateDir, "", target, 0));
                    else steps.Add(new SyncStep(SyncKind.Copy, node.FullPath, target, node.Size, node.Modified));
                }
            }

            foreach (var row in acts)
            {
                if (row.Action == SyncAction.CopyLR) AddCopy(row, true);
                else if (row.Action == SyncAction.CopyRL) AddCopy(row, false);
            }

            // видалення — після копіювання
            foreach (var row in acts)
            {
                if (row.Action == SyncAction.DeleteLeft)
                    steps.Add(new SyncStep(SyncKind.Delete, "", TargetPath(lRoot, row.Rel), 0));
                else if (row.Action == SyncAction.DeleteRight)
                    steps.Add(new SyncStep(SyncKind.Delete, "", TargetPath(rRoot, row.Rel), 0));
            }

            return steps;
        }

        private async void RunSync()
        {
            if (running || scan == null) return;

            var acts = scan.Rows.Where(r => r.Action != SyncAction.None).ToList();
            if (acts.Count == 0) return;

            bool hasDelete = acts.Any(r => r.Action is SyncAction.DeleteLeft or SyncAction.DeleteRight);
            string text = lblSummary.Text + (hasDelete
                ? $"\n\nУВАГА: файли й папки будуть видалені {(chkRecycle.Checked ? "(у кошик)" : "БЕЗПОВОРОТНО")}."
                : "");

            if (scan.Skipped > 0)
                text += $"\n\nУВАГА: під час сканування {scan.Skipped} папок було недоступно; видалення вимкнено, а частина файлів могла бути не показана.";
            if (acts.Any(r => r.Action is SyncAction.DeleteLeft or SyncAction.DeleteRight) &&
                (Vfs.IsSftp(lRoot) || Vfs.IsSftp(rRoot)))
                text += "\nНа сервері видалення безповоротне (кошика немає).";

            if (Dialogs.Show(this, text + "\n\nПродовжити?", "Синхронізація",
                    MessageBoxButtons.YesNo, hasDelete ? MessageBoxIcon.Warning : MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            running = true;
            SetBusy(true);
            lblInfo.Text = "Підготовка кроків…";

            OperationReport report;
            try
            {
                var steps = await Task.Run(() => BuildSteps(acts));
                bool recycle = chkRecycle.Checked;

                report = await OperationRunner.RunAsync(this, "Синхронізація", ops => ops.RunStepsAsync(steps, recycle));
            }
            catch (Exception ex)
            {
                report = new OperationReport();
                report.Failed++;
                report.Errors.Add(ex.Message);
            }
            finally
            {
                running = false;
                SetBusy(false);
            }

            string result = $"Виконано кроків: {report.Ok}" +
                            (report.Failed > 0 ? $", помилок: {report.Failed}" : "") +
                            (report.Cancelled ? " (скасовано)" : "");

            if (report.Failed > 0)
            {
                string details = string.Join("\n", report.Errors.Take(10).Select(x => "• " + x));
                Dialogs.Show(this, result + "\n\n" + details, "Звіт", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            lblInfo.Text = result;
            StartCompare();   // оновлюємо список: що лишилось несинхронізованим
        }
    }
}