using System;
using System.Drawing;
using System.Windows.Forms;

namespace Explorer
{
    // Захоплення нового сполучення клавіш
    internal sealed class KeyCaptureDialog : AureonDialogBase
    {
        private readonly Label lblHint = new();
        private readonly Panel box = new();
        private readonly Label lblKeys = new();
        private readonly Label lblError = new();
        private readonly Button btnCancel = new() { Text = "Скасувати", DialogResult = DialogResult.Cancel };

        public Keys Captured { get; private set; }

        private int S(int v) => LogicalToDeviceUnits(v);

        public KeyCaptureDialog(string commandTitle)
        {
            Caption = "Нова клавіша";
            ClientSize = new Size(S(500), S(270));

            int pad = S(24);
            int y = TitleHeight + S(16);

            lblHint.Text = $"Команда: {commandTitle}\n\nНатисніть бажане сполучення клавіш.\nEsc — скасувати.";
            lblHint.SetBounds(pad, y, ClientSize.Width - pad * 2, S(70));
            Controls.Add(lblHint);
            y += S(80);

            box.SetBounds(pad, y, ClientSize.Width - pad * 2, S(52));
            lblKeys.Dock = DockStyle.Fill;
            lblKeys.Font = new Font("Segoe UI Semibold", 15F);
            lblKeys.TextAlign = ContentAlignment.MiddleCenter;
            lblKeys.Text = "…";
            box.Controls.Add(lblKeys);
            Controls.Add(box);
            y += S(60);

            lblError.SetBounds(pad, y, ClientSize.Width - pad * 2, S(24));
            lblError.ForeColor = Color.FromArgb(255, 90, 90);
            Controls.Add(lblError);

            btnCancel.SetBounds(ClientSize.Width - pad - S(110), ClientSize.Height - S(48), S(110), S(32));
            Controls.Add(btnCancel);
            CancelButton = btnCancel;

            ApplyAureonTheme();

            var p = AppTheme.Current;
            box.BackColor = Palette.Mix(p.Window, p.Accent, 0.12);
            lblKeys.ForeColor = p.Accent;
        }

        // Усі натискання (включно з Tab, Enter, Alt+…) надходять сюди раніше за кнопки діалогу
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            var code = keyData & Keys.KeyCode;
            var mods = keyData & Keys.Modifiers;

            if (code == Keys.Escape && mods == Keys.None)
            {
                DialogResult = DialogResult.Cancel;
                return true;
            }

            if (Hotkeys.IsModifierKey(code))
            {
                // користувач ще тримає модифікатори — показуємо, що вже натиснуто
                lblKeys.Text = Hotkeys.DescribeModifiers(mods) + "…";
                lblError.Text = "";
                return true;
            }

            lblKeys.Text = Hotkeys.Describe(keyData);

            string err = Hotkeys.Validate(keyData);
            if (err != null)
            {
                lblError.Text = err;
                return true;
            }

            Captured = keyData;
            DialogResult = DialogResult.OK;
            return true;
        }
    }
}