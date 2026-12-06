﻿using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Explorer
{
    // Тип фрагмента тексту (індекс у таблиці кольорів)
    internal enum Tok : byte
    {
        Plain, Comment, String, Number, Keyword, Builtin, Variable, Key,
        Tag, Attr, Section, Error, Warn, Info, Date, Meta
    }

    internal readonly struct TokSpan
    {
        public readonly int Start, Len;
        public readonly Tok Kind;
        public TokSpan(int start, int len, Tok kind) { Start = start; Len = len; Kind = kind; }
    }

    // Лексер працює по одному рядку; state — стан на вході (0 — звичайний), повертає стан на виході
    internal abstract class Lexer
    {
        public virtual bool Stateful => false;

        // sp може бути null: тоді потрібен лише стан наприкінці рядка
        public abstract int Lex(string s, int state, List<TokSpan> sp);

        protected static void Add(List<TokSpan> sp, int start, int end, Tok kind)
        {
            if (sp != null && end > start) sp.Add(new TokSpan(start, end - start, kind));
        }

        protected static bool IsId(char c) => char.IsLetterOrDigit(c) || c == '_';
        protected static bool IsIdStart(char c) => char.IsLetter(c) || c == '_';

        private static readonly HashSet<string> Consts = new(StringComparer.OrdinalIgnoreCase)
        {
            "true", "false", "null", "yes", "no", "on", "off", "~", "enabled", "disabled", "none"
        };

        private static bool NumLike(string w)
        {
            if (w.Length == 0 || !char.IsDigit(w[0])) return false;
            foreach (char c in w)
                if (!char.IsLetterOrDigit(c) && ".-:/_%".IndexOf(c) < 0) return false;
            return true;
        }

        // Значення в yaml/ini: рядки, числа, константи, змінні, коментарі
        protected static void ScanValue(string s, int i, List<TokSpan> sp, bool yaml)
        {
            int n = s.Length;

            while (i < n)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }

                bool boundary = i == 0 || char.IsWhiteSpace(s[i - 1]);

                if ((c == '#' || (!yaml && c == ';')) && boundary) { Add(sp, i, n, Tok.Comment); return; }

                if (c == '"' || c == '\'')
                {
                    int j = i + 1;
                    while (j < n)
                    {
                        if (c == '"' && s[j] == '\\') { j += 2; continue; }
                        if (s[j] == c) { j++; break; }
                        j++;
                    }
                    j = Math.Min(j, n);
                    Add(sp, i, j, Tok.String);
                    i = j;
                    continue;
                }

                if (c == '$' && i + 1 < n)
                {
                    int j = i + 1;
                    if (s[j] == '{') { int e = s.IndexOf('}', j); j = e < 0 ? n : e + 1; }
                    else while (j < n && IsId(s[j])) j++;
                    Add(sp, i, Math.Max(j, i + 1), Tok.Variable);
                    i = Math.Max(j, i + 1);
                    continue;
                }

                if (yaml && boundary && (c == '&' || c == '*') && i + 1 < n && IsIdStart(s[i + 1]))
                {
                    int j = i + 1;
                    while (j < n && (IsId(s[j]) || s[j] == '-')) j++;
                    Add(sp, i, j, Tok.Variable);
                    i = j;
                    continue;
                }

                if (yaml && boundary && c == '!')
                {
                    int j = i + 1;
                    while (j < n && !char.IsWhiteSpace(s[j])) j++;
                    Add(sp, i, j, Tok.Meta);
                    i = j;
                    continue;
                }

                if (yaml && boundary && (c == '|' || c == '>') && (i + 1 == n || "+-0123456789 ".IndexOf(s[i + 1]) >= 0))
                {
                    Add(sp, i, i + 1, Tok.Meta);
                    i++;
                    continue;
                }

                int k = i;
                while (k < n && !char.IsWhiteSpace(s[k]) && ",[]{}".IndexOf(s[k]) < 0) k++;
                if (k == i) { i++; continue; }

                string w = s.Substring(i, k - i);
                Tok t = Consts.Contains(w) ? Tok.Keyword
                      : (double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out _) || NumLike(w)) ? Tok.Number
                      : Tok.Plain;
                if (t != Tok.Plain) Add(sp, i, k, t);
                i = k;
            }
        }
    }

    // Універсальний лексер: коментарі, рядки, змінні, ключові слова, числа
    internal sealed class GenericLexer : Lexer
    {
        public string[] LineComments = Array.Empty<string>();
        public bool CommentNeedsBoundary;     // коментар — на початку рядка або після пробілу
        public bool CommentAtStartOnly;       // лише першим непробільним символом рядка
        public string BlockOpen, BlockClose;
        public string Quotes = "\"'";
        public char Escape = '\\';            // '\0' — немає екранування
        public bool Dollar;                   // $змінна, ${…}
        public bool DashOptions;              // -o, --option
        public bool KeyEquals;                // ім'я= → ключ
        public bool HyphenWords;              // слова з дефісом (access-list)
        public bool FuncCall;                 // слово( → вбудована функція
        public bool RosSyntax;                // RouterOS: /ip/…, :команда
        public HashSet<string> Keywords = new();
        public HashSet<string> Builtins = new();
        public string[] BuiltinPrefixes = Array.Empty<string>();

        public override bool Stateful => BlockOpen != null;

        private bool IsBuiltinPrefix(string w)
        {
            foreach (var p in BuiltinPrefixes)
                if (w.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public override int Lex(string s, int state, List<TokSpan> sp)
        {
            int n = s.Length, i = 0;
            bool needTok = sp != null;

            if (state == 1)
            {
                int e = s.IndexOf(BlockClose, StringComparison.Ordinal);
                if (e < 0) { Add(sp, 0, n, Tok.Comment); return 1; }
                i = e + BlockClose.Length;
                Add(sp, 0, i, Tok.Comment);
            }

            if (n - i > 4000) return 0;   // надто довгий рядок — без розмітки

            bool first = true;

            while (i < n)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }

                bool atFirst = first;
                first = false;
                bool boundary = i == 0 || char.IsWhiteSpace(s[i - 1]);

                // коментар до кінця рядка
                bool isComment = false;
                for (int k = 0; k < LineComments.Length; k++)
                {
                    var lc = LineComments[k];
                    if (string.CompareOrdinal(s, i, lc, 0, lc.Length) != 0) continue;
                    if (CommentAtStartOnly && !atFirst) continue;
                    if (CommentNeedsBoundary && !boundary) continue;
                    isComment = true;
                    break;
                }
                if (isComment) { Add(sp, i, n, Tok.Comment); return 0; }

                // блоковий коментар
                if (BlockOpen != null && string.CompareOrdinal(s, i, BlockOpen, 0, BlockOpen.Length) == 0)
                {
                    int e = s.IndexOf(BlockClose, i + BlockOpen.Length, StringComparison.Ordinal);
                    if (e < 0) { Add(sp, i, n, Tok.Comment); return 1; }
                    e += BlockClose.Length;
                    Add(sp, i, e, Tok.Comment);
                    i = e;
                    continue;
                }

                // рядок у лапках
                if (Quotes.IndexOf(c) >= 0)
                {
                    int j = i + 1;
                    while (j < n)
                    {
                        if (Escape != '\0' && s[j] == Escape) { j += 2; continue; }
                        if (s[j] == c) { j++; break; }
                        j++;
                    }
                    j = Math.Min(j, n);
                    Add(sp, i, j, Tok.String);
                    i = j;
                    continue;
                }

                // $змінна
                if (Dollar && c == '$' && i + 1 < n)
                {
                    int j = i + 1;
                    if (s[j] == '{') { int e = s.IndexOf('}', j); j = e < 0 ? n : e + 1; }
                    else if (s[j] == '(') j = i + 2;
                    else if (IsId(s[j])) { while (j < n && IsId(s[j])) j++; }
                    else j = i + 2;

                    j = Math.Min(j, n);
                    Add(sp, i, j, Tok.Variable);
                    i = j;
                    continue;
                }

                // RouterOS: «/ip …» на початку рядка та «:команда»
                if (RosSyntax && i + 1 < n && IsIdStart(s[i + 1]) &&
                    ((c == '/' && atFirst) ||
                     (c == ':' && (boundary || (i > 0 && "[;{(".IndexOf(s[i - 1]) >= 0)))))
                {
                    int j = i + 1;
                    while (j < n && (IsId(s[j]) || s[j] == '-' || s[j] == '/')) j++;
                    Add(sp, i, j, Tok.Keyword);
                    i = j;
                    continue;
                }

                // -o / --option
                if (DashOptions && c == '-' && boundary && i + 1 < n && (char.IsLetter(s[i + 1]) || s[i + 1] == '-'))
                {
                    int j = i + 1;
                    while (j < n && (IsId(s[j]) || s[j] == '-')) j++;
                    Add(sp, i, j, Tok.Attr);
                    i = j;
                    continue;
                }

                // числа та IP-адреси
                if (char.IsDigit(c) && (i == 0 || !IsId(s[i - 1])))
                {
                    int j = i + 1;
                    while (j < n && (IsId(s[j]) || s[j] == '.')) j++;
                    Add(sp, i, j, Tok.Number);
                    i = j;
                    continue;
                }

                // слова
                if (IsIdStart(c))
                {
                    int j = i + 1;
                    while (j < n && (IsId(s[j]) || (HyphenWords && s[j] == '-' && j + 1 < n && IsId(s[j + 1])))) j++;

                    if (needTok)
                    {
                        Tok k = Tok.Plain;

                        if (KeyEquals && j < n && s[j] == '=' && !(j + 1 < n && s[j + 1] == '=')) k = Tok.Key;
                        else
                        {
                            string w = s.Substring(i, j - i);
                            if (Keywords.Contains(w)) k = Tok.Keyword;
                            else if (Builtins.Contains(w)) k = Tok.Builtin;
                            else if (BuiltinPrefixes.Length > 0 && IsBuiltinPrefix(w)) k = Tok.Builtin;
                            else if (FuncCall && j < n && s[j] == '(') k = Tok.Builtin;
                        }

                        if (k != Tok.Plain) Add(sp, i, j, k);
                    }

                    i = j;
                    continue;
                }

                i++;
            }

            return 0;
        }
    }

    internal sealed class JsonLexer : Lexer
    {
        public override int Lex(string s, int state, List<TokSpan> sp)
        {
            if (sp == null) return 0;

            int n = s.Length;
            if (n > 20000) return 0;

            int i = 0;
            while (i < n)
            {
                char c = s[i];

                if (c == '"')
                {
                    int j = i + 1;
                    while (j < n)
                    {
                        if (s[j] == '\\') { j += 2; continue; }
                        if (s[j] == '"') { j++; break; }
                        j++;
                    }
                    j = Math.Min(j, n);

                    int k = j;
                    while (k < n && char.IsWhiteSpace(s[k])) k++;
                    Add(sp, i, j, k < n && s[k] == ':' ? Tok.Key : Tok.String);
                    i = j;
                    continue;
                }

                if (c == '/' && i + 1 < n && s[i + 1] == '/') { Add(sp, i, n, Tok.Comment); return 0; }

                if (char.IsDigit(c) || (c == '-' && i + 1 < n && char.IsDigit(s[i + 1])))
                {
                    int j = i + 1;
                    while (j < n && (char.IsDigit(s[j]) || ".eE+-".IndexOf(s[j]) >= 0)) j++;
                    Add(sp, i, j, Tok.Number);
                    i = j;
                    continue;
                }

                if (char.IsLetter(c))
                {
                    int j = i + 1;
                    while (j < n && char.IsLetter(s[j])) j++;
                    string w = s.Substring(i, j - i);
                    if (w is "true" or "false" or "null") Add(sp, i, j, Tok.Keyword);
                    i = j;
                    continue;
                }

                i++;
            }

            return 0;
        }
    }

    internal sealed class YamlLexer : Lexer
    {
        public override int Lex(string s, int state, List<TokSpan> sp)
        {
            if (sp == null) return 0;

            int n = s.Length;
            if (n == 0 || n > 4000) return 0;

            int i = 0;
            while (i < n && s[i] == ' ') i++;
            if (i >= n) return 0;

            if (i == 0 && (string.CompareOrdinal(s, 0, "---", 0, 3) == 0 || string.CompareOrdinal(s, 0, "...", 0, 3) == 0))
            {
                Add(sp, 0, 3, Tok.Meta);
                ScanValue(s, 3, sp, true);
                return 0;
            }

            if (s[i] == '#') { Add(sp, i, n, Tok.Comment); return 0; }

            // маркери списку
            while (i < n && s[i] == '-' && (i + 1 == n || s[i + 1] == ' '))
            {
                Add(sp, i, i + 1, Tok.Meta);
                i++;
                while (i < n && s[i] == ' ') i++;
            }
            if (i >= n) return 0;

            int colon = FindKeyColon(s, i);
            if (colon >= 0)
            {
                Add(sp, i, colon, Tok.Key);
                i = colon + 1;
            }

            ScanValue(s, i, sp, true);
            return 0;
        }

        private static int FindKeyColon(string s, int i)
        {
            int n = s.Length;

            if (s[i] == '"' || s[i] == '\'')
            {
                int e = s.IndexOf(s[i], i + 1);
                if (e < 0) return -1;
                int j = e + 1;
                return j < n && s[j] == ':' && (j + 1 == n || s[j + 1] == ' ') ? j : -1;
            }

            for (int j = i; j < n; j++)
            {
                char c = s[j];
                if (c == ':' && (j + 1 == n || s[j + 1] == ' ')) return j > i ? j : -1;
                if (c == '#' && j > i && s[j - 1] == ' ') return -1;
                if (c == '"' || c == '\'' || c == '{' || c == '[') return -1;   // це значення, а не ключ
            }
            return -1;
        }
    }

    internal sealed class IniLexer : Lexer
    {
        public override int Lex(string s, int state, List<TokSpan> sp)
        {
            if (sp == null) return 0;

            int n = s.Length;
            if (n == 0 || n > 4000) return 0;

            int i = 0;
            while (i < n && char.IsWhiteSpace(s[i])) i++;
            if (i >= n) return 0;

            char c = s[i];
            if (c == ';' || c == '#') { Add(sp, i, n, Tok.Comment); return 0; }

            if (c == '[')
            {
                int e = s.IndexOf(']', i);
                if (e > 0)
                {
                    Add(sp, i, e + 1, Tok.Section);
                    ScanValue(s, e + 1, sp, false);
                    return 0;
                }
            }

            int k = i;
            while (k < n && !char.IsWhiteSpace(s[k]) && s[k] != '=' && s[k] != ':') k++;
            Add(sp, i, k, Tok.Key);

            while (k < n && char.IsWhiteSpace(s[k])) k++;
            if (k < n && (s[k] == '=' || s[k] == ':')) k++;

            ScanValue(s, k, sp, false);
            return 0;
        }
    }

    internal sealed class XmlLexer : Lexer
    {
        public override bool Stateful => true;

        private static bool IsNameChar(char c) => IsId(c) || c == ':' || c == '-' || c == '.';

        private static void Entities(string s, int from, int to, List<TokSpan> sp)
        {
            if (sp == null) return;

            int i = from;
            while (i < to)
            {
                int a = s.IndexOf('&', i, to - i);
                if (a < 0) return;

                int e = s.IndexOf(';', a, Math.Min(10, to - a));
                if (e < 0) { i = a + 1; continue; }

                Add(sp, a, e + 1, Tok.Variable);
                i = e + 1;
            }
        }

        // Стан: 0 — текст, 1 — коментар, 2 — всередині тега
        public override int Lex(string s, int state, List<TokSpan> sp)
        {
            int n = s.Length, i = 0;
            if (n > 20000 && state == 0) return 0;

            while (i < n)
            {
                if (state == 1)
                {
                    int e = s.IndexOf("-->", i, StringComparison.Ordinal);
                    if (e < 0) { Add(sp, i, n, Tok.Comment); return 1; }
                    Add(sp, i, e + 3, Tok.Comment);
                    i = e + 3;
                    state = 0;
                    continue;
                }

                if (state == 2)
                {
                    bool closed = false;
                    while (i < n && !closed)
                    {
                        char c = s[i];

                        if (c == '>') { Add(sp, i, i + 1, Tok.Tag); i++; closed = true; }
                        else if (c == '/' && i + 1 < n && s[i + 1] == '>') { Add(sp, i, i + 2, Tok.Tag); i += 2; closed = true; }
                        else if (c == '"' || c == '\'')
                        {
                            int j = s.IndexOf(c, i + 1);
                            int end = j < 0 ? n : j + 1;
                            Add(sp, i, end, Tok.String);
                            i = end;
                        }
                        else if (IsIdStart(c) || c == ':')
                        {
                            int j = i + 1;
                            while (j < n && IsNameChar(s[j])) j++;
                            Add(sp, i, j, Tok.Attr);
                            i = j;
                        }
                        else i++;
                    }

                    if (closed) state = 0;
                    continue;
                }

                int lt = s.IndexOf('<', i);
                if (lt < 0) { Entities(s, i, n, sp); break; }

                Entities(s, i, lt, sp);
                i = lt;

                if (string.CompareOrdinal(s, i, "<!--", 0, 4) == 0) { state = 1; continue; }

                if (i + 1 < n && (s[i + 1] == '?' || s[i + 1] == '!'))
                {
                    int e = s.IndexOf('>', i);
                    int end = e < 0 ? n : e + 1;
                    Add(sp, i, end, Tok.Meta);
                    i = end;
                    continue;
                }

                if (i + 1 < n && (IsIdStart(s[i + 1]) || s[i + 1] == '/'))
                {
                    int j = i + 1;
                    if (s[j] == '/') j++;
                    while (j < n && IsNameChar(s[j])) j++;
                    Add(sp, i, j, Tok.Tag);
                    i = j;
                    state = 2;
                    continue;
                }

                i++;   // «<» у тексті
            }

            return state;
        }
    }

    internal sealed class MarkdownLexer : Lexer
    {
        public override bool Stateful => true;

        // Стан: 1 — усередині блоку коду
        public override int Lex(string s, int state, List<TokSpan> sp)
        {
            int n = s.Length, i = 0;
            while (i < n && i < 4 && s[i] == ' ') i++;

            bool fence = string.CompareOrdinal(s, i, "```", 0, 3) == 0 || string.CompareOrdinal(s, i, "~~~", 0, 3) == 0;
            if (fence) { Add(sp, 0, n, Tok.Meta); return state == 1 ? 0 : 1; }
            if (state == 1) { Add(sp, 0, n, Tok.String); return 1; }

            if (sp == null || i >= n || n > 4000) return 0;

            int h = i;
            while (h < n && s[h] == '#') h++;
            if (h > i && h - i <= 6 && (h == n || s[h] == ' ')) { Add(sp, 0, n, Tok.Tag); return 0; }

            if (s[i] == '>') { Add(sp, 0, n, Tok.Comment); return 0; }

            string t = s.Trim();
            if (t.Length >= 3 && (t.All(ch => ch == '-') || t.All(ch => ch == '*') || t.All(ch => ch == '_')))
            {
                Add(sp, 0, n, Tok.Meta);
                return 0;
            }

            // маркер списку
            if ("-*+".IndexOf(s[i]) >= 0 && i + 1 < n && s[i + 1] == ' ') { Add(sp, i, i + 1, Tok.Meta); i += 2; }
            else
            {
                int d = i;
                while (d < n && char.IsDigit(s[d])) d++;
                if (d > i && d + 1 < n && s[d] == '.' && s[d + 1] == ' ') { Add(sp, i, d + 1, Tok.Meta); i = d + 2; }
            }

            while (i < n)
            {
                char c = s[i];

                if (c == '`')
                {
                    int e = s.IndexOf('`', i + 1);
                    if (e > 0) { Add(sp, i, e + 1, Tok.String); i = e + 1; continue; }
                }
                else if ((c == '*' || c == '_') && i + 1 < n && s[i + 1] == c)
                {
                    int e = s.IndexOf(new string(c, 2), i + 2, StringComparison.Ordinal);
                    if (e > 0) { Add(sp, i, e + 2, Tok.Keyword); i = e + 2; continue; }
                }
                else if (c == '[')
                {
                    int e = s.IndexOf(']', i + 1);
                    if (e > 0)
                    {
                        Add(sp, i, e + 1, Tok.Builtin);
                        i = e + 1;

                        if (i < n && s[i] == '(')
                        {
                            int p = s.IndexOf(')', i);
                            if (p > 0) { Add(sp, i, p + 1, Tok.Comment); i = p + 1; }
                        }
                        continue;
                    }
                }

                i++;
            }

            return 0;
        }
    }

    internal sealed class LogLexer : Lexer
    {
        private static readonly Regex Rx = new(
            @"(?<d>\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}(?:[.,]\d+)?(?:Z|[+-]\d{2}:?\d{2})?|\b[A-Z][a-z]{2}\s+\d{1,2}\s\d{2}:\d{2}:\d{2}\b|\b\d{2}:\d{2}:\d{2}(?:[.,]\d+)?\b)" +
            @"|(?<ip>\b\d{1,3}(?:\.\d{1,3}){3}(?::\d+)?\b)" +
            @"|(?<br>\[[^\]\r\n]{1,40}\])" +
            @"|(?<w>(?i:\b(?:emerg|alert|crit|critical|fatal|panic|err|error|errors|fail|failed|failure|denied|refused|warn|warning|notice|info|debug|trace)\b))",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static Tok Level(string w) => w.ToLowerInvariant() switch
        {
            "emerg" or "alert" or "crit" or "critical" or "fatal" or "panic" or "err" or "error" or "errors"
                or "fail" or "failed" or "failure" or "denied" or "refused" => Tok.Error,
            "warn" or "warning" => Tok.Warn,
            "notice" or "info" => Tok.Info,
            "debug" or "trace" => Tok.Comment,
            _ => Tok.Plain
        };

        public override int Lex(string s, int state, List<TokSpan> sp)
        {
            if (sp == null || s.Length == 0 || s.Length > 3000) return 0;

            foreach (Match m in Rx.Matches(s))
            {
                if (m.Groups["d"].Success) Add(sp, m.Index, m.Index + m.Length, Tok.Date);
                else if (m.Groups["ip"].Success) Add(sp, m.Index, m.Index + m.Length, Tok.Number);
                else if (m.Groups["br"].Success)
                {
                    Tok t = Level(m.Value.Substring(1, m.Length - 2));
                    Add(sp, m.Index, m.Index + m.Length, t == Tok.Plain ? Tok.Meta : t);
                }
                else
                {
                    Tok t = Level(m.Value);
                    if (t != Tok.Plain) Add(sp, m.Index, m.Index + m.Length, t);
                }
            }
            return 0;
        }
    }

    // ===================== Мови та визначення за файлом =====================
    internal sealed class SyntaxLanguage
    {
        public string Id { get; }
        public string Name { get; }
        public Lexer Lexer { get; }

        public SyntaxLanguage(string id, string name, Lexer lexer)
        {
            Id = id;
            Name = name;
            Lexer = lexer;
        }
    }

    internal static partial class Syntax
    {
        private static HashSet<string> W(bool ignoreCase, string words) =>
            new(words.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        public static readonly SyntaxLanguage Plain = new("plain", "Звичайний текст", null);

        public static readonly SyntaxLanguage Bash = new("bash", "Bash / Shell", new GenericLexer
        {
            LineComments = new[] { "#" },
            CommentNeedsBoundary = true,
            Dollar = true,
            DashOptions = true,
            KeyEquals = true,
            Keywords = W(false, "if then else elif fi for while until do done case esac in function select time return exit break continue local export readonly declare typeset unset shift source alias trap eval exec set"),
            Builtins = W(false, "echo printf cd ls cp mv rm mkdir rmdir cat grep egrep sed awk find sort uniq head tail cut tr xargs chmod chown tar gzip gunzip curl wget ssh scp rsync sudo su systemctl journalctl apt apt-get yum dnf docker git kill pkill ps top df du mount umount test read touch ln date sleep tee diff less more wc id whoami hostname ip ss nft iptables")
        });

        public static readonly SyntaxLanguage Json = new("json", "JSON", new JsonLexer());
        public static readonly SyntaxLanguage Yaml = new("yaml", "YAML", new YamlLexer());
        public static readonly SyntaxLanguage Ini = new("ini", "INI / conf", new IniLexer());
        public static readonly SyntaxLanguage Xml = new("xml", "XML / HTML", new XmlLexer());

        public static readonly SyntaxLanguage Nginx = new("nginx", "nginx / Apache", new GenericLexer
        {
            LineComments = new[] { "#" },
            CommentNeedsBoundary = true,
            Dollar = true,
            Keywords = W(true, "server location listen server_name root index try_files proxy_pass proxy_set_header return rewrite if set upstream http events stream include ssl_certificate ssl_certificate_key ssl_protocols ssl_ciphers fastcgi_pass fastcgi_param gzip error_page access_log error_log worker_processes worker_connections keepalive_timeout client_max_body_size add_header deny allow auth_basic user pid ServerName ServerAlias DocumentRoot Directory VirtualHost Listen RewriteEngine RewriteRule RewriteCond Require Options AllowOverride Redirect ProxyPass ProxyPassReverse ErrorLog CustomLog LoadModule SSLEngine SSLCertificateFile SSLCertificateKeyFile"),
            Builtins = W(true, "on off true false")
        });

        public static readonly SyntaxLanguage RouterOs = new("routeros", "RouterOS", new GenericLexer
        {
            LineComments = new[] { "#" },
            CommentNeedsBoundary = true,
            Quotes = "\"",
            Dollar = true,
            KeyEquals = true,
            HyphenWords = true,
            RosSyntax = true,
            Keywords = W(false, "add set remove print enable disable export find get edit move unset comment default import monitor reset run scan send ping tool system ip ipv6 interface firewall filter nat mangle raw address-list bridge port vlan route dns dhcp-server dhcp-client pool queue routing ospf bgp ppp user log script scheduler certificate wireless wifi capsman hotspot snmp ntp-client ntp-server service package backup resource identity clock health license neighbor arp lease network settings"),
            Builtins = W(false, "yes no true false")
        });

        public static readonly SyntaxLanguage Cisco = new("cisco", "Cisco IOS", new GenericLexer
        {
            LineComments = new[] { "!" },
            CommentAtStartOnly = true,
            Quotes = "\"",
            HyphenWords = true,
            Keywords = W(true, "interface ip ipv6 router access-list access-group hostname no shutdown description vlan switchport mode trunk access allowed native line vty console login password enable secret service logging snmp-server spanning-tree permit deny network neighbor redistribute route ospf eigrp bgp area default-gateway domain-name name-server ntp clock banner aaa username privilege transport input output exec-timeout end exit configure terminal duplex speed channel-group lacp portfast bpdu-guard dhcp helper-address nat inside outside static version crypto key rsa"),
            Builtins = W(true, "true false enabled disabled up down administratively")
        });

        public static readonly SyntaxLanguage PowerShell = new("powershell", "PowerShell", new GenericLexer
        {
            LineComments = new[] { "#" },
            CommentNeedsBoundary = true,
            BlockOpen = "<#",
            BlockClose = "#>",
            Escape = '`',
            Dollar = true,
            DashOptions = true,
            HyphenWords = true,
            Keywords = W(true, "if elseif else switch foreach for while do until function param begin process end return break continue throw try catch finally trap exit in filter class using"),
            Builtins = W(true, "true false null"),
            BuiltinPrefixes = new[] { "Get-", "Set-", "New-", "Remove-", "Add-", "Invoke-", "Write-", "Out-", "Select-", "Where-", "ForEach-", "Start-", "Stop-", "Test-", "Import-", "Export-", "ConvertTo-", "ConvertFrom-", "Copy-", "Move-", "Rename-", "Read-", "Format-", "Sort-", "Measure-", "Enable-", "Disable-", "Restart-", "Install-", "Uninstall-", "Clear-", "Join-", "Split-", "Resolve-", "Wait-" }
        });

        public static readonly SyntaxLanguage Sql = new("sql", "SQL", new GenericLexer
        {
            LineComments = new[] { "--" },
            BlockOpen = "/*",
            BlockClose = "*/",
            Quotes = "'\"`",
            Escape = '\0',
            FuncCall = true,
            Keywords = W(true, "select from where and or not in is null like between join inner left right outer full cross on group by order having limit offset insert into values update set delete create table alter drop index view database schema primary key foreign references default unique constraint distinct as union all case when then else end exists asc desc top with begin commit rollback grant revoke truncate use show describe explain if int integer varchar char text date datetime timestamp boolean decimal float")
        });

        public static readonly SyntaxLanguage Markdown = new("markdown", "Markdown", new MarkdownLexer());
        public static readonly SyntaxLanguage Log = new("log", "Журнал (log)", new LogLexer());

        public static readonly IReadOnlyList<SyntaxLanguage> All = new List<SyntaxLanguage>
        {
            Plain, Bash, Json, Yaml, Ini, Xml, Nginx, RouterOs, Cisco, PowerShell, Sql, Markdown, Log
        };

        public static SyntaxLanguage ById(string id) =>
            All.FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Plain;

        private static readonly Regex NginxSniff = new(
            @"\b(server|http|location|upstream|events|stream)\b[^;{}\n]*\{|<VirtualHost|<Directory",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex Shebang = new(
            @"^#!.*\b(ba|z|k|da|a)?sh\b", RegexOptions.Compiled);

        // Мова за іменем файла, а якщо розширення невідоме — за початком вмісту
        public static SyntaxLanguage Detect(string fileName, string text)
        {
            string name = Path.GetFileName(fileName ?? "").ToLowerInvariant();
            string head = text == null ? "" : (text.Length > 8000 ? text.Substring(0, 8000) : text);

            var custom = DetectCustom(name);
            if (custom != null) return custom;

            if (name.Contains("running-config") || name.Contains("startup-config")) return Cisco;
            if (name.StartsWith("nginx")) return Nginx;
            if (name.StartsWith("syslog") || name == "messages") return Log;

            string ext = Path.GetExtension(name).TrimStart('.');
            SyntaxLanguage byExt = null;

            switch (name.TrimStart('.'))
            {
                case "bashrc":
                case "profile":
                case "bash_profile":
                case "bash_aliases":
                case "bash_logout":
                case "zshrc":
                case "zprofile":
                    return Bash;
                case "gitconfig":
                case "editorconfig":
                case "env":
                    return Ini;
            }

            switch (ext)
            {
                case "sh": case "bash": case "zsh": case "ksh": byExt = Bash; break;
                case "json": case "jsonc": case "webmanifest": byExt = Json; break;
                case "yml": case "yaml": byExt = Yaml; break;
                case "ini":
                case "cfg":
                case "conf":
                case "cnf":
                case "service":
                case "timer":
                case "socket":
                case "mount":
                case "target":
                case "desktop":
                case "properties":
                case "toml":
                case "repo":
                    byExt = Ini; break;
                case "xml":
                case "html":
                case "htm":
                case "xhtml":
                case "svg":
                case "config":
                case "csproj":
                case "vbproj":
                case "props":
                case "targets":
                case "xaml":
                case "resx":
                case "plist":
                case "rss":
                case "xsd":
                case "xslt":
                case "manifest":
                case "nuspec":
                    byExt = Xml; break;
                case "rsc": byExt = RouterOs; break;
                case "ios": case "cisco": byExt = Cisco; break;
                case "ps1": case "psm1": case "psd1": byExt = PowerShell; break;
                case "sql": byExt = Sql; break;
                case "md": case "markdown": byExt = Markdown; break;
                case "log": byExt = Log; break;
            }

            if ((byExt == Ini && ext is "conf" or "cnf") && NginxSniff.IsMatch(head)) return Nginx;
            if (byExt != null) return byExt;

            // розширення невідоме — дивимося на початок
            if (Shebang.IsMatch(head)) return Bash;
            if (head.StartsWith("#!") && head.Contains("pwsh")) return PowerShell;

            string trimmed = head.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
            if (trimmed.StartsWith("<?xml") || trimmed.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
                return Xml;

            return Plain;
        }

        // Кольори за типом фрагмента (індекс — значення Tok)
        public static Color[] Colors(Palette p)
        {
            bool dark = AppTheme.IsDark;
            var c = new Color[16];

            c[(int)Tok.Plain] = p.Text;
            c[(int)Tok.Comment] = dark ? Color.FromArgb(106, 153, 85) : Color.FromArgb(0, 128, 0);
            c[(int)Tok.String] = dark ? Color.FromArgb(206, 145, 120) : Color.FromArgb(163, 21, 21);
            c[(int)Tok.Number] = dark ? Color.FromArgb(181, 206, 168) : Color.FromArgb(9, 134, 88);
            c[(int)Tok.Keyword] = dark ? Color.FromArgb(86, 156, 214) : Color.FromArgb(0, 0, 255);
            c[(int)Tok.Builtin] = dark ? Color.FromArgb(220, 220, 170) : Color.FromArgb(121, 94, 38);
            c[(int)Tok.Variable] = dark ? Color.FromArgb(156, 220, 254) : Color.FromArgb(0, 16, 128);
            c[(int)Tok.Key] = dark ? Color.FromArgb(78, 201, 176) : Color.FromArgb(38, 127, 153);
            c[(int)Tok.Tag] = dark ? Color.FromArgb(86, 156, 214) : Color.FromArgb(128, 0, 0);
            c[(int)Tok.Attr] = dark ? Color.FromArgb(156, 220, 254) : Color.FromArgb(210, 70, 0);
            c[(int)Tok.Section] = dark ? Color.FromArgb(197, 134, 192) : Color.FromArgb(175, 0, 219);
            c[(int)Tok.Error] = dark ? Color.FromArgb(244, 100, 100) : Color.FromArgb(200, 30, 30);
            c[(int)Tok.Warn] = dark ? Color.FromArgb(240, 170, 60) : Color.FromArgb(180, 110, 0);
            c[(int)Tok.Info] = dark ? Color.FromArgb(86, 180, 220) : Color.FromArgb(0, 110, 170);
            c[(int)Tok.Date] = dark ? Color.FromArgb(128, 150, 170) : Color.FromArgb(110, 110, 110);
            c[(int)Tok.Meta] = dark ? Color.FromArgb(197, 134, 192) : Color.FromArgb(175, 0, 219);
            return c;
        }
    }
}