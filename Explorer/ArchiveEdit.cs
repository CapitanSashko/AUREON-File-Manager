using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Explorer
{
    // Транзакція редагування ZIP: усі зміни — у тимчасовій копії, оригінал підміняється лише при успіху
    internal sealed class ArchiveEditor : IDisposable
    {
        // У режимі оновлення .NET тримає змінені й нові записи в пам'яті
        public const long MaxEditBytes = 512L * 1024 * 1024;

        private readonly string archive;
        private readonly string tmp;
        private ZipArchive zip;
        private bool done;

        public ZipArchive Zip => zip;

        public ArchiveEditor(string archivePath)
        {
            archive = archivePath;
            tmp = archivePath + ".~" + Guid.NewGuid().ToString("N").Substring(0, 8);

            File.Copy(archivePath, tmp, true);

            FileStream fs = null;
            try
            {
                fs = new FileStream(tmp, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                zip = new ZipArchive(fs, ZipArchiveMode.Update, false, Encoding.UTF8);
            }
            catch
            {
                fs?.Dispose();
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }

        // Записи на початок роботи: індекси з ZipIndex (Ordinal) відповідають цьому списку
        public List<ZipArchiveEntry> Snapshot() => zip.Entries.ToList();

        public void Commit()
        {
            var z = zip;
            zip = null;
            z.Dispose();                        // тут .NET записує зміни у файл
            File.Move(tmp, archive, true);      // готовий архів підміняє оригінал
            done = true;
            ZipProvider.Invalidate(archive);
        }

        public void Dispose()
        {
            if (done) return;
            try { zip?.Dispose(); } catch { }
            try { File.Delete(tmp); } catch { }
        }
    }

    // Невеликі синхронні операції над архівом
    internal static class ArchiveTools
    {
        public static void CreateFolder(string archive, string inner)
        {
            var idx = ZipProvider.GetIndex(archive);
            if (idx.Find(inner) != null) throw new IOException("В архіві вже є елемент з таким іменем.");

            using var ed = new ArchiveEditor(archive);
            ed.Zip.CreateEntry(inner.Replace('\\', '/').TrimEnd('/') + "/");
            ed.Commit();
        }

        public static void CreateFile(string archive, string inner)
        {
            var idx = ZipProvider.GetIndex(archive);
            if (idx.Find(inner) != null) throw new IOException("В архіві вже є елемент з таким іменем.");

            using var ed = new ArchiveEditor(archive);
            var entry = ed.Zip.CreateEntry(inner.Replace('\\', '/'));
            using (entry.Open()) { }   // порожній файл
            ed.Commit();
        }

        // Перейменування файлу або папки (для папки перейменовуються всі вкладені записи)
        public static void Rename(string virtualPath, string newName)
        {
            if (!Vfs.TrySplit(virtualPath, out var archive, out var inner) || inner.Length == 0)
                throw new InvalidOperationException("Корінь архіву перейменувати не можна.");

            var idx = ZipProvider.GetIndex(archive);
            var info = idx.Find(inner) ?? throw new FileNotFoundException("Елемент не знайдено в архіві.");

            int i = inner.LastIndexOf('\\');
            string parent = i < 0 ? "" : inner.Substring(0, i);
            string newInner = parent.Length == 0 ? newName : parent + "\\" + newName;

            bool caseOnly = string.Equals(inner, newInner, StringComparison.OrdinalIgnoreCase);
            if (!caseOnly && idx.Find(newInner) != null)
                throw new IOException($"«{newName}» уже існує в цій папці.");

            // що саме переносимо: (запис, новий повний шлях)
            var moves = new List<(ZipEntryInfo Info, string NewPath)>();
            if (!info.IsDir) moves.Add((info, newInner));
            else
            {
                if (info.Ordinal >= 0) moves.Add((info, newInner));   // явний запис папки
                foreach (var (rel, child) in ZipProvider.Descendants(idx, inner))
                    if (child.Ordinal >= 0) moves.Add((child, newInner + "\\" + rel));
            }

            long bytes = moves.Where(m => !m.Info.IsDir).Sum(m => m.Info.Size);
            if (bytes > ArchiveEditor.MaxEditBytes)
                throw new IOException("Занадто великий обсяг для перейменування всередині архіву (ліміт 512 МБ).");

            using var ed = new ArchiveEditor(archive);
            var snap = ed.Snapshot();

            foreach (var (e, newPath) in moves)
            {
                var old = snap[e.Ordinal];

                if (e.IsDir)
                    ed.Zip.CreateEntry(newPath.Replace('\\', '/').TrimEnd('/') + "/");
                else
                {
                    var ne = ed.Zip.CreateEntry(newPath.Replace('\\', '/'), CompressionLevel.Optimal);
                    try { ne.LastWriteTime = old.LastWriteTime; } catch { }

                    using var src = old.Open();
                    using var dst = ne.Open();
                    src.CopyTo(dst);
                }

                old.Delete();
            }

            // папка без явного запису та без вмісту: зберігаємо її новим записом
            if (info.IsDir && moves.Count == 0)
                ed.Zip.CreateEntry(newInner.Replace('\\', '/').TrimEnd('/') + "/");

            ed.Commit();
        }
    }
}