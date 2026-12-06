using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace Explorer
{
    // Global — працює з будь-якого місця вікна; List — лише коли фокус у списку файлів
    internal enum HotkeyScope { Global, List }

    internal sealed class CommandDef
    {
        public string Id { get; }
        public string Category { get; }
        public string Title { get; }
        public HotkeyScope Scope { get; }
        public Keys[] Defaults { get; }

        public CommandDef(string id, string category, string title, HotkeyScope scope, params Keys[] defaults)
        {
            Id = id;
            Category = category;
            Title = title;
            Scope = scope;
            Defaults = defaults ?? Array.Empty<Keys>();
        }
    }

    // Реєстр команд та гарячих клавіш (за замовчуванням + зміни користувача з settings.json)
    internal static class Hotkeys
    {
        private const string CatNav = "Навігація", CatFiles = "Файли", CatSel = "Позначення",
                             CatClip = "Буфер обміну", CatTools = "Інструменти", CatView = "Вигляд";

        private static CommandDef G(string id, string cat, string title, params Keys[] keys) =>
            new(id, cat, title, HotkeyScope.Global, keys);

        private static CommandDef L(string id, string cat, string title, params Keys[] keys) =>
            new(id, cat, title, HotkeyScope.List, keys);

        public static readonly IReadOnlyList<CommandDef> All = new List<CommandDef>
        {
            // ----- навігація -----
            G("panel.switch", CatNav, "Інша панель", Keys.Tab, Keys.Shift | Keys.Tab),
            G("nav.up", CatNav, "Вгору (батьківська папка)", Keys.Back),
            G("nav.back", CatNav, "Назад", Keys.Alt | Keys.Left),
            G("nav.forward", CatNav, "Вперед", Keys.Alt | Keys.Right),
            G("nav.path", CatNav, "Редагувати шлях", Keys.Control | Keys.L),
            G("nav.drive.left", CatNav, "Диск ліворуч", Keys.Alt | Keys.F1),
            G("nav.drive.right", CatNav, "Диск праворуч", Keys.Alt | Keys.F2),
            G("nav.quick", CatNav, "Швидкий перехід (недавні, вкладки, обране)", Keys.Control | Keys.Q),
            G("nav.refresh", CatNav, "Оновити", Keys.Control | Keys.R),
            G("tab.new", CatNav, "Нова вкладка", Keys.Control | Keys.T),
            G("tab.close", CatNav, "Закрити вкладку", Keys.Control | Keys.W),
            G("filter.focus", CatNav, "Фільтр списку", Keys.Control | Keys.F),

            // ----- файли -----
            G("file.view", CatFiles, "Перегляд", Keys.F3),
            G("file.edit", CatFiles, "Редагування", Keys.F4),
            G("file.new", CatFiles, "Новий файл", Keys.Shift | Keys.F4),
            G("file.copy", CatFiles, "Копіювати в іншу панель", Keys.F5),
            G("file.move", CatFiles, "Перемістити в іншу панель", Keys.F6),
            G("file.mkdir", CatFiles, "Нова папка", Keys.F7),
            G("file.delete", CatFiles, "Видалити (F8; з Shift — назавжди)", Keys.F8, Keys.Shift | Keys.F8),
            L("file.delete.key", CatFiles, "Видалити клавішею Delete", Keys.Delete, Keys.Shift | Keys.Delete),
            L("file.rename", CatFiles, "Перейменувати", Keys.F2, Keys.Shift | Keys.F6),
            L("file.props", CatFiles, "Властивості / права на сервері", Keys.Alt | Keys.Enter),
            L("file.context", CatFiles, "Контекстне меню з клавіатури", Keys.Apps, Keys.Shift | Keys.F10),
            G("file.terminal", CatFiles, "Термінал (SSH на сервері / Windows на диску)", Keys.F9, Keys.Control | Keys.Shift | Keys.T),
            L("file.sizes", CatFiles, "Підрахувати розмір папок", Keys.Space),
            L("file.hash", CatFiles, "Контрольні суми файлу", Keys.Control | Keys.Shift | Keys.H),
            G("file.archive", CatFiles, "Відкрити архів як папку", Keys.Control | Keys.PageDown),
            G("file.pack", CatFiles, "Додати вибране в ZIP", Keys.Alt | Keys.F5),
            G("file.unpack", CatFiles, "Розпакувати ZIP", Keys.Alt | Keys.F9),

            // ----- позначення -----
            L("select.mark", CatSel, "Позначити й перейти нижче", Keys.Insert),
            L("select.all", CatSel, "Позначити все", Keys.Control | Keys.A),
            L("select.add", CatSel, "Позначити за маскою", Keys.Add),
            L("select.sub", CatSel, "Зняти позначення за маскою", Keys.Subtract),
            L("select.invert", CatSel, "Інвертувати позначення", Keys.Multiply),

            // ----- буфер обміну -----
            L("clip.copy", CatClip, "Копіювати", Keys.Control | Keys.C),
            L("clip.cut", CatClip, "Вирізати", Keys.Control | Keys.X),
            L("clip.paste", CatClip, "Вставити", Keys.Control | Keys.V),
            L("clip.copypath", CatClip, "Копіювати шлях", Keys.Control | Keys.Shift | Keys.C),

            // ----- інструменти -----
            G("tools.search", CatTools, "Пошук файлів (диск, сервер)", Keys.Alt | Keys.F7),
            G("tools.multirename", CatTools, "Масове перейменування", Keys.Alt | Keys.F6),
            G("tools.compare", CatTools, "Порівняти панелі (позначки)", Keys.Control | Keys.K),
            G("tools.sync", CatTools, "Синхронізація папок", Keys.Control | Keys.Shift | Keys.K),
            G("tools.devcmd", CatTools, "Команда на пристрої", Keys.Control | Keys.Shift | Keys.R),
            G("tools.syslog", CatTools, "Syslog-сервер"),

            // ----- вигляд -----
            G("view.preview", CatView, "Панель перегляду", Keys.Control | Keys.P),
            G("view.hidden", CatView, "Приховані файли", Keys.Control | Keys.H),
            G("view.tree", CatView, "Дерево папок", Keys.Alt | Keys.Shift | Keys.Left),
            G("view.fav", CatView, "Додати папку в «Обране»", Keys.Control | Keys.D),
            G("view.transfers", CatView, "Панель передач", Keys.Control | Keys.J),
            G("view.terminal", CatView, "Панель терміналу", Keys.Control | Keys.Oemtilde),
            G("view.settings", CatView, "Параметри програми", Keys.Control | Keys.Oemcomma),
            G("view.help", CatView, "Довідка", Keys.F1),
            G("app.exit", CatView, "Вихід", Keys.F10)
        };

        // ---------- пошук команд ----------

        private static readonly Dictionary<string, CommandDef> byId = All.ToDictionary(d => d.Id);

        public static CommandDef Find(string id) => id != null && byId.TryGetValue(id, out var d) ? d : null;

        // ---------- ефективні призначення ----------

        // Результат застосування змін користувача до стандартних призначень.
        // Клавіша, що вже віддана раніше в реєстрі, видаляється з пізніших команд (захист від конфліктів у ручному файлі).
        public static Dictionary<string, Keys[]> Effective(IDictionary<string, string> overrides)
        {
            var result = new Dictionary<string, Keys[]>();
            var used = new HashSet<Keys>();

            foreach (var d in All)
            {
                Keys[] keys = d.Defaults;
                if (overrides != null && overrides.TryGetValue(d.Id, out var text))
                    keys = TryParseList(text, out var parsed) ? parsed : d.Defaults;

                result[d.Id] = keys.Where(k => used.Add(k)).ToArray();
            }
            return result;
        }

        private static readonly object gate = new();
        private static Dictionary<string, Keys[]> effective;
        private static Dictionary<Keys, string> map;
        private static bool subscribed;

        // Призначення змінились (будуються з AppSettings.Current)
        public static event Action Changed;

        private static void Build()
        {
            var eff = Effective(AppSettings.Current.HotkeyOverrides);
            var m = new Dictionary<Keys, string>();
            foreach (var kv in eff)
                foreach (var k in kv.Value) m[k] = kv.Key;

            effective = eff;
            map = m;
        }

        private static void EnsureBuilt()
        {
            if (effective != null) return;

            lock (gate)
            {
                if (effective != null) return;
                Build();

                if (!subscribed)
                {
                    subscribed = true;
                    AppSettings.Changed += () =>
                    {
                        lock (gate) Build();
                        Changed?.Invoke();
                    };
                }
            }
        }

        // Команда за натиснутою клавішею (null — не призначена)
        public static string Lookup(Keys keyData)
        {
            EnsureBuilt();
            return map.TryGetValue(keyData, out var id) ? id : null;
        }

        public static Keys[] KeysOf(string id)
        {
            EnsureBuilt();
            return effective.TryGetValue(id, out var k) ? k : Array.Empty<Keys>();
        }

        // Перша клавіша команди для меню та підказок («F5», «Ctrl+K»); порожньо, якщо не призначена
        public static string Display(string id)
        {
            var k = KeysOf(id);
            return k.Length > 0 ? Describe(k[0]) : "";
        }

        public static string WithKey(string text, string id)
        {
            string d = Display(id);
            return d.Length > 0 ? $"{text} ({d})" : text;
        }

        // ---------- запис / розбір ----------

        private static readonly KeysConverter Kc = new();

        public static string Serialize(IEnumerable<Keys> keys) =>
            string.Join(";", keys.Select(k => Kc.ConvertToInvariantString(k)));

        public static bool TryParseList(string text, out Keys[] keys)
        {
            var list = new List<Keys>();

            foreach (var part in (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var k = (Keys)Kc.ConvertFromInvariantString(part);
                    var code = k & Keys.KeyCode;
                    if (code == Keys.None || IsModifierKey(code)) { keys = null; return false; }
                    list.Add(k);
                }
                catch { keys = null; return false; }
            }

            keys = list.Distinct().ToArray();
            return true;
        }

        // Очищує набір змін: лише відомі команди й допустимі клавіші (файл може бути відредагований вручну або чужий)
        public static Dictionary<string, string> Sanitize(Dictionary<string, string> input)
        {
            var result = new Dictionary<string, string>();
            if (input == null) return result;

            foreach (var kv in input.Take(300))
            {
                var def = Find(kv.Key);
                if (def == null || kv.Value == null || kv.Value.Length > 200) continue;
                if (!TryParseList(kv.Value, out var keys) || keys.Length > 6) continue;
                if (keys.Any(k => Validate(k) != null && !def.Defaults.Contains(k))) continue;

                result[def.Id] = Serialize(keys);
            }
            return result;
        }

        // ---------- правила допустимості ----------

        public static bool IsModifierKey(Keys code) => code is Keys.ControlKey or Keys.ShiftKey or Keys.Menu
            or Keys.LControlKey or Keys.RControlKey or Keys.LShiftKey or Keys.RShiftKey or Keys.LMenu or Keys.RMenu;

        private static bool IsCharKey(Keys c) =>
            (c >= Keys.A && c <= Keys.Z) || (c >= Keys.D0 && c <= Keys.D9) ||
            (c >= Keys.Oem1 && c <= Keys.Oem102) || c == Keys.Oemplus || c == Keys.Oemcomma ||
            c == Keys.OemMinus || c == Keys.OemPeriod;

        private static bool IsNavKey(Keys c) =>
            c is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown;

        // null — клавішу можна призначити; інакше пояснення
        public static string Validate(Keys k)
        {
            var code = k & Keys.KeyCode;
            bool ctrl = (k & Keys.Control) != 0, alt = (k & Keys.Alt) != 0;

            if (code == Keys.None || IsModifierKey(code)) return "Потрібна основна клавіша разом із модифікатором.";
            if (code == Keys.LWin || code == Keys.RWin) return "Клавіші Windows використовувати не можна.";
            if (code == Keys.Escape) return "Esc зарезервовано (скасування).";
            if (code == Keys.Enter && !ctrl && !alt) return "Enter зарезервовано (відкрити).";
            if (alt && code == Keys.F4) return "Alt+F4 закриває вікно Windows.";
            if (alt && code == Keys.Space) return "Alt+Space — системне меню вікна.";
            if (ctrl && alt && IsCharKey(code)) return "Ctrl+Alt+символ використовується розкладками (AltGr) — виберіть інше сполучення.";

            if (code == Keys.Tab) return null;
            if (code >= Keys.F1 && code <= Keys.F12) return null;
            if (ctrl || alt) return null;

            if (IsNavKey(code)) return "Клавіші навігації (стрілки, Home, End, PgUp, PgDn) зарезервовано для списків.";

            switch (code)
            {
                case Keys.Delete:
                case Keys.Insert:
                case Keys.Back:
                case Keys.Space:
                case Keys.Apps:
                case Keys.Add:
                case Keys.Subtract:
                case Keys.Multiply:
                case Keys.Divide:
                    return null;
            }

            return "Без Ctrl або Alt така клавіша заважала б вводу тексту. Додайте Ctrl або Alt.";
        }

        // true — натискання належить полю вводу (його не перехоплюємо)
        public static bool PassesToTextBox(Keys k)
        {
            var code = k & Keys.KeyCode;
            bool ctrl = (k & Keys.Control) != 0, alt = (k & Keys.Alt) != 0;

            if (code >= Keys.F1 && code <= Keys.F24) return false;
            if (code == Keys.Tab) return false;
            if (!ctrl && !alt) return true;       // звичайні клавіші, Shift+клавіші, Backspace, Delete, Insert…

            if (ctrl && !alt)
            {
                switch (code)
                {
                    case Keys.A:
                    case Keys.C:
                    case Keys.X:
                    case Keys.V:
                    case Keys.Z:
                    case Keys.Y:
                    case Keys.Insert:
                    case Keys.Delete:
                    case Keys.Back:
                    case Keys.Left:
                    case Keys.Right:
                    case Keys.Home:
                    case Keys.End:
                        return true;
                }
            }
            return false;
        }

        // ---------- відображення ----------

        public static string DescribeModifiers(Keys k)
        {
            var sb = new StringBuilder();
            if ((k & Keys.Control) != 0) sb.Append("Ctrl+");
            if ((k & Keys.Alt) != 0) sb.Append("Alt+");
            if ((k & Keys.Shift) != 0) sb.Append("Shift+");
            return sb.ToString();
        }

        private static string KeyName(Keys code)
        {
            if (code >= Keys.D0 && code <= Keys.D9) return ((char)('0' + (code - Keys.D0))).ToString();

            return code switch
            {
                Keys.Oemtilde => "`",
                Keys.Oemcomma => ",",
                Keys.OemPeriod => ".",
                Keys.OemMinus => "-",
                Keys.Oemplus => "=",
                Keys.OemQuestion => "/",
                Keys.OemSemicolon => ";",
                Keys.OemQuotes => "'",
                Keys.OemOpenBrackets => "[",
                Keys.OemCloseBrackets => "]",
                Keys.OemPipe => "\\",
                Keys.Add => "Num +",
                Keys.Subtract => "Num −",
                Keys.Multiply => "Num *",
                Keys.Divide => "Num /",
                Keys.PageDown => "PgDn",
                Keys.PageUp => "PgUp",
                Keys.Back => "Backspace",
                Keys.Enter => "Enter",
                Keys.Apps => "Menu",
                Keys.Space => "Space",
                Keys.Delete => "Del",
                Keys.Insert => "Ins",
                _ => code.ToString()
            };
        }

        public static string Describe(Keys k) => DescribeModifiers(k) + KeyName(k & Keys.KeyCode);

        // Змінює набір клавіш команди в словнику змін (якщо збігається зі стандартними — запис зникає)
        public static void SetKeys(IDictionary<string, string> overrides, string id, Keys[] keys)
        {
            var def = Find(id);
            if (def == null) return;

            if (keys.SequenceEqual(def.Defaults)) overrides.Remove(id);
            else overrides[id] = Serialize(keys);
        }
    }
}