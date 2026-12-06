using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Explorer
{
    internal static class UiHelpers
    {
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string subAppName, string subIdList);

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string x, string y);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private const int LVM_GETEDITCONTROL = 0x1018;
        private const int EM_SETSEL = 0x00B1;

        // «Натуральне» порівняння: file2 іде перед file10, як у Провіднику
        public static int NaturalCompare(string a, string b) => StrCmpLogicalW(a, b);

        // Сучасний вигляд виділення та стрілок (стиль Провідника)
        public static void ApplyExplorerTheme(Control c)
        {
            void Apply() { try { SetWindowTheme(c.Handle, "explorer", null); } catch { } }
            if (c.IsHandleCreated) Apply();
            else c.HandleCreated += (s, e) => Apply();
        }

        // Прибирає мерехтіння ListView/TreeView
        public static void EnableDoubleBuffer(Control c)
        {
            typeof(Control)
                .GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(c, true);
        }

        // Під час перейменування виділяє лише ім'я без розширення (як у Провіднику)
        public static void SelectNameInLabelEdit(ListView lv, int length)
        {
            try
            {
                IntPtr edit = SendMessage(lv.Handle, LVM_GETEDITCONTROL, IntPtr.Zero, IntPtr.Zero);
                if (edit != IntPtr.Zero)
                    SendMessage(edit, EM_SETSEL, IntPtr.Zero, (IntPtr)length);
            }
            catch { }
        }

        // Розбір маски: "*.jpg;*.png, readme*"
        public static string[] ParseMasks(string input)
        {
            var parts = (input ?? "").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++) parts[i] = parts[i].Trim();
            return parts;
        }

        // Збіг імені з будь-якою з масок (* і ?), без урахування регістру
        public static bool MatchesMask(string name, string[] masks)
        {
            foreach (var m in masks)
            {
                string mask = m == "*.*" ? "*" : m;
                string pattern = "^" + Regex.Escape(mask).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                if (Regex.IsMatch(name, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    return true;
            }
            return false;
        }

        private const int LVM_SCROLL = 0x1014;

        // Прокрутка списку на dy пікселів (від'ємне — вгору)
        public static void ScrollList(ListView lv, int dy)
        {
            try { SendMessage(lv.Handle, LVM_SCROLL, IntPtr.Zero, (IntPtr)dy); } catch { }
        }

        private const int LVM_GETTOPINDEX = 0x1027;

        // Индекс первой видимой строки списка
        public static int TopIndex(ListView lv)
        {
            try { return (int)SendMessage(lv.Handle, LVM_GETTOPINDEX, IntPtr.Zero, IntPtr.Zero); }
            catch { return 0; }
        }

        // Прокручивает список так, чтобы строка index оказалась вверху
        public static void SetTopIndex(ListView lv, int index)
        {
            try
            {
                if (lv.VirtualListSize <= 0) return;

                int cur = TopIndex(lv);
                if (cur == index) return;

                int rowH = lv.GetItemRect(0).Height;
                if (rowH > 0) ScrollList(lv, (index - cur) * rowH);
            }
            catch { }
        }
    }
}