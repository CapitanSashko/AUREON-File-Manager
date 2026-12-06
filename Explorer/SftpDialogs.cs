using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Explorer
{
    // Запит пароля / passphrase
    internal sealed class SecretPromptDialog : AureonDialogBase
    {
        private readonly TextBox box = new() { UseSystemPasswordChar = true };
        private readonly Button btnOk = new() { Text = "ОК", DialogResult = DialogResult.OK };
        private readonly Button btnCancel = new() { Text = "Скасувати", DialogResult = DialogResult.Cancel };

        public string Secret => box.Text;

        public static string Ask(IWin32Window owner, string caption, string message)
        {
            using var dlg = new SecretPromptDialog(caption, message);
            return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.Secret : null;
        }

        private SecretPromptDialog(string caption, string message)
        {
            Caption = caption;
            int pad = LogicalToDeviceUnits(22);
            int top = TitleHeight + LogicalToDeviceUnits(16);

            ClientSize = new Size(LogicalToDeviceUnits(480), top + LogicalToDeviceUnits(128));

            var lbl = new Label { Text = message, Left = pad, Top = top, Width = ClientSize.Width - pad * 2, Height = LogicalToDeviceUnits(24), AutoEllipsis = true };
            box.SetBounds(pad, top + LogicalToDeviceUnits(30), ClientSize.Width - pad * 2, LogicalToDeviceUnits(26));
            box.BorderStyle = BorderStyle.FixedSingle;

            int bw = LogicalToDeviceUnits(100), bh = LogicalToDeviceUnits(32);
            int by = ClientSize.Height - LogicalToDeviceUnits(52);
            btnCancel.SetBounds(ClientSize.Width - pad - bw, by, bw, bh);
            btnOk.SetBounds(ClientSize.Width - pad - bw * 2 - LogicalToDeviceUnits(8), by, bw, bh);

            Controls.AddRange(new Control[] { lbl, box, btnOk, btnCancel });
            AcceptButton = btnOk;
            CancelButton = btnCancel;

            ApplyAureonTheme();

            var p = AppTheme.Current;
            double luma = 0.299 * p.Accent.R + 0.587 * p.Accent.G + 0.114 * p.Accent.B;
            btnOk.BackColor = p.Accent;
            btnOk.ForeColor = luma > 150 ? Color.Black : Color.White;
            btnOk.FlatAppearance.BorderColor = p.Accent;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            box.Focus();
        }
    }

    // Створення та редагування підключення SFTP
    internal sealed class ConnectionEditDialog : AureonDialogBase
    {
        private readonly ComboBox profile = new() { DropDownStyle = ComboBoxStyle.DropDownList };
        private List<DeviceProfile> profiles = new();
        private readonly ComboBox jump = new() { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly SftpConnection original;
        private readonly TextBox name = new(), host = new(), user = new(), start = new();
        private readonly NumericUpDown port = new() { Minimum = 1, Maximum = 65535, Value = 22 };
        private readonly ComboBox auth = new() { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox password = new() { UseSystemPasswordChar = true };
        private readonly CheckBox savePassword = new() { Text = "Запам'ятати (шифрується Windows)", AutoSize = true };
        private readonly TextBox keyPath = new();
        private readonly Button btnKey = new() { Text = "…" };
        private readonly TextBox passphrase = new() { UseSystemPasswordChar = true };
        private readonly CheckBox savePass = new() { Text = "Запам'ятати passphrase", AutoSize = true };
        private readonly Label lblPwd = new(), lblKey = new(), lblPass = new(), lblResult = new();
        private readonly Button btnTest = new() { Text = "Перевірити" };
        private readonly Button btnOk = new() { Text = "Зберегти" };
        private readonly Button btnCancel = new() { Text = "Скасувати", DialogResult = DialogResult.Cancel };

        public SftpConnection Result { get; private set; }
        public string OriginalName => original?.Name;

        public ConnectionEditDialog(SftpConnection existing, bool preferDevice = false)
        {
            original = existing;
            Caption = existing == null ? "Нове підключення SFTP" : $"Підключення: {existing.Name}";

            BuildUi();
            Load(existing);
            ApplyAureonTheme();
            StylePrimary();
            UpdateAuthUi();
            if (existing == null && preferDevice && profile.Items.Count > 1) profile.SelectedIndex = 1;
        }

        private int S(int v) => LogicalToDeviceUnits(v);

        private void Row(string text, Control c, int y, int w, int x = 148)
        {
            Controls.Add(new Label
            {
                Text = text,
                Left = S(22),
                Top = TitleHeight + S(y) + S(4),
                Width = S(x - 28),
                AutoEllipsis = true
            });
            c.SetBounds(S(x), TitleHeight + S(y), S(w), S(26));
            Controls.Add(c);
        }

        private void BuildUi()
        {
            const int xField = 148;
            const int wField = 390; // права межа полів: 148 + 390 = 538 (+ 22 відступ = 560)

            int clientW = S(560);
            int clientH = TitleHeight + S(448);
            ClientSize = new Size(clientW, clientH);

            Row("Назва", name, 16, wField, xField);
            Row("Хост", host, 52, 276, xField);

            Controls.Add(new Label { Text = "Порт", Left = S(432), Top = TitleHeight + S(56), AutoSize = true });
            port.SetBounds(S(474), TitleHeight + S(52), S(64), S(26));
            Controls.Add(port);

            Row("Користувач", user, 88, wField, xField);

            auth.Items.AddRange(new object[] { "Пароль", "Ключ (файл)" });
            auth.SelectedIndex = 0;
            Row("Автентифікація", auth, 124, 210, xField);

            // пароль
            lblPwd.Text = "Пароль";
            lblPwd.SetBounds(S(22), TitleHeight + S(164), S(120), S(22));
            Controls.Add(lblPwd);
            password.SetBounds(S(xField), TitleHeight + S(160), S(wField), S(26));
            Controls.Add(password);
            savePassword.Location = new Point(S(xField), TitleHeight + S(192));
            Controls.Add(savePassword);

            // ключ
            lblKey.Text = "Файл ключа";
            lblKey.SetBounds(S(22), TitleHeight + S(164), S(120), S(22));
            Controls.Add(lblKey);
            keyPath.SetBounds(S(xField), TitleHeight + S(160), S(wField - 40), S(26));
            btnKey.SetBounds(S(xField + wField - 34), TitleHeight + S(159), S(34), S(28));
            Controls.Add(keyPath);
            Controls.Add(btnKey);

            lblPass.Text = "Passphrase";
            lblPass.SetBounds(S(22), TitleHeight + S(200), S(120), S(22));
            Controls.Add(lblPass);
            passphrase.SetBounds(S(xField), TitleHeight + S(196), S(wField), S(26));
            Controls.Add(passphrase);
            savePass.Location = new Point(S(xField), TitleHeight + S(228));
            Controls.Add(savePass);

            Row("Початкова папка", start, 264, wField, xField);
            start.PlaceholderText = "порожньо — домашня папка";

            jump.Items.Add("(без jump-host)");
            foreach (var c in SftpStore.All().Where(c => !string.Equals(c.Name, original?.Name, StringComparison.OrdinalIgnoreCase)))
                jump.Items.Add(c.Name);
            jump.SelectedIndex = 0;
            Row("Через (jump-host)", jump, 300, wField, xField);

            profiles = DeviceProfiles.All().ToList();
            profile.Items.Add("(звичайний SFTP-сервер)");
            foreach (var p in profiles) profile.Items.Add(p.Title);
            profile.SelectedIndex = 0;
            Row("Тип пристрою", profile, 336, wField, xField);

            int by = ClientSize.Height - S(52);
            int bw = S(110), bh = S(32);

            btnTest.SetBounds(S(22), by, S(120), bh);
            btnTest.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;

            lblResult.SetBounds(S(150), TitleHeight + S(374), S(388), S(20));
            lblResult.AutoEllipsis = true;
            Controls.Add(btnTest);
            Controls.Add(lblResult);

            btnCancel.SetBounds(ClientSize.Width - S(22) - bw, by, bw, bh);
            btnCancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;

            btnOk.SetBounds(ClientSize.Width - S(22) - bw * 2 - S(8), by, bw, bh);
            btnOk.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;

            Controls.Add(btnOk);
            Controls.Add(btnCancel);
            AcceptButton = btnOk;
            CancelButton = btnCancel;

            auth.SelectedIndexChanged += (s, e) => UpdateAuthUi();
            btnKey.Click += (s, e) =>
            {
                using var dlg = new OpenFileDialog { Title = "Приватний ключ", CheckFileExists = true };
                if (dlg.ShowDialog(this) == DialogResult.OK) keyPath.Text = dlg.FileName;
            };
            btnTest.Click += async (s, e) => await TestAsync();
            btnOk.Click += (s, e) => Save();
        }

        private void StylePrimary()
        {
            var p = AppTheme.Current;
            double luma = 0.299 * p.Accent.R + 0.587 * p.Accent.G + 0.114 * p.Accent.B;
            btnOk.BackColor = p.Accent;
            btnOk.ForeColor = luma > 150 ? Color.Black : Color.White;
            btnOk.FlatAppearance.BorderColor = p.Accent;
            btnOk.FlatAppearance.MouseOverBackColor = Palette.Mix(p.Accent, Color.White, 0.18);
            btnOk.FlatAppearance.MouseDownBackColor = Palette.Mix(p.Accent, Color.Black, 0.18);
        }

        private void Load(SftpConnection c)
        {
            if (c == null) return;

            name.Text = c.Name;
            host.Text = c.Host;
            port.Value = Math.Clamp(c.Port, 1, 65535);
            user.Text = c.User;
            auth.SelectedIndex = c.Auth == "key" ? 1 : 0;
            savePassword.Checked = !string.IsNullOrEmpty(c.PasswordEnc);
            if (savePassword.Checked) password.Text = Secrets.Unprotect(c.PasswordEnc);
            keyPath.Text = c.KeyPath;
            savePass.Checked = !string.IsNullOrEmpty(c.PassphraseEnc);
            if (savePass.Checked) passphrase.Text = Secrets.Unprotect(c.PassphraseEnc);
            start.Text = c.StartPath;
            int ji = jump.Items.IndexOf(c.Jump ?? "");
            jump.SelectedIndex = ji > 0 ? ji : 0;
            int pi = profiles.FindIndex(p => string.Equals(p.Id, c.Profile, StringComparison.OrdinalIgnoreCase));
            profile.SelectedIndex = pi >= 0 ? pi + 1 : 0;
        }

        private void UpdateAuthUi()
        {
            bool key = auth.SelectedIndex == 1;

            lblPwd.Visible = password.Visible = savePassword.Visible = !key;
            lblKey.Visible = keyPath.Visible = btnKey.Visible = lblPass.Visible =
                passphrase.Visible = savePass.Visible = key;
        }

        private SftpConnection Build()
        {
            bool key = auth.SelectedIndex == 1;
            int pi = profile.SelectedIndex - 1;
            return new SftpConnection
            {
                Name = name.Text.Trim(),
                Host = host.Text.Trim(),
                Port = (int)port.Value,
                User = user.Text.Trim(),
                Auth = key ? "key" : "password",
                PasswordEnc = !key && savePassword.Checked ? Secrets.Protect(password.Text) : "",
                KeyPath = keyPath.Text.Trim(),
                PassphraseEnc = key && savePass.Checked ? Secrets.Protect(passphrase.Text) : "",
                StartPath = start.Text.Trim(),
                Jump = jump.SelectedIndex > 0 ? jump.SelectedItem.ToString() : "",
                Profile = pi >= 0 && pi < profiles.Count ? profiles[pi].Id : "",
                HostKey = original?.HostKey ?? ""
            };
        }

        private string Validate(SftpConnection c)
        {
            if (c.Name.Length == 0) return "Вкажіть назву підключення.";
            if (c.Name.IndexOfAny(new[] { '/', '\\', '|', ':' }) >= 0) return "У назві не можна використовувати / \\ | :";
            if (c.Host.Length == 0) return "Вкажіть хост.";
            if (c.User.Length == 0) return "Вкажіть користувача.";
            if (c.Auth == "key" && !File.Exists(c.KeyPath)) return "Файл ключа не знайдено.";

            string j = c.Jump;
            for (int guard = 0; !string.IsNullOrEmpty(j) && guard < 6; guard++)
            {
                if (string.Equals(j, c.Name, StringComparison.OrdinalIgnoreCase)) return "Jump-host утворює цикл.";
                j = SftpStore.Find(j)?.Jump;
            }

            var same = SftpStore.Find(c.Name);
            if (same != null && !string.Equals(same.Name, original?.Name, StringComparison.OrdinalIgnoreCase))
                return "Підключення з такою назвою вже є.";
            return null;
        }

        private async Task TestAsync()
        {
            var c = Build();
            string err = Validate(c);
            if (err != null) { Report(err, true); return; }

            string pwd = auth.SelectedIndex == 0 ? password.Text : null;
            string pass = auth.SelectedIndex == 1 ? passphrase.Text : null;

            btnTest.Enabled = false;
            Report("Підключення…", false);

            try
            {
                string home = await Task.Run(() =>
                {
                    var client = SftpManager.CreateClient(c, pwd, pass);
                    try { return client.WorkingDirectory; }
                    finally { SftpManager.Close(client); }
                });

                // відбиток, прийнятий під час перевірки, зберігається в c.HostKey
                if (original != null && string.IsNullOrEmpty(original.HostKey)) original.HostKey = c.HostKey;
                Report($"✓ З'єднання встановлено. Домашня папка: {home}", false);
            }
            catch (OperationCanceledException) { Report("Скасовано.", false); }
            catch (Exception ex) { Report("✗ " + ex.Message, true); }
            finally { btnTest.Enabled = true; }
        }

        private void Report(string text, bool error)
        {
            lblResult.Text = text;
            lblResult.ForeColor = error ? Color.FromArgb(255, 90, 90) : AppTheme.Current.TextMuted;
        }

        private void Save()
        {
            var c = Build();
            string err = Validate(c);
            if (err != null) { Report(err, true); return; }

            Result = c;
            DialogResult = DialogResult.OK;
        }
    }
}
