using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Explorer
{
    // Масове перейменування з попереднім переглядом
    internal sealed class MultiRenameForm : Form
    {
        private sealed class Item
        {
            public string OldPath = "";
            public string Dir = "";
            public string OldName = "";
            public string Name = "";       // ім'я без розширення
            public string Ext = "";        // розширення без крапки
            public bool IsDir;
            public DateTime Modified;

            public string NewName = "";
            public bool Changed;           // нове ім'я відрізняється від старого
            public bool Ok = true;         // нове ім'я допустиме й не конфліктує
            public string Status = "";
        }

        private static readonly Regex NRange = new(@"^N(\d+)(?:-(\d+))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly List<Item> items = new();

        private readonly TextBox nameMask = new() { Text = "[N]" };
        private readonly TextBox extMask = new() { Text = "[E]" };
        private readonly TextBox findBox = new();
        private readonly TextBox replaceBox = new();
        private readonly CheckBox chkRegex = new() { Text = "Регулярний вираз", AutoSize = true };
        private readonly NumericUpDown numStart = new() { Minimum = 0, Maximum = 999999, Value = 1 };
        private readonly NumericUpDown numStep = new() { Minimum = 1, Maximum = 9999, Value = 1 };
        private readonly NumericUpDown numDigits = new() { Minimum = 1, Maximum = 8, Value = 1 };
        private readonly ComboBox cmbCase = new() { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly Label lblHint = new();
        private readonly Label lblError = new();
        private readonly Label lblSummary = new();
        private readonly ListView list = new();
        private readonly Button btnApply = new() { Text = "Застосувати", Enabled = false };
        private readonly Button btnCancel = new() { Text = "Скасувати", DialogResult = DialogResult.Cancel };

        // Старі шляхи успішно перейменованих елементів (щоб головне вікно зняло з них позначення)
        public List<string> RenamedOld { get; } = new();

        public MultiRenameForm(IReadOnlyList<string> paths)
        {
            foreach (var path in paths.OrderBy(p => Path.GetFileName(p), Comparer<string>.Create(UiHelpers.NaturalCompare)))
            {
                string clean = path.TrimEnd('\\', '/');
                bool isDir = Directory.Exists(clean);
                string name = Path.GetFileName(clean);

                DateTime mod = DateTime.MinValue;
                try { mod = isDir ? Directory.GetLastWriteTime(clean) : File.GetLastWriteTime(clean); } catch { }

                items.Add(new Item
                {
                    OldPath = clean,
                    Dir = Path.GetDirectoryName(clean) ?? "",
                    OldName = name,
                    IsDir = isDir,
                    Name = isDir ? name : Path.GetFileNameWithoutExtension(name),
                    Ext = isDir ? "" : Path.GetExtension(name).TrimStart('.'),
                    Modified = mod
                });
            }

            Text = $"Масове перейменування ({items.Count}) — AUREON FM";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(900, 640);
            MinimumSize = new Size(760, 480);

            BuildUi();
            ThemeManager.Apply(this);
            lblHint.ForeColor = AppTheme.Current.TextMuted;
            lblError.ForeColor = Color.FromArgb(255, 90, 90);

            Recompute();
        }

        // ---------- інтерфейс ----------

        private static Label MakeLabel(string text, int x, int y) =>
            new Label { Text = text, Left = x, Top = y, AutoSize = true };

        private void BuildUi()
        {
            var top = new Panel { Dock = DockStyle.Top, Height = 180 };

            top.Controls.Add(MakeLabel("Маска імені:", 12, 18));
            nameMask.SetBounds(110, 14, 260, 24);

            top.Controls.Add(MakeLabel("Розширення:", 390, 18));
            extMask.SetBounds(480, 14, 120, 24);

            top.Controls.Add(MakeLabel("Регістр:", 620, 18));
            cmbCase.Items.AddRange(new object[] { "Без змін", "нижній", "ВЕРХНІЙ", "Перша велика", "Кожне слово з великої" });
            cmbCase.SelectedIndex = 0;
            cmbCase.SetBounds(690, 14, 198, 24);

            top.Controls.Add(MakeLabel("Знайти:", 12, 52));
            findBox.SetBounds(110, 48, 260, 24);

            top.Controls.Add(MakeLabel("Замінити на:", 390, 52));
            replaceBox.SetBounds(480, 48, 260, 24);
            chkRegex.Location = new Point(752, 50);

            top.Controls.Add(MakeLabel("Лічильник [C]:   початок", 12, 86));
            numStart.SetBounds(170, 82, 70, 24);
            top.Controls.Add(MakeLabel("крок", 252, 86));
            numStep.SetBounds(290, 82, 60, 24);
            top.Controls.Add(MakeLabel("цифр", 362, 86));
            numDigits.SetBounds(405, 82, 50, 24);

            lblHint.SetBounds(12, 114, 876, 36);
            lblHint.Text = "Теги: [N] ім'я · [N1-3] символи 1–3 імені · [E] розширення · [C] лічильник · " +
                           "[D] дата зміни · [T] час · [P] назва батьківської папки.   " +
                           "Звичайна заміна — без урахування регістру.";

            lblError.SetBounds(12, 154, 876, 20);

            top.Controls.AddRange(new Control[]
            {
                nameMask, extMask, cmbCase, findBox, replaceBox, chkRegex,
                numStart, numStep, numDigits, lblHint, lblError
            });

            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.BorderStyle = BorderStyle.None;
            list.Font = new Font("Segoe UI", 9.5F);
            list.Columns.Add("Було", 320);
            list.Columns.Add("Стало", 320);
            list.Columns.Add("Статус", 220);
            UiHelpers.EnableDoubleBuffer(list);
            ThemedViews.Attach(list);

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 52 };
            lblSummary.SetBounds(12, 18, 620, 20);
            btnApply.SetBounds(658, 10, 110, 30);
            btnApply.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnCancel.SetBounds(778, 10, 110, 30);
            btnCancel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            bottom.Controls.AddRange(new Control[] { lblSummary, btnApply, btnCancel });
            CancelButton = btnCancel;

            foreach (var tb in new[] { nameMask, extMask, findBox, replaceBox })
                tb.TextChanged += (s, e) => Recompute();
            foreach (var nud in new[] { numStart, numStep, numDigits })
                nud.ValueChanged += (s, e) => Recompute();
            chkRegex.CheckedChanged += (s, e) => Recompute();
            cmbCase.SelectedIndexChanged += (s, e) => Recompute();
            btnApply.Click += (s, e) => Apply();

            Controls.Add(list);
            Controls.Add(bottom);
            Controls.Add(top);
        }

        // ---------- обчислення нових імен ----------

        private void Recompute()
        {
            int start = (int)numStart.Value, step = (int)numStep.Value, digits = (int)numDigits.Value;
            int caseMode = cmbCase.SelectedIndex;

            Regex rx = null;
            string error = null;
            if (chkRegex.Checked && findBox.Text.Length > 0)
            {
                try { rx = new Regex(findBox.Text, RegexOptions.CultureInvariant); }
                catch (ArgumentException ex) { error = "Регулярний вираз: " + ex.Message; }
            }
            lblError.Text = error ?? "";

            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                int counter = start + i * step;

                string name = Expand(nameMask.Text, it, counter, digits);
                string ext = it.IsDir ? "" : Expand(extMask.Text, it, counter, digits);

                if (findBox.Text.Length > 0 && error == null)
                {
                    name = rx != null
                        ? rx.Replace(name, replaceBox.Text)
                        : name.Replace(findBox.Text, replaceBox.Text, StringComparison.OrdinalIgnoreCase);
                }

                name = ApplyCase(name, caseMode, false);
                ext = ApplyCase(ext, caseMode, true);

                it.NewName = ext.Length > 0 ? name + "." + ext : name;
                it.Changed = !string.Equals(it.NewName, it.OldName, StringComparison.Ordinal);
                it.Ok = true;
                it.Status = it.Changed ? "OK" : "без змін";
            }

            Validate();
            FillList();
        }

        private static bool ValidName(string n) =>
            n.Length > 0 &&
            n.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            !n.EndsWith(' ') && !n.EndsWith('.');

        // Допустимість імен, дублікати серед нових імен, збіги з наявними файлами
        private void Validate()
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var oldSet = new HashSet<string>(items.Select(i => i.OldPath), StringComparer.OrdinalIgnoreCase);

            foreach (var it in items)
            {
                if (!ValidName(it.NewName)) continue;
                string target = Path.Combine(it.Dir, it.NewName);
                counts[target] = counts.TryGetValue(target, out int c) ? c + 1 : 1;
            }

            foreach (var it in items)
            {
                if (!it.Changed) continue;

                if (!ValidName(it.NewName))
                {
                    it.Ok = false;
                    it.Status = "⚠ недопустиме ім'я";
                    continue;
                }

                string target = Path.Combine(it.Dir, it.NewName);

                if (counts[target] > 1)
                {
                    it.Ok = false;
                    it.Status = "⚠ однакові нові імена";
                }
                else if (!oldSet.Contains(target) && (File.Exists(target) || Directory.Exists(target)))
                {
                    it.Ok = false;
                    it.Status = "⚠ уже існує";
                }
            }
        }

        private void FillList()
        {
            var p = AppTheme.Current;
            Color bad = Palette.Mix(p.Content, Color.FromArgb(220, 60, 60), 0.28);

            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                foreach (var it in items)
                {
                    var row = new ListViewItem(it.OldName);
                    row.SubItems.Add(it.Changed ? it.NewName : "—");
                    row.SubItems.Add(it.Status);
                    if (it.Changed && !it.Ok) row.BackColor = bad;
                    list.Items.Add(row);
                }
            }
            finally { list.EndUpdate(); }

            int ready = items.Count(i => i.Changed && i.Ok);
            int problems = items.Count(i => i.Changed && !i.Ok);
            int same = items.Count(i => !i.Changed);

            lblSummary.Text = $"Буде перейменовано: {ready} · без змін: {same} · проблем: {problems}";
            btnApply.Enabled = problems == 0 && ready > 0;
        }

        // ---------- шаблон імені ----------

        private static string Expand(string mask, Item it, int counter, int digits)
        {
            var sb = new StringBuilder();

            for (int i = 0; i < mask.Length; i++)
            {
                char ch = mask[i];
                int end = ch == '[' ? mask.IndexOf(']', i + 1) : -1;
                if (end < 0) { sb.Append(ch); continue; }

                string tag = mask.Substring(i + 1, end - i - 1);
                string up = tag.ToUpperInvariant();
                string value = null;

                if (up == "N") value = it.Name;
                else if (up == "E") value = it.Ext;
                else if (up == "C") value = counter.ToString().PadLeft(digits, '0');
                else if (up == "D") value = it.Modified.ToString("yyyy-MM-dd");
                else if (up == "T") value = it.Modified.ToString("HH-mm-ss");
                else if (up == "P") value = new DirectoryInfo(it.Dir).Name;
                else
                {
                    var m = NRange.Match(tag);
                    if (m.Success &&
                        int.TryParse(m.Groups[1].Value, out int a) &&
                        (!m.Groups[2].Success || int.TryParse(m.Groups[2].Value, out _)))
                    {
                        int b = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : a;
                        a = Math.Max(1, a);
                        string n = it.Name;
                        value = a > n.Length
                            ? ""
                            : n.Substring(a - 1, Math.Min(Math.Max(0, b - a + 1), n.Length - (a - 1)));
                    }
                }

                if (value == null) { sb.Append(ch); continue; }   // невідомий тег лишаємо як є

                sb.Append(value);
                i = end;
            }

            return sb.ToString();
        }

        private static string ApplyCase(string s, int mode, bool isExt)
        {
            switch (mode)
            {
                case 1: return s.ToLowerInvariant();
                case 2: return s.ToUpperInvariant();
                case 3:
                    return isExt || s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1).ToLowerInvariant();
                case 4:
                    return isExt ? s : CultureInfo.CurrentCulture.TextInfo.ToTitleCase(s.ToLowerInvariant());
                default:
                    return s;
            }
        }

        // ---------- застосування ----------

        private static void MoveItem(string from, string to, bool isDir)
        {
            if (isDir) Directory.Move(from, to);
            else File.Move(from, to);
        }

        // Два проходи через тимчасові імена: працюють обміни імен (a↔b) і ланцюжки
        private void Apply()
        {
            var todo = items.Where(i => i.Changed && i.Ok).ToList();
            var temps = new List<(Item Item, string Temp)>();
            var errors = new List<string>();

            foreach (var it in todo)
            {
                string tmp = Path.Combine(it.Dir, "~mr_" + Guid.NewGuid().ToString("N").Substring(0, 10));
                try
                {
                    MoveItem(it.OldPath, tmp, it.IsDir);
                    temps.Add((it, tmp));
                }
                catch (Exception ex) { errors.Add($"{it.OldName}: {ex.Message}"); }
            }

            foreach (var (it, tmp) in temps)
            {
                string target = Path.Combine(it.Dir, it.NewName);
                try
                {
                    MoveItem(tmp, target, it.IsDir);
                    RenamedOld.Add(it.OldPath);
                }
                catch (Exception ex)
                {
                    errors.Add($"{it.OldName} → {it.NewName}: {ex.Message}");
                    try { MoveItem(tmp, it.OldPath, it.IsDir); }
                    catch { errors.Add($"Не вдалося повернути ім'я, файл лишився як: {tmp}"); }
                }
            }

            if (errors.Count > 0)
            {
                MessageBox.Show(this,
                    $"Перейменовано: {RenamedOld.Count}, помилок: {errors.Count}\n\n" +
                    string.Join("\n", errors.Take(10)),
                    "Звіт", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            DialogResult = RenamedOld.Count > 0 ? DialogResult.OK : DialogResult.Cancel;
            Close();
        }
    }
}