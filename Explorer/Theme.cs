using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Explorer
{
    internal enum ThemeMode { System, Light, Dark, Aureon }

    // Палітра кольорів теми (record: підтримує «with» для підміни акценту)
    internal sealed record Palette
    {
        public bool IsDark { get; init; }
        public Color Window { get; init; }          // фон вікна
        public Color Surface { get; init; }         // фон панелей і дерева
        public Color Content { get; init; }         // фон списків і перегляду
        public Color ContentActive { get; init; }   // фон списку активної панелі
        public Color Input { get; init; }           // поля вводу
        public Color InputActive { get; init; }     // рядок шляху активної панелі
        public Color Header { get; init; }          // заголовки
        public Color Toolbar { get; init; }
        public Color Menu { get; init; }
        public Color Text { get; init; }
        public Color TextMuted { get; init; }
        public Color Border { get; init; }
        public Color Splitter { get; init; }
        public Color Accent { get; init; }
        public Color Hover { get; init; }
        public Color Pressed { get; init; }
        public Color Marked { get; init; }          // позначені файли (Insert)
        public Color ButtonBg { get; init; }
        public Color TabInactive { get; init; }

        // Змішує кольори: t = 0 — a, t = 1 — b
        public static Color Mix(Color a, Color b, double t) => Color.FromArgb(
            (int)Math.Round(a.R + (b.R - a.R) * t),
            (int)Math.Round(a.G + (b.G - a.G) * t),
            (int)Math.Round(a.B + (b.B - a.B) * t));

        public static readonly Palette Light = new()
        {
            IsDark = false,
            Window = Color.FromArgb(243, 244, 246),
            Surface = Color.FromArgb(248, 249, 250),
            Content = Color.White,
            ContentActive = Color.FromArgb(252, 253, 255),
            Input = Color.FromArgb(250, 251, 252),
            InputActive = Color.FromArgb(242, 247, 255),
            Header = Color.FromArgb(245, 246, 248),
            Toolbar = Color.FromArgb(245, 246, 248),
            Menu = Color.FromArgb(250, 250, 250),
            Text = Color.FromArgb(32, 33, 36),
            TextMuted = Color.FromArgb(110, 115, 125),
            Border = Color.FromArgb(216, 219, 224),
            Splitter = Color.FromArgb(222, 224, 229),
            Accent = Color.FromArgb(0, 120, 212),
            Hover = Color.FromArgb(226, 232, 240),
            Pressed = Color.FromArgb(210, 220, 235),
            Marked = Color.FromArgb(255, 224, 130),
            ButtonBg = Color.FromArgb(240, 241, 243),
            TabInactive = Color.FromArgb(238, 240, 243)
        };

        public static readonly Palette Dark = new()
        {
            IsDark = true,
            Window = Color.FromArgb(28, 29, 32),
            Surface = Color.FromArgb(35, 36, 40),
            Content = Color.FromArgb(26, 27, 30),
            ContentActive = Color.FromArgb(31, 34, 42),
            Input = Color.FromArgb(38, 39, 44),
            InputActive = Color.FromArgb(44, 52, 68),
            Header = Color.FromArgb(39, 40, 44),
            Toolbar = Color.FromArgb(39, 40, 44),
            Menu = Color.FromArgb(35, 36, 40),
            Text = Color.FromArgb(232, 234, 237),
            TextMuted = Color.FromArgb(150, 154, 163),
            Border = Color.FromArgb(56, 58, 64),
            Splitter = Color.FromArgb(48, 50, 56),
            Accent = Color.FromArgb(76, 163, 255),
            Hover = Color.FromArgb(52, 54, 60),
            Pressed = Color.FromArgb(68, 70, 78),
            Marked = Color.FromArgb(96, 80, 24),
            ButtonBg = Color.FromArgb(50, 52, 58),
            TabInactive = Color.FromArgb(38, 39, 43)
        };

        // AUREON: глибокий темно-синій фон і неоновий блакитний акцент
        public static readonly Palette Aureon = new()
        {
            IsDark = true,
            Window = Color.FromArgb(11, 13, 19),
            Surface = Color.FromArgb(16, 19, 27),
            Content = Color.FromArgb(13, 16, 23),
            ContentActive = Color.FromArgb(15, 21, 31),
            Input = Color.FromArgb(19, 23, 33),
            InputActive = Color.FromArgb(17, 34, 46),
            Header = Color.FromArgb(18, 22, 31),
            Toolbar = Color.FromArgb(16, 19, 27),
            Menu = Color.FromArgb(13, 16, 23),
            Text = Color.FromArgb(228, 234, 242),
            TextMuted = Color.FromArgb(124, 136, 158),
            Border = Color.FromArgb(33, 41, 56),
            Splitter = Color.FromArgb(26, 32, 45),
            Accent = Color.FromArgb(0, 229, 255),
            Hover = Color.FromArgb(26, 34, 49),
            Pressed = Color.FromArgb(14, 54, 68),
            Marked = Color.FromArgb(10, 76, 88),
            ButtonBg = Color.FromArgb(24, 30, 42),
            TabInactive = Color.FromArgb(14, 17, 24)
        };
    }

    // Поточна тема застосунку: режим + (необов'язково) свій акцентний колір
    internal static class AppTheme
    {
        public static ThemeMode Mode { get; private set; } = ThemeMode.System;
        public static Color? AccentOverride { get; private set; }
        public static Palette Current { get; private set; } = Palette.Light;
        public static bool IsDark => Current.IsDark;

        public static event Action Changed;

        // Готові акценти для меню
        public static readonly (string Name, Color Color)[] AccentPresets =
        {
            ("Блакитний (AUREON)", Color.FromArgb(0, 229, 255)),
            ("Синій",              Color.FromArgb(56, 139, 253)),
            ("Фіолетовий",         Color.FromArgb(167, 112, 255)),
            ("Рожевий",            Color.FromArgb(255, 94, 160)),
            ("Червоний",           Color.FromArgb(255, 82, 82)),
            ("Помаранчевий",       Color.FromArgb(255, 160, 40)),
            ("Жовтий",             Color.FromArgb(255, 214, 10)),
            ("Зелений",            Color.FromArgb(46, 230, 140))
        };

        public static void SetMode(ThemeMode mode)
        {
            Mode = mode;
            Refresh();
        }

        // null — акцент самої теми
        public static void SetAccent(Color? accent)
        {
            AccentOverride = accent;
            Refresh();
        }

        // Перераховує палітру (також при зміні системної теми)
        public static void Refresh()
        {
            Palette baseP = Mode switch
            {
                ThemeMode.Light => Palette.Light,
                ThemeMode.Dark => Palette.Dark,
                ThemeMode.Aureon => Palette.Aureon,
                _ => SystemUsesDark() ? Palette.Dark : Palette.Light
            };

            var next = AccentOverride is Color a ? Tint(baseP, a) : baseP;
            if (next == Current) return;

            Current = next;
            Changed?.Invoke();
        }

        // Підмішує акцент у похідні кольори (активна панель, натискання, позначення)
        private static Palette Tint(Palette b, Color a) => b with
        {
            Accent = a,
            InputActive = Palette.Mix(b.Input, a, b.IsDark ? 0.22 : 0.14),
            ContentActive = Palette.Mix(b.Content, a, b.IsDark ? 0.06 : 0.04),
            Pressed = Palette.Mix(b.Pressed, a, 0.28),
            Marked = Palette.Mix(b.Content, a, b.IsDark ? 0.35 : 0.42)
        };

        private static bool SystemUsesDark()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            catch { return false; }
        }
    }

    internal static class ThemeManager
    {

        public static void ApplyScrollTheme(Control c) => ApplyNative(c);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string subAppName, string subIdList);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private const int LVM_GETHEADER = 0x101F;

        private static bool rendererInstalled;

        public static void Apply(Control root)
        {
            if (!rendererInstalled)
            {
                // один рендерер на весь застосунок: меню, панелі, контекстні меню
                ToolStripManager.Renderer = new ThemedRenderer();
                rendererInstalled = true;
            }

            ApplyRecursive(root);

            if (root is Form form) ApplyTitleBar(form);
        }

        private static void ApplyRecursive(Control c)
        {
            ApplyTo(c);
            foreach (Control child in c.Controls)
                ApplyRecursive(child);
        }

        private static void ApplyTo(Control c)
        {
            var p = AppTheme.Current;

            switch (c)
            {
                case Form f:
                    f.BackColor = p.Window;
                    f.ForeColor = p.Text;
                    break;

                case ToolStrip ts:
                    ts.BackColor = ts is MenuStrip ? p.Menu : p.Toolbar;
                    ts.ForeColor = p.Text;
                    ts.Invalidate();
                    break;

                case SplitContainer sc:
                    sc.BackColor = p.Splitter;
                    break;

                case TabControl tc:
                    tc.BackColor = p.Surface;
                    tc.ForeColor = p.Text;
                    tc.Invalidate();
                    break;

                case TabPage tp:
                    tp.UseVisualStyleBackColor = false;
                    tp.BackColor = p.Surface;
                    tp.ForeColor = p.Text;
                    break;

                case TextBox tb:
                    tb.BackColor = tb.Multiline ? p.Content : p.Input;
                    tb.ForeColor = p.Text;
                    if (tb.Multiline) ApplyNative(tb);
                    break;

                case ListView lv:
                    lv.BackColor = p.Content;
                    lv.ForeColor = p.Text;
                    ApplyNative(lv);
                    break;

                case TreeView tv:
                    tv.BackColor = p.Surface;
                    tv.ForeColor = p.Text;
                    tv.LineColor = p.Border;
                    ApplyNative(tv);
                    break;

                case ComboBox cb:
                    cb.FlatStyle = FlatStyle.Flat;
                    cb.BackColor = p.Input;
                    cb.ForeColor = p.Text;
                    break;

                case NumericUpDown nud:
                    nud.BackColor = p.Input;
                    nud.ForeColor = p.Text;
                    break;

                case Button b:
                    b.UseVisualStyleBackColor = false;
                    b.FlatStyle = FlatStyle.Flat;
                    b.BackColor = p.ButtonBg;
                    b.ForeColor = p.Text;
                    b.FlatAppearance.BorderColor = p.Border;
                    b.FlatAppearance.MouseOverBackColor = p.Hover;
                    b.FlatAppearance.MouseDownBackColor = p.Pressed;
                    break;

                case CheckBox:
                case RadioButton:
                case Label:
                    c.BackColor = Color.Transparent;
                    c.ForeColor = p.Text;
                    break;

                case PictureBox pb:
                    pb.BackColor = Color.Transparent;
                    break;

                case FlowLayoutPanel:
                case TableLayoutPanel:
                    c.BackColor = Color.Transparent;
                    break;

                case Panel pnl:
                    pnl.BackColor = p.Surface;
                    pnl.ForeColor = p.Text;
                    break;
            }
        }

        // Темні смуги прокручування та заголовки колонок (Windows 10 1903+ / Windows 11)
        private static void ApplyNative(Control c)
        {
            void Set()
            {
                try
                {
                    SetWindowTheme(c.Handle, AppTheme.IsDark ? "DarkMode_Explorer" : "Explorer", null);

                    if (c is ListView lv && lv.View == View.Details)
                    {
                        IntPtr header = SendMessage(lv.Handle, LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero);
                        if (header != IntPtr.Zero)
                            SetWindowTheme(header, AppTheme.IsDark ? "DarkMode_ItemsView" : "ItemsView", null);
                    }
                }
                catch { }
            }

            if (c.IsHandleCreated) Set();
            else c.HandleCreated += (s, e) => Set();
        }

        // Темна/світла системна шапка вікна
        private static void ApplyTitleBar(Form f)
        {
            void Set()
            {
                try
                {
                    int v = AppTheme.IsDark ? 1 : 0;
                    DwmSetWindowAttribute(f.Handle, 20, ref v, sizeof(int));   // Windows 10 20H1+ / 11
                    DwmSetWindowAttribute(f.Handle, 19, ref v, sizeof(int));   // старіші збірки Windows 10
                }
                catch { }
            }

            if (f.IsHandleCreated) Set();
            else f.HandleCreated += (s, e) => Set();
        }
    }

    // Таблиця кольорів для меню та панелей: плоский стиль без градієнтів
    internal sealed class ThemedColorTable : ProfessionalColorTable
    {
        private static Palette P => AppTheme.Current;

        public override Color ToolStripDropDownBackground => P.Menu;
        public override Color MenuBorder => P.Border;
        public override Color MenuItemBorder => P.Hover;
        public override Color MenuItemSelected => P.Hover;
        public override Color MenuItemSelectedGradientBegin => P.Hover;
        public override Color MenuItemSelectedGradientEnd => P.Hover;
        public override Color MenuItemPressedGradientBegin => P.Pressed;
        public override Color MenuItemPressedGradientMiddle => P.Pressed;
        public override Color MenuItemPressedGradientEnd => P.Pressed;
        public override Color MenuStripGradientBegin => P.Menu;
        public override Color MenuStripGradientEnd => P.Menu;

        public override Color ToolStripBorder => P.Border;
        public override Color ToolStripGradientBegin => P.Toolbar;
        public override Color ToolStripGradientMiddle => P.Toolbar;
        public override Color ToolStripGradientEnd => P.Toolbar;
        public override Color ToolStripContentPanelGradientBegin => P.Toolbar;
        public override Color ToolStripContentPanelGradientEnd => P.Toolbar;
        public override Color ToolStripPanelGradientBegin => P.Toolbar;
        public override Color ToolStripPanelGradientEnd => P.Toolbar;
        public override Color StatusStripGradientBegin => P.Toolbar;
        public override Color StatusStripGradientEnd => P.Toolbar;
        public override Color OverflowButtonGradientBegin => P.Toolbar;
        public override Color OverflowButtonGradientMiddle => P.Toolbar;
        public override Color OverflowButtonGradientEnd => P.Toolbar;
        public override Color RaftingContainerGradientBegin => P.Toolbar;
        public override Color RaftingContainerGradientEnd => P.Toolbar;

        public override Color ImageMarginGradientBegin => P.Menu;
        public override Color ImageMarginGradientMiddle => P.Menu;
        public override Color ImageMarginGradientEnd => P.Menu;
        public override Color ImageMarginRevealedGradientBegin => P.Menu;
        public override Color ImageMarginRevealedGradientMiddle => P.Menu;
        public override Color ImageMarginRevealedGradientEnd => P.Menu;

        public override Color SeparatorDark => P.Border;
        public override Color SeparatorLight => P.Menu;
        public override Color GripDark => P.Border;
        public override Color GripLight => P.Menu;

        public override Color ButtonSelectedBorder => P.Border;
        public override Color ButtonSelectedGradientBegin => P.Hover;
        public override Color ButtonSelectedGradientMiddle => P.Hover;
        public override Color ButtonSelectedGradientEnd => P.Hover;
        public override Color ButtonSelectedHighlight => P.Hover;
        public override Color ButtonSelectedHighlightBorder => P.Border;
        public override Color ButtonPressedBorder => P.Border;
        public override Color ButtonPressedGradientBegin => P.Pressed;
        public override Color ButtonPressedGradientMiddle => P.Pressed;
        public override Color ButtonPressedGradientEnd => P.Pressed;
        public override Color ButtonPressedHighlight => P.Pressed;
        public override Color ButtonPressedHighlightBorder => P.Border;
        public override Color ButtonCheckedGradientBegin => P.Pressed;
        public override Color ButtonCheckedGradientMiddle => P.Pressed;
        public override Color ButtonCheckedGradientEnd => P.Pressed;
        public override Color ButtonCheckedHighlight => P.Pressed;
        public override Color ButtonCheckedHighlightBorder => P.Border;

        public override Color CheckBackground => P.Pressed;
        public override Color CheckSelectedBackground => P.Pressed;
        public override Color CheckPressedBackground => P.Pressed;
    }

    internal sealed class ThemedRenderer : ToolStripProfessionalRenderer
    {
        public ThemedRenderer() : base(new ThemedColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            var p = AppTheme.Current;
            e.TextColor = e.Item.Enabled ? p.Text : p.TextMuted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            var p = AppTheme.Current;
            e.ArrowColor = e.Item.Enabled ? p.Text : p.TextMuted;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            var p = AppTheme.Current;
            Color c = e.ToolStrip is ToolStripDropDown || e.ToolStrip is MenuStrip ? p.Menu : p.Toolbar;
            using var b = new SolidBrush(c);
            e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var p = AppTheme.Current;
            using var pen = new Pen(p.Border);

            if (e.ToolStrip is ToolStripDropDown)
                e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            else if (e.ToolStrip is not StatusStrip && e.ToolStrip is not MenuStrip)
                e.Graphics.DrawLine(pen, 0, e.ToolStrip.Height - 1, e.ToolStrip.Width, e.ToolStrip.Height - 1);
        }
    }
}