using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace Explorer
{
    // Позиція в документі: рядок і символ у рядку
    internal readonly struct TextPos : IEquatable<TextPos>, IComparable<TextPos>
    {
        public readonly int Line, Col;

        public TextPos(int line, int col) { Line = line; Col = col; }

        public int CompareTo(TextPos o) => Line != o.Line ? Line.CompareTo(o.Line) : Col.CompareTo(o.Col);
        public bool Equals(TextPos o) => Line == o.Line && Col == o.Col;
        public override bool Equals(object obj) => obj is TextPos p && Equals(p);
        public override int GetHashCode() => HashCode.Combine(Line, Col);

        public static bool operator ==(TextPos a, TextPos b) => a.Equals(b);
        public static bool operator !=(TextPos a, TextPos b) => !a.Equals(b);
        public static bool operator <(TextPos a, TextPos b) => a.CompareTo(b) < 0;
        public static bool operator >(TextPos a, TextPos b) => a.CompareTo(b) > 0;
        public static bool operator <=(TextPos a, TextPos b) => a.CompareTo(b) <= 0;
        public static bool operator >=(TextPos a, TextPos b) => a.CompareTo(b) >= 0;
    }

    // Власний текстовий редактор: віртуальне малювання, скасування по групах, перенос рядків
    internal sealed partial class CodeEditor : Control
    {
        private enum EditKind { Other, Typing, Backspace, Delete }

        private sealed class UndoStep
        {
            public TextPos Start;
            public string Removed = "", Inserted = "";
            public TextPos AnchorBefore, CaretBefore, CaretAfter;
            public EditKind Kind;
            public long Tick;
        }

        private const int MaxUndo = 2000;

        // ----- документ -----
        private List<string> lines = new() { "" };
        private List<int> rowCnt = new();          // кількість візуальних рядків (лише при переносі)
        private int[] starts = Array.Empty<int>();   // зсув початку кожного рядка (з «\n»)
        private int[] prefix = Array.Empty<int>();   // перший візуальний рядок кожного логічного
        private bool startsValid, prefixValid;
        private string textCache;
        private int maxCols;                         // верхня межа візуальної довжини рядків (без переносу)
        private int gutterDigits = 3;
        private int lastWrapCols;

        // ----- виділення і прокрутка -----
        private TextPos anchor, caret;
        private int desiredV;
        private bool caretOn = true;
        private int topRow, leftCol;

        // ----- вигляд -----
        private int cellW = 8, lineH = 16;
        private bool wrap, readOnly;
        private int tabSize = 4;

        // ----- скасування -----
        private readonly List<UndoStep> undo = new(), redo = new();
        private int cleanDepth;                      // глибина стеку скасування «чистого» стану (-1 — недосяжний)
        private bool breakCoalesce;

        private readonly VScrollBar vbar = new() { SmallChange = 1 };
        private readonly HScrollBar hbar = new() { SmallChange = 1 };
        private readonly System.Windows.Forms.Timer blink = new();
        private bool syncingBars, dragging;
        private char pendingHigh;
        private long lastDblTick;

        public event EventHandler SelectionChanged;
        public event EventHandler ContentChanged;

        public CodeEditor()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.Selectable, true);
            TabStop = true;
            Cursor = Cursors.IBeam;
            Font = new Font("Consolas", 10.5F);

            vbar.Cursor = Cursors.Default;
            hbar.Cursor = Cursors.Default;
            vbar.ValueChanged += (s, e) => { if (!syncingBars) { topRow = vbar.Value; Invalidate(); } };
            hbar.ValueChanged += (s, e) => { if (!syncingBars) { leftCol = hbar.Value; Invalidate(); } };
            vbar.HandleCreated += (s, e) => ThemeManager.ApplyScrollTheme(vbar);
            hbar.HandleCreated += (s, e) => ThemeManager.ApplyScrollTheme(hbar);
            Controls.Add(vbar);
            Controls.Add(hbar);

            blink.Interval = SystemInformation.CaretBlinkTime > 0 ? SystemInformation.CaretBlinkTime : 530;
            blink.Tick += (s, e) => { if (Focused) { caretOn = !caretOn; Invalidate(); } };
            blink.Start();

            MeasureFont();
            RecomputeAll();
            InitSyntax();
        }

        private int S(int v) => LogicalToDeviceUnits(v);

        // ===================== Публічний інтерфейс =====================

        public bool ReadOnly
        {
            get => readOnly;
            set { readOnly = value; Invalidate(); }
        }

        public bool WordWrap
        {
            get => wrap;
            set
            {
                if (wrap == value) return;

                int topLine = LineOfRow(topRow).Line;
                wrap = value;
                leftCol = 0;
                hbar.Visible = !wrap;
                LayoutBars();
                RecomputeAll();

                EnsurePrefix();
                topRow = prefix[Math.Min(topLine, lines.Count)];

                ClampScroll();
                UpdateScrollBars();
                ScrollToCaret();
            }
        }

        public int TabSize
        {
            get => tabSize;
            set { tabSize = Math.Clamp(value, 1, 16); RecomputeAll(); }
        }

        public int LineCount => lines.Count;
        public int CaretLine => caret.Line;
        public int CaretColumn => caret.Col;

        // Увесь текст із «\n» як роздільником рядків
        public string DocumentText
        {
            get => textCache ??= string.Join("\n", lines);
            set
            {
                string t = Normalize(value ?? "");
                lines = new List<string>(t.Split('\n'));
                undo.Clear();
                redo.Clear();
                cleanDepth = 0;
                breakCoalesce = false;
                anchor = caret = default;
                desiredV = 0;
                topRow = leftCol = 0;
                textCache = t;
                startsValid = prefixValid = false;
                RecomputeAll();
                foldMap.Clear();
                SyntaxReset();
                caretOn = true;
                ContentChanged?.Invoke(this, EventArgs.Empty);
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public bool Modified
        {
            get => cleanDepth != undo.Count;
            set
            {
                if (value) cleanDepth = -1;
                else { cleanDepth = undo.Count; breakCoalesce = true; }
            }
        }

        public bool CanUndo => undo.Count > 0;
        public bool CanRedo => redo.Count > 0;

        public void ClearUndo()
        {
            bool was = Modified;
            undo.Clear();
            redo.Clear();
            cleanDepth = was ? -1 : 0;
        }

        private bool HasSelection => anchor != caret;
        private TextPos SelStart => anchor < caret ? anchor : caret;
        private TextPos SelEnd => anchor < caret ? caret : anchor;

        public int SelectionStart
        {
            get => OffsetOf(SelStart);
            set { var p = PosOf(value); SetSel(p, p); }
        }

        public int SelectionLength
        {
            get => OffsetOf(SelEnd) - OffsetOf(SelStart);
            set { var s = SelStart; SetSel(s, PosOf(OffsetOf(s) + Math.Max(0, value))); }
        }

        public string SelectedText
        {
            get => GetText(SelStart, SelEnd);
            set { if (!readOnly) ReplaceSelection(Normalize(value ?? ""), EditKind.Other); }
        }

        public void Select(int start, int length) => SetSel(PosOf(start), PosOf(start + Math.Max(0, length)));

        public void SelectAll() => SetSel(new TextPos(0, 0), EndPos());

        public int LineOfChar(int offset) => PosOf(offset).Line;

        public int StartOfLine(int line)
        {
            EnsureStarts();
            return starts[Math.Clamp(line, 0, lines.Count - 1)];
        }

        public void GoToLine(int line)
        {
            var p = new TextPos(Math.Clamp(line, 0, lines.Count - 1), 0);
            SetSel(p, p);
            ScrollToCaret();
        }

        public void Copy()
        {
            if (!HasSelection) return;
            try { Clipboard.SetText(SelectedText.Replace("\n", "\r\n")); } catch { }
        }

        public void Cut()
        {
            if (readOnly || !HasSelection) return;
            Copy();
            ReplaceSelection("", EditKind.Other);
        }

        public void Paste()
        {
            if (readOnly) return;

            string text;
            try
            {
                if (!Clipboard.ContainsText()) return;
                text = Clipboard.GetText(TextDataFormat.UnicodeText);
            }
            catch { return; }

            if (text.Length > 0) ReplaceSelection(Normalize(text), EditKind.Other);
        }

        // Усі заміни одним кроком скасування; елементи — за зростанням і без перекриття
        public void ReplaceRanges(IReadOnlyList<(int Start, int Length, string Text)> items)
        {
            if (readOnly || items.Count == 0) return;

            string all = DocumentText;
            int from = items[0].Start;
            int to = items[items.Count - 1].Start + items[items.Count - 1].Length;

            var sb = new StringBuilder();
            int pos = from;
            foreach (var it in items)
            {
                sb.Append(all, pos, it.Start - pos).Append(Normalize(it.Text ?? ""));
                pos = it.Start + it.Length;
            }

            Edit(PosOf(from), PosOf(to), sb.ToString(), EditKind.Other);
        }

        public void Undo()
        {
            if (undo.Count == 0) return;

            var st = undo[^1];
            undo.RemoveAt(undo.Count - 1);

            ApplyReplace(st.Start, EndOf(st.Start, st.Inserted), st.Removed);
            redo.Add(st);

            anchor = Clamp(st.AnchorBefore);
            caret = Clamp(st.CaretBefore);
            breakCoalesce = true;
            Changed();
        }

        public void Redo()
        {
            if (redo.Count == 0) return;

            var st = redo[^1];
            redo.RemoveAt(redo.Count - 1);

            ApplyReplace(st.Start, EndOf(st.Start, st.Removed), st.Inserted);
            undo.Add(st);

            anchor = caret = Clamp(st.CaretAfter);
            breakCoalesce = true;
            Changed();
        }

        public void ApplyTheme()
        {
            if (vbar.IsHandleCreated) ThemeManager.ApplyScrollTheme(vbar);
            if (hbar.IsHandleCreated) ThemeManager.ApplyScrollTheme(hbar);
            Invalidate();
        }

        // ===================== Модель документа =====================

        private static string Normalize(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

        private TextPos EndPos() => new(lines.Count - 1, lines[lines.Count - 1].Length);

        private TextPos Clamp(TextPos p)
        {
            int line = Math.Clamp(p.Line, 0, lines.Count - 1);
            return new TextPos(line, Math.Clamp(p.Col, 0, lines[line].Length));
        }

        private static TextPos EndOf(TextPos start, string text)
        {
            int nl = 0, last = -1;
            for (int i = 0; i < text.Length; i++)
                if (text[i] == '\n') { nl++; last = i; }

            return nl == 0
                ? new TextPos(start.Line, start.Col + text.Length)
                : new TextPos(start.Line + nl, text.Length - last - 1);
        }

        private string GetText(TextPos a, TextPos b)
        {
            if (a.Line == b.Line) return lines[a.Line].Substring(a.Col, b.Col - a.Col);

            var sb = new StringBuilder();
            sb.Append(lines[a.Line], a.Col, lines[a.Line].Length - a.Col);
            for (int i = a.Line + 1; i < b.Line; i++) sb.Append('\n').Append(lines[i]);
            sb.Append('\n').Append(lines[b.Line], 0, b.Col);
            return sb.ToString();
        }

        private void EnsureStarts()
        {
            if (startsValid) return;

            starts = new int[lines.Count];
            int o = 0;
            for (int i = 0; i < lines.Count; i++) { starts[i] = o; o += lines[i].Length + 1; }
            startsValid = true;
        }

        private int OffsetOf(TextPos p)
        {
            EnsureStarts();
            return starts[p.Line] + p.Col;
        }

        private TextPos PosOf(int offset)
        {
            EnsureStarts();
            offset = Math.Clamp(offset, 0, starts[^1] + lines[^1].Length);

            int idx = Array.BinarySearch(starts, offset);
            int line = idx >= 0 ? idx : ~idx - 1;
            return new TextPos(line, offset - starts[line]);
        }

        // Заміна діапазону [a, b) текстом (рядки розділені «\n»); повертає кінець вставленого
        private TextPos ApplyReplace(TextPos a, TextPos b, string text)
        {
            if (foldMap.Count > 0) UnfoldAllRows();   // правка розгортає всі згорнуті блоки

            string head = lines[a.Line].Substring(0, a.Col);
            string tail = lines[b.Line].Substring(b.Col);
            string[] parts = text.Split('\n');
            int removed = b.Line - a.Line + 1;

            var repl = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string s = parts[i];
                if (i == 0) s = head + s;
                if (i == parts.Length - 1) s += tail;
                repl.Add(s);
            }

            lines.RemoveRange(a.Line, removed);
            lines.InsertRange(a.Line, repl);

            int w = WrapCols;
            var counts = new List<int>(repl.Count);
            foreach (var s in repl)
            {
                int vl = VisualLength(s);
                if (!wrap) maxCols = Math.Max(maxCols, vl);
                counts.Add(wrap ? vl / w + 1 : 1);
            }
            rowCnt.RemoveRange(a.Line, removed);
            rowCnt.InsertRange(a.Line, counts);

            SyntaxEdited(a.Line, removed, repl.Count);

            textCache = null;
            startsValid = prefixValid = false;

            return new TextPos(a.Line + parts.Length - 1,
                parts.Length == 1 ? a.Col + parts[0].Length : parts[parts.Length - 1].Length);
        }

        // ===================== Редагування та скасування =====================

        private bool Edit(TextPos a, TextPos b, string text, EditKind kind)
        {
            if (readOnly) return false;

            if (b < a) (a, b) = (b, a);
            a = Clamp(a);
            b = Clamp(b);

            string removed = GetText(a, b);
            if (removed.Length == 0 && text.Length == 0) return false;

            var step = new UndoStep
            {
                Start = a,
                Removed = removed,
                Inserted = text,
                AnchorBefore = anchor,
                CaretBefore = caret,
                Kind = kind,
                Tick = Environment.TickCount64
            };

            TextPos end = ApplyReplace(a, b, text);
            anchor = caret = end;
            step.CaretAfter = end;

            Push(step);
            Changed();
            return true;
        }

        private void Push(UndoStep s)
        {
            if (redo.Count > 0)
            {
                redo.Clear();
                if (cleanDepth > undo.Count) cleanDepth = -1;   // «чистий» стан лишився в скасованому майбутньому
            }

            if (undo.Count > 0 && !breakCoalesce && s.Kind != EditKind.Other)
            {
                var l = undo[^1];
                if (l.Kind == s.Kind && s.Tick - l.Tick < 1000 && TryMerge(l, s)) return;
            }

            breakCoalesce = false;
            undo.Add(s);

            if (undo.Count > MaxUndo)
            {
                undo.RemoveAt(0);
                cleanDepth = cleanDepth > 0 ? cleanDepth - 1 : -1;
            }
        }

        // Склеювання набору, серії Backspace та Delete в один крок
        private static bool TryMerge(UndoStep l, UndoStep s)
        {
            switch (s.Kind)
            {
                case EditKind.Typing:
                    if (s.Removed.Length != 0 || s.Inserted.Contains('\n')) return false;
                    if (s.Start != EndOf(l.Start, l.Inserted)) return false;
                    l.Inserted += s.Inserted;
                    break;

                case EditKind.Backspace:
                    if (l.Inserted.Length != 0 || s.Inserted.Length != 0) return false;
                    if (EndOf(s.Start, s.Removed) != l.Start) return false;
                    l.Start = s.Start;
                    l.Removed = s.Removed + l.Removed;
                    break;

                case EditKind.Delete:
                    if (l.Inserted.Length != 0 || s.Inserted.Length != 0) return false;
                    if (s.Start != l.Start) return false;
                    l.Removed += s.Removed;
                    break;

                default:
                    return false;
            }

            l.CaretAfter = s.CaretAfter;
            l.Tick = s.Tick;
            return true;
        }

        // Після будь-якої зміни вмісту
        private void Changed()
        {
            int digits = Math.Max(3, lines.Count.ToString().Length);
            bool digitsChanged = digits != gutterDigits;
            gutterDigits = digits;

            if (digitsChanged && wrap) RecomputeAll();   // змінилася ширина смуги номерів → ширина переносу

            caretOn = true;
            desiredV = VColAt(lines[caret.Line], caret.Col);
            ScrollToCaret();

            ContentChanged?.Invoke(this, EventArgs.Empty);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ReplaceSelection(string text, EditKind kind) => Edit(SelStart, SelEnd, text, kind);

        private void InsertNewLine()
        {
            var s0 = SelStart;
            var e = SelEnd;
            string src = lines[s0.Line];

            int i = 0;
            while (i < s0.Col && i < src.Length && (src[i] == ' ' || src[i] == '\t')) i++;
            string indent = src.Substring(0, i);

            // курсор між парою дужок: порожній рядок усередині з додатковим відступом
            bool between = false;
            if (AutoCloseOn && s0 == e && s0.Col > 0 && s0.Col < src.Length)
            {
                int oi = "{[(".IndexOf(src[s0.Col - 1]);
                between = oi >= 0 && src[s0.Col] == "}])"[oi];
            }

            if (between)
            {
                if (Edit(s0, e, "\n" + indent + "\t" + "\n" + indent, EditKind.Other))
                {
                    var p = new TextPos(s0.Line + 1, indent.Length + 1);
                    anchor = caret = p;
                    undo[^1].CaretAfter = p;
                    desiredV = VColAt(lines[p.Line], p.Col);
                    ScrollToCaret();
                    SelectionChanged?.Invoke(this, EventArgs.Empty);
                }
                return;
            }

            Edit(s0, e, "\n" + indent, EditKind.Other);
        }

        private void DeleteBack(bool word)
        {
            if (HasSelection) { ReplaceSelection("", EditKind.Other); return; }

            if (!word && AutoCloseOn && caret.Col > 0)
            {
                string s = lines[caret.Line];
                if (caret.Col < s.Length)
                {
                    int oi = OpenChars.IndexOf(s[caret.Col - 1]);
                    if (oi >= 0 && s[caret.Col] == CloseChars[oi])
                    {
                        Edit(new TextPos(caret.Line, caret.Col - 1), new TextPos(caret.Line, caret.Col + 1), "", EditKind.Other);
                        return;
                    }
                }
            }

            var from = word ? WordLeft(caret) : CharLeft(caret);
            if (from != caret) Edit(from, caret, "", EditKind.Backspace);
        }

        private void DeleteForward(bool word)
        {
            if (HasSelection) { ReplaceSelection("", EditKind.Other); return; }

            var to = word ? WordRight(caret) : CharRight(caret);
            if (to != caret) Edit(caret, to, "", EditKind.Delete);
        }

        // Зсув виділених рядків (або поточного) вправо/вліво
        private void IndentSelection(bool outdent)
        {
            var s = SelStart;
            var e = SelEnd;
            bool hadSel = s != e;

            int l0 = s.Line;
            int l1 = (e.Col == 0 && e.Line > s.Line) ? e.Line - 1 : e.Line;

            var sb = new StringBuilder();
            int firstRemoved = 0;

            for (int l = l0; l <= l1; l++)
            {
                string t = lines[l];
                int removed = 0;

                if (outdent)
                {
                    if (t.StartsWith('\t')) { t = t.Substring(1); removed = 1; }
                    else
                    {
                        int k = 0;
                        while (k < tabSize && k < t.Length && t[k] == ' ') k++;
                        t = t.Substring(k);
                        removed = k;
                    }
                }
                else t = "\t" + t;

                if (l > l0) sb.Append('\n');
                sb.Append(t);
                if (l == l0) firstRemoved = removed;
            }

            if (!Edit(new TextPos(l0, 0), new TextPos(l1, lines[l1].Length), sb.ToString(), EditKind.Other)) return;

            if (hadSel)
            {
                anchor = new TextPos(l0, 0);
                caret = new TextPos(l1, lines[l1].Length);
            }
            else
            {
                int col = outdent ? Math.Max(0, s.Col - firstRemoved) : s.Col + 1;
                anchor = caret = new TextPos(l0, Math.Min(col, lines[l0].Length));
            }

            undo[^1].CaretAfter = caret;
            desiredV = VColAt(lines[caret.Line], caret.Col);
            Invalidate();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        // ===================== Курсор та виділення =====================

        private void SetSel(TextPos a, TextPos c, bool keepDesired = false)
        {
            a = Clamp(a);
            c = Clamp(c);

            if (foldMap.Count > 0) RevealLine(c.Line);   // курсор у згорнутому блоці — розгортаємо

            bool changed = a != anchor || c != caret;
            anchor = a;
            caret = c;

            if (!keepDesired) desiredV = VColAt(lines[c.Line], c.Col);
            caretOn = true;

            if (changed)
            {
                Invalidate();
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private void MoveCaret(TextPos np, bool extend, bool keepDesired = false)
        {
            SetSel(extend ? anchor : np, np, keepDesired);
            ScrollToCaret();
        }

        private TextPos CharLeft(TextPos p)
        {
            if (p.Col > 0)
            {
                string s = lines[p.Line];
                int c = p.Col - 1;
                if (c > 0 && char.IsLowSurrogate(s[c]) && char.IsHighSurrogate(s[c - 1])) c--;
                return new TextPos(p.Line, c);
            }
            return p.Line > 0 ? new TextPos(p.Line - 1, lines[p.Line - 1].Length) : p;
        }

        private TextPos CharRight(TextPos p)
        {
            string s = lines[p.Line];
            if (p.Col < s.Length)
            {
                int c = p.Col + 1;
                if (c < s.Length && char.IsLowSurrogate(s[c]) && char.IsHighSurrogate(s[c - 1])) c++;
                return new TextPos(p.Line, c);
            }
            return p.Line < lines.Count - 1 ? new TextPos(p.Line + 1, 0) : p;
        }

        private TextPos WordLeft(TextPos p)
        {
            if (p.Col == 0) return p.Line > 0 ? new TextPos(p.Line - 1, lines[p.Line - 1].Length) : p;

            string s = lines[p.Line];
            int i = p.Col;
            while (i > 0 && char.IsWhiteSpace(s[i - 1])) i--;
            if (i > 0)
            {
                bool w = IsWordChar(s[i - 1]);
                while (i > 0 && !char.IsWhiteSpace(s[i - 1]) && IsWordChar(s[i - 1]) == w) i--;
            }
            return new TextPos(p.Line, i);
        }

        private TextPos WordRight(TextPos p)
        {
            string s = lines[p.Line];
            if (p.Col >= s.Length) return p.Line < lines.Count - 1 ? new TextPos(p.Line + 1, 0) : p;

            int i = p.Col;
            bool w = IsWordChar(s[i]);
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && IsWordChar(s[i]) == w) i++;
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            return new TextPos(p.Line, i);
        }

        private TextPos SmartHome()
        {
            string s = lines[caret.Line];
            int first = 0;
            while (first < s.Length && (s[first] == ' ' || s[first] == '\t')) first++;

            return new TextPos(caret.Line, caret.Col == first || first == s.Length ? 0 : first);
        }

        private void MoveVertical(int delta, bool extend)
        {
            int total = TotalRows;
            int row = RowOf(caret);
            int target = Math.Clamp(row + delta, 0, total - 1);

            TextPos np;
            if (target == row)
            {
                // на першому рядку «вгору» йде на початок, на останньому «вниз» — у кінець
                if (delta < 0) np = new TextPos(0, 0);
                else np = EndPos();
            }
            else
            {
                var (line, sub) = LineOfRow(target);
                int v = wrap ? sub * WrapCols + desiredV % WrapCols : desiredV;
                np = new TextPos(line, ColFromV(lines[line], v));
            }

            MoveCaret(np, extend, keepDesired: true);
        }

        private void SelectWordAt(TextPos p)
        {
            string s = lines[p.Line];
            if (s.Length == 0) { SetSel(p, p); return; }

            static int Cls(char c) => char.IsWhiteSpace(c) ? 0 : IsWordChar(c) ? 1 : 2;

            int i = Math.Min(p.Col, s.Length - 1);
            int a = i, b = i + 1, k = Cls(s[i]);
            while (a > 0 && Cls(s[a - 1]) == k) a--;
            while (b < s.Length && Cls(s[b]) == k) b++;

            SetSel(new TextPos(p.Line, a), new TextPos(p.Line, b));
        }

        private void SelectLineAt(TextPos p)
        {
            var from = new TextPos(p.Line, 0);
            var to = p.Line + 1 < lines.Count ? new TextPos(p.Line + 1, 0) : new TextPos(p.Line, lines[p.Line].Length);
            SetSel(from, to);
        }

        // ===================== Геометрія: колонки, рядки, перенос =====================

        private int VisualLength(string s)
        {
            int v = 0;
            for (int i = 0; i < s.Length; i++)
                v = s[i] == '\t' ? (v / tabSize + 1) * tabSize : v + 1;
            return v;
        }

        // Візуальна колонка символу з індексом col (з табуляціями)
        private int VColAt(string s, int col)
        {
            int v = 0;
            int n = Math.Min(col, s.Length);
            for (int i = 0; i < n; i++)
                v = s[i] == '\t' ? (v / tabSize + 1) * tabSize : v + 1;
            return v;
        }

        // Індекс символу, найближчий до візуальної колонки v
        private int ColFromV(string s, int v)
        {
            int vpos = 0;
            for (int i = 0; i < s.Length; i++)
            {
                int next = s[i] == '\t' ? (vpos / tabSize + 1) * tabSize : vpos + 1;
                if (v < next) return (v - vpos) < (next - v) ? i : i + 1;
                vpos = next;
            }
            return s.Length;
        }

        private string Expand(string s)
        {
            if (s.IndexOf('\t') < 0) return s;

            var sb = new StringBuilder(s.Length + 16);
            int v = 0;
            foreach (char c in s)
            {
                if (c == '\t')
                {
                    int n = (v / tabSize + 1) * tabSize;
                    sb.Append(' ', n - v);
                    v = n;
                }
                else { sb.Append(c); v++; }
            }
            return sb.ToString();
        }

        private int GutterWidth => Math.Max(3, lines.Count.ToString().Length) * cellW + S(30);
        private int TextLeft => GutterWidth + S(6);
        private int BarW => SystemInformation.VerticalScrollBarWidth;
        private int BarH => SystemInformation.HorizontalScrollBarHeight;
        private int TextWidth => Math.Max(cellW, ClientSize.Width - BarW - TextLeft - S(4));
        private int TextHeight => Math.Max(lineH, ClientSize.Height - (wrap ? 0 : BarH));
        private int VisibleRows => Math.Max(1, TextHeight / lineH);
        private int VisCols => Math.Max(1, TextWidth / cellW);
        private int WrapCols => Math.Max(8, TextWidth / cellW);

        private void EnsurePrefix()
        {
            if (prefixValid) return;

            prefix = new int[lines.Count + 1];
            for (int i = 0; i < lines.Count; i++) prefix[i + 1] = prefix[i] + rowCnt[i];
            prefixValid = true;
        }

        private int TotalRows
        {
            get
            {
                EnsurePrefix();
                return prefix[lines.Count];
            }
        }

        // Рядок, що відповідає візуальному ряду (приховані рядки мають нуль рядів)
        private (int Line, int Sub) LineOfRow(int row)
        {
            EnsurePrefix();
            int total = prefix[lines.Count];
            if (total <= 0) return (0, 0);

            row = Math.Clamp(row, 0, total - 1);

            int lo = 0, hi = lines.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (prefix[mid] <= row) lo = mid; else hi = mid - 1;
            }
            return (lo, row - prefix[lo]);
        }

        private int RowOf(TextPos p)
        {
            EnsurePrefix();
            return prefix[p.Line] + (wrap ? VColAt(lines[p.Line], p.Col) / WrapCols : 0);
        }

        // Повний перерахунок розмірів рядків (після зміни шрифта, ширини, режиму переносу, завантаження)
        private void RecomputeAll()
        {
            maxCols = 0;
            lastWrapCols = WrapCols;
            int w = lastWrapCols;

            rowCnt = new List<int>(lines.Count);
            foreach (var s in lines)
            {
                int vl = VisualLength(s);
                if (!wrap) maxCols = Math.Max(maxCols, vl);
                rowCnt.Add(wrap ? vl / w + 1 : 1);
            }

            // згорнуті блоки лишаються згорнутими
            foreach (var kv in foldMap)
                for (int l = kv.Key + 1; l <= kv.Value && l < rowCnt.Count; l++) rowCnt[l] = 0;

            prefixValid = false;
            gutterDigits = Math.Max(3, lines.Count.ToString().Length);
            ClampScroll();
            UpdateScrollBars();
            Invalidate();
        }

        // ===================== Прокрутка =====================

        private void ClampScroll()
        {
            topRow = Math.Clamp(topRow, 0, Math.Max(0, TotalRows - VisibleRows));
            leftCol = wrap ? 0 : Math.Clamp(leftCol, 0, Math.Max(0, maxCols + 2 - VisCols));
        }

        private void LayoutBars()
        {
            int bw = BarW, bh = BarH;
            vbar.SetBounds(ClientSize.Width - bw, 0, bw, Math.Max(0, ClientSize.Height - (hbar.Visible ? bh : 0)));
            hbar.SetBounds(0, ClientSize.Height - bh, Math.Max(0, ClientSize.Width - bw), bh);
        }

        private void UpdateScrollBars()
        {
            syncingBars = true;
            try
            {
                int vis = VisibleRows, total = TotalRows;
                vbar.Enabled = total > vis;
                vbar.LargeChange = Math.Max(1, vis);
                vbar.Maximum = Math.Max(0, total - 1);
                vbar.Value = Math.Clamp(topRow, 0, Math.Max(0, vbar.Maximum - vbar.LargeChange + 1));

                hbar.Visible = !wrap;
                if (!wrap)
                {
                    int vc = VisCols;
                    hbar.Enabled = maxCols + 2 > vc;
                    hbar.LargeChange = Math.Max(1, vc);
                    hbar.Maximum = Math.Max(0, maxCols + 1);
                    hbar.Value = Math.Clamp(leftCol, 0, Math.Max(0, hbar.Maximum - hbar.LargeChange + 1));
                }
            }
            finally { syncingBars = false; }

            LayoutBars();
        }

        private void ScrollRows(int delta)
        {
            topRow += delta;
            ClampScroll();
            UpdateScrollBars();
            Invalidate();
        }

        // Показує курсор у вікні (мінімальною прокруткою)
        public void ScrollToCaret()
        {
            int row = RowOf(caret);
            int vis = VisibleRows;

            if (row < topRow) topRow = row;
            else if (row >= topRow + vis) topRow = row - vis + 1;

            if (!wrap)
            {
                int v = VColAt(lines[caret.Line], caret.Col);
                int vc = VisCols;
                if (v < leftCol) leftCol = v;
                else if (v >= leftCol + vc - 1) leftCol = v - vc + 2;
            }

            ClampScroll();
            UpdateScrollBars();
            Invalidate();
        }

        // ===================== Малювання =====================

        private void MeasureFont()
        {
            var sz = TextRenderer.MeasureText(new string('W', 100), Font, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            cellW = Math.Max(4, (int)Math.Round(sz.Width / 100.0));
            lineH = Font.Height + S(2);
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            MeasureFont();
            RecomputeAll();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutBars();

            if (wrap && WrapCols != lastWrapCols) RecomputeAll();
            else { ClampScroll(); UpdateScrollBars(); }

            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Content);

            if (brDirty) ComputeBrackets();
            PrepareColors(p);

            int gw = GutterWidth, textLeft = TextLeft;
            int textRight = ClientSize.Width - BarW;
            int vis = VisibleRows, w = WrapCols, visCols = VisCols;
            var textRect = new Rectangle(textLeft, 0, Math.Max(0, textRight - textLeft), TextHeight);

            using (var gb = new SolidBrush(Palette.Mix(p.Content, p.Surface, 0.8)))
                g.FillRectangle(gb, 0, 0, gw, ClientSize.Height);
            using (var sep = new Pen(p.Border))
                g.DrawLine(sep, gw - 1, 0, gw - 1, ClientSize.Height);

            bool hasSel = HasSelection;
            TextPos s0 = SelStart, s1 = SelEnd;
            using var selBrush = new SolidBrush(Palette.Mix(p.Content, p.Accent, Focused ? 0.40 : 0.22));
            using var curBrush = new SolidBrush(Palette.Mix(p.Content, p.Accent, 0.07));
            using var caretBrush = new SolidBrush(p.Text);
            using var brPen = new Pen(p.Accent);

            bool showWs = AppSettings.Current.EditorShowWhitespace;
            Color wsColor = Palette.Mix(p.Content, p.TextMuted, 0.6);

            int caretV = VColAt(lines[caret.Line], caret.Col);
            int caretSub = wrap ? caretV / w : 0;
            int ypad = Math.Max(0, (lineH - Font.Height) / 2);
            var clip = e.ClipRectangle;

            var (ln, sub) = LineOfRow(topRow);

            for (int r = 0; r <= vis; r++)
            {
                while (ln < lines.Count && rowCnt[ln] == 0) ln++;   // згорнуті рядки пропускаємо
                if (ln >= lines.Count) break;

                int y = r * lineH;
                int cnt = rowCnt[ln];

                if (y + lineH >= clip.Top && y <= clip.Bottom)
                {
                    // номер рядка та маркер згортання (лише біля першого підрядка)
                    if (sub == 0)
                    {
                        TextRenderer.DrawText(g, (ln + 1).ToString(), Font,
                            new Rectangle(0, y + ypad, gw - S(24), lineH),
                            ln == caret.Line ? p.Accent : p.TextMuted,
                            TextFormatFlags.Right | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.Top);

                        DrawFoldMarker(g, ln, y, gw, p.TextMuted);
                    }

                    g.SetClip(textRect);

                    string src = lines[ln];
                    string vtext = Expand(src);
                    int vlen = vtext.Length;
                    int startV = wrap ? sub * w : leftCol;
                    int cols = wrap ? w : visCols + 2;

                    if (ln == caret.Line && !hasSel)
                        g.FillRectangle(curBrush, textLeft, y, textRight - textLeft, lineH);

                    if (hasSel && ln >= s0.Line && ln <= s1.Line)
                    {
                        int v0 = ln == s0.Line ? VColAt(src, s0.Col) : 0;
                        int v1 = ln == s1.Line ? VColAt(src, s1.Col) : vlen + 1;   // +1 — виділений кінець рядка
                        int a0 = Math.Max(v0, startV), a1 = Math.Min(v1, startV + cols);
                        if (a1 > a0)
                            g.FillRectangle(selBrush, textLeft + (a0 - startV) * cellW, y, (a1 - a0) * cellW, lineH);
                    }

                    DrawLineText(g, ln, src, vtext, startV, cols, textLeft, y + ypad, p.Text);

                    if (showWs) DrawWhitespace(g, src, startV, cols, textLeft, y, wsColor);

                    DrawBracketMark(g, brA, ln, sub, startV, textLeft, y, brPen);
                    DrawBracketMark(g, brB, ln, sub, startV, textLeft, y, brPen);

                    if (foldMap.ContainsKey(ln) && sub == cnt - 1)
                        DrawFoldedTag(g, vlen, startV, textLeft, y, p);

                    if (ln == caret.Line && sub == caretSub && Focused && caretOn)
                    {
                        int cx = textLeft + (caretV - startV) * cellW;
                        if (cx >= textLeft - 1 && cx <= textRight)
                            g.FillRectangle(caretBrush, cx, y, Math.Max(1, S(2)), lineH);
                    }

                    g.ResetClip();
                }

                if (++sub >= cnt) { ln++; sub = 0; }
            }
        }

        // ===================== Клавіатура =====================

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Left:
                case Keys.Right:
                case Keys.Up:
                case Keys.Down:
                case Keys.Home:
                case Keys.End:
                case Keys.PageUp:
                case Keys.PageDown:
                case Keys.Enter:
                case Keys.Back:
                case Keys.Delete:
                case Keys.Insert:
                    return true;
                case Keys.Tab:
                    return (keyData & Keys.Control) == 0;   // Ctrl+Tab — перемикання вкладок
            }
            return base.IsInputKey(keyData);
        }

        protected override bool IsInputChar(char charCode) => true;

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Handled) return;

            if (HandleKey(e))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        private bool HandleKey(KeyEventArgs e)
        {
            if (e.Alt) return false;   // Alt і AltGr (Ctrl+Alt) дають звичайні символи через KeyPress

            bool ctrl = e.Control, shift = e.Shift;

            switch (e.KeyCode)
            {
                case Keys.Left:
                    if (!shift && !ctrl && HasSelection) MoveCaret(SelStart, false);
                    else MoveCaret(ctrl ? WordLeft(caret) : CharLeft(caret), shift);
                    return true;

                case Keys.Right:
                    if (!shift && !ctrl && HasSelection) MoveCaret(SelEnd, false);
                    else MoveCaret(ctrl ? WordRight(caret) : CharRight(caret), shift);
                    return true;

                case Keys.Up:
                    if (ctrl) ScrollRows(-1); else MoveVertical(-1, shift);
                    return true;

                case Keys.Down:
                    if (ctrl) ScrollRows(1); else MoveVertical(1, shift);
                    return true;

                case Keys.PageUp:
                    ScrollRows(-(VisibleRows - 1));
                    MoveVertical(-(VisibleRows - 1), shift);
                    return true;

                case Keys.PageDown:
                    ScrollRows(VisibleRows - 1);
                    MoveVertical(VisibleRows - 1, shift);
                    return true;

                case Keys.Home:
                    MoveCaret(ctrl ? new TextPos(0, 0) : SmartHome(), shift);
                    return true;

                case Keys.End:
                    MoveCaret(ctrl ? EndPos() : new TextPos(caret.Line, lines[caret.Line].Length), shift);
                    return true;

                case Keys.Enter:
                    if (!readOnly) InsertNewLine();
                    return true;

                case Keys.Tab:
                    if (ctrl) return false;
                    if (readOnly) return true;

                    if (shift) IndentSelection(true);
                    else if (SelStart.Line != SelEnd.Line) IndentSelection(false);
                    else ReplaceSelection("\t", EditKind.Typing);
                    return true;

                case Keys.Back:
                    if (!readOnly) DeleteBack(ctrl);
                    return true;

                case Keys.Delete:
                    if (shift && !ctrl) { Cut(); return true; }
                    if (!readOnly) DeleteForward(ctrl);
                    return true;

                case Keys.Insert:
                    if (ctrl) { Copy(); return true; }
                    if (shift) { Paste(); return true; }
                    return false;

                case Keys.OemOpenBrackets:
                    if (!(ctrl && shift)) return false;
                    ToggleFoldAtCaret();
                    return true;

                case Keys.OemCloseBrackets:
                    if (!(ctrl && shift)) return false;
                    UnfoldAll();
                    return true;

                case Keys.A: if (!ctrl) return false; SelectAll(); return true;
                case Keys.C: if (!ctrl) return false; Copy(); return true;
                case Keys.X: if (!ctrl) return false; Cut(); return true;
                case Keys.V: if (!ctrl) return false; Paste(); return true;
                case Keys.Y: if (!ctrl) return false; Redo(); return true;
                case Keys.Z:
                    if (!ctrl) return false;
                    if (shift) Redo(); else Undo();
                    return true;
            }

            return false;
        }

        // Звичайні символи (розкладки, AltGr, мертві клавіші)
        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (e.Handled) return;

            char c = e.KeyChar;
            if (readOnly) return;

            if (char.IsHighSurrogate(c)) { pendingHigh = c; e.Handled = true; return; }

            if (char.IsLowSurrogate(c) && pendingHigh != '\0')
            {
                ReplaceSelection(new string(new[] { pendingHigh, c }), EditKind.Typing);
                pendingHigh = '\0';
                e.Handled = true;
                return;
            }

            if (c >= ' ' && c != 0x7f)
            {
                if (!TryAutoClose(c)) ReplaceSelection(c.ToString(), EditKind.Typing);
                e.Handled = true;
            }
        }

        // ===================== Миша =====================

        private TextPos HitTest(Point pt)
        {
            int row = topRow + Math.Max(0, pt.Y) / lineH;
            var (line, sub) = LineOfRow(row);

            int cell = Math.Max(0, (int)Math.Round((pt.X - TextLeft) / (double)cellW));
            int v;

            if (wrap)
            {
                int w = WrapCols;
                bool lastSub = sub >= rowCnt[line] - 1;
                v = sub * w + Math.Min(cell, lastSub ? w : w - 1);
            }
            else v = leftCol + cell;

            return new TextPos(line, ColFromV(lines[line], v));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();

            var pos = HitTest(e.Location);

            if (e.Button == MouseButtons.Right)
            {
                if (!(HasSelection && pos >= SelStart && pos < SelEnd)) SetSel(pos, pos);
                return;
            }

            if (e.Button != MouseButtons.Left) return;

            long now = Environment.TickCount64;

            if (e.X < GutterWidth)
            {
                // клік по трикутнику згортає/розгортає блок, по номеру — виділяє рядок
                if (e.X >= GutterWidth - S(22) && (foldMap.ContainsKey(pos.Line) || IsFoldable(pos.Line)))
                    ToggleFold(pos.Line);
                else
                    SelectLineAt(pos);
                return;
            }

            if (e.Clicks >= 2)
            {
                SelectWordAt(pos);
                lastDblTick = now;
                return;
            }

            if (now - lastDblTick < SystemInformation.DoubleClickTime)
            {
                SelectLineAt(pos);   // третій клік
                lastDblTick = 0;
                return;
            }

            if ((ModifierKeys & Keys.Shift) != 0) SetSel(anchor, pos);
            else SetSel(pos, pos);

            dragging = true;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            bool hot = e.X < GutterWidth;
            if (hot != gutterHot) { gutterHot = hot; Invalidate(); }
            Cursor = hot && !dragging ? Cursors.Arrow : Cursors.IBeam;

            if (!dragging) return;

            // автопрокрутка біля країв
            bool scrolled = false;
            if (e.Y < 0) { topRow--; scrolled = true; }
            else if (e.Y >= TextHeight) { topRow++; scrolled = true; }

            if (!wrap)
            {
                if (e.X < TextLeft) { leftCol--; scrolled = true; }
                else if (e.X > ClientSize.Width - BarW) { leftCol++; scrolled = true; }
            }

            if (scrolled) { ClampScroll(); UpdateScrollBars(); }

            SetSel(anchor, HitTest(new Point(e.X, Math.Clamp(e.Y, 0, TextHeight - 1))));
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (gutterHot) { gutterHot = false; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            dragging = false;
            Capture = false;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);

            if ((ModifierKeys & Keys.Control) != 0)
            {
                // масштаб шрифту
                float size = Math.Clamp(Font.Size + (e.Delta > 0 ? 1 : -1), 6f, 40f);
                Font = new Font(Font.FontFamily, size);
                return;
            }

            if ((ModifierKeys & Keys.Shift) != 0 && !wrap)
            {
                leftCol -= Math.Sign(e.Delta) * 6;
                ClampScroll();
                UpdateScrollBars();
                Invalidate();
                return;
            }

            ScrollRows(-Math.Sign(e.Delta) * 3);
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            caretOn = true;
            Invalidate();
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                blink.Stop();
                blink.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
