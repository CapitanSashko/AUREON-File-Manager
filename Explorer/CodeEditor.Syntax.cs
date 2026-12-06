using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace Explorer
{
    // Підсвічування синтаксису та підсвічування парних дужок для CodeEditor
    internal sealed partial class CodeEditor
    {
        private SyntaxLanguage language = Syntax.Plain;
        private int[] endState = Array.Empty<int>();   // стан лексера наприкінці кожного рядка
        private int lexValid;                          // скільки перших рядків мають актуальний стан
        private readonly List<TokSpan> spanBuf = new();
        private byte[] vtok = new byte[256];
        private Color[] tokColors = Array.Empty<Color>();
        private TextPos? brA, brB;
        private bool brDirty = true;

        public SyntaxLanguage Language
        {
            get => language;
            set
            {
                language = value ?? Syntax.Plain;
                SyntaxReset();
                brDirty = true;
                Invalidate();
            }
        }

        private bool SyntaxOn => language.Lexer != null && AppSettings.Current.EditorHighlight;

        private void InitSyntax()
        {
            SelectionChanged += (s, e) => brDirty = true;
            ContentChanged += (s, e) => brDirty = true;
        }

        private void SyntaxReset()
        {
            endState = new int[lines.Count];
            lexValid = 0;
        }

        // Викликається після зміни списку рядків: [line, line+removed) замінено на inserted рядків
        private void SyntaxEdited(int line, int removed, int inserted)
        {
            int oldCount = lines.Count - inserted + removed;

            if (endState.Length != oldCount)
            {
                endState = new int[lines.Count];
                lexValid = 0;
                return;
            }

            if (inserted != removed)
            {
                var next = new int[lines.Count];
                Array.Copy(endState, 0, next, 0, line);

                int tailFrom = line + removed, tailTo = line + inserted;
                Array.Copy(endState, tailFrom, next, tailTo, oldCount - tailFrom);
                endState = next;
            }

            lexValid = Math.Min(lexValid, line);
        }

        // Обчислює стани лише тоді, коли вони потрібні (для лексерів зі станом між рядками)
        private void EnsureLex(int upTo)
        {
            var lx = language.Lexer;
            if (lx == null || !lx.Stateful) return;

            if (endState.Length != lines.Count) { endState = new int[lines.Count]; lexValid = 0; }

            upTo = Math.Min(upTo, lines.Count);
            for (; lexValid < upTo; lexValid++)
                endState[lexValid] = lx.Lex(lines[lexValid], lexValid == 0 ? 0 : endState[lexValid - 1], null);
        }

        private void LexLine(int ln, List<TokSpan> spans)
        {
            spans.Clear();
            var lx = language.Lexer;
            if (lx == null) return;

            int st = 0;
            if (lx.Stateful)
            {
                EnsureLex(ln);
                st = ln == 0 ? 0 : endState[ln - 1];
            }

            lx.Lex(lines[ln], st, spans);
        }

        private void PrepareColors(Palette p) => tokColors = Syntax.Colors(p);

        // Малює видиму частину рядка кольоровими фрагментами
        private void DrawLineText(Graphics g, int ln, string src, string vtext, int startV, int cols, int x0, int y, Color plain)
        {
            int vlen = vtext.Length;
            if (startV >= vlen) return;

            int end = Math.Min(vlen, startV + cols);
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
                                          TextFormatFlags.Left | TextFormatFlags.Top;

            if (!SyntaxOn || src.Length > 20000)
            {
                TextRenderer.DrawText(g, vtext.Substring(startV, end - startV), Font, new Point(x0, y), plain, flags);
                return;
            }

            LexLine(ln, spanBuf);
            if (spanBuf.Count == 0)
            {
                TextRenderer.DrawText(g, vtext.Substring(startV, end - startV), Font, new Point(x0, y), plain, flags);
                return;
            }

            if (vtok.Length < vlen) vtok = new byte[Math.Max(vlen, vtok.Length * 2)];
            Array.Clear(vtok, 0, vlen);

            // переносимо фрагменти з індексів символів у візуальні колонки (з урахуванням табуляцій)
            bool tabs = src.IndexOf('\t') >= 0;
            int si = 0, v = 0;

            foreach (var sp in spanBuf)
            {
                int vs, ve;

                if (!tabs) { vs = sp.Start; ve = sp.Start + sp.Len; }
                else
                {
                    while (si < sp.Start && si < src.Length)
                    {
                        v = src[si] == '\t' ? (v / tabSize + 1) * tabSize : v + 1;
                        si++;
                    }
                    vs = v;

                    while (si < sp.Start + sp.Len && si < src.Length)
                    {
                        v = src[si] == '\t' ? (v / tabSize + 1) * tabSize : v + 1;
                        si++;
                    }
                    ve = v;
                }

                ve = Math.Min(ve, vlen);
                for (int k = vs; k < ve; k++) vtok[k] = (byte)sp.Kind;
            }

            int i = startV;
            while (i < end)
            {
                byte t = vtok[i];
                int j = i + 1;
                while (j < end && vtok[j] == t) j++;

                string seg = vtext.Substring(i, j - i);
                if (seg.Trim().Length > 0)
                    TextRenderer.DrawText(g, seg, Font, new Point(x0 + (i - startV) * cellW, y),
                        t == 0 || t >= tokColors.Length ? plain : tokColors[t], flags);

                i = j;
            }
        }

        // ===================== Парні дужки =====================

        private void ComputeBrackets()
        {
            brDirty = false;
            brA = brB = null;
            if (!AppSettings.Current.EditorHighlight || HasSelection) return;

            const string opens = "([{", closes = ")]}";
            string s = lines[caret.Line];

            for (int k = 0; k < 2; k++)
            {
                int col = caret.Col - 1 + k;   // k = 0 — символ перед курсором, k = 1 — після
                if (col < 0 || col >= s.Length) continue;

                char ch = s[col];
                int oi = opens.IndexOf(ch), ci = closes.IndexOf(ch);
                if (oi < 0 && ci < 0) continue;

                bool forward = oi >= 0;
                char self = ch, other = forward ? closes[oi] : opens[ci];
                int depth = 0, budget = 200000;
                int line = caret.Line, c = col;

                if (forward)
                {
                    c++;
                    while (line < lines.Count && budget > 0)
                    {
                        string t = lines[line];
                        for (; c < t.Length; c++, budget--)
                        {
                            if (t[c] == self) depth++;
                            else if (t[c] == other && depth-- == 0)
                            {
                                brA = new TextPos(caret.Line, col);
                                brB = new TextPos(line, c);
                                return;
                            }
                        }
                        line++;
                        c = 0;
                    }
                }
                else
                {
                    c--;
                    while (line >= 0 && budget > 0)
                    {
                        string t = lines[line];
                        for (; c >= 0; c--, budget--)
                        {
                            if (t[c] == self) depth++;
                            else if (t[c] == other && depth-- == 0)
                            {
                                brA = new TextPos(caret.Line, col);
                                brB = new TextPos(line, c);
                                return;
                            }
                        }
                        line--;
                        if (line >= 0) c = lines[line].Length - 1;
                    }
                }
            }
        }

        private void DrawBracketMark(Graphics g, TextPos? pos, int ln, int sub, int startV, int textLeft, int y, Pen pen)
        {
            if (!pos.HasValue || pos.Value.Line != ln) return;

            int v = VColAt(lines[ln], pos.Value.Col);
            if (wrap && v / WrapCols != sub) return;

            g.DrawRectangle(pen, textLeft + (v - startV) * cellW, y, cellW - 1, lineH - 1);
        }
    }
}