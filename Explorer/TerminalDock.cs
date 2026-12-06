using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Renci.SshNet;

namespace Explorer
{
    // SSH-сесія з інтерактивною оболонкою
    internal sealed class SshTerminalSession : IDisposable
    {
        private readonly string connection;
        private readonly string startPath;
        private readonly object writeLock = new();
        private SshClient ssh;
        private ShellStream shell;
        private Thread reader;
        private volatile bool disposed;
        private int closedRaised;

        public bool Ended => closedRaised != 0;

        // Дані з сервера (викликається з фонового потоку)
        public event Action<byte[], int> DataReceived;
        public event Action<string> Closed;

        public SshTerminalSession(string connection, string startPath)
        {
            this.connection = connection;
            this.startPath = startPath;
        }

        private static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";

        public Task ConnectAsync(int cols, int rows, int widthPx, int heightPx)
        {
            return Task.Run(() =>
            {
                ssh = SftpManager.CreateSshClient(connection);

                shell = ssh.CreateShellStream("xterm-256color", (uint)cols, (uint)rows, (uint)widthPx, (uint)heightPx, 8192);
                shell.ErrorOccurred += (s, e) => RaiseClosed(e.Exception?.Message ?? "Помилка з'єднання.");

                reader = new Thread(ReadLoop) { IsBackground = true, Name = "ssh-terminal-" + connection };
                reader.Start();

                if (!string.IsNullOrEmpty(startPath) && startPath != "/")
                    Send("cd " + Q(startPath) + "\r");
            });
        }

        private void ReadLoop()
        {
            var buf = new byte[8192];

            try
            {
                while (!disposed)
                {
                    int n = shell.Read(buf, 0, buf.Length);

                    if (n > 0) DataReceived?.Invoke(buf, n);
                    else
                    {
                        if (ssh == null || !ssh.IsConnected) break;
                        Thread.Sleep(15);
                    }
                }
            }
            catch { /* потік закрито */ }

            RaiseClosed(disposed ? null : "З'єднання закрито.");
        }

        private void RaiseClosed(string reason)
        {
            if (Interlocked.Exchange(ref closedRaised, 1) != 0) return;
            if (reason != null) Closed?.Invoke(reason);
        }

        public void Send(string text)
        {
            if (shell == null || disposed || Ended) return;

            var data = Encoding.UTF8.GetBytes(text);
            lock (writeLock)
            {
                try
                {
                    shell.Write(data, 0, data.Length);
                    shell.Flush();
                }
                catch { /* з'єднання втрачено — повідомить читач */ }
            }
        }

        public void Resize(int cols, int rows, int widthPx, int heightPx)
        {
            if (shell == null || disposed || Ended) return;

            try
            {
                const System.Reflection.BindingFlags flags =
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Public;

                object channel = typeof(ShellStream).GetProperty("Channel", flags)?.GetValue(shell)
                              ?? typeof(ShellStream).GetField("_channel", flags)?.GetValue(shell);

                var method = channel?.GetType().GetMethod("SendWindowChangeRequest", flags);
                method?.Invoke(channel, new object[] { (uint)cols, (uint)rows, (uint)widthPx, (uint)heightPx });
            }
            catch { }
        }

        public void Dispose()
        {
            disposed = true;
            try { shell?.Dispose(); } catch { }
            SftpManager.Close(ssh);
        }
    }

    // Шапка панелі терміналу
    internal sealed class TerminalHeader : Control
    {
        private int hover = -1;
        private Font iconFont;
        private Font titleFont;

        public event Action NewClicked;
        public event Action HideClicked;

        public TerminalHeader()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            Height = LogicalToDeviceUnits(30);
        }

        private Rectangle Btn(int i)
        {
            int s = LogicalToDeviceUnits(24), gap = LogicalToDeviceUnits(4);
            int x = Width - LogicalToDeviceUnits(8) - (2 - i) * s - (1 - i) * gap;
            return new Rectangle(x, (Height - s) / 2, s, s);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Header);

