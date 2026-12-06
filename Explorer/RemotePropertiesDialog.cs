using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Explorer
{
    // Властивості на сервері: права rwx / 8-кова, власник і група, рекурсія
    internal sealed class RemotePropertiesDialog : AureonDialogBase
    {
        private static readonly Regex OctalRx = new("^[0-7]{3}$", RegexOptions.Compiled);

        private readonly IReadOnlyList<FileEntry> entries;
        private readonly Dictionary<int, string> users, groups;

        private readonly CheckBox[,] boxes = new CheckBox[3, 3];
        private readonly TextBox octal = new() { MaxLength = 3, Font = new Font("Consolas", 11F) };
        private readonly TextBox ownerBox = new(), groupBox = new();
        private readonly CheckBox chkRecursive = new() { Text = "Застосувати рекурсивно до вмісту папок", AutoSize = true };
        private readonly ComboBox cmbScope = new() { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly Label lblError = new();
        private readonly Button btnOk = new() { Text = "Застосувати" };
        private readonly Button btnCancel = new() { Text = "Скасувати", DialogResult = DialogResult.Cancel };

        private bool updating;
        private bool modeDirty;
        private readonly string initialOwner, initialGroup;

        // Результат (null — параметр не змінюється)
        public short? Mode { get; private set; }
        public int? Uid { get; private set; }
        public int? Gid { get; private set; }
        public bool Recursive { get; private set; }
        public int Scope { get; private set; }

        public RemotePropertiesDialog(IReadOnlyList<FileEntry> entries, Dictionary<int, string> users, Dictionary<int, string> groups)
        {
            this.entries = entries;
            this.users = users;
            this.groups = groups;

            var first = entries[0];
            Caption = entries.Count == 1 ? $"Властивості: {first.Name}" : $"Властивості: {entries.Count} елементів";
            ClientSize = new Size(LogicalToDeviceUnits(540), LogicalToDeviceUnits(entries.Count == 1 ? 600 : 540));

            // стартові значення
            string owner0 = first.Owner ?? "";
            int colon = owner0.IndexOf(':');
            initialOwner = entries.All(e => e.Owner == first.Owner) && colon > 0 ? owner0.Substring(0, colon) : "";
            initialGroup = entries.All(e => e.Owner == first.Owner) && colon > 0 ? owner0.Substring(colon + 1) : "";

            BuildUi();
            SetMode(first.Mode >= 0 ? first.Mode : (first.IsDirectory ? 493 : 420), markDirty: false);
            ApplyAureonTheme();
            StylePrimary();
        }

        private int S(int v) => LogicalToDeviceUnits(v);

        private void BuildUi()
        {
            int pad = S(22);
            int y = TitleHeight + S(14);
            var first = entries[0];

            // ----- сведения -----
            void Info(string label, string value)
            {
                Controls.Add(new Label { Text = label, Left = pad, Top = y, Width = S(90), Height = S(20), ForeColor = AppTheme.Current.TextMuted });
                Controls.Add(new Label
                {
                    Text = value,
                    Left = pad + S(96),
                    Top = y,
                    Width = ClientSize.Width - pad * 2 - S(96),
                    Height = S(20),
                    AutoEllipsis = true
                });
                y += S(24);
            }

            if (entries.Count == 1)
            {
                Info("Шлях", first.FullPath);
                Info("Тип", first.IsLink ? "Символьне посилання" : first.IsDirectory ? "Папка" : "Файл");
                Info("Розмір", first.IsDirectory ? "—" : $"{FileOperations.FormatSize(first.Size)} ({first.Size:N0} Б)");
                Info("Змінено", first.Modified == DateTime.MinValue ? "—" : first.Modified.ToString("dd.MM.yyyy HH:mm:ss"));
                Info("Права", string.IsNullOrEmpty(first.Perms) ? "—" : first.Perms);
                Info("Власник", string.IsNullOrEmpty(first.Owner) ? "—" : first.Owner);
            }
            else
            {
                Info("Вибрано", $"{entries.Count} елементів (однакові права буде застосовано до всіх)");
            }

            y += S(8);

            // ----- матриця прав -----
            string[] cols = { "Читання", "Запис", "Виконання" };
            string[] rows = { "Власник", "Група", "Інші" };

            for (int c = 0; c < 3; c++)
                Controls.Add(new Label { Text = cols[c], Left = pad + S(110) + c * S(112), Top = y, Width = S(110), Height = S(20), ForeColor = AppTheme.Current.TextMuted });
            y += S(24);

            for (int r = 0; r < 3; r++)
            {
                Controls.Add(new Label { Text = rows[r], Left = pad, Top = y + S(2), Width = S(100), Height = S(20) });
                for (int c = 0; c < 3; c++)
                {
                    var cb = new CheckBox { Left = pad + S(110) + c * S(112), Top = y, Width = S(24), Height = S(24) };
                    cb.CheckedChanged += (s, e) => { if (!updating) OnBoxChanged(); };
                    boxes[r, c] = cb;
                    Controls.Add(cb);
                }
                y += S(28);
            }

            y += S(6);
            Controls.Add(new Label { Text = "Числом (8-кова)", Left = pad, Top = y + S(4), AutoSize = true });
            octal.SetBounds(pad + S(140), y, S(70), S(26));
            octal.BorderStyle = BorderStyle.FixedSingle;
            octal.TextChanged += (s, e) => OnOctalChanged();
            Controls.Add(octal);
            y += S(42);

            // ----- власник і група -----
            Controls.Add(new Label { Text = "Власник", Left = pad, Top = y + S(4), AutoSize = true });
            ownerBox.SetBounds(pad + S(110), y, S(150), S(26));
            ownerBox.BorderStyle = BorderStyle.FixedSingle;
            ownerBox.Text = initialOwner;
            Controls.Add(ownerBox);

            Controls.Add(new Label { Text = "Група", Left = pad + S(280), Top = y + S(4), AutoSize = true });
            groupBox.SetBounds(pad + S(340), y, S(150), S(26));
            groupBox.BorderStyle = BorderStyle.FixedSingle;
            groupBox.Text = initialGroup;
            Controls.Add(groupBox);
            y += S(30);

            Controls.Add(new Label
            {
                Text = "ім'я або число; не змінюйте, якщо власник має лишитися тим самим (зазвичай потрібні права root)",
                Left = pad,
                Top = y,
                Width = ClientSize.Width - pad * 2,
                Height = S(20),
                ForeColor = AppTheme.Current.TextMuted
            });
            y += S(32);

            // ----- рекурсія -----
            bool anyDir = entries.Any(e => e.IsDirectory);
            if (anyDir)
            {
                chkRecursive.Location = new Point(pad, y);
                Controls.Add(chkRecursive);
                y += S(28);

                cmbScope.Items.AddRange(new object[] { "До всіх вкладених", "Лише до папок", "Лише до файлів" });
                cmbScope.SelectedIndex = 0;
                cmbScope.SetBounds(pad + S(22), y, S(220), S(26));
                Controls.Add(cmbScope);
                y += S(36);

                cmbScope.Enabled = false;
                chkRecursive.CheckedChanged += (s, e) => cmbScope.Enabled = chkRecursive.Checked;
            }

            lblError.SetBounds(pad, y, ClientSize.Width - pad * 2, S(22));
            lblError.ForeColor = Color.FromArgb(255, 90, 90);
            Controls.Add(lblError);

            // ----- кнопки -----
            int bw = S(120), bh = S(32);
            int by = ClientSize.Height - S(52);
            btnCancel.SetBounds(ClientSize.Width - pad - bw, by, bw, bh);
            btnOk.SetBounds(ClientSize.Width - pad - bw * 2 - S(8), by, bw, bh);
            btnOk.Click += (s, e) => Accept();
            Controls.Add(btnOk);
            Controls.Add(btnCancel);
            AcceptButton = btnOk;
            CancelButton = btnCancel;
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

        // ---------- права ----------

        private int ReadBoxes()
        {
            int mode = 0;
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 3; c++)
                    if (boxes[r, c].Checked) mode |= 1 << (8 - (r * 3 + c));
            return mode;
        }

        private void SetMode(int mode, bool markDirty)
        {
            updating = true;
            try
            {
                for (int r = 0; r < 3; r++)
                    for (int c = 0; c < 3; c++)
                        boxes[r, c].Checked = (mode & (1 << (8 - (r * 3 + c)))) != 0;

                octal.Text = $"{(mode >> 6) & 7}{(mode >> 3) & 7}{mode & 7}";
            }
            finally { updating = false; }

            if (markDirty) modeDirty = true;
        }

        private void OnBoxChanged() => SetMode(ReadBoxes(), markDirty: true);

        private void OnOctalChanged()
        {
            if (updating || !OctalRx.IsMatch(octal.Text)) return;

            int mode = Convert.ToInt32(octal.Text, 8);
            SetMode(mode, markDirty: true);
        }

        // ---------- результат ----------

        private int? ParseId(string text, string initial, Dictionary<int, string> map, string what, out bool error)
        {
            error = false;
            text = text.Trim();
            if (text.Length == 0 || string.Equals(text, initial, StringComparison.Ordinal)) return null;

            if (int.TryParse(text, out int num) && num >= 0) return num;

            foreach (var kv in map)
                if (string.Equals(kv.Value, text, StringComparison.Ordinal)) return kv.Key;

            lblError.Text = $"Невідомий {what}: «{text}». Введіть числовий ідентифікатор.";
            error = true;
            return null;
        }

        private void Accept()
        {
            lblError.Text = "";

            int? uid = ParseId(ownerBox.Text, initialOwner, users, "користувач", out bool e1);
            if (e1) return;
            int? gid = ParseId(groupBox.Text, initialGroup, groups, "група", out bool e2);
            if (e2) return;

            short? mode = null;
            if (modeDirty)
            {
                if (!OctalRx.IsMatch(octal.Text)) { lblError.Text = "Права мають бути трьома вісімковими цифрами (наприклад 755)."; return; }
                mode = Convert.ToInt16(octal.Text, 8);
            }

            if (mode == null && uid == null && gid == null)
            {
                lblError.Text = "Нічого не змінено.";
                return;
            }

            Mode = mode;
            Uid = uid;
            Gid = gid;
            Recursive = chkRecursive.Visible && chkRecursive.Checked;
            Scope = cmbScope.SelectedIndex < 0 ? 0 : cmbScope.SelectedIndex;
            DialogResult = DialogResult.OK;
        }
    }
}