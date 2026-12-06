using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Explorer
{
    // Опис власної мови підсвічування (JSON у %AppData%\TwopanePlus\syntax)
    internal sealed class CustomLanguageDef
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public List<string> Extensions { get; set; } = new();
        public List<string> FileNames { get; set; } = new();
        public List<string> LineComments { get; set; } = new();
        public string BlockOpen { get; set; } = "";
        public string BlockClose { get; set; } = "";
        public string Quotes { get; set; } = "\"'";
        public string Escape { get; set; } = "\\";
        public bool IgnoreCase { get; set; }
        public bool Dollar { get; set; }
        public bool DashOptions { get; set; }
        public bool KeyEquals { get; set; }
        public bool HyphenWords { get; set; }
        public bool FuncCall { get; set; }
        public bool CommentNeedsBoundary { get; set; }
        public bool CommentAtStartOnly { get; set; }
        public List<string> Keywords { get; set; } = new();
        public List<string> Builtins { get; set; } = new();
    }

    internal static partial class Syntax
    {
        public static string CustomDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TwopanePlus", "syntax");

        private static List<(CustomLanguageDef Def, SyntaxLanguage Lang)> custom = new();
        private static string customStamp = "";

        private static readonly JsonSerializerOptions CustomJson = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static List<string> CleanList(List<string> list, int maxItems, int maxLen) =>
            (list ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x) && x.Length <= maxLen)
                .Select(x => x.Trim())
                .Distinct()
                .Take(maxItems)
                .ToList();

        private static SyntaxLanguage BuildCustom(CustomLanguageDef d)
        {
            var cmp = d.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            bool block = !string.IsNullOrEmpty(d.BlockOpen) && !string.IsNullOrEmpty(d.BlockClose);

            var lexer = new GenericLexer
            {
                LineComments = d.LineComments.ToArray(),
                CommentNeedsBoundary = d.CommentNeedsBoundary,
                CommentAtStartOnly = d.CommentAtStartOnly,
                BlockOpen = block ? d.BlockOpen : null,
                BlockClose = block ? d.BlockClose : null,
                Quotes = d.Quotes ?? "",
                Escape = string.IsNullOrEmpty(d.Escape) ? '\0' : d.Escape[0],
                Dollar = d.Dollar,
                DashOptions = d.DashOptions,
                KeyEquals = d.KeyEquals,
                HyphenWords = d.HyphenWords,
                FuncCall = d.FuncCall,
                Keywords = new HashSet<string>(d.Keywords, cmp),
                Builtins = new HashSet<string>(d.Builtins, cmp)
            };

            return new SyntaxLanguage(d.Id, d.Title, lexer);
        }

        // Перечитує файли лише якщо вони змінилися; некоректні файли пропускаються
        private static List<(CustomLanguageDef Def, SyntaxLanguage Lang)> LoadCustom()
        {
            try
            {
                string dir = CustomDirectory;
                if (!Directory.Exists(dir)) { custom = new(); customStamp = ""; return custom; }

                var files = new DirectoryInfo(dir).GetFiles("*.json");
                string stamp = string.Join("|", files.Select(f => f.Name + f.LastWriteTimeUtc.Ticks));
                if (stamp == customStamp) return custom;

                var list = new List<(CustomLanguageDef, SyntaxLanguage)>();
                var ids = new HashSet<string>(All.Select(l => l.Id), StringComparer.OrdinalIgnoreCase);

                foreach (var f in files.Where(f => f.Length <= 256 * 1024).Take(40))
                {
                    try
                    {
                        var d = JsonSerializer.Deserialize<CustomLanguageDef>(File.ReadAllText(f.FullName), CustomJson);
                        if (d == null) continue;

                        d.Id = (d.Id ?? "").Trim().ToLowerInvariant();
                        if (d.Id.Length == 0 || d.Id.Length > 32 ||
                            !d.Id.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_') || !ids.Add(d.Id))
                            continue;

                        d.Title = string.IsNullOrWhiteSpace(d.Title) ? d.Id : d.Title.Trim();
                        if (d.Title.Length > 48) d.Title = d.Title.Substring(0, 48);

                        d.Extensions = CleanList(d.Extensions, 50, 16);
                        d.FileNames = CleanList(d.FileNames, 50, 64);
                        d.LineComments = CleanList(d.LineComments, 5, 8);
                        d.Keywords = CleanList(d.Keywords, 5000, 48);
                        d.Builtins = CleanList(d.Builtins, 5000, 48);
                        d.BlockOpen = (d.BlockOpen ?? "").Length > 8 ? "" : d.BlockOpen ?? "";
                        d.BlockClose = (d.BlockClose ?? "").Length > 8 ? "" : d.BlockClose ?? "";
                        d.Quotes = (d.Quotes ?? "").Length > 6 ? "\"'": d.Quotes ?? "";

                        list.Add((d, BuildCustom(d)));
                    }
                    catch { /* пошкоджений файл мови пропускаємо */ }
                }

                custom = list;
                customStamp = stamp;
                return custom;
            }
            catch { return custom; }
        }

        public static IReadOnlyList<SyntaxLanguage> CustomLanguages() => LoadCustom().Select(x => x.Lang).ToList();

        private static SyntaxLanguage DetectCustom(string lowerName)
        {
            string ext = Path.GetExtension(lowerName).TrimStart('.');

            foreach (var (def, lang) in LoadCustom())
            {
                if (def.FileNames.Any(n => string.Equals(n, lowerName, StringComparison.OrdinalIgnoreCase)) ||
                    (ext.Length > 0 && def.Extensions.Any(x => string.Equals(x.TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase))))
                    return lang;
            }
            return null;
        }
    }
}
