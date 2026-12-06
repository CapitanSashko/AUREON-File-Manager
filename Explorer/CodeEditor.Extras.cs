using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace Explorer
{
    internal sealed partial class CodeEditor
    {
        // ===================== Автозакриття дужок і лапок =====================
        private const string OpenChars = "([{\"'`";
        private const string CloseChars = ")]}\"'`";

        private bool AutoCloseOn => AppSettings.Current.EditorAutoClose && language.Id is not ("plain" or "log");

        // true — символ оброблено (парою, обгортанням виділення або перестрибуванням)
        private bool TryAutoClose(char c)
        {
            if (!AutoCloseOn) return false;

            int oi = OpenChars.IndexOf(c);
            int ci = CloseChars.IndexOf(c);
            if (oi < 0 && ci < 0) return false;

            string s = lines[caret.Line];
            bool quote = c is '"' or '\'' or '`';

            // наступний символ уже той самий закритий — перестрибуємо
            if (ci >= 0 && !HasSelection && caret.Col < s.Length && s[caret.Col] == c)
            {
                MoveCaret(new TextPos(caret.Line, caret.Col + 1), false);
                return true;
            }

            if (oi < 0) return false;

            // виділення обгортається парою, текст лишається виділеним
            if (HasSelection)
            {
                string sel = SelectedText;
                int off = OffsetOf(SelStart);
                int len = sel.Length;

                if (Edit(SelStart, SelEnd, c + sel + CloseChars[oi], EditKind.Other))
                {
                    anchor = PosOf(off + 1);
                    caret = PosOf(off + 1 + len);
                    undo[^1].CaretAfter = caret;
                    Invalidate();
                    SelectionChanged?.Invoke(this, EventArgs.Empty);
                }
                return true;
            }

            char prev = caret.Col > 0 ? s[caret.Col - 1] : '\0';
            char next = caret.Col < s.Length ? s[caret.Col] : '\0';

            // апостроф у слові та третя лапка поспіль пари не створюють
            if (quote && (char.IsLetterOrDigit(prev) || prev == c)) return false;
            if (!(next == '\0' || char.IsWhiteSpace(next) || ")]},;:".IndexOf(next) >= 0)) return false;

            if (!Edit(caret, caret, c.ToString() + CloseChars[oi], EditKind.Other)) return true;

            var p = new TextPos(caret.Line, caret.Col - 1);
            anchor = caret = p;
            undo[^1].CaretAfter = p;
            desiredV = VColAt(lines[p.Line], p.Col);
            Invalidate();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        // ===================== Показ пробілів і табуляцій =====================
        private void DrawWhitespace(Graphics g, string src, int startV, int cols, int x0, int y, Color c)
        {
            if (src.Length == 0 || src.Length > 20000) return;

            using var pen = new Pen(c);
            using var br = new SolidBrush(c);
            int mid = y + lineH / 2, endV = startV + cols, v = 0;

            for (int i = 0; i < src.Length && v < endV; i++)
            {
                char ch = src[i];

                if (ch == '\t')
                {
                    int nv = (v / tabSize + 1) * tabSize;
                    if (nv > startV)
                    {
                        int xa = x0 + (Math.Max(v, startV) - startV) * cellW + 2;
                        int xb = x0 + (Math.Min(nv, endV) - startV) * cellW - 2;
                        if (xb > xa)
                        {
                            g.DrawLine(pen, xa, mid, xb, mid);
                            if (nv <= endV)
                            {
                                g.DrawLine(pen, xb, mid, xb - 3, mid - 3);
                                g.DrawLine(pen, xb, mid, xb - 3, mid + 3);
                            }
                        }
                    }
                    v = nv;
                }
                else
                {
                    if (ch == ' ' && v >= startV)
                        g.FillRectangle(br, x0 + (v - startV) * cellW + cellW / 2 - 1, mid - 1, 2, 2);
                    v++;
                }
            }
        }

        // ===================== Згортання блоків =====================
        private readonly Dictionary<int, int> foldMap = new();   // перший рядок → останній прихований рядок
        private bool gutterHot;

        // Кількість візуальних рядків логічного рядка без урахування згортання
        private int BaseRows(int l) => wrap ? VisualLength(lines[l]) / WrapCols + 1 : 1;

        private int IndentOf(string s)
        {
            int v = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == ' ') v++;
                else if (c == '\t') v = (v / tabSize + 1) * tabSize;
                else return v;
            }
            return -1;   // порожній рядок
        }

        // Блок — це рядки нижче, що мають більший відступ
        private bool IsFoldable(int line)
        {
            int ind = IndentOf(lines[line]);
            if (ind < 0) return false;

            for (int j = line + 1, n = 0; j < lines.Count && n < 200; j++, n++)
            {
                int iv = IndentOf(lines[j]);
                if (iv < 0) continue;
                return iv > ind;
            }
            return false;
        }

        private int FoldEndOf(int line)
        {
            int ind = IndentOf(lines[line]);
            if (ind < 0) return -1;

            int j = line + 1;
            while (j < lines.Count && IndentOf(lines[j]) < 0) j++;
            if (j >= lines.Count || IndentOf(lines[j]) <= ind) return -1;

            int end = j;
            for (int k = j + 1; k < lines.Count; k++)
            {
                int iv = IndentOf(lines[k]);
                if (iv < 0) continue;
                if (iv <= ind) break;
                end = k;
            }
            return end;
        }

        private int EnclosingFoldStart(int line)
        {
            if (foldMap.ContainsKey(line) || IsFoldable(line)) return line;

            int ind = IndentOf(lines[line]);
            if (ind < 0) ind = int.MaxValue;

            for (int l = line - 1, n = 0; l >= 0 && n < 5000; l--, n++)
            {
                int iv = IndentOf(lines[l]);
                if (iv < 0 || iv >= ind) continue;

                if (FoldEndOf(l) >= line) return l;
                ind = iv;
            }
            return -1;
        }

        public void ToggleFold(int line)
        {
            if (line < 0 || line >= lines.Count) return;

            if (foldMap.TryGetValue(line, out int end))
            {
                for (int l = line + 1; l <= end && l < rowCnt.Count; l++) rowCnt[l] = BaseRows(l);
                foldMap.Remove(line);
            }
            else
            {
                end = FoldEndOf(line);
                if (end < 0) return;

                foreach (var k in foldMap.Keys.Where(k => k > line && k <= end).ToList()) foldMap.Remove(k);
                for (int l = line + 1; l <= end; l++) rowCnt[l] = 0;
                foldMap[line] = end;

                bool cIn = caret.Line > line && caret.Line <= end;
                bool aIn = anchor.Line > line && anchor.Line <= end;
                if (cIn) caret = new TextPos(line, lines[line].Length);
                if (cIn || aIn) anchor = caret;
            }

            prefixValid = false;
            ClampScroll();
            UpdateScrollBars();
            Invalidate();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        public void ToggleFoldAtCaret()
        {
            int start = EnclosingFoldStart(caret.Line);
            if (start >= 0) ToggleFold(start);
        }

        // Згортає зовнішні блоки всього документа
        public void FoldAll()
        {
            UnfoldAllRows();

            int l = 0;
            while (l < lines.Count)
            {
                int end = FoldEndOf(l);
                if (end > l)
                {
                    foldMap[l] = end;
                    for (int k = l + 1; k <= end; k++) rowCnt[k] = 0;
                    l = end + 1;
                }
                else l++;
            }

            foreach (var kv in foldMap)
            {
                if (caret.Line > kv.Key && caret.Line <= kv.Value) caret = new TextPos(kv.Key, lines[kv.Key].Length);
            }
            anchor = caret;

            prefixValid = false;
            ClampScroll();
            UpdateScrollBars();
            Invalidate();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void UnfoldAllRows()
        {
            foreach (var kv in foldMap)
                for (int l = kv.Key + 1; l <= kv.Value && l < rowCnt.Count; l++) rowCnt[l] = BaseRows(l);

            foldMap.Clear();
            prefixValid = false;
        }

        public void UnfoldAll()
        {
            if (foldMap.Count == 0) return;

            UnfoldAllRows();
            ClampScroll();
            UpdateScrollBars();
            Invalidate();
        }

        // Курсор потрапив у прихований рядок — розгортаємо блок
        private void RevealLine(int line)
        {
            foreach (var kv in foldMap.ToList())
            {
                if (line > kv.Key && line <= kv.Value) { ToggleFold(kv.Key); break; }
            }
        }

        private void DrawFoldMarker(Graphics g, int ln, int y, int gw, Color c)
        {
            bool folded = foldMap.ContainsKey(ln);
            if (!folded && !(gutterHot && IsFoldable(ln))) return;

            int sz = S(8), x = gw - S(17), cy = y + lineH / 2;
            Point[] pts = folded
                ? new[] { new Point(x + 1, cy - sz / 2), new Point(x + 1 + sz / 2, cy), new Point(x + 1, cy + sz / 2) }
                : new[] { new Point(x - 1, cy - sz / 4), new Point(x - 1 + sz, cy - sz / 4), new Point(x - 1 + sz / 2, cy + sz / 4 + 1) };

            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var b = new SolidBrush(folded ? AppTheme.Current.Accent : c);
            g.FillPolygon(b, pts);
            g.SmoothingMode = old;
        }

        // Мітка «…» після згорнутого рядка
        private void DrawFoldedTag(Graphics g, int vlen, int startV, int textLeft, int y, Palette p)
        {
            var r = new Rectangle(textLeft + (vlen - startV + 1) * cellW, y + S(2), cellW * 3, lineH - S(4));
            using var pen = new Pen(p.Border);
            g.DrawRectangle(pen, r);
            TextRenderer.DrawText(g, "…", Font, r, p.TextMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
    }
}
