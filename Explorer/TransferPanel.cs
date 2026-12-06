using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace Explorer
{
    // Панель черги передач: рядок на завдання з прогресом та кнопками керування
    internal sealed class TransferPanel : Control
    {
        private const int RowH = 58;
        private const int HeaderH = 32;
        private const int MaxRows = 4;

        private enum Kind { Pause, Resume, Cancel, Retry, Remove }

        private readonly TransferQueue queue;
        private readonly ToolTip tip = new();
        private Font boldFont, smallFont, iconFont;
        private List<TransferJob> view = new();
        private bool userHidden;
        private int lastCount;
        private int scroll;
        private (int Row, int Btn) hot = (-1, -1);   // Row: -2 — шапка, інакше індекс у view

        public event Action<TransferJob> JobClicked;

        public TransferPanel(TransferQueue q)
        {
            queue = q;

            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);

            Font = new Font("Segoe UI", 9F);
            queue.Changed += OnQueueChanged;
        }

        private int S(int v) => LogicalToDeviceUnits(v);

        // Ctrl+J / меню
        public void Toggle()
        {
            userHidden = !userHidden;
            Relayout();
        }

        private void OnQueueChanged()
        {
            if (IsDisposed) return;

            if (queue.Jobs.Count > lastCount) userHidden = false;   // нова операція повертає панель
            lastCount = queue.Jobs.Count;

            Relayout();
        }

        private void Relayout()
        {
            var active = queue.Jobs.Where(j => j.IsActive).OrderBy(j => j.State == JobState.Queued ? 1 : 0).ThenBy(j => j.Id);
            var finished = queue.Jobs.Where(j => j.IsFinished).OrderByDescending(j => j.Finished);
            view = active.Concat(finished).ToList();

            scroll = Math.Clamp(scroll, 0, Math.Max(0, view.Count - MaxRows));

            bool show = view.Count > 0 && !userHidden;
            int h = show ? S(HeaderH) + Math.Min(view.Count, MaxRows) * S(RowH) : 0;

            if (Height != h) Height = h;
            if (Visible != show) Visible = show;
            Invalidate();
        }

        // ---------- геометрія ----------

        private Rectangle HeaderBtn(int i)
        {
            // 0 — «Паралельно», 1 — «Очистити», 2 — закрити
            int h = S(HeaderH) - S(8);
            int x = Width - S(8);

            int[] widths = { S(116), S(84), S(28) };
            for (int k = 2; k >= i; k--) x -= widths[k] + (k < 2 ? S(4) : 0);
            return new Rectangle(x, S(4), widths[i], h);
        }

        private static int ButtonCount(TransferJob j) => j.State switch
        {
            JobState.Queued => 1,
            JobState.Running or JobState.Paused => 2,
            JobState.Failed or JobState.Cancelled => 2,
            _ => 1
        };

        private static Kind ButtonKind(TransferJob j, int b) => j.State switch
        {
            JobState.Queued => Kind.Cancel,
            JobState.Running => b == 0 ? Kind.Pause : Kind.Cancel,
            JobState.Paused => b == 0 ? Kind.Resume : Kind.Cancel,
            JobState.Failed or JobState.Cancelled => b == 0 ? Kind.Retry : Kind.Remove,
            _ => Kind.Remove
        };

        private Rectangle RowButton(int screenRow, int b, int count)
        {
            int s = S(28);
            int x = Width - S(10) - (count - b) * (s + S(4)) + S(4);
            int y = S(HeaderH) + screenRow * S(RowH) + (S(RowH) - s) / 2;
            return new Rectangle(x, y, s, s);
        }

        private (int Row, int Btn) HitTest(Point pt)
        {
            if (pt.Y < S(HeaderH))
            {
                for (int b = 0; b < 3; b++)
                    if (HeaderBtn(b).Contains(pt)) return (-2, b);
                return (-2, -1);
            }

            int screenRow = (pt.Y - S(HeaderH)) / S(RowH);
            int idx = screenRow + scroll;
            if (screenRow >= MaxRows || idx >= view.Count) return (-1, -1);

            var job = view[idx];
            int nb = ButtonCount(job);
            for (int b = 0; b < nb; b++)
                if (RowButton(screenRow, b, nb).Contains(pt)) return (idx, b);

            return (idx, -1);
        }

        // ---------- малювання ----------

        private static string Eta(double sec)
        {
            if (sec < 1) return "менше секунди";
            var t = TimeSpan.FromSeconds(sec);
            if (t.TotalHours >= 1) return $"{(int)t.TotalHours} год {t.Minutes} хв";
            if (t.TotalMinutes >= 1) return $"{t.Minutes} хв {t.Seconds} с";
            return $"{t.Seconds} с";
        }

        private static string StatusText(TransferJob j)
        {
            var p = j.Last;
            switch (j.State)
            {
                case JobState.Queued: return "Очікує у черзі…";
                case JobState.Running:
                case JobState.Paused:
                    {
                        if (j.Cancelling) return "Скасування…";
                        string prefix = j.State == JobState.Paused ? "Пауза · " : "";

                        if (p.ByBytes)
                        {
                            string s = $"{prefix}{FileOperations.FormatSize(p.Done)} з {FileOperations.FormatSize(p.Total)}";
                            if (j.State == JobState.Running && j.Speed > 1)
                            {
                                s += $" · {FileOperations.FormatSize((long)j.Speed)}/с";
                                if (p.Total > p.Done) s += $" · залишилось {Eta((p.Total - p.Done) / j.Speed)}";
                            }
                            return s;
                        }
                        return $"{prefix}{p.ItemsDone} з {p.ItemsTotal}";
                    }
                case JobState.Done:
                    return $"Готово ✓ · елементів: {j.Report?.Ok}" + (j.Report?.Skipped > 0 ? $" · пропущено: {j.Report.Skipped}" : "");
                case JobState.Failed:
                    return $"Помилок: {j.Report?.Failed} · виконано: {j.Report?.Ok} — натисніть, щоб побачити звіт";
                default:
                    return $"Скасовано · виконано: {j.Report?.Ok}";
            }
        }

        private void DrawGlyph(Graphics g, string glyph, string fallback, Rectangle r, Color color)
        {
            string fontName = ToolbarIcons.GetFontName();
            iconFont ??= new Font(fontName ?? "Segoe UI Symbol", 10F, FontStyle.Regular, GraphicsUnit.Point);

            TextRenderer.DrawText(g, fontName != null ? glyph : fallback, iconFont, r, color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }

        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = Math.Max(1, radius * 2);
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Surface);

            boldFont ??= new Font("Segoe UI Semibold", 9.5F);
            smallFont ??= new Font("Segoe UI", 8.75F);

            var flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

            // ----- шапка -----
            int hh = S(HeaderH);
            using (var hb = new SolidBrush(p.Header)) g.FillRectangle(hb, 0, 0, Width, hh);
            using (var line = new Pen(p.Border)) g.DrawLine(line, 0, 0, Width, 0);

            int running = queue.Jobs.Count(j => j.State is JobState.Running or JobState.Paused);
            int queued = queue.Jobs.Count(j => j.State == JobState.Queued);
            string summary = $"ПЕРЕДАЧІ  ·  активних: {running}  ·  у черзі: {queued}";
            using (var titleFont = new Font("Segoe UI", 8.5F, FontStyle.Bold))
                TextRenderer.DrawText(g, summary, titleFont, new Rectangle(S(14), 0, Width / 2, hh), p.TextMuted, flags);

            string[] headerText = { $"Паралельно: {queue.MaxParallel}", "Очистити", "" };
            for (int i = 0; i < 3; i++)
            {
                var r = HeaderBtn(i);
                if (hot.Row == -2 && hot.Btn == i)
                {
                    using var hp = RoundRect(r, S(5));
                    using var hv = new SolidBrush(p.Hover);
                    var old = g.SmoothingMode;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillPath(hv, hp);
                    g.SmoothingMode = old;
                }

                if (i == 2) DrawGlyph(g, "\uE711", "✕", r, p.TextMuted);
                else TextRenderer.DrawText(g, headerText[i], smallFont, r,
                    hot.Row == -2 && hot.Btn == i ? p.Text : p.TextMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            // ----- рядки -----
            int rows = Math.Min(view.Count - scroll, MaxRows);
            for (int sr = 0; sr < rows; sr++)
            {
                int idx = sr + scroll;
                var job = view[idx];
                int top = hh + sr * S(RowH);
                var row = new Rectangle(0, top, Width, S(RowH));

                if (hot.Row == idx)
                {
                    using var hb = new SolidBrush(Color.FromArgb(40, p.Accent));
                    g.FillRectangle(hb, row);
                }
                using (var sep = new Pen(Palette.Mix(p.Surface, p.Border, 0.6)))
                    g.DrawLine(sep, S(14), row.Bottom - 1, Width - S(14), row.Bottom - 1);

                int nb = ButtonCount(job);
                int pad = S(14);
                int right = Width - S(10) - nb * (S(28) + S(4)) - S(8);

                // назва + поточний файл
                string title = job.Title;
                if (job.State == JobState.Running && !string.IsNullOrEmpty(job.Last.Current))
                    title += "  ·  " + job.Last.Current;

                TextRenderer.DrawText(g, title, boldFont,
                    new Rectangle(pad, top + S(6), Math.Max(0, right - pad - S(54)), S(18)), p.Text, flags);

                // відсоток
                double ratio = job.Last.Total > 0 ? Math.Clamp((double)job.Last.Done / job.Last.Total, 0, 1) : 0;
                if (job.State == JobState.Done) ratio = 1;
                string pct = job.State == JobState.Queued ? "" : $"{(int)(ratio * 100)}%";
                TextRenderer.DrawText(g, pct, boldFont, new Rectangle(right - S(48), top + S(6), S(48), S(18)), p.TextMuted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

                // смужка прогресу
                var bar = new Rectangle(pad, top + S(28), Math.Max(0, right - pad), S(6));
                using (var track = new SolidBrush(p.Border)) g.FillRectangle(track, bar);

                Color fill = job.State switch
                {
                    JobState.Done => Color.FromArgb(46, 200, 120),
                    JobState.Failed => Color.FromArgb(255, 170, 60),
                    JobState.Cancelled => p.TextMuted,
                    JobState.Paused => p.TextMuted,
                    _ => p.Accent
                };
                using (var fb = new SolidBrush(fill))
                    g.FillRectangle(fb, bar.X, bar.Y, (int)(bar.Width * ratio), bar.Height);

                // статус
                TextRenderer.DrawText(g, StatusText(job), smallFont,
                    new Rectangle(pad, top + S(37), Math.Max(0, right - pad), S(18)),
                    job.State == JobState.Failed ? Color.FromArgb(255, 170, 60) : p.TextMuted, flags);

                // кнопки
                for (int b = 0; b < nb; b++)
                {
                    var r = RowButton(sr, b, nb);
                    bool over = hot.Row == idx && hot.Btn == b;

                    if (over)
                    {
                        using var bp = RoundRect(r, S(6));
                        using var bv = new SolidBrush(p.Hover);
                        var old = g.SmoothingMode;
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.FillPath(bv, bp);
                        g.SmoothingMode = old;
                    }

                    Color c = over ? p.Text : p.TextMuted;
                    switch (ButtonKind(job, b))
                    {
                        case Kind.Pause: DrawGlyph(g, "\uE769", "⏸", r, c); break;
                        case Kind.Resume: DrawGlyph(g, "\uE768", "▶", r, c); break;
                        case Kind.Cancel: DrawGlyph(g, "\uE711", "✕", r, c); break;
                        case Kind.Retry: DrawGlyph(g, "\uE72C", "↻", r, c); break;
                        default: DrawGlyph(g, "\uE711", "✕", r, c); break;
                    }
                }
            }
        }

        // ---------- миша ----------

        private static string Tip(Kind k) => k switch
        {
            Kind.Pause => "Пауза",
            Kind.Resume => "Продовжити",
            Kind.Cancel => "Скасувати",
            Kind.Retry => "Повторити (докачати)",
            _ => "Прибрати зі списку"
        };

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            var h = HitTest(e.Location);
            if (h == hot) return;

            hot = h;
            Cursor = h.Btn >= 0 || (h.Row >= 0 && view[h.Row].State == JobState.Failed) ? Cursors.Hand : Cursors.Default;
            Invalidate();

            tip.Hide(this);
            if (h.Row >= 0 && h.Btn >= 0)
                tip.Show(Tip(ButtonKind(view[h.Row], h.Btn)), this, e.X, e.Y - S(24), 2500);
            else if (h.Row == -2 && h.Btn >= 0)
                tip.Show(new[] { "Скільки передач виконується одночасно (клік змінює)", "Прибрати завершені", "Сховати панель (передачі триватимуть)" }[h.Btn],
                    this, e.X, S(HeaderH) + 2, 2500);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hot = (-1, -1);
            tip.Hide(this);
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);

            int max = Math.Max(0, view.Count - MaxRows);
            int next = Math.Clamp(scroll - Math.Sign(e.Delta), 0, max);
            if (next != scroll) { scroll = next; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            var h = HitTest(e.Location);

            if (h.Row == -2)
            {
                switch (h.Btn)
                {
                    case 0: queue.MaxParallel = queue.MaxParallel % 3 + 1; AppSettings.Current.ParallelTransfers = queue.MaxParallel;
                        AppSettings.Save(); break;
                    case 1: queue.ClearFinished(); break;
                    case 2: userHidden = true; Relayout(); break;
                }
                return;
            }

            if (h.Row < 0 || h.Row >= view.Count) return;
            var job = view[h.Row];

            if (h.Btn < 0)
            {
                if (job.State == JobState.Failed || (job.State == JobState.Done && job.Report?.Skipped > 0))
                    JobClicked?.Invoke(job);
                return;
            }

            switch (ButtonKind(job, h.Btn))
            {
                case Kind.Pause: queue.Pause(job); break;
                case Kind.Resume: queue.Resume(job); break;
                case Kind.Cancel: queue.Cancel(job); break;
                case Kind.Retry: queue.Retry(job); break;
                default: queue.Remove(job); break;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                queue.Changed -= OnQueueChanged;
                tip.Dispose();
                boldFont?.Dispose();
                smallFont?.Dispose();
                iconFont?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}