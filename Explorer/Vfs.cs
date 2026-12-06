using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Explorer
{
    // Віртуальні шляхи:
    //   ZIP:    «<файл архіву>|\<шлях усередині>»,  наприклад C:\data\a.zip|\docs\x
    //   SFTP:   «sftp://<підключення>/<шлях>»,        наприклад sftp://web1/var/www
    //   Device: «dev://<пристрій>/<шлях>»,           наприклад dev://phone/DCIM
    internal static class Vfs
    {
        public const char Sep = '|';

        private static readonly string[] ZipContainers =
            { ".zip", ".jar", ".apk", ".nupkg", ".vsix", ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".epub" };

        private static string TempBase => Path.Combine(Path.GetTempPath(), "AureonFM");
        private static string TempRoot => Path.Combine(TempBase, "arc");

        static Vfs()
        {
            Task.Run(() => CleanupTemp(false));   // застарілі тимчасові файли минулих сеансів
        }

        // ---------- типи шляхів ----------

        public static bool IsDevice(string path) => DevicePath.TryParse(path, out _, out _);

        public static bool IsSftp(string path) => SftpPath.TryParse(path, out _, out _);

        public static bool IsVirtual(string path) =>
            IsSftp(path) || IsDevice(path) || (!string.IsNullOrEmpty(path) && path.IndexOf(Sep) > 0);

        public static bool IsZipFile(string path) =>
            path != null && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

        public static bool IsZipContainer(string path)
        {
            string ext = Path.GetExtension(path ?? "");
            return ZipContainers.Contains(ext, StringComparer.OrdinalIgnoreCase);
        }

        // ---------- ZIP-шляхи ----------

        public static string Root(string archive) => archive + Sep + "\\";

        public static string Compose(string archive, string inner) =>
            archive + Sep + "\\" + (inner ?? "").Trim('\\', '/');

        public static bool TrySplit(string path, out string archive, out string inner)
        {
            archive = "";
            inner = "";

            if (IsSftp(path) || IsDevice(path)) return false;

            int i = path == null ? -1 : path.IndexOf(Sep);
            if (i <= 0) return false;

            archive = path.Substring(0, i);
            inner = path.Substring(i + 1).Replace('/', '\\').Trim('\\');
            return true;
        }

        // ---------- загальне для всіх видів ----------

        public static string Normalize(string path)
        {
            if (IsDevice(path)) return DevicePath.Normalize(path);
            if (IsSftp(path)) return SftpPath.Normalize(path);
            return TrySplit(path, out var archive, out var inner) ? Compose(archive, inner) : path;
        }

        public static bool Same(string a, string b) =>
            string.Equals(Normalize(a ?? "").TrimEnd('\\', '/'), Normalize(b ?? "").TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);

        // Батьківська папка: з кореня архіву — звичайна папка, де лежить архів; з кореня SFTP/Device — null
        public static string Parent(string path)
        {
            if (IsDevice(path)) return DevicePath.Parent(path);
            if (IsSftp(path)) return SftpPath.Parent(path);

            if (!TrySplit(path, out var archive, out var inner)) return null;
            if (inner.Length == 0) return Path.GetDirectoryName(archive);

            if (IsSftp(path))
            {
                string up = SftpPath.Parent(path);
                if (up == null && SftpPath.TryParse(path, out var cn, out _) &&
                    !string.IsNullOrEmpty(SftpStore.Find(cn)?.Profile))
                    return DevicePath.Compose(cn, "");
                return up;
            }
            if (IsDevice(path)) return DevicePath.Parent(path);

            int i = inner.LastIndexOf('\\');
            return i < 0 ? Root(archive) : Compose(archive, inner.Substring(0, i));
        }

        // Звичайна папка, найближча до шляху (для пошуку, терміналу тощо)
        public static string LocalFolder(string path)
        {
            if (IsSftp(path) || IsDevice(path)) return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return TrySplit(path, out var archive, out _) ? (Path.GetDirectoryName(archive) ?? path) : path;
        }

        public static string LastName(string path)
        {
            if (IsDevice(path)) return DevicePath.LastName(path);
            if (IsSftp(path)) return SftpPath.LastName(path);

            if (!TrySplit(path, out var archive, out var inner))
                return Path.GetFileName((path ?? "").TrimEnd('\\', '/'));

            if (inner.Length == 0) return Path.GetFileName(archive);

            int i = inner.LastIndexOf('\\');
            return i < 0 ? inner : inner.Substring(i + 1);
        }

        // Шлях дочірнього елемента
        public static string Combine(string parent, string name)
        {
            if (DevicePath.TryParse(parent, out var dn, out var dr))
                return DevicePath.Compose(dn, DevicePath.Join(dr, name));

            if (SftpPath.TryParse(parent, out var n, out var remote))
                return SftpPath.Compose(n, SftpPath.Join(remote, name));

            if (TrySplit(parent, out var archive, out var inner))
                return Compose(archive, inner.Length == 0 ? name : inner + "\\" + name);

            return Path.Combine(parent, name);
        }

        // ---------- перегляд вмісту ----------

        public static bool DirectoryExists(string path)
        {
            if (IsDevice(path)) return DeviceProvider.DirectoryExists(path);
            if (IsSftp(path)) return SftpProvider.DirectoryExists(path);
            if (!TrySplit(path, out var archive, out var inner)) return false;

            try { return File.Exists(archive) && ZipProvider.GetIndex(archive).DirExists(inner); }
            catch { return false; }
        }

        public static List<FileEntry> List(string path, bool includeHidden, CancellationToken ct)
        {
            if (IsDevice(path)) return DeviceProvider.List(path, includeHidden, ct);
            if (IsSftp(path)) return SftpProvider.List(path, includeHidden, ct);

            if (!TrySplit(path, out var archive, out var inner))
                throw new ArgumentException("Не віртуальний шлях.");

            var idx = ZipProvider.GetIndex(archive);
            if (!idx.Dirs.TryGetValue(inner, out var children))
                throw new DirectoryNotFoundException(path);

            var list = new List<FileEntry>(children.Count);
            foreach (var c in children.Values)
            {
                ct.ThrowIfCancellationRequested();
                list.Add(new FileEntry
                {
                    Name = c.Name,
                    FullPath = Compose(archive, inner.Length == 0 ? c.Name : inner + "\\" + c.Name),
                    IsDirectory = c.IsDir,
                    Size = c.Size,
                    Modified = c.Modified
                });
            }
            return list;
        }

        public static FileEntry Stat(string path)
        {
            if (IsDevice(path)) return DeviceProvider.Stat(path);
            if (IsSftp(path)) return SftpProvider.Stat(path);
            if (!TrySplit(path, out var archive, out var inner)) return null;

            try
            {
                var info = ZipProvider.GetIndex(archive).Find(inner);
                if (info == null) return null;

                return new FileEntry
                {
                    Name = inner.Length == 0 ? Path.GetFileName(archive) : info.Name,
                    FullPath = Compose(archive, inner),
                    IsDirectory = info.IsDir,
                    Size = info.Size,
                    Modified = info.Modified
                };
            }
            catch { return null; }
        }

        // ---------- тимчасові копії ----------

        // Файл з архіву або сервера → тимчасовий файл (null — не вдалося або завеликий)
        public static string ExtractToTemp(string path, long maxBytes = long.MaxValue)
        {
            if (IsDevice(path)) return DeviceProvider.ExportToTemp(path);
            if (IsSftp(path)) return SftpProvider.DownloadToTemp(path, Math.Min(maxBytes, AppSettings.Current.RemoteOpenLimitMB * 1024L * 1024));
            if (!TrySplit(path, out var archive, out var inner)) return path;

            try
            {
                var idx = ZipProvider.GetIndex(archive);
                var info = idx.Find(inner);
                if (info == null || info.IsDir || info.Size > maxBytes) return null;

                string baseDir = Path.Combine(TempRoot, ZipProvider.StampKey(archive), "files");
                string target = Path.GetFullPath(Path.Combine(baseDir, inner));
                if (!target.StartsWith(Path.GetFullPath(baseDir), StringComparison.OrdinalIgnoreCase)) return null;

                if (File.Exists(target) && new FileInfo(target).Length == info.Size) return target;

                Directory.CreateDirectory(Path.GetDirectoryName(target));

                using var zip = ZipProvider.Open(archive);
                var entry = zip.GetEntry(info.Original);
                if (entry == null) return null;

                using (var input = entry.Open())
                using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.Read))
                    input.CopyTo(output);

                try { File.SetLastWriteTime(target, info.Modified); } catch { }
                return target;
            }
            catch { return null; }
        }

        // Файл або папка → тимчасовий шлях (для перетягування й буфера обміну).
        // Папки сервера/пристрою не підтримуються (використовуйте F5).
        public static string ExtractAnyToTemp(string path)
        {
            if (IsDevice(path)) return ExtractToTemp(path);
            if (IsSftp(path)) return ExtractToTemp(path);
            if (!TrySplit(path, out var archive, out var inner)) return path;

            try
            {
                var idx = ZipProvider.GetIndex(archive);
                var info = idx.Find(inner);
                if (info == null) return null;
                if (!info.IsDir) return ExtractToTemp(path);

                string baseDir = Path.GetFullPath(Path.Combine(TempRoot, ZipProvider.StampKey(archive), "dirs", inner));
                Directory.CreateDirectory(baseDir);

                using var zip = ZipProvider.Open(archive);
                foreach (var (rel, e) in ZipProvider.Descendants(idx, inner))
                {
                    string target = Path.GetFullPath(Path.Combine(baseDir, rel));
                    if (!target.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)) continue;

                    if (e.IsDir) { Directory.CreateDirectory(target); continue; }

                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    if (File.Exists(target) && new FileInfo(target).Length == e.Size) continue;

                    var entry = zip.GetEntry(e.Original);
                    if (entry == null) continue;

                    using (var input = entry.Open())
                    using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.Read))
                        input.CopyTo(output);

                    try { File.SetLastWriteTime(target, e.Modified); } catch { }
                }
                return baseDir;
            }
            catch { return null; }
        }

        // all = false: лише старші за добу (запуск); true: усе (вихід)
        public static void CleanupTemp(bool all)
        {
            foreach (var root in new[] { TempRoot, Path.Combine(TempBase, "sftp"), Path.Combine(TempBase, "dev") })
            {
                try
                {
                    if (!Directory.Exists(root)) continue;

                    foreach (var dir in Directory.GetDirectories(root))
                    {
                        try
                        {
                            if (all || Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddDays(-1))
                                Directory.Delete(dir, true);
                        }
                        catch { /* файл ще відкритий у програмі — лишаємо до наступного разу */ }
                    }
                }
                catch { }
            }
        }
    }

    // ---------- ZIP ----------

    internal sealed class ZipEntryInfo
    {
        public string Name = "";        // ім'я для показу (очищене від небезпечних символів)
        public string Original = "";    // справжнє ім'я запису в архіві (для пошуку запису)
        public bool IsDir;
        public long Size;
        public DateTime Modified = DateTime.MinValue;
        public int Ordinal = -1;
    }

    internal sealed class ZipIndex
    {
        public DateTime Stamp;
        public long Length;

        // ключ папки: "" — корінь, "a", "a\b"; значення — діти за іменем
        public readonly Dictionary<string, Dictionary<string, ZipEntryInfo>> Dirs =
            new(StringComparer.OrdinalIgnoreCase);

        public bool DirExists(string inner) => inner.Length == 0 || Dirs.ContainsKey(inner);

        public ZipEntryInfo Find(string inner)
        {
            if (inner.Length == 0) return new ZipEntryInfo { Name = "", IsDir = true };

            int i = inner.LastIndexOf('\\');
            string parent = i < 0 ? "" : inner.Substring(0, i);
            string name = i < 0 ? inner : inner.Substring(i + 1);

            return Dirs.TryGetValue(parent, out var d) && d.TryGetValue(name, out var info) ? info : null;
        }
    }

    internal static class ZipProvider
    {
        private static readonly Encoding Cp437;
        private static readonly Encoding StrictCp437;
        private static readonly Dictionary<string, ZipIndex> cache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, object> locks = new(StringComparer.OrdinalIgnoreCase);


        public static void Invalidate(string archivePath)
        {
            lock (cache) cache.Remove(archivePath);
        }

        static ZipProvider()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            Cp437 = Encoding.GetEncoding(437);
            StrictCp437 = Encoding.GetEncoding(437, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
        }

        // Імена без прапорця UTF-8 читаємо як CP437 (байти зберігаються без втрат) і за потреби перекодовуємо
        public static ZipArchive Open(string archivePath)
        {
            var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            try { return new ZipArchive(fs, ZipArchiveMode.Read, false, Cp437); }
            catch { fs.Dispose(); throw; }
        }

        public static string StampKey(string archivePath)
        {
            var fi = new FileInfo(archivePath);
            string s = archivePath.ToLowerInvariant() + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
            return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s))).Substring(0, 12);
        }

        private static object LockFor(string archivePath)
        {
            lock (locks)
            {
                if (!locks.TryGetValue(archivePath, out var o)) locks[archivePath] = o = new object();
                return o;
            }
        }

        public static ZipIndex GetIndex(string archivePath)
        {
            var fi = new FileInfo(archivePath);
            if (!fi.Exists) throw new FileNotFoundException("Архів не знайдено.", archivePath);

            lock (LockFor(archivePath))   // один потік будує індекс, решта чекають готовий
            {
                lock (cache)
                {
                    if (cache.TryGetValue(archivePath, out var cached) &&
                        cached.Stamp == fi.LastWriteTimeUtc && cached.Length == fi.Length)
                        return cached;
                }

                var built = Build(archivePath, fi);
                lock (cache) cache[archivePath] = built;
                return built;
            }
        }

        private static string Sanitize(string part)
        {
            var bad = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(part.Length);
            foreach (char c in part) sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);
            return sb.ToString().TrimEnd(' ', '.');
        }

        private static ZipIndex Build(string archivePath, FileInfo fi)
        {
            var idx = new ZipIndex { Stamp = fi.LastWriteTimeUtc, Length = fi.Length };
            idx.Dirs[""] = new Dictionary<string, ZipEntryInfo>(StringComparer.OrdinalIgnoreCase);

            using var zip = Open(archivePath);

            int ord = -1;
            foreach (var entry in zip.Entries)
            {
                ord++;

                string raw = entry.FullName;
                string full = FixName(raw).Replace('/', '\\');
                bool isDir = full.EndsWith('\\');

                var parts = full.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || parts.Any(p => p == ".." || p == ".")) continue;   // захист від Zip Slip

                for (int i = 0; i < parts.Length; i++)
                {
                    parts[i] = Sanitize(parts[i]);
                    if (parts[i].Length == 0) parts[i] = "_";
                }

                DateTime mod;
                try { mod = entry.LastWriteTime.LocalDateTime; } catch { mod = DateTime.MinValue; }

                string key = "";
                for (int i = 0; i < parts.Length; i++)
                {
                    bool last = i == parts.Length - 1;

                    if (!idx.Dirs.TryGetValue(key, out var children))
                        idx.Dirs[key] = children = new Dictionary<string, ZipEntryInfo>(StringComparer.OrdinalIgnoreCase);

                    if (last && !isDir)
                    {
                        children[parts[i]] = new ZipEntryInfo
                        {
                            Name = parts[i],
                            Original = raw,
                            IsDir = false,
                            Size = entry.Length,
                            Modified = mod,
                            Ordinal = ord
                        };
                    }
                    else
                    {
                        if (!children.TryGetValue(parts[i], out var d))
                            children[parts[i]] = d = new ZipEntryInfo { Name = parts[i], IsDir = true };

                        if (last)   // явний запис папки
                        {
                            d.Modified = mod;
                            d.Original = raw;
                            d.Ordinal = ord;
                        }

                        key = key.Length == 0 ? parts[i] : key + "\\" + parts[i];
                        if (!idx.Dirs.ContainsKey(key))
                            idx.Dirs[key] = new Dictionary<string, ZipEntryInfo>(StringComparer.OrdinalIgnoreCase);
                    }
                }
            }

            return idx;
        }


        private static bool IsCyr(char c) => c >= '\u0400' && c <= '\u04FF';

        private static bool IsLowerCyr(char c) =>
            (c >= 'а' && c <= 'я') || c == 'ё' || c == 'і' || c == 'ї' || c == 'є' || c == 'ґ';

        // Ім'я без прапорця UTF-8 (старі архіватори): пробуємо CP866 та Windows-1251, вибираємо найбільш «кириличне»
        private static string FixName(string name)
        {
            bool ascii = true;
            foreach (char c in name) if (c > 127) { ascii = false; break; }
            if (ascii) return name;

            byte[] bytes;
            try { bytes = StrictCp437.GetBytes(name); }
            catch { return name; }   // ім'я вже в UTF-8 (прапорець EFS): символи поза CP437

            string best = null;
            int bestLower = -1, bestCyr = 0;

            foreach (int cp in new[] { 866, 1251 })
            {
                string s = Encoding.GetEncoding(cp).GetString(bytes);

                int letters = 0, cyr = 0, lower = 0;
                foreach (char c in s)
                {
                    if (!char.IsLetter(c)) continue;
                    letters++;
                    if (IsCyr(c)) cyr++;
                    if (IsLowerCyr(c)) lower++;
                }

                if (letters > 0 && cyr * 2 >= letters && (lower > bestLower || (lower == bestLower && cyr > bestCyr)))
                {
                    best = s;
                    bestLower = lower;
                    bestCyr = cyr;
                }
            }

            return best ?? name;
        }

        // Усі вкладені елементи папки: (шлях відносно папки, опис)
        public static IEnumerable<(string Rel, ZipEntryInfo Info)> Descendants(ZipIndex idx, string innerDir)
        {
            var stack = new Stack<(string Dir, string Rel)>();
            stack.Push((innerDir, ""));

            while (stack.Count > 0)
            {
                var (dir, rel) = stack.Pop();
                if (!idx.Dirs.TryGetValue(dir, out var children)) continue;

                foreach (var kv in children)
                {
                    string childRel = rel.Length == 0 ? kv.Key : rel + "\\" + kv.Key;
                    string childDir = dir.Length == 0 ? kv.Key : dir + "\\" + kv.Key;

                    yield return (childRel, kv.Value);
                    if (kv.Value.IsDir) stack.Push((childDir, childRel));
                }
            }
        }
    }
}