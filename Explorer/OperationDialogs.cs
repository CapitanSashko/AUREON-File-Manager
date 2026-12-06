using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace Explorer
{
    // Діалог конфлікту: файл з таким іменем уже існує
    internal sealed class ConflictDialog : AureonDialogBase
    {
        private readonly CheckBox chkAll;
        private ConflictDecision result = new() { Action = ConflictAction.Cancel };

        private int S(int v) => LogicalToDeviceUnits(v);

        public static ConflictDecision Ask(IWin32Window owner, ConflictInfo info)
        {
            using var dlg = new ConflictDialog(info);
            dlg.ShowDialog(owner);
            return dlg.result;
        }

        private ConflictDialog(ConflictInfo info)
        {
            Caption = "Файл уже існує";

            int pad = S(22);
            int maxW = S(520);
            int y = TitleHeight + S(18);

            var title = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(maxW, 0),
                Left = pad,
                Top = y,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                Text = $"У папці призначення вже є файл «{Path.GetFileName(info.TargetPath)}»."
            };
            Controls.Add(title);
            y += title.GetPreferredSize(new Size(maxW, 0)).Height + S(14);

            bool srcNewer = info.SourceModified > info.TargetModified;
            bool srcOlder = info.SourceModified < info.TargetModified;
            string tag = srcNewer ? "  (новіший)" : srcOlder ? "  (старіший)" : "";

            var existingCard = BuildFileCard(
                "Існує у призначенні",
                info.TargetPath,
                $"{FileOperations.FormatSize(info.TargetSize)}  ·  змінено {info.TargetModified:dd.MM.yyyy HH:mm:ss}",
                pad, y, maxW, highlight: false);
            Controls.Add(existingCard);
            y += existingCard.Height + S(10);

            var incomingCard = BuildFileCard(
                "Новий файл" + tag,
                info.SourcePath,
                $"{FileOperations.FormatSize(info.SourceSize)}  ·  змінено {info.SourceModified:dd.MM.yyyy HH:mm:ss}",
                pad, y, maxW, highlight: srcNewer);
            Controls.Add(incomingCard);
            y += incomingCard.Height + S(14);

            chkAll = new CheckBox
            {
                AutoSize = true,
                Left = pad,
                Top = y,
                Text = "Застосувати до всіх конфліктів"
            };
            Controls.Add(chkAll);
            y += chkAll.PreferredSize.Height + S(18);

            int bw = S(124), bh = S(32), gap = S(8);
            int totalBtnW = bw * 4 + gap * 3;
            int width = Math.Max(maxW + pad * 2, totalBtnW + pad * 2);
            int bx = width - pad - totalBtnW;

            var btnOverwrite = MakeButton("Замінити", ConflictAction.Overwrite, bx, y, bw, bh);
            var btnSkip = MakeButton("Пропустити", ConflictAction.Skip, bx + (bw + gap), y, bw, bh);
            var btnBoth = MakeButton("Зберегти обидва", ConflictAction.KeepBoth, bx + (bw + gap) * 2, y, bw, bh);
            var btnCancel = MakeButton("Скасувати", ConflictAction.Cancel, bx + (bw + gap) * 3, y, bw, bh);

            Controls.AddRange(new Control[] { btnOverwrite, btnSkip, btnBoth, btnCancel });

            ClientSize = new Size(width, y + bh + S(20));

            AcceptButton = btnOverwrite;
            CancelButton = btnCancel;

            ApplyAureonTheme();

            var p = AppTheme.Current;
            double luma = 0.299 * p.Accent.R + 0.587 * p.Accent.G + 0.114 * p.Accent.B;
            btnOverwrite.BackColor = p.Accent;
            btnOverwrite.ForeColor = luma > 150 ? Color.Black : Color.White;
            btnOverwrite.FlatAppearance.BorderColor = p.Accent;
            btnOverwrite.FlatAppearance.MouseOverBackColor = Palette.Mix(p.Accent, Color.White, 0.18);
            btnOverwrite.FlatAppearance.MouseDownBackColor = Palette.Mix(p.Accent, Color.Black, 0.18);
        }

        private Panel BuildFileCard(string header, string fullPath, string meta, int x, int y, int width, bool highlight)
        {
            var p = AppTheme.Current;
            int innerPad = S(10);
            int textW = width - innerPad * 2;

            var card = new Panel
            {
                Left = x,
                Top = y,
                Width = width,
                BackColor = p.Content
            };

            card.Paint += (s, e) =>
            {
                var th = AppTheme.Current;
                card.BackColor = th.Content;
                using var border = new Pen(highlight ? Palette.Mix(th.Border, th.Accent, 0.55) : th.Border);
                e.Graphics.DrawRectangle(border, 0, 0, card.Width - 1, card.Height - 1);
                if (highlight)
                {
                    using var ab = new SolidBrush(th.Accent);
                    e.Graphics.FillRectangle(ab, 0, 0, 3, card.Height);
                }
            };

            var lblHeader = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(textW, 0),
                Left = innerPad,
                Top = S(8),
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                ForeColor = highlight ? p.Accent : p.TextMuted,
                Text = header
            };

            var lblPath = new Label
            {
                AutoSize = false,
                Left = innerPad,
                Top = lblHeader.Bottom + S(4),
                Width = textW,
                Height = S(20),
                AutoEllipsis = true,
                ForeColor = p.Text,
                Text = fullPath
            };

            var lblMeta = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(textW, 0),
                Left = innerPad,
                Top = lblPath.Bottom + S(2),
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = p.TextMuted,
                Text = meta
            };

            card.Controls.Add(lblHeader);
            card.Controls.Add(lblPath);
            card.Controls.Add(lblMeta);
            card.Height = lblMeta.Bottom + S(8);
            return card;
        }

        private Button MakeButton(string text, ConflictAction action, int x, int y, int w, int h)
        {
            var b = new Button
            {
                Text = text,
                Left = x,
                Top = y,
                Width = w,
                Height = h
            };
            b.Click += (s, e) =>
            {
                result = new ConflictDecision
                {
                    Action = action,
                    ApplyToAll = action != ConflictAction.Cancel && chkAll.Checked
                };
                DialogResult = action == ConflictAction.Cancel ? DialogResult.Cancel : DialogResult.OK;
            };
            return b;
        }
    }
}
