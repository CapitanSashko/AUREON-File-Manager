using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace Explorer
{
    internal struct TermCell
    {
        public char Ch;
        public int Fg;      // -1 — за замовчуванням; 0..255 — палітра; 0x1000000|RGB — true color
        public int Bg;
        public byte Attr;
    }

    // ===================== Емулятор терміналу (VT100 / xterm) =====================
    internal sealed class TermEmu
    {
        public const byte Bold = 1, Dim = 2, Italic = 4, Underline = 8, Reverse = 16, Strike = 32;
        private static int MaxScrollback => AppSettings.Current.TerminalScrollback;
        private const int TrimBlock = 500;

        private enum St { Ground, Esc, Charset, Csi, Osc, OscEsc, Str, StrEsc }

        private TermCell[][] screen, mainScreen, altScreen;
        private readonly List<TermCell[]> scrollback = new();
        private readonly StringBuilder param = new();
        private readonly StringBuilder osc = new();
        private readonly Decoder decoder = new UTF8Encoding(false).GetDecoder();
        private char[] charBuf = new char[8192];
        private St state = St.Ground;

        private int cx, cy, top, bottom;
        private bool wrapPending, alt, autoWrap = true;
        private int curFg = -1, curBg = -1;
        private byte curAttr;
        private int savedX, savedY, savedFg = -1, savedBg = -1;
        private byte savedAttr;

        public int Cols { get; private set; }
        public int Rows { get; private set; }
        public int CursorX => cx;
        public int CursorY => cy;
        public bool CursorVisible { get; private set; } = true;
        public bool AppCursor { get; private set; }
        public bool BracketedPaste { get; private set; }
        public bool AltScreen => alt;
        public int ScrollbackCount => scrollback.Count;

        public event Action<string> Respond;        // відповіді на запити сервера (позиція курсора, ідентифікація)
        public event Action<string> TitleChanged;
        public event Action<int> LinesTrimmed;      // скільки найстаріших рядків історії видалено

        public TermEmu(int cols, int rows)
        {
            Cols = Math.Max(2, cols);
            Rows = Math.Max(1, rows);
            mainScreen = NewScreen(Cols, Rows);
            screen = mainScreen;
            top = 0;
            bottom = Rows - 1;
        }

        // ---------- доступ для малювання ----------

        // Абсолютний індекс: 0..ScrollbackCount-1 — історія, далі — екран
        public TermCell[] Line(int abs)
        {
            if (abs < 0) return null;
            if (abs < scrollback.Count) return scrollback[abs];

            int r = abs - scrollback.Count;
            return r < Rows ? screen[r] : null;
        }

        // ---------- побудова екрана ----------

        private TermCell Blank() => new TermCell { Ch = ' ', Fg = -1, Bg = curBg, Attr = 0 };

        private TermCell[] NewRow(int cols)
        {
            var row = new TermCell[cols];
            var b = Blank();
            for (int i = 0; i < cols; i++) row[i] = b;
            return row;
        }

        private TermCell[][] NewScreen(int cols, int rows)
        {
            var s = new TermCell[rows][];
            for (int i = 0; i < rows; i++) s[i] = NewRow(cols);
            return s;
        }

        private void PushScrollback(TermCell[] row)
        {
            scrollback.Add(row);
            if (scrollback.Count > MaxScrollback + TrimBlock)
            {
                scrollback.RemoveRange(0, TrimBlock);
                LinesTrimmed?.Invoke(TrimBlock);
            }
        }

        public void ClearScrollback()
        {
            int n = scrollback.Count;
            scrollback.Clear();
            if (n > 0) LinesTrimmed?.Invoke(n);
        }

        // ---------- розмір ----------

        public void Resize(int cols, int rows)
        {
            cols = Math.Max(2, cols);
            rows = Math.Max(1, rows);
            if (cols == Cols && rows == Rows) return;

            int oldRows = Rows;
            int shift = 0;
            if (!alt && rows < oldRows && cy >= rows) shift = cy - rows + 1;   // курсор лишається на екрані

            TermCell[][] Remake(TermCell[][] old, int fromRow)
            {
                var s = NewScreen(cols, rows);
                for (int r = 0; r < rows; r++)
                {
                    int src = r + fromRow;
                    if (src >= oldRows) break;
                    var row = old[src];
                    Array.Copy(row, s[r], Math.Min(row.Length, cols));
                }
                return s;
            }

            for (int i = 0; i < shift; i++) PushScrollback(mainScreen[i]);

            mainScreen = Remake(mainScreen, alt ? 0 : shift);
            if (altScreen != null) altScreen = Remake(altScreen, 0);
            screen = alt ? altScreen : mainScreen;

            Cols = cols;
            Rows = rows;
            cy = Math.Clamp(cy - shift, 0, rows - 1);
            cx = Math.Clamp(cx, 0, cols - 1);
            top = 0;
            bottom = rows - 1;
            wrapPending = false;
        }

        // ---------- вхідні дані ----------

        public void Feed(byte[] data, int count)
        {
            int need = Encoding.UTF8.GetMaxCharCount(count);
            if (charBuf.Length < need) charBuf = new char[need];

            int n = decoder.GetChars(data, 0, count, charBuf, 0, false);
            for (int i = 0; i < n; i++) Process(charBuf[i]);
        }

        public void Feed(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Feed(bytes, bytes.Length);
        }

        private void Process(char c)
        {
            switch (state)
            {
                case St.Ground: Ground(c); break;
                case St.Esc: EscState(c); break;
                case St.Charset: state = St.Ground; break;        // ESC ( B — набір символів, пропускаємо
                case St.Csi: CsiState(c); break;
                case St.Osc: OscState(c); break;
                case St.OscEsc: FinishOsc(); state = St.Ground; break;
                case St.Str:
                    if (c == '\x1b') state = St.StrEsc;
                    else if (c == '\a') state = St.Ground;
                    break;
                case St.StrEsc: state = St.Ground; break;
            }
        }

        private void Ground(char c)
        {
            if (c < ' ' || c == 0x7f)
            {
                Control(c);
                return;
            }
            Print(c);
        }

        private void Control(char c)
        {
            switch (c)
            {
                case '\x1b': state = St.Esc; break;
                case '\r': cx = 0; wrapPending = false; break;
                case '\n':
                case '\v':
                case '\f': LineFeed(); wrapPending = false; break;
                case '\b': if (cx > 0) cx--; wrapPending = false; break;
                case '\t': cx = Math.Min(Cols - 1, (cx / 8 + 1) * 8); wrapPending = false; break;
            }
        }

        private void Print(char c)
        {
            if (wrapPending)
            {
                if (autoWrap) { cx = 0; LineFeed(); }
                wrapPending = false;
            }

            screen[cy][cx] = new TermCell { Ch = c, Fg = curFg, Bg = curBg, Attr = curAttr };

            if (cx >= Cols - 1)
            {
                if (autoWrap) wrapPending = true;
            }
            else cx++;
        }

        // ---------- переведення рядка і прокрутка ----------

        private void LineFeed()
        {
            if (cy == bottom) ScrollUp(1);
            else if (cy < Rows - 1) cy++;
        }

        private void ReverseIndex()
        {
            if (cy == top) ScrollDown(1);
            else if (cy > 0) cy--;
        }

        private void ScrollUp(int n)
        {
            n = Math.Min(n, bottom - top + 1);
            for (int k = 0; k < n; k++)
            {
                var removed = screen[top];
                if (!alt && top == 0) PushScrollback(removed);

                for (int r = top; r < bottom; r++) screen[r] = screen[r + 1];
                screen[bottom] = NewRow(Cols);
            }
        }

        private void ScrollDown(int n)
        {
            n = Math.Min(n, bottom - top + 1);
            for (int k = 0; k < n; k++)
            {
                for (int r = bottom; r > top; r--) screen[r] = screen[r - 1];
                screen[top] = NewRow(Cols);
            }
        }

        // ---------- ESC ----------

        private void EscState(char c)
        {
            state = St.Ground;

            switch (c)
            {
                case '[': param.Clear(); state = St.Csi; break;
                case ']': osc.Clear(); state = St.Osc; break;
                case '(':
                case ')':
                case '*':
                case '+': state = St.Charset; break;
                case 'P':
                case '^':
                case '_':
                case 'X': state = St.Str; break;
                case '7': SaveCursor(); break;
                case '8': RestoreCursor(); break;
                case 'M': ReverseIndex(); break;
                case 'D': LineFeed(); break;
                case 'E': cx = 0; LineFeed(); break;
                case 'c': Reset(); break;
            }
        }

        private void Reset()
        {
            mainScreen = NewScreen(Cols, Rows);
            altScreen = null;
            screen = mainScreen;
            alt = false;
            cx = cy = 0;
            top = 0;
            bottom = Rows - 1;
            curFg = curBg = -1;
            curAttr = 0;
            wrapPending = false;
            autoWrap = true;
            CursorVisible = true;
            AppCursor = false;
            BracketedPaste = false;
        }

        private void SaveCursor()
        {
            savedX = cx; savedY = cy;
            savedFg = curFg; savedBg = curBg; savedAttr = curAttr;
        }

        private void RestoreCursor()
        {
            cx = Math.Clamp(savedX, 0, Cols - 1);
            cy = Math.Clamp(savedY, 0, Rows - 1);
            curFg = savedFg; curBg = savedBg; curAttr = savedAttr;
            wrapPending = false;
        }

        // ---------- OSC (заголовок вікна) ----------

        private void OscState(char c)
        {
            if (c == '\a') { FinishOsc(); state = St.Ground; }
            else if (c == '\x1b') state = St.OscEsc;
            else if (osc.Length < 2048) osc.Append(c);
        }

        private void FinishOsc()
        {
            string s = osc.ToString();
            int i = s.IndexOf(';');
            if (i <= 0) return;

            if (s.Substring(0, i) is "0" or "2")
                TitleChanged?.Invoke(s.Substring(i + 1));
        }

        // ---------- CSI ----------

        private void CsiState(char c)
        {
            if (c >= 0x40 && c <= 0x7E)
            {
                state = St.Ground;
                Csi(c);
            }
            else if (c >= 0x20 && c <= 0x3F)
            {
                if (param.Length < 128) param.Append(c);
            }
            else if (c == '\x1b') state = St.Esc;
            else if (c < ' ') Control(c);
        }

        private static int[] ParseParams(string s, out char prefix, out string inter)
        {
            prefix = '\0';
            inter = "";

            int i = 0;
            if (s.Length > 0 && (s[0] == '?' || s[0] == '>' || s[0] == '=' || s[0] == '<')) { prefix = s[0]; i = 1; }

            var list = new List<int>();
            int cur = -1;
            bool any = false;

            for (; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch >= '0' && ch <= '9')
                {
                    cur = (cur < 0 ? 0 : cur) * 10 + (ch - '0');
                    if (cur > 100000) cur = 100000;
                    any = true;
                }
                else if (ch == ';' || ch == ':')
                {
                    list.Add(cur);
                    cur = -1;
                    any = true;
                }
                else inter += ch;
            }

            if (any) list.Add(cur);
            return list.ToArray();
        }

        private static int P(int[] a, int i, int def) => i < a.Length && a[i] > 0 ? a[i] : def;
        private static int PZ(int[] a, int i) => i < a.Length && a[i] >= 0 ? a[i] : 0;

        private void Csi(char final)
        {
            var p = ParseParams(param.ToString(), out char prefix, out string inter);
            if (inter.Length > 0) return;   // CSI … SP q (стиль курсора), CSI ! p тощо — ігноруємо

            switch (final)
            {
                case 'A': { int n = P(p, 0, 1); int min = cy >= top ? top : 0; cy = Math.Max(min, cy - n); wrapPending = false; break; }
                case 'B':
                case 'e': { int n = P(p, 0, 1); int max = cy <= bottom ? bottom : Rows - 1; cy = Math.Min(max, cy + n); wrapPending = false; break; }
                case 'C':
                case 'a': cx = Math.Min(Cols - 1, cx + P(p, 0, 1)); wrapPending = false; break;
                case 'D': cx = Math.Max(0, cx - P(p, 0, 1)); wrapPending = false; break;
                case 'E': cx = 0; cy = Math.Min(Rows - 1, cy + P(p, 0, 1)); wrapPending = false; break;
                case 'F': cx = 0; cy = Math.Max(0, cy - P(p, 0, 1)); wrapPending = false; break;
                case 'G':
                case '`': cx = Math.Clamp(P(p, 0, 1) - 1, 0, Cols - 1); wrapPending = false; break;
                case 'H':
                case 'f':
                    cy = Math.Clamp(P(p, 0, 1) - 1, 0, Rows - 1);
                    cx = Math.Clamp(P(p, 1, 1) - 1, 0, Cols - 1);
                    wrapPending = false;
                    break;
                case 'd': cy = Math.Clamp(P(p, 0, 1) - 1, 0, Rows - 1); wrapPending = false; break;
                case 'J': EraseDisplay(PZ(p, 0)); break;
                case 'K': EraseLine(PZ(p, 0)); break;
                case 'L': InsertLines(P(p, 0, 1)); break;
                case 'M': DeleteLines(P(p, 0, 1)); break;
                case 'P': DeleteChars(P(p, 0, 1)); break;
                case '@': InsertChars(P(p, 0, 1)); break;
                case 'X': EraseChars(P(p, 0, 1)); break;
                case 'S': ScrollUp(P(p, 0, 1)); break;
                case 'T': ScrollDown(P(p, 0, 1)); break;
                case 'm': Sgr(p); break;
                case 'r':
                    {
                        int t = P(p, 0, 1) - 1, b = P(p, 1, Rows) - 1;
                        if (t < b && b < Rows) { top = t; bottom = b; }
                        else { top = 0; bottom = Rows - 1; }
                        cx = 0; cy = 0; wrapPending = false;
                        break;
                    }
                case 's': SaveCursor(); break;
                case 'u': RestoreCursor(); break;
                case 'h': SetModes(p, prefix, true); break;
                case 'l': SetModes(p, prefix, false); break;
                case 'n':
                    if (prefix == '\0')
                    {
                        int q = PZ(p, 0);
                        if (q == 5) Respond?.Invoke("\x1b[0n");
                        else if (q == 6) Respond?.Invoke($"\x1b[{cy + 1};{cx + 1}R");
                    }
                    break;
                case 'c':
                    if (prefix == '>') Respond?.Invoke("\x1b[>0;0;0c");
                    else if (prefix == '\0' || prefix == '?') Respond?.Invoke("\x1b[?1;2c");
                    break;
            }
        }

        private void SetModes(int[] p, char prefix, bool on)
        {
            foreach (int mode in p)
            {
                if (prefix != '?') continue;

                switch (mode)
                {
                    case 1: AppCursor = on; break;
                    case 7: autoWrap = on; break;
                    case 25: CursorVisible = on; break;
                    case 47:
                    case 1047: SetAlt(on, false); break;
                    case 1049: SetAlt(on, true); break;
                    case 2004: BracketedPaste = on; break;
                }
            }
        }

        private void SetAlt(bool on, bool saveRestore)
        {
            if (on == alt) return;

            if (on)
            {
                if (saveRestore) SaveCursor();
                altScreen = NewScreen(Cols, Rows);
                screen = altScreen;
                alt = true;
            }
            else
            {
                screen = mainScreen;
                alt = false;
                if (saveRestore) RestoreCursor();
            }

            top = 0;
            bottom = Rows - 1;
            wrapPending = false;
        }

        private void Sgr(int[] p)
        {
            if (p.Length == 0) { curFg = curBg = -1; curAttr = 0; return; }

            for (int i = 0; i < p.Length; i++)
            {
                int v = p[i] < 0 ? 0 : p[i];

                switch (v)
                {
                    case 0: curFg = curBg = -1; curAttr = 0; break;
                    case 1: curAttr |= Bold; break;
                    case 2: curAttr |= Dim; break;
                    case 3: curAttr |= Italic; break;
                    case 4: curAttr |= Underline; break;
                    case 7: curAttr |= Reverse; break;
                    case 9: curAttr |= Strike; break;
                    case 22: curAttr &= unchecked((byte)~(Bold | Dim)); break;
                    case 23: curAttr &= unchecked((byte)~Italic); break;
                    case 24: curAttr &= unchecked((byte)~Underline); break;
                    case 27: curAttr &= unchecked((byte)~Reverse); break;
                    case 29: curAttr &= unchecked((byte)~Strike); break;
                    case 39: curFg = -1; break;
                    case 49: curBg = -1; break;
                    case 38:
                    case 48:
                        {
                            bool fg = v == 38;
                            if (i + 2 < p.Length && p[i + 1] == 5)
                            {
                                int idx = Math.Clamp(p[i + 2], 0, 255);
                                if (fg) curFg = idx; else curBg = idx;
                                i += 2;
                            }
                            else if (i + 4 < p.Length && p[i + 1] == 2)
                            {
                                int rgb = 0x1000000 | (Math.Clamp(p[i + 2], 0, 255) << 16) |
                                          (Math.Clamp(p[i + 3], 0, 255) << 8) | Math.Clamp(p[i + 4], 0, 255);
                                if (fg) curFg = rgb; else curBg = rgb;
                                i += 4;
                            }
                            break;
                        }
                    default:
                        if (v >= 30 && v <= 37) curFg = v - 30;
                        else if (v >= 40 && v <= 47) curBg = v - 40;
                        else if (v >= 90 && v <= 97) curFg = v - 90 + 8;
                        else if (v >= 100 && v <= 107) curBg = v - 100 + 8;
                        break;
                }
            }
        }

        // ---------- стирання та редагування ----------

        private void Erase(int row, int from, int to)
        {
            var line = screen[row];
            var b = Blank();
            for (int i = Math.Max(0, from); i <= Math.Min(to, Cols - 1); i++) line[i] = b;
        }

        private void EraseDisplay(int mode)
        {
            switch (mode)
            {
                case 0:
                    Erase(cy, cx, Cols - 1);
                    for (int r = cy + 1; r < Rows; r++) Erase(r, 0, Cols - 1);
                    break;
                case 1:
                    for (int r = 0; r < cy; r++) Erase(r, 0, Cols - 1);
                    Erase(cy, 0, cx);
                    break;
                case 3:
                    ClearScrollback();
                    goto default;
                case 2:
                default:
                    for (int r = 0; r < Rows; r++) Erase(r, 0, Cols - 1);
                    break;
            }
        }

        private void EraseLine(int mode)
        {
            switch (mode)
            {
                case 0: Erase(cy, cx, Cols - 1); break;
                case 1: Erase(cy, 0, cx); break;
                default: Erase(cy, 0, Cols - 1); break;
            }
        }

        private void InsertLines(int n)
        {
            if (cy < top || cy > bottom) return;
            n = Math.Min(n, bottom - cy + 1);
            for (int k = 0; k < n; k++)
            {
                for (int r = bottom; r > cy; r--) screen[r] = screen[r - 1];
                screen[cy] = NewRow(Cols);
            }
            cx = 0;
        }

        private void DeleteLines(int n)
        {
            if (cy < top || cy > bottom) return;
            n = Math.Min(n, bottom - cy + 1);
            for (int k = 0; k < n; k++)
            {
                for (int r = cy; r < bottom; r++) screen[r] = screen[r + 1];
                screen[bottom] = NewRow(Cols);
            }
            cx = 0;
        }

        private void DeleteChars(int n)
        {
            var line = screen[cy];
            n = Math.Min(n, Cols - cx);
            Array.Copy(line, cx + n, line, cx, Cols - cx - n);
            var b = Blank();
            for (int i = Cols - n; i < Cols; i++) line[i] = b;
            wrapPending = false;
        }

        private void InsertChars(int n)
        {
            var line = screen[cy];
            n = Math.Min(n, Cols - cx);
            Array.Copy(line, cx, line, cx + n, Cols - cx - n);
            var b = Blank();
            for (int i = cx; i < cx + n; i++) line[i] = b;
            wrapPending = false;
        }

        private void EraseChars(int n) => Erase(cy, cx, cx + n - 1);
    }

    // ===================== Палітра =====================
    internal static class TermPalette
    {
        private static readonly Color[] Dark =
        {
            Color.FromArgb(0, 0, 0), Color.FromArgb(205, 49, 49), Color.FromArgb(13, 188, 121), Color.FromArgb(229, 229, 16),
            Color.FromArgb(36, 114, 200), Color.FromArgb(188, 63, 188), Color.FromArgb(17, 168, 205), Color.FromArgb(229, 229, 229),
            Color.FromArgb(102, 102, 102), Color.FromArgb(241, 76, 76), Color.FromArgb(35, 209, 139), Color.FromArgb(245, 245, 67),
            Color.FromArgb(59, 142, 234), Color.FromArgb(214, 112, 214), Color.FromArgb(41, 184, 219), Color.FromArgb(255, 255, 255)
        };

        private static readonly Color[] Light =
        {
            Color.FromArgb(0, 0, 0), Color.FromArgb(205, 49, 49), Color.FromArgb(0, 150, 0), Color.FromArgb(148, 152, 0),
            Color.FromArgb(4, 81, 165), Color.FromArgb(188, 5, 188), Color.FromArgb(5, 152, 188), Color.FromArgb(85, 85, 85),
            Color.FromArgb(102, 102, 102), Color.FromArgb(205, 49, 49), Color.FromArgb(20, 160, 20), Color.FromArgb(160, 165, 0),
            Color.FromArgb(4, 81, 165), Color.FromArgb(188, 5, 188), Color.FromArgb(5, 152, 188), Color.FromArgb(165, 165, 165)
        };

        public static Color Indexed(int i)
        {
            if (i < 16) return (AppTheme.IsDark ? Dark : Light)[i];

            if (i < 232)
            {
                int n = i - 16;
                int[] lv = { 0, 95, 135, 175, 215, 255 };
                return Color.FromArgb(lv[n / 36], lv[(n / 6) % 6], lv[n % 6]);
            }

            int g = 8 + (i - 232) * 10;
            return Color.FromArgb(g, g, g);
        }

        public static Color Resolve(int c, bool fg)
        {
            var p = AppTheme.Current;
            if (c == -1) return fg ? p.Text : p.Content;
            if ((c & 0x1000000) != 0) return Color.FromArgb((c >> 16) & 255, (c >> 8) & 255, c & 255);
            return Indexed(c & 255);
        }
    }

    // ===================== Елемент відображення =====================
    internal sealed class TerminalView : Control
    {
        private const int Pad = 6;

        private readonly TermEmu emu;
        private readonly ConcurrentQueue<byte[]> incoming = new();
        private readonly System.Windows.Forms.Timer pump = new() { Interval = 15 };
        private readonly Font[] fonts = new Font[4];
        private readonly StringBuilder runSb = new();

        private float fontSize = (float)AppSettings.Current.TerminalFontSize;
        private int cellW = 8, cellH = 16;
        private int scrollOffset;
        private bool selecting;
        private (int Line, int Col)? selAnchor, selActive;
        private char pendingHigh;

        // Передає введення на сервер
        public Action<string> SendText { get; set; }
        public bool SessionEnded { get; set; }
        public string Title { get; private set; } = "";

        public event Action<int, int, int, int> TerminalResized;   // cols, rows, widthPx, heightPx
        public event Action TitleChanged;
        public event Action CloseRequested;
        public event Action ToggleRequested;

        public (int Cols, int Rows, int W, int H) GridSize => (emu.Cols, emu.Rows, Width, Height);

        public TerminalView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            Cursor = Cursors.IBeam;

            emu = new TermEmu(80, 24);
            emu.Respond += s => SendText?.Invoke(s);
            emu.TitleChanged += t => { Title = t; TitleChanged?.Invoke(); };
            emu.LinesTrimmed += n =>
            {
                if (selAnchor.HasValue) selAnchor = (selAnchor.Value.Line - n, selAnchor.Value.Col);
                if (selActive.HasValue) selActive = (selActive.Value.Line - n, selActive.Value.Col);
                if (selAnchor.HasValue && selAnchor.Value.Line < 0) { selAnchor = null; selActive = null; }
            };

            pump.Tick += (s, e) => Pump();
            pump.Start();

            Menu();
            MeasureFont();
        }

        // ---------- шрифт і сітка ----------

        private Font GetFont(bool bold, bool italic)
        {
            int k = (bold ? 1 : 0) | (italic ? 2 : 0);
            return fonts[k] ??= new Font("Consolas", fontSize,
                (bold ? FontStyle.Bold : FontStyle.Regular) | (italic ? FontStyle.Italic : FontStyle.Regular));
        }

        private void MeasureFont()
        {
            for (int i = 0; i < fonts.Length; i++) { fonts[i]?.Dispose(); fonts[i] = null; }

            var f = GetFont(false, false);
            var sz = TextRenderer.MeasureText("W", f, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            cellW = Math.Max(4, sz.Width);
            cellH = Math.Max(8, f.Height);
        }

        private void RecalcGrid()
        {
            int cols = Math.Max(20, (ClientSize.Width - Pad * 2) / cellW);
            int rows = Math.Max(4, (ClientSize.Height - Pad) / cellH);

            if (cols == emu.Cols && rows == emu.Rows) return;

            emu.Resize(cols, rows);
            scrollOffset = Math.Clamp(scrollOffset, 0, emu.ScrollbackCount);
            TerminalResized?.Invoke(cols, rows, Width, Height);
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (IsHandleCreated || Width > 0) RecalcGrid();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RecalcGrid();
        }

        // ---------- дані ----------

        public void Feed(byte[] data, int count)
        {
            var copy = new byte[count];
            Buffer.BlockCopy(data, 0, copy, 0, count);
            incoming.Enqueue(copy);
        }

        // Локальне повідомлення в терміналі (UI-потік)
        public void Local(string text)
        {
            emu.Feed(text);
            Invalidate();
        }

        private void Pump()
        {
            bool any = false;
            int budget = 256 * 1024;

            while (budget > 0 && incoming.TryDequeue(out var chunk))
            {
                emu.Feed(chunk, chunk.Length);
                budget -= chunk.Length;
                any = true;
            }

            if (any)
            {
                if (scrollOffset > 0 && emu.AltScreen) scrollOffset = 0;
                Invalidate();
            }
        }

        // ---------- малювання ----------

        private bool IsSelected(int abs, int col)
        {
            if (!selAnchor.HasValue || !selActive.HasValue) return false;

            var (s, e) = Ordered();
            if (abs < s.Line || abs > e.Line) return false;
            if (abs == s.Line && col < s.Col) return false;
            if (abs == e.Line && col > e.Col) return false;
            return true;
        }

        private ((int Line, int Col) S, (int Line, int Col) E) Ordered()
        {
            var a = selAnchor.Value;
            var b = selActive.Value;
            bool swap = a.Line > b.Line || (a.Line == b.Line && a.Col > b.Col);
            return swap ? (b, a) : (a, b);
        }

        public bool HasSelection => selAnchor.HasValue && selActive.HasValue &&
                                    !(selAnchor.Value.Line == selActive.Value.Line && selAnchor.Value.Col == selActive.Value.Col);

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Content);

            int offset = emu.AltScreen ? 0 : scrollOffset;
            int firstAbs = emu.ScrollbackCount - offset;
            Color selBg = Palette.Mix(p.Content, p.Accent, 0.45);

            for (int r = 0; r < emu.Rows; r++)
            {
                int y = Pad / 2 + r * cellH;
                if (y + cellH < e.ClipRectangle.Top || y > e.ClipRectangle.Bottom) continue;

                DrawRow(g, emu.Line(firstAbs + r), firstAbs + r, y, p, selBg);
            }

            // курсор
            if (emu.CursorVisible && offset == 0 && emu.CursorY < emu.Rows)
            {
                var rect = new Rectangle(Pad + emu.CursorX * cellW, Pad / 2 + emu.CursorY * cellH, cellW, cellH);
                if (Focused)
                {
                    using var cb = new SolidBrush(p.Accent);
                    g.FillRectangle(cb, rect);

                    var line = emu.Line(emu.ScrollbackCount + emu.CursorY);
                    if (line != null && emu.CursorX < line.Length && line[emu.CursorX].Ch > ' ')
                        TextRenderer.DrawText(g, line[emu.CursorX].Ch.ToString(), GetFont(false, false), rect.Location,
                            p.Content, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.Top);
                }
                else
                {
                    using var pen = new Pen(p.Accent);
                    g.DrawRectangle(pen, rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
                }
            }

            // показник положення в історії
            if (offset > 0 && emu.ScrollbackCount > 0)
            {
                int total = emu.ScrollbackCount + emu.Rows;
                int h = Math.Max(20, Height * emu.Rows / total);
                int yThumb = (int)((long)(Height - h) * (emu.ScrollbackCount - offset) / Math.Max(1, emu.ScrollbackCount));
                using var tb = new SolidBrush(Color.FromArgb(120, p.TextMuted));
                g.FillRectangle(tb, Width - 5, yThumb, 3, h);

                TextRenderer.DrawText(g, "↓ Shift+PgDn — до кінця", Font,
                    new Rectangle(0, Height - cellH - 4, Width - 12, cellH), p.TextMuted,
                    TextFormatFlags.Right | TextFormatFlags.NoPadding);
            }
        }

        private void DrawRow(Graphics g, TermCell[] line, int abs, int y, Palette p, Color selBg)
        {
            int cols = emu.Cols;
            int i = 0;

            while (i < cols)
            {
                TermCell cell = line != null && i < line.Length ? line[i] : new TermCell { Ch = ' ', Fg = -1, Bg = -1 };
                bool sel = IsSelected(abs, i);
                Resolve(cell, sel, p, selBg, out Color fg, out Color bg, out bool bold, out bool italic, out byte attr);

                // збираємо рядок однакового вигляду
                runSb.Clear();
                runSb.Append(cell.Ch == '\0' ? ' ' : cell.Ch);
                int j = i + 1;

                while (j < cols)
                {
                    TermCell c2 = line != null && j < line.Length ? line[j] : new TermCell { Ch = ' ', Fg = -1, Bg = -1 };
                    bool sel2 = IsSelected(abs, j);
                    Resolve(c2, sel2, p, selBg, out Color fg2, out Color bg2, out bool b2, out bool i2, out byte a2);

                    if (fg2 != fg || bg2 != bg || b2 != bold || i2 != italic || (a2 & TermEmu.Underline) != (attr & TermEmu.Underline)) break;

                    runSb.Append(c2.Ch == '\0' ? ' ' : c2.Ch);
                    j++;
                }

                int x = Pad + i * cellW;
                int w = (j - i) * cellW;

                if (bg != p.Content)
                {
                    using var bb = new SolidBrush(bg);
                    g.FillRectangle(bb, x, y, w, cellH);
                }

                string text = runSb.ToString();
                if (text.Trim().Length > 0)
                    TextRenderer.DrawText(g, text, GetFont(bold, italic), new Point(x, y), fg,
                        TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.Top);

                if ((attr & TermEmu.Underline) != 0)
                {
                    using var pen = new Pen(fg);
                    g.DrawLine(pen, x, y + cellH - 2, x + w, y + cellH - 2);
                }

                i = j;
            }
        }

        private static void Resolve(TermCell c, bool selected, Palette p, Color selBg,
            out Color fg, out Color bg, out bool bold, out bool italic, out byte attr)
        {
            attr = c.Attr;
            bold = (attr & TermEmu.Bold) != 0;
            italic = (attr & TermEmu.Italic) != 0;

            int fi = c.Fg;
            if (bold && fi >= 0 && fi < 8) fi += 8;   // класична поведінка: жирний + колір 0–7 = яскравий колір

            fg = TermPalette.Resolve(fi, true);
            bg = TermPalette.Resolve(c.Bg, false);

            if ((attr & TermEmu.Reverse) != 0)
            {
                var t = fg; fg = bg; bg = t;
                if (c.Bg == -1) bg = p.Text;       // інверсія кольорів за замовчуванням
                if (c.Fg == -1) fg = p.Content;
            }

            if ((attr & TermEmu.Dim) != 0) fg = Palette.Mix(fg, bg, 0.5);
            if (selected) bg = selBg;
        }

        // ---------- введення з клавіатури ----------

        protected override bool IsInputKey(Keys keyData) => true;
        protected override bool IsInputChar(char charCode) => true;

        private void Send(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            scrollOffset = 0;
            ClearSelection();
            SendText?.Invoke(s);
            Invalidate();
        }

        private static int ModParam(bool shift, bool alt, bool ctrl) =>
            1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);

        private static char? KeyToChar(Keys key, bool shift)
        {
            if (key >= Keys.A && key <= Keys.Z) return (char)((shift ? 'A' : 'a') + (key - Keys.A));
            if (key >= Keys.D0 && key <= Keys.D9 && !shift) return (char)('0' + (key - Keys.D0));
            return key switch
            {
                Keys.OemMinus => shift ? '_' : '-',
                Keys.Oemplus => shift ? '+' : '=',
                Keys.Oemcomma => shift ? '<' : ',',
                Keys.OemPeriod => shift ? '>' : '.',
                Keys.OemQuestion => shift ? '?' : '/',
                Keys.OemSemicolon => shift ? ':' : ';',
                Keys.OemQuotes => shift ? '"' : '\'',
                Keys.OemOpenBrackets => shift ? '{' : '[',
                Keys.OemCloseBrackets => shift ? '}' : ']',
                Keys.OemPipe => shift ? '|' : '\\',
                Keys.Space => ' ',
                _ => null
            };
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            return HandleKey(keyData) || base.ProcessCmdKey(ref msg, keyData);
        }

        private bool HandleKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            bool ctrl = (keyData & Keys.Control) != 0;
            bool alt = (keyData & Keys.Alt) != 0;
            bool shift = (keyData & Keys.Shift) != 0;

            if (key == Keys.ControlKey || key == Keys.ShiftKey || key == Keys.Menu || key == Keys.LWin || key == Keys.RWin)
                return false;

            // ----- команди самого терміналу -----
            if (ctrl && shift && key == Keys.C) { Copy(); return true; }
            if ((ctrl && shift && key == Keys.V) || (shift && !ctrl && key == Keys.Insert)) { Paste(); return true; }
            if (ctrl && !shift && key == Keys.Insert) { Copy(); return true; }
            if (ctrl && !alt && key == Keys.Oemtilde) { ToggleRequested?.Invoke(); return true; }
            if (alt && key == Keys.F4) return false;          // закриття вікна лишається системним
            if (shift && !ctrl && key == Keys.PageUp) { ScrollLines(emu.Rows - 1); return true; }
            if (shift && !ctrl && key == Keys.PageDown) { ScrollLines(-(emu.Rows - 1)); return true; }

            if (ctrl && !shift && !alt && key == Keys.C && HasSelection)
            {
                Copy();
                ClearSelection();
                Invalidate();
                return true;
            }

            // сесію завершено: Enter закриває вкладку
            if (SessionEnded)
            {
                if (key == Keys.Enter) CloseRequested?.Invoke();
                return key == Keys.Enter || key == Keys.Escape;
            }

            bool mod = shift || alt || ctrl;
            int m = ModParam(shift, alt, ctrl);
            string seq = null;

            string Arrow(char c) => mod ? $"\x1b[1;{m}{c}" : (emu.AppCursor ? "\x1bO" + c : "\x1b[" + c);
            string Tilde(int n) => mod ? $"\x1b[{n};{m}~" : $"\x1b[{n}~";
            string Fn(int n, char ss3) => mod ? $"\x1b[1;{m}{ss3}" : "\x1bO" + ss3;

            switch (key)
            {
                case Keys.Up: seq = Arrow('A'); break;
                case Keys.Down: seq = Arrow('B'); break;
                case Keys.Right: seq = Arrow('C'); break;
                case Keys.Left: seq = Arrow('D'); break;
                case Keys.Home: seq = mod ? $"\x1b[1;{m}H" : (emu.AppCursor ? "\x1bOH" : "\x1b[H"); break;
                case Keys.End: seq = mod ? $"\x1b[1;{m}F" : (emu.AppCursor ? "\x1bOF" : "\x1b[F"); break;
                case Keys.Insert: seq = Tilde(2); break;
                case Keys.Delete: seq = Tilde(3); break;
                case Keys.PageUp: seq = Tilde(5); break;
                case Keys.PageDown: seq = Tilde(6); break;
                case Keys.F1: seq = Fn(1, 'P'); break;
                case Keys.F2: seq = Fn(2, 'Q'); break;
                case Keys.F3: seq = Fn(3, 'R'); break;
                case Keys.F4: seq = Fn(4, 'S'); break;
                case Keys.F5: seq = Tilde(15); break;
                case Keys.F6: seq = Tilde(17); break;
                case Keys.F7: seq = Tilde(18); break;
                case Keys.F8: seq = Tilde(19); break;
                case Keys.F9: seq = Tilde(20); break;
                case Keys.F10: seq = Tilde(21); break;
                case Keys.F11: seq = Tilde(23); break;
                case Keys.F12: seq = Tilde(24); break;
                case Keys.Back: seq = ctrl ? "\x08" : (alt ? "\x1b\x7f" : "\x7f"); break;
                case Keys.Tab: seq = shift ? "\x1b[Z" : (alt ? "\x1b\t" : "\t"); break;
                case Keys.Enter: seq = alt ? "\x1b\r" : "\r"; break;
                case Keys.Escape: seq = "\x1b"; break;
            }

            if (seq != null) { Send(seq); return true; }

            // Ctrl+символ → керуючий код (AltGr = Ctrl+Alt: це звичайний символ, його принесе KeyPress)
            if (ctrl && !alt)
            {
                if (key >= Keys.A && key <= Keys.Z) { Send(((char)(key - Keys.A + 1)).ToString()); return true; }

                switch (key)
                {
                    case Keys.Space:
                    case Keys.D2: Send("\0"); return true;
                    case Keys.OemOpenBrackets: Send("\x1b"); return true;
                    case Keys.OemPipe: Send("\x1c"); return true;
                    case Keys.OemCloseBrackets: Send("\x1d"); return true;
                    case Keys.D6: Send("\x1e"); return true;
                    case Keys.OemMinus: Send("\x1f"); return true;
                }
            }

            // Alt+символ → ESC + символ (Alt+B, Alt+F, Alt+. тощо)
            if (alt && !ctrl)
            {
                var ch = KeyToChar(key, shift);
                if (ch.HasValue) { Send("\x1b" + ch.Value); return true; }
            }

            return false;
        }

        // Звичайні символи (включно з розкладками, AltGr, IME)
        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (SessionEnded) { e.Handled = true; return; }

            char c = e.KeyChar;

            if (char.IsHighSurrogate(c)) { pendingHigh = c; e.Handled = true; return; }
            if (char.IsLowSurrogate(c) && pendingHigh != '\0')
            {
                Send(new string(new[] { pendingHigh, c }));
                pendingHigh = '\0';
                e.Handled = true;
                return;
            }

            if (c >= ' ' && c != 0x7f)
            {
                Send(c.ToString());
                e.Handled = true;
            }
        }

        // ---------- виділення, копіювання, вставка ----------

        private void ClearSelection()
        {
            selAnchor = selActive = null;
        }

        private (int Line, int Col) CellAt(Point pt)
        {
            int offset = emu.AltScreen ? 0 : scrollOffset;
            int row = Math.Clamp((pt.Y - Pad / 2) / cellH, 0, emu.Rows - 1);
            int col = Math.Clamp((pt.X - Pad) / cellW, 0, emu.Cols - 1);
            return (emu.ScrollbackCount - offset + row, col);
        }

        public string SelectedText()
        {
            if (!HasSelection) return "";

            var (s, e) = Ordered();
            var sb = new StringBuilder();

            for (int abs = s.Line; abs <= e.Line; abs++)
            {
                var line = emu.Line(abs);
                var row = new StringBuilder();
                int c0 = abs == s.Line ? s.Col : 0;
                int c1 = abs == e.Line ? e.Col : emu.Cols - 1;

                for (int c = c0; c <= c1; c++)
                    row.Append(line != null && c < line.Length ? (line[c].Ch == '\0' ? ' ' : line[c].Ch) : ' ');

                sb.Append(row.ToString().TrimEnd());
                if (abs < e.Line) sb.Append('\n');
            }

            return sb.ToString();
        }

        public void Copy()
        {
            string t = SelectedText();
            if (t.Length == 0) return;

            try { Clipboard.SetText(t); } catch { }
        }

        public void Paste()
        {
            if (SessionEnded) return;

            string text;
            try { text = Clipboard.ContainsText() ? Clipboard.GetText(TextDataFormat.UnicodeText) : ""; }
            catch { return; }

            if (text.Length == 0) return;

            text = text.Replace("\r\n", "\r").Replace('\n', '\r');

            // вставка кількох рядків без bracketed paste може виконати команди — підтверджуємо
            if (text.Contains('\r') && text.TrimEnd('\r').Contains('\r') && !emu.BracketedPaste && !emu.BracketedPaste && AppSettings.Current.TerminalConfirmMultiPaste)
            {
                int lines = text.Split('\r').Length;
                if (Dialogs.Show(FindForm(), $"Вставити {lines} рядків? Кожен рядок буде виконано як окрему команду.",
                        "Вставка", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;
            }

            if (emu.BracketedPaste) text = "\x1b[200~" + text + "\x1b[201~";
            Send(text);
        }

        public void SelectAllVisible()
        {
            int first = emu.ScrollbackCount - (emu.AltScreen ? 0 : scrollOffset);
            selAnchor = (first, 0);
            selActive = (first + emu.Rows - 1, emu.Cols - 1);
            Invalidate();
        }

        public void ClearScreen()
        {
            emu.Feed("\x1b[3J\x1b[2J\x1b[H");
            scrollOffset = 0;
            Invalidate();
        }

        private void ScrollLines(int delta)
        {
            if (emu.AltScreen) return;

            int next = Math.Clamp(scrollOffset + delta, 0, emu.ScrollbackCount);
            if (next != scrollOffset) { scrollOffset = next; Invalidate(); }
        }

        private void Menu()
        {
            var m = new ContextMenuStrip();
            m.Items.Add("Копіювати", null, (s, e) => Copy());
            m.Items.Add("Вставити", null, (s, e) => Paste());
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Виділити все на екрані", null, (s, e) => SelectAllVisible());
            m.Items.Add("Очистити екран та історію", null, (s, e) => ClearScreen());
            ContextMenuStrip = m;
        }

        // ---------- миша ----------

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();

            if (e.Button == MouseButtons.Left)
            {
                var c = CellAt(e.Location);

                if (e.Clicks == 2)
                {
                    SelectWord(c);
                    return;
                }

                selAnchor = c;
                selActive = c;
                selecting = true;
                Invalidate();
            }
            else if (e.Button == MouseButtons.Middle)
            {
                Paste();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!selecting) return;

            selActive = CellAt(e.Location);

            // автопрокрутка біля країв
            if (e.Y < 0) ScrollLines(1);
            else if (e.Y > Height) ScrollLines(-1);

            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            selecting = false;
        }

        private void SelectWord((int Line, int Col) c)
        {
            var line = emu.Line(c.Line);
            if (line == null) return;

            bool Word(int i) => i >= 0 && i < line.Length && !char.IsWhiteSpace(line[i].Ch) && line[i].Ch != '\0';
            if (!Word(c.Col)) return;

            int a = c.Col, b = c.Col;
            while (Word(a - 1)) a--;
            while (Word(b + 1)) b++;

            selAnchor = (c.Line, a);
            selActive = (c.Line, b);
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);

            if ((ModifierKeys & Keys.Control) != 0)
            {
                // масштаб шрифту
                fontSize = Math.Clamp(fontSize + (e.Delta > 0 ? 1 : -1), 7f, 28f);
                MeasureFont();
                RecalcGrid();
                Invalidate();
                return;
            }

            int lines = 3 * Math.Sign(e.Delta);

            if (emu.AltScreen)
            {
                // vim, less, man: колесо прокручує стрілками
                string key = lines > 0 ? "\x1b[A" : "\x1b[B";
                for (int i = 0; i < Math.Abs(lines); i++) SendText?.Invoke(key);
            }
            else ScrollLines(lines);
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                pump.Stop();
                pump.Dispose();
                foreach (var f in fonts) f?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}