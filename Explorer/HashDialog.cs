using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Explorer
{
    // Контрольні суми файлу: MD5, SHA-1, SHA-256, SHA-512 за один прохід
    internal sealed class HashDialog : Form
    {
        private static readonly (string Name, HashAlgorithmName Algo)[] Algos =
        {
            ("MD5", HashAlgorithmName.MD5),
            ("SHA-1", HashAlgorithmName.SHA1),
            ("SHA-256", HashAlgorithmName.SHA256),
            ("SHA-512", HashAlgorithmName.SHA512)
        };

        private readonly string path;
        private readonly CancellationTokenSource cts = new();
        private readonly TextBox[] boxes = new TextBox[4];
        private readonly ProgressBar bar = new() { Minimum = 0, Maximum = 100 };
        private readonly Label lblStatus = new();
        private readonly TextBox compare = new();
        private readonly Label lblMatch = new();
        private bool done;

        public HashDialog(string filePath)
        {
            path = filePath;
            var fi = new FileInfo(path);

            Text = "Контрольні суми — " + fi.Name;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(700, 340);

            Controls.Add(new Label
            {
                Left = 16,
                Top = 14,
                Width = 668,
                Height = 20,
                AutoEllipsis = true,
                Text = $"{fi.FullName}  ·  {FileOperations.FormatSize(fi.Length)}"
            });

            for (int i = 0; i < Algos.Length; i++)
            {
                int top = 48 + i * 38;

                var lbl = new Label { Left = 16, Top = top + 4, Width = 70, Text = Algos[i].Name };
                var tb = new TextBox
                {
                    Left = 90,
                    Top = top,
                    Width = 500,
                    ReadOnly = true,
                    Font = new Font("Consolas", 9.5F),
                    BorderStyle = BorderStyle.FixedSingle,
                    Text = "…"
                };
                var btn = new Button { Left = 600, Top = top - 1, Width = 84, Height = 26, Text = "Копіювати" };
                btn.Click += (s, e) =>
                {
                    if (tb.Text.Length < 8) return;
                    try { Clipboard.SetText(tb.Text); } catch { }
                };

                boxes[i] = tb;
                Controls.Add(lbl);
                Controls.Add(tb);
                Controls.Add(btn);
            }

            Controls.Add(new Label { Left = 16, Top = 210, Width = 74, Text = "Порівняти:" });
            compare.SetBounds(90, 206, 594, 24);
            compare.Font = new Font("Consolas", 9.5F);
            compare.BorderStyle = BorderStyle.FixedSingle;
            compare.TextChanged += (s, e) => UpdateMatch();
            Controls.Add(compare);

            lblMatch.SetBounds(90, 236, 594, 20);
            Controls.Add(lblMatch);

            bar.SetBounds(16, 272, 668, 16);
            Controls.Add(bar);

            lblStatus.SetBounds(16, 296, 560, 20);
            lblStatus.Text = "Обчислення…";
            Controls.Add(lblStatus);

            var close = new Button { Text = "Закрити", Left = 600, Top = 300, Width = 84, Height = 28, DialogResult = DialogResult.Cancel };
            Controls.Add(close);
            CancelButton = close;

            ThemeManager.Apply(this);
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);

            var progress = new Progress<int>(pct =>
            {
                if (IsDisposed) return;
                bar.Value = Math.Clamp(pct, 0, 100);
                lblStatus.Text = $"Обчислення… {pct}%";
            });

            try
            {
                var hashes = await Task.Run(() => Compute(progress, cts.Token));
                if (IsDisposed) return;

                for (int i = 0; i < hashes.Length; i++) boxes[i].Text = hashes[i];
                done = true;
                bar.Value = 100;
                lblStatus.Text = "Готово.";
                UpdateMatch();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!IsDisposed) lblStatus.Text = "Помилка: " + ex.Message;
            }
        }

        private string[] Compute(IProgress<int> progress, CancellationToken ct)
        {
            var hashers = Algos.Select(a => IncrementalHash.CreateHash(a.Algo)).ToArray();
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);

                var buf = new byte[1 << 20];
                long total = Math.Max(1, fs.Length), processed = 0;
                int last = -1, n;

                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var h in hashers) h.AppendData(buf, 0, n);

                    processed += n;
                    int pct = (int)(processed * 100 / total);
                    if (pct != last) { last = pct; progress.Report(pct); }
                }

                return hashers.Select(h => Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant()).ToArray();
            }
            finally
            {
                foreach (var h in hashers) h.Dispose();
            }
        }

        // Ігноруємо пробіли, дефіси, двокрапки та регістр: сума з сайту вставляється як є
        private static string Normalize(string s) =>
            new string((s ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

        private void UpdateMatch()
        {
            string q = Normalize(compare.Text);
            if (q.Length == 0) { lblMatch.Text = ""; return; }

            if (!done)
            {
                lblMatch.Text = "Дочекайтесь завершення обчислення…";
                lblMatch.ForeColor = AppTheme.Current.TextMuted;
                return;
            }

            for (int i = 0; i < Algos.Length; i++)
            {
                if (string.Equals(boxes[i].Text, q, StringComparison.OrdinalIgnoreCase))
                {
                    lblMatch.Text = $"✓ Збігається ({Algos[i].Name})";
                    lblMatch.ForeColor = Color.FromArgb(46, 200, 120);
                    return;
                }
            }

            lblMatch.Text = "✗ Не збігається з жодною сумою";
            lblMatch.ForeColor = Color.FromArgb(255, 90, 90);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            cts.Cancel();
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) cts.Dispose();
            base.Dispose(disposing);
        }
    }
}