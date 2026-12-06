using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Explorer
{
    // Пошук файлів за маскою імені та (необов'язково) текстом усередині файлів
    internal sealed class SearchForm : Form
    {
        private sealed class Hit
        {
            public string Path = "";
            public long Size;
            public DateTime Modified;
            public bool IsDir;
            public string Preview;
        }

        // Маски: "*.cs;*.txt". Без * і ? — частина імені («містить»)
        private sealed class MaskMatcher
        {
            private readonly System.Collections.Generic.List<Regex> rx = new();

            public MaskMatcher(string input)
            {
                foreach (var m in UiHelpers.ParseMasks(string.IsNullOrWhiteSpace(input) ? "*" : input))
                {
                    if (m.Length == 0) continue;

                    string mask = m == "*.*" ? "*" : m;
                    if (mask.IndexOfAny(new[] { '*', '?' }) < 0) mask = "*" + mask + "*";

                    string pattern = "^" + Regex.Escape(mask).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                    rx.Add(new Regex(pattern,
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled));
                }

                if (rx.Count == 0) rx.Add(new Regex(".*", RegexOptions.Compiled));
            }

            public bool IsMatch(string name)
            {
                foreach (var r in rx)
                    if (r.IsMatch(name)) return true;
                return false;
            }
        }

        private readonly Action<string> goTo;

        private readonly TextBox whereBox = new();
        private readonly TextBox maskBox = new() { Text = "*" };
        private readonly TextBox textBox = new();
        private readonly CheckBox chkSub = new() { Checked = true, Text = "Шукати в підпапках", AutoSize = true };
        private readonly CheckBox chkCase = new() { Text = "Враховувати регістр тексту", AutoSize = true };
        private readonly NumericUpDown numMax = new() { Minimum = 1, Maximum = 100000, Value = 200 };
        private readonly Button btnFind = new() { Text = "Знайти" };
        private readonly Button btnStop = new() { Text = "Зупинити", Enabled = false };
        private readonly Button btnBrowse = new() { Text = "Огляд…" };
        private readonly Button btnGo = new() { Text = "Перейти (Enter)" };
        private readonly Button btnView = new() { Text = "Перегляд (F3)" };
        private readonly ListView list = new();
        private readonly StatusStrip status = new();
        private readonly ToolStripStatusLabel info = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly System.Windows.Forms.Timer drain = new() { Interval = 200 };
        private readonly ConcurrentQueue<Hit> queue = new();

        private CancellationTokenSource cts;
        private volatile string currentDir = "";
        private long scanned;
        private int found;
        private bool running;

        public SearchForm(string startDir, Action<string> goToCallback)
        {
            goTo = goToCallback;

            Text = "Пошук файлів — AUREON FM";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(940, 620);
            MinimumSize = new Size(760, 420);
            KeyPreview = true;

            BuildUi(startDir);
            ThemeManager.Apply(this);
            AppTheme.Changed += OnThemeChanged;

            drain.Tick += (s, e) => Drain();
            info.Text = "Задайте умови й натисніть «Знайти».";
        }

        // ---------- інтерфейс ----------

        private static Label MakeLabel(string text, int x, int y) =>
            new Label { Text = text, Left = x, Top = y, AutoSize = true };

        private static void Place(Control c, int x, int y, int w, int h, AnchorStyles anchor = AnchorStyles.Top | AnchorStyles.Left)
        {
            c.SetBounds(x, y, w, h);
            c.Anchor = anchor;
        }

        private void BuildUi(string startDir)
        {
            var top = new Panel { Dock = DockStyle.Top, Height = 144 };

            top.Controls.Add(MakeLabel("Де шукати:", 12, 16));
            whereBox.Text = startDir;
            Place(whereBox, 106, 12, 714, 24, AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right);
            Place(btnBrowse, 832, 11, 96, 26, AnchorStyles.Top | AnchorStyles.Right);

            top.Controls.Add(MakeLabel("Маска імені:", 12, 50));
            maskBox.PlaceholderText = "напр. *.cs;*.txt або частина імені";
            Place(maskBox, 106, 46, 300, 24);

            top.Controls.Add(MakeLabel("Текст у файлі:", 426, 50));
            textBox.PlaceholderText = "(необов'язково)";
            Place(textBox, 530, 46, 398, 24, AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right);

            Place(chkSub, 12, 82, 170, 22);
            Place(chkCase, 190, 82, 220, 22);
            top.Controls.Add(MakeLabel("Макс. розмір файлу для пошуку тексту, МБ:", 426, 84));
            Place(numMax, 706, 80, 80, 24);

            Place(btnFind, 12, 108, 100, 28);
            Place(btnStop, 118, 108, 100, 28);
            Place(btnGo, 650, 108, 140, 28, AnchorStyles.Top | AnchorStyles.Right);
            Place(btnView, 798, 108, 130, 28, AnchorStyles.Top | AnchorStyles.Right);

            top.Controls.AddRange(new Control[]
            {
                whereBox, btnBrowse, maskBox, textBox, chkSub, chkCase, numMax, btnFind, btnStop, btnGo, btnView
            });

            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.MultiSelect = false;
            list.HideSelection = false;
            list.BorderStyle = BorderStyle.None;
            list.Font = new Font("Segoe UI", 9.5F);
            list.SmallImageList = FileIcons.Images;
            list.Columns.Add("Ім'я", 240);
            list.Columns.Add("Папка", 320);
            list.Columns.Add("Розмір", 80, HorizontalAlignment.Right);
            list.Columns.Add("Змінено", 130);
            list.Columns.Add("Збіг у файлі", 300);
            UiHelpers.EnableDoubleBuffer(list);
            ThemedViews.Attach(list);

            list.DoubleClick += (s, e) => GoToSelected();
            list.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { GoToSelected(); e.SuppressKeyPress = true; }
            };

            btnFind.Click += (s, e) => StartSearch();
            btnStop.Click += (s, e) => cts?.Cancel();
            btnGo.Click += (s, e) => GoToSelected();
            btnView.Click += (s, e) => ViewSelected();
            btnBrowse.Click += (s, e) => Browse();

            foreach (var tb in new[] { whereBox, maskBox, textBox })
                tb.KeyDown += (s, e) =>
                {
                    if (e.KeyCode == Keys.Enter) { StartSearch(); e.SuppressKeyPress = true; }
                };

            status.SizingGrip = false;
            status.Items.Add(info);

            // останній доданий стає найзовнішнім
            Controls.Add(list);
            Controls.Add(status);
            Controls.Add(top);
        }

        private void OnThemeChanged()
        {
            ThemeManager.Apply(this);
            list.Invalidate();
        }

        private void Browse()
        {
            if (Vfs.IsSftp(whereBox.Text))
            {
                info.Text = "Для сервера впишіть шлях вручну: sftp://підключення/папка " +
                            "(або відкрийте панель на сервері й натисніть Alt+F7).";
                return;
            }

            string dir = PickerDialogs.PickFolder(this, "Де шукати", whereBox.Text);
            if (dir != null) whereBox.Text = dir;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            switch (e.KeyData)
            {
                case Keys.Escape:
                    if (running) cts?.Cancel(); else Close();
                    break;
                case Keys.F3:
                    ViewSelected();
                    break;
                default:
                    return;
            }

            e.Handled = true;
            e.SuppressKeyPress = true;
        }

        // ---------- дії над результатом ----------

        private Hit SelectedHit() =>
            list.SelectedItems.Count > 0 ? list.SelectedItems[0].Tag as Hit : null;

        private void GoToSelected()
        {
            var h = SelectedHit();
            if (h != null) goTo?.Invoke(h.Path);
        }

        private async void ViewSelected()
        {
            var h = SelectedHit();
            if (h == null || h.IsDir) return;

            try
            {
                string local = h.Path;

                if (Vfs.IsSftp(h.Path))
                {
                    info.Text = "Завантаження файлу…";
                    local = await Task.Run(() => Vfs.ExtractToTemp(h.Path));

                    if (local == null)
                    {
                        info.Text = "Не вдалося завантажити файл (завеликий або недоступний).";
                        return;
                    }
                    info.Text = "";
                }

                new ViewerForm(local).Show(this);
            }
            catch (Exception ex) { info.Text = ex.Message; }
        }

        // ---------- пошук ----------

        private void StartSearch()
        {
            if (running) return;

            string root = whereBox.Text.Trim();
            bool remote = Vfs.IsSftp(root);

            if (remote) root = SftpPath.Normalize(root);
            else if (!Directory.Exists(root))
            {
                info.Text = "Папка для пошуку не існує.";
                return;
            }

            var matcher = new MaskMatcher(maskBox.Text);
            string maskInput = maskBox.Text;
            string query = textBox.Text;
            bool recurse = chkSub.Checked;
            bool matchCase = chkCase.Checked;
            long maxBytes = (long)numMax.Value * 1024 * 1024;

            list.Items.Clear();
            while (queue.TryDequeue(out _)) { }
            found = 0;
            Interlocked.Exchange(ref scanned, 0);
            currentDir = root;

            cts = new CancellationTokenSource();
            var token = cts.Token;

            running = true;
            btnFind.Enabled = false;
            btnStop.Enabled = true;
            drain.Start();

            var task = Task.Run(() =>
            {
                if (remote) ScanRemote(root, matcher, maskInput, query, recurse, matchCase, maxBytes, token);
                else Scan(root, matcher, query, recurse, matchCase, maxBytes, token);
            }, token);

            task.ContinueWith(t =>
            {
                try
                {
                    if (!IsDisposed && IsHandleCreated)
                        BeginInvoke(new Action(() => Finish(t)));
                }
                catch { }
            }, TaskScheduler.Default);
        }

        // Пошук на сервері (фоновий потік)
        private void ScanRemote(string root, MaskMatcher matcher, string maskInput, string query,
            bool recurse, bool matchCase, long maxBytes, CancellationToken ct)
        {
            var masks = RemoteSearch.NormalizeMasks(maskInput);

            string method = RemoteSearch.Run(root, masks, matcher.IsMatch, query, recurse, matchCase, maxBytes,
                hit => queue.Enqueue(new Hit
                {
                    Path = hit.Virtual,
                    IsDir = hit.IsDir,
                    Size = hit.Size,
                    Modified = hit.Modified,
                    Preview = hit.Preview
                }),
                status => currentDir = status,
                n => Interlocked.Add(ref scanned, n),
                ct);

            currentDir = method;
        }


        private void Finish(Task t)
        {
            running = false;
            drain.Stop();
            Drain();

            btnFind.Enabled = true;
            btnStop.Enabled = false;

            bool canceled = t.IsCanceled || (t.IsFaulted && t.Exception?.InnerException is OperationCanceledException);
            string state = canceled ? "Зупинено" : t.IsFaulted ? "Помилка: " + t.Exception?.InnerException?.Message : "Готово";

            info.Text = $"{state}. Знайдено: {found} · перевірено файлів: {Interlocked.Read(ref scanned):N0}";
        }

        // Виконується у фоновому потоці
        private void Scan(string root, MaskMatcher matcher, string query, bool recurse,
                          bool matchCase, long maxBytes, CancellationToken ct)
        {
            bool hasText = !string.IsNullOrEmpty(query);
            var stack = new System.Collections.Generic.Stack<string>();
            stack.Push(root);

            var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false };

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();

                string dir = stack.Pop();
                currentDir = dir;

                try
                {
                    var di = new DirectoryInfo(dir);

                    if (recurse)
                    {
                        foreach (var d in di.EnumerateDirectories("*", opts))
                        {
                            ct.ThrowIfCancellationRequested();
                            if ((d.Attributes & FileAttributes.ReparsePoint) != 0) continue;   // не заходимо в посилання

                            stack.Push(d.FullName);

                            if (!hasText && matcher.IsMatch(d.Name))
                                queue.Enqueue(new Hit { Path = d.FullName, IsDir = true, Modified = SafeTime(() => d.LastWriteTime) });
                        }
                    }

                    foreach (var f in di.EnumerateFiles("*", opts))
                    {
                        ct.ThrowIfCancellationRequested();
                        Interlocked.Increment(ref scanned);

                        if (!matcher.IsMatch(f.Name)) continue;

                        string preview = null;
                        if (hasText)
                        {
                            long len = SafeLen(() => f.Length);
                            if (len == 0 || len > maxBytes) continue;
                            if (!ContentMatch(f.FullName, query, matchCase, ct, out preview)) continue;
                        }

                        queue.Enqueue(new Hit
                        {
                            Path = f.FullName,
                            Size = SafeLen(() => f.Length),
                            Modified = SafeTime(() => f.LastWriteTime),
                            Preview = preview
                        });
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* недоступна папка — пропускаємо */ }
            }
        }

        private static DateTime SafeTime(Func<DateTime> f) { try { return f(); } catch { return DateTime.MinValue; } }
        private static long SafeLen(Func<long> f) { try { return f(); } catch { return 0; } }

        // Потокове читання з автовизначенням кодування; двійкові файли пропускаються
        private static bool ContentMatch(string path, string q, bool matchCase, CancellationToken ct, out string preview)
        {
            preview = null;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

                var head = new byte[65536];
                int hn = fs.Read(head, 0, head.Length);
                if (hn == 0) return false;

                int ei = ViewerEncodings.Detect(head, hn);
                bool utf16 = ei == 1 || ei == 2;
                if (!utf16 && Array.IndexOf(head, (byte)0, 0, hn) >= 0) return false;   // двійковий файл

                var enc = ViewerEncodings.All[ei].Create();
                var decoder = enc.GetDecoder();
                var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

                fs.Position = ViewerEncodings.BomLength(ei, head, hn);

                var buf = new byte[1 << 20];
                var chars = new char[enc.GetMaxCharCount(buf.Length)];
                string tail = "";
                int n;

                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();

                    int c = decoder.GetChars(buf, 0, n, chars, 0, false);
                    string s = tail + new string(chars, 0, c);

                    int idx = s.IndexOf(q, cmp);
                    if (idx >= 0)
                    {
                        preview = LineAround(s, idx);
                        return true;
                    }

                    // зберігаємо хвіст, щоб не пропустити збіг на межі блоків
                    int keep = Math.Min(s.Length, Math.Max(0, q.Length - 1));
                    tail = s.Substring(s.Length - keep);
                }
                return false;
            }
            catch (OperationCanceledException) { throw; }
            catch { return false; }
        }

        private static string LineAround(string s, int idx)
        {
            int ls = s.LastIndexOf('\n', idx);
            ls = ls < 0 ? 0 : ls + 1;
            int le = s.IndexOf('\n', idx);
            if (le < 0) le = s.Length;

            return s.Substring(ls, Math.Min(le - ls, 240)).Trim('\r', '\t', ' ');
        }

        // ---------- результати ----------

        private void Drain()
        {
            if (!queue.IsEmpty)
            {
                list.BeginUpdate();
                try
                {
                    int n = 0;
                    while (n < 1000 && queue.TryDequeue(out var h))
                    {
                        list.Items.Add(MakeItem(h));
                        found++;
                        n++;
                    }
                }
                finally { list.EndUpdate(); }
            }

            if (running)
                info.Text = $"Пошук… знайдено: {found} · перевірено файлів: {Interlocked.Read(ref scanned):N0} · {currentDir}";
        }

        private static ListViewItem MakeItem(Hit h)
        {
            bool remote = Vfs.IsSftp(h.Path);
            string name = remote ? Vfs.LastName(h.Path) : Path.GetFileName(h.Path.TrimEnd('\\', '/'));
            string dir = remote
                ? Vfs.Parent(h.Path) ?? ""
                : Path.GetDirectoryName(h.Path.TrimEnd('\\', '/')) ?? "";

            var fe = new FileEntry { Name = name, FullPath = h.Path, IsDirectory = h.IsDir };

            var item = new ListViewItem(name, FileIcons.GetKey(fe)) { Tag = h };
            item.SubItems.Add(dir);
            item.SubItems.Add(h.IsDir ? "<DIR>" : FileOperations.FormatSize(h.Size));
            item.SubItems.Add(h.Modified == DateTime.MinValue ? "" : h.Modified.ToString("dd.MM.yyyy HH:mm"));
            item.SubItems.Add(h.Preview ?? "");
            return item;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            cts?.Cancel();
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            AppTheme.Changed -= OnThemeChanged;
            drain.Stop();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                drain.Dispose();
                cts?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}