            using (var line = new Pen(p.Border)) g.DrawLine(line, 0, 0, Width, 0);

            titleFont ??= new Font("Segoe UI", 8.5F, FontStyle.Bold);
            TextRenderer.DrawText(g, "ТЕРМІНАЛ  ·  Ctrl+` — показати/сховати", titleFont,
                new Rectangle(LogicalToDeviceUnits(14), 0, Width / 2, Height), p.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            string fn = ToolbarIcons.GetFontName();
            iconFont ??= new Font(fn ?? "Segoe UI Symbol", 10F, FontStyle.Regular, GraphicsUnit.Point);
            string[] glyph = { "\uE710", "\uE70D" };
            string[] fallback = { "+", "▾" };

            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < 2; i++)
            {
                var r = Btn(i);
                if (i == hover)
                {
                    using var hb = new SolidBrush(p.Hover);
                    g.FillRectangle(hb, r);
                }

                TextRenderer.DrawText(g, fn != null ? glyph[i] : fallback[i], iconFont, r,
                    i == hover ? p.Text : p.TextMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            g.SmoothingMode = old;
        }

        private int Hit(Point pt)
        {
            for (int i = 0; i < 2; i++) if (Btn(i).Contains(pt)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = Hit(e.Location);
            if (h == hover) return;
            hover = h;
            Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != -1) { hover = -1; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int h = Hit(e.Location);
            if (h == 0) NewClicked?.Invoke();
            else if (h == 1) HideClicked?.Invoke();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { iconFont?.Dispose(); titleFont?.Dispose(); }
            base.Dispose(disposing);
        }
    }

    // Рукоятка для зміни висоти панелі (за верхній край)
    internal sealed class HeightGrip : Control
    {
        private readonly Control target;
        private bool hover, dragging;
        private int startY, startH;

        public Func<int> MaxHeightProvider { get; set; }

        public HeightGrip(Control target)
        {
            this.target = target;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);

            Height = LogicalToDeviceUnits(5);
            Dock = DockStyle.Top;
            Cursor = Cursors.SizeNS;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            bool active = hover || dragging;
            e.Graphics.Clear(active ? Color.FromArgb(60, p.Accent) : p.Surface);

            using var line = new SolidBrush(active ? p.Accent : p.Border);
            e.Graphics.FillRectangle(line, 0, 0, Width, active ? 2 : 1);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            dragging = true;
            startY = MousePosition.Y;
            startH = target.Height;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging) return;

            int min = LogicalToDeviceUnits(140);
            int max = Math.Max(min, MaxHeightProvider?.Invoke() ?? 800);
            target.Height = Math.Clamp(startH + (startY - MousePosition.Y), min, max);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            dragging = false;
            Invalidate();
        }
    }

    // Панель терміналу: вкладки сесій, шапка, рукоятка зміни висоти
    internal sealed class TerminalDock : Panel
    {
        private sealed class Entry
        {
            public string Connection = "";
            public string StartPath = "";
            public TerminalView View;
            public SshTerminalSession Session;
            public bool Ended;
        }

        private readonly ThemedTabControl tabs = new() { Dock = DockStyle.Fill };
        private readonly TerminalHeader header = new() { Dock = DockStyle.Top };
        private readonly HeightGrip grip;

        // Фокус потрібно повернути до файлових панелей
        public event Action FocusLeft;

        public bool HasSessions => tabs.TabCount > 0;
        public bool HasLiveSessions => Entries().Any(e => !e.Ended);

        private IEnumerable<Entry> Entries() => tabs.TabPages.Cast<TabPage>().Select(p => p.Tag as Entry).Where(e => e != null);

        public TerminalDock(Func<int> maxHeight)
        {
            Dock = DockStyle.Bottom;
            Height = LogicalToDeviceUnits(300);
            Visible = false;

            grip = new HeightGrip(this) { MaxHeightProvider = maxHeight };

            tabs.IsActivePanel = () => true;
            tabs.CloseRequested += idx => CloseTab(idx);
            tabs.SelectedIndexChanged += (s, e) => FocusActive();

            header.NewClicked += () =>
            {
                var cur = Current;
                if (cur != null) Open(cur.Connection, cur.StartPath);
            };
            header.HideClicked += HidePanel;

            Controls.Add(tabs);
            Controls.Add(header);
            Controls.Add(grip);
        }

        private Entry Current => tabs.SelectedTab?.Tag as Entry;

        public void ShowPanel()
        {
            if (!HasSessions) return;
            Visible = true;
            FocusActive();
        }

        public void HidePanel()
        {
            Visible = false;
            FocusLeft?.Invoke();
        }

        public void Toggle()
        {
            if (!HasSessions) return;

            if (Visible) HidePanel();
            else ShowPanel();
        }

        public void FocusActive() => Current?.View.Focus();

        // ---------- сесії ----------

        public void Open(string connection, string startPath)
        {
            var en = new Entry { Connection = connection, StartPath = startPath };

            var view = new TerminalView { Dock = DockStyle.Fill };
            var session = new SshTerminalSession(connection, startPath);
            en.View = view;
            en.Session = session;

            var page = new TabPage(connection) { Tag = en };
            page.UseVisualStyleBackColor = false;
            page.BackColor = AppTheme.Current.Content;
            page.Controls.Add(view);

            view.SendText = session.Send;
            view.TerminalResized += (c, r, w, h) => session.Resize(c, r, w, h);
            view.CloseRequested += () => CloseEntry(en);
            view.ToggleRequested += Toggle;
            view.TitleChanged += () =>
            {
                string t = view.Title.Length > 26 ? view.Title.Substring(0, 26) + "…" : view.Title;
                page.Text = t.Length > 0 ? $"{connection}: {t}" : connection;
                tabs.Invalidate();
            };

            session.DataReceived += (b, n) => view.Feed(b, n);
            session.Closed += reason =>
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new Action(() => MarkEnded(en, reason)));
            };

            tabs.TabPages.Add(page);
            tabs.SelectedTab = page;
            Visible = true;

            // подключаемся, когда элемент уже получил размеры
            BeginInvoke(new Action(() => StartSession(en)));
            view.Focus();
        }

        private async void StartSession(Entry en)
        {
            var v = en.View;
            v.Local($"\x1b[90mПідключення до «{en.Connection}»…\x1b[0m\r\n");

            try
            {
                var (cols, rows, w, h) = v.GridSize;
                await en.Session.ConnectAsync(cols, rows, w, h);
            }
            catch (OperationCanceledException) { MarkEnded(en, "Скасовано."); }
            catch (Exception ex) { MarkEnded(en, "Не вдалося підключитися: " + ex.Message); }
        }

        private void MarkEnded(Entry en, string reason)
        {
            if (en.Ended) return;
            en.Ended = true;
            en.View.SessionEnded = true;
            en.View.Local($"\r\n\x1b[33m[{reason} Натисніть Enter, щоб закрити вкладку.]\x1b[0m\r\n");
        }

        private void CloseTab(int index)
        {
            if (index < 0 || index >= tabs.TabCount) return;
            CloseEntry(tabs.TabPages[index].Tag as Entry);
        }

        private void CloseEntry(Entry en)
        {
            if (en == null) return;

            var page = tabs.TabPages.Cast<TabPage>().FirstOrDefault(p => p.Tag == en);
            if (page == null) return;

            tabs.TabPages.Remove(page);
            en.Session.Dispose();
            page.Dispose();

            if (tabs.TabCount == 0) HidePanel();
            else FocusActive();
        }

        public void CloseAll()
        {
            foreach (var en in Entries().ToList())
            {
                try { en.Session.Dispose(); } catch { }
            }
        }
    }
}