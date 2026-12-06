using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Explorer
{
    // Запускає операцію: коротку виконує непомітно, довшу (> 0,3 с) показує у вікні прогресу
    internal static class OperationRunner
    {
        public static async Task<OperationReport> RunAsync(Form owner, string title,
            Func<FileOperations, Task<OperationReport>> work)
        {
            var cts = new CancellationTokenSource();
            var dlg = new OperationProgressForm(title, cts);
            var ui = SynchronizationContext.Current;

            var progress = new Progress<OperationProgress>(dlg.OnProgress);   // створено в UI-потоці
            var ops = new FileOperations(progress, cts.Token, info => AskConflict(owner, dlg, info));
            dlg.Bind(ops);

            Task<OperationReport> task = work(ops);

            // коротка операція — без вікна (якщо вже відкрито діалог конфлікту — чекаємо його завершення)
            var first = await Task.WhenAny(task, Task.Delay(300));
            if (first != task)
            {
                _ = task.ContinueWith(t => ui?.Post(state => dlg.RequestClose(), null), TaskScheduler.Default);
                if (!dlg.SuppressShow && !dlg.IsCloseRequested)
                    dlg.ShowDialog(owner);   // повертається, коли операція завершилась (або вікно закрито)
            }

            OperationReport report;
            try { report = await task; }
            catch (Exception ex)
            {
                report = new OperationReport();
                report.Failed++;
                report.Errors.Add(ex.Message);
            }

            dlg.Dispose();
            cts.Dispose();
            return report;
        }

        // Викликається з фонового потоку: питання про конфлікт імен
        private static ConflictDecision AskConflict(Form owner, OperationProgressForm dlg, ConflictInfo info)
        {
            ConflictDecision decision = null;
            owner.Invoke(new Action(() =>
            {
                dlg.SuppressShow = true;
                bool wasVisible = dlg.Visible;
                if (wasVisible) dlg.Hide();
                try
                {
                    decision = ConflictDialog.Ask(owner, info);
                }
                finally
                {
                    dlg.SuppressShow = false;
                    if (wasVisible && !dlg.IsCloseRequested && !dlg.IsDisposed)
                        dlg.Show(owner);
                }
            }));
            return decision;
        }
    }

    // Вікно прогресу, схоже на системне: графік швидкості, залишок часу та елементів, пауза
    internal sealed class OperationProgressForm : Form
    {
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int v, int size);

        private const int TitleH = 40;

        private readonly string title;
        private readonly CancellationTokenSource cts;
        private readonly SpeedGraph graph = new();
        private readonly Button btnPause = new() { Text = "Пауза" };
        private readonly Button btnCancel = new() { Text = "Скасувати" };
        private readonly System.Windows.Forms.Timer tick = new() { Interval = 500 };
        private readonly Stopwatch clock = Stopwatch.StartNew();

        private FileOperations ops;
        private OperationProgress last = new();
        private long prevDone;
        private long prevMs;
        private double speed;            // згладжена швидкість, байт/с
        private bool closeRequested;
        private bool canceling;
        internal bool SuppressShow;
        internal bool IsCloseRequested => closeRequested;

        public OperationProgressForm(string title, CancellationTokenSource cts)
        {
            this.title = title;
            this.cts = cts;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            KeyPreview = true;
            DoubleBuffered = true;
            Font = new Font("Segoe UI", 9.5F);
            ClientSize = new Size(LogicalToDeviceUnits(560), LogicalToDeviceUnits(340));

            int pad = LogicalToDeviceUnits(22);
            graph.SetBounds(pad, LogicalToDeviceUnits(112), ClientSize.Width - pad * 2, LogicalToDeviceUnits(100));
            Controls.Add(graph);

            int bw = LogicalToDeviceUnits(110), bh = LogicalToDeviceUnits(32);
            int by = ClientSize.Height - LogicalToDeviceUnits(52);
            btnCancel.SetBounds(ClientSize.Width - pad - bw, by, bw, bh);
            btnPause.SetBounds(ClientSize.Width - pad - bw * 2 - LogicalToDeviceUnits(8), by, bw, bh);
            Controls.Add(btnCancel);
            Controls.Add(btnPause);
            CancelButton = btnCancel;

            btnPause.Click += (s, e) => TogglePause();
            btnCancel.Click += (s, e) => RequestCancel();
            tick.Tick += (s, e) => Sample();

            ThemeManager.Apply(this);
            BackColor = Palette.Mix(AppTheme.Current.Border, AppTheme.Current.Accent, AppTheme.Current.IsDark ? 0.45 : 0.25);
        }

        public void Bind(FileOperations operations) => ops = operations;

        // ---------- стан ----------

        public void OnProgress(OperationProgress p)
        {
            if (IsDisposed) return;

            last = p;
            graph.Progress = p.Total > 0 ? (double)p.Done / p.Total : 0;
            graph.ShowSpeed = p.ByBytes;
            Invalidate();
        }

        public void RequestClose()
        {
            closeRequested = true;
            if (IsHandleCreated && !IsDisposed) Close();
        }

        private void TogglePause()
        {
            if (ops == null) return;

            if (ops.IsPaused)
            {
                ops.Resume();
                btnPause.Text = "Пауза";
            }
            else
            {
                ops.Pause();
                btnPause.Text = "Продовжити";
            }
            Invalidate();
        }

        private void RequestCancel()
        {
            if (canceling) return;
            canceling = true;

            btnCancel.Enabled = false;
            btnPause.Enabled = false;
            cts.Cancel();
            Invalidate();
        }

        // Раз на півсекунди: швидкість для графіка й оцінка залишку часу
        private void Sample()
        {
            long now = clock.ElapsedMilliseconds;
            double dt = Math.Max(0.001, (now - prevMs) / 1000.0);

            double v = last.ByBytes && ops != null && !ops.IsPaused ? Math.Max(0, (last.Done - prevDone) / dt) : 0;
            prevDone = last.Done;
            prevMs = now;

            if (ops != null && ops.IsPaused) speed = 0;
            else speed = speed <= 0 ? v : speed * 0.7 + v * 0.3;

            graph.AddSample(v);
            Invalidate();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            prevMs = clock.ElapsedMilliseconds;
            prevDone = last.Done;
            tick.Start();

            if (closeRequested) Close();
        }

        // Alt+F4 під час роботи = скасування операції
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!closeRequested)
            {
                e.Cancel = true;
                RequestCancel();
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) tick.Dispose();
            base.Dispose(disposing);
        }

        // ---------- вигляд вікна ----------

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
            if (e.Button == MouseButtons.Left && e.Y < LogicalToDeviceUnits(TitleH))
            {
                ReleaseCapture();
                SendMessage(Handle, 0x00A1, (IntPtr)2, IntPtr.Zero);   // перетягування за заголовок
            }
        }

        private static string FormatEta(double seconds)
        {
            if (seconds < 1) return "менше секунди";

            var t = TimeSpan.FromSeconds(seconds);
            if (t.TotalHours >= 1) return $"≈ {(int)t.TotalHours} год {t.Minutes} хв";
            if (t.TotalMinutes >= 1) return $"≈ {t.Minutes} хв {t.Seconds} с";
            return $"≈ {t.Seconds} с";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Window);

            int titleH = LogicalToDeviceUnits(TitleH);
            int pad = LogicalToDeviceUnits(22);

            // ----- заголовок -----
            using (var tb = new SolidBrush(p.Menu))
                g.FillRectangle(tb, 1, 1, Width - 2, titleH - 1);
            using (var line = new Pen(p.Border))
                g.DrawLine(line, 1, titleH, Width - 2, titleH);

            int pct = last.Total > 0 ? (int)Math.Min(100, last.Done * 100 / last.Total) : 0;
            string caption = canceling ? "Скасування…"
                : ops != null && ops.IsPaused ? $"{title} · пауза · {pct}%"
                : $"{title} · {pct}%";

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
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            // ----- звідки / куди -----
            var pathFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                            TextFormatFlags.PathEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            int labelW = LogicalToDeviceUnits(36);
            int row1 = LogicalToDeviceUnits(52), row2 = LogicalToDeviceUnits(76), rh = LogicalToDeviceUnits(22);
            int valueW = Width - pad * 2 - labelW;

            TextRenderer.DrawText(g, "З:", Font, new Rectangle(pad, row1, labelW, rh), p.TextMuted, pathFlags);
            TextRenderer.DrawText(g, last.From, Font, new Rectangle(pad + labelW, row1, valueW, rh), p.Text, pathFlags);

            if (!string.IsNullOrEmpty(last.To))
            {
                TextRenderer.DrawText(g, "До:", Font, new Rectangle(pad, row2, labelW, rh), p.TextMuted, pathFlags);
                TextRenderer.DrawText(g, last.To, Font, new Rectangle(pad + labelW, row2, valueW, rh), p.Text, pathFlags);
            }

            // ----- подробиці -----
            int y = LogicalToDeviceUnits(222);
            int step = LogicalToDeviceUnits(22);
            int vx = pad + LogicalToDeviceUnits(150);
            int vw = Width - vx - pad;

            void Line(string label, string value)
            {
                TextRenderer.DrawText(g, label, Font, new Rectangle(pad, y, LogicalToDeviceUnits(150), rh), p.TextMuted, pathFlags);
                TextRenderer.DrawText(g, value, Font, new Rectangle(vx, y, vw, rh), p.Text, pathFlags);
                y += step;
            }

            Line("Ім'я:", last.Current);

            bool paused = ops != null && ops.IsPaused;
            if (last.ByBytes)
            {
                string eta = paused ? "пауза"
                    : speed > 1 && last.Total > last.Done ? FormatEta((last.Total - last.Done) / speed)
                    : "обчислення…";
                Line("Залишилось часу:", eta);
            }

            int remaining = Math.Max(0, last.ItemsTotal - last.ItemsDone);
            Line("Залишилось елементів:", last.ByBytes
                ? $"{remaining:N0} ({FileOperations.FormatSize(Math.Max(0, last.Total - last.Done))})"
                : remaining.ToString("N0"));

            if (last.ByBytes)
                Line("Швидкість:", paused ? "—" : $"{FileOperations.FormatSize((long)speed)}/с");

            // ----- рамка -----
            using var border = new Pen(Palette.Mix(p.Border, p.Accent, p.IsDark ? 0.45 : 0.25));
            g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        }
    }

    // Графік швидкості копіювання з полосою прогресу внизу
    internal sealed class SpeedGraph : Control
    {
        private const int MaxSamples = 90;
        private readonly List<double> samples = new();
        private double progress;

        public bool ShowSpeed { get; set; } = true;

        public double Progress
        {
            get => progress;
            set { progress = Math.Clamp(value, 0, 1); Invalidate(); }
        }

        public SpeedGraph()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
        }

        public void AddSample(double bytesPerSec)
        {
            samples.Add(bytesPerSec);
            if (samples.Count > MaxSamples) samples.RemoveAt(0);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Content);

            int barH = LogicalToDeviceUnits(8);
            int plotH = Height - barH;

            // сітка
            using (var grid = new Pen(Palette.Mix(p.Content, p.Border, 0.7)))
                for (int i = 1; i < 4; i++)
                    g.DrawLine(grid, 0, plotH * i / 4, Width, plotH * i / 4);

            if (ShowSpeed && samples.Count >= 2)
            {
                double max = Math.Max(1, samples.Max()) * 1.15;
                int n = samples.Count;
                float stepX = (float)Width / (MaxSamples - 1);

                var pts = new PointF[n];
                for (int i = 0; i < n; i++)
                    pts[i] = new PointF(Width - (n - 1 - i) * stepX,
                        plotH - (float)(samples[i] / max * (plotH - 6)) - 1);

                var poly = pts.Concat(new[] { new PointF(pts[n - 1].X, plotH), new PointF(pts[0].X, plotH) }).ToArray();

                var old = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var fill = new SolidBrush(Color.FromArgb(70, p.Accent)))
                    g.FillPolygon(fill, poly);
                using (var pen = new Pen(p.Accent, 1.6f))
                    g.DrawLines(pen, pts);
                g.SmoothingMode = old;

                TextRenderer.DrawText(g, FileOperations.FormatSize((long)samples[^1]) + "/с", Font,
                    new Rectangle(0, 4, Width - 8, LogicalToDeviceUnits(20)), p.TextMuted,
                    TextFormatFlags.Right | TextFormatFlags.NoPadding);
            }

            // смужка прогресу
            using (var track = new SolidBrush(p.Border))
                g.FillRectangle(track, 0, plotH, Width, barH);
            using (var fill = new SolidBrush(p.Accent))
                g.FillRectangle(fill, 0, plotH, (int)(Width * progress), barH);

            using var border = new Pen(p.Border);
            g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        }
    }
}
