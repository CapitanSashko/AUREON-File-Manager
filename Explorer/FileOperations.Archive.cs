using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Explorer
{
    // Операції з архівами: розпаковка вибраних елементів ZIP та створення ZIP
    public sealed partial class FileOperations
    {
        private sealed record ExtractJob(string Archive, string Inner, string Rel, ZipEntryInfo Info);
        private sealed record PackItem(string Path, string Name, bool IsDir, long Size);

        public Task<OperationReport> ExtractAsync(IReadOnlyList<string> virtualItems, string destDir)
            => Task.Run(() => RunExtract(virtualItems, destDir));

        public Task<OperationReport> PackAsync(IReadOnlyList<string> localItems, string zipPath)
            => Task.Run(() => RunPack(localItems, zipPath));

        private ConflictAction ResolveConflictInfo(ConflictInfo info)
        {
            if (SkipIdentical && info.SourceSize == info.TargetSize &&
                Math.Abs((info.SourceModified - info.TargetModified).TotalSeconds) <= 2)
                return ConflictAction.Skip;

            if (stickyAction.HasValue) return stickyAction.Value;
            if (resolver == null) return ConflictAction.Skip;

            var decision = resolver(info);
            if (decision.Action == ConflictAction.Cancel)
                throw new OperationCanceledException();

            if (decision.ApplyToAll) stickyAction = decision.Action;
            return decision.Action;
        }

        // ---------- розпаковка ----------

        private OperationReport RunExtract(IReadOnlyList<string> items, string destDir)
        {
            var archives = new Dictionary<string, ZipArchive>(StringComparer.OrdinalIgnoreCase);

            try
            {
                byBytes = true;
                toDir = destDir;

                // план: усі файли й папки, які треба розпакувати
                var jobs = new List<ExtractJob>();
                foreach (var vp in items)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Vfs.TrySplit(vp, out var archive, out var inner) || inner.Length == 0) continue;

                    var idx = ZipProvider.GetIndex(archive);
                    var info = idx.Find(inner);
                    if (info == null) { Fail(vp, "Елемент не знайдено в архіві."); continue; }

                    fromDir = archive;
                    jobs.Add(new ExtractJob(archive, inner, info.Name, info));

                    if (info.IsDir)
                        foreach (var (rel, child) in ZipProvider.Descendants(idx, inner))
                            jobs.Add(new ExtractJob(archive, inner + "\\" + rel, info.Name + "\\" + rel, child));
                }

                total = jobs.Where(j => !j.Info.IsDir).Sum(j => j.Info.Size);
                totalItems = jobs.Count(j => !j.Info.IsDir);
                PushProgress(true);

                string destFull = Path.GetFullPath(destDir).TrimEnd('\\') + "\\";

                foreach (var job in jobs)
                {
                    token.ThrowIfCancellationRequested();
                    gate.Wait(token);

                    try { ExtractOne(job, destDir, destFull, archives); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Fail(job.Rel, ex.Message); }
                    finally { if (!job.Info.IsDir) doneItems++; }

                    PushProgress(false);
                }
            }
            catch (OperationCanceledException) { report.Cancelled = true; }
            catch (Exception ex) { Fail(items.Count > 0 ? items[0] : "", ex.Message); }
            finally
            {
                foreach (var z in archives.Values) z.Dispose();
            }

            PushProgress(true);
            return report;
        }

        private void ExtractOne(ExtractJob job, string destDir, string destFull, Dictionary<string, ZipArchive> archives)
        {
            string target = Path.GetFullPath(Path.Combine(destDir, job.Rel));

            // Zip Slip: розпаковка не повинна вийти за межі папки призначення
            if (!target.StartsWith(destFull, StringComparison.OrdinalIgnoreCase))
            {
                Fail(job.Rel, "Небезпечний шлях в архіві.");
                return;
            }

            if (job.Info.IsDir)
            {
                Directory.CreateDirectory(target);
                return;
            }

            current = job.Info.Name;
            PushProgress(false);

            Directory.CreateDirectory(Path.GetDirectoryName(target));

            if (Directory.Exists(target))
            {
                Fail(job.Rel, "У призначенні є папка з таким самим іменем.");
                Advance(job.Info.Size);
                return;
            }

            bool overwrite = false;
            if (File.Exists(target))
            {
                var act = ResolveConflictInfo(new ConflictInfo
                {
                    SourcePath = Vfs.Compose(job.Archive, job.Inner),
                    TargetPath = target,
                    SourceSize = job.Info.Size,
                    TargetSize = new FileInfo(target).Length,
                    SourceModified = job.Info.Modified,
                    TargetModified = File.GetLastWriteTime(target)
                });

                switch (act)
                {
                    case ConflictAction.Skip:
                        report.Skipped++;
                        Advance(job.Info.Size);
                        return;
                    case ConflictAction.KeepBoth:
                        target = UniquePath(target);
                        break;
                    case ConflictAction.Overwrite:
                        overwrite = true;
                        break;
                }
            }

            if (!archives.TryGetValue(job.Archive, out var zip))
            {
                zip = ZipProvider.Open(job.Archive);
                archives[job.Archive] = zip;
            }

            var entry = zip.GetEntry(job.Info.Original)
                        ?? throw new FileNotFoundException("Запис не знайдено в архіві.");

            using (var input = entry.Open())
                WriteStreamToFile(input, target, overwrite, job.Info.Modified);

            report.Ok++;
        }

        // Запис потоку у файл: при заміні — через тимчасовий файл; недописане видаляється
        private void WriteStreamToFile(Stream input, string target, bool overwrite, DateTime modified)
        {
            bool targetExists = overwrite && File.Exists(target);
            if (targetExists) ClearReadOnly(target);

            string writePath = targetExists
                ? target + ".~" + Guid.NewGuid().ToString("N").Substring(0, 8)
                : target;

            bool created = false, completed = false;
            try
            {
                {
                    using var output = new FileStream(writePath, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, BufferSize, FileOptions.SequentialScan);
                    created = true;

                    var buffer = new byte[BufferSize];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        gate.Wait(token);

                        output.Write(buffer, 0, read);
                        Advance(read);
                    }
                }

                if (modified != DateTime.MinValue)
                    try { File.SetLastWriteTime(writePath, modified); } catch { }

                if (writePath != target) File.Move(writePath, target, true);
                completed = true;
            }
            finally
            {
                if (created && !completed)
                {
                    try { File.Delete(writePath); } catch { }
                }
            }
        }

        // ---------- створення ZIP ----------

        private static long SafeLength(string path)
        {
            try { return new FileInfo(path).Length; } catch { return 0; }
        }

        private void CollectDir(string dir, string zipName, List<PackItem> plan, string zipFull)
        {
            var di = new DirectoryInfo(dir);
            if (di.Attributes.HasFlag(FileAttributes.ReparsePoint)) { report.Skipped++; return; }

            plan.Add(new PackItem(dir, zipName, true, 0));

            try
            {
                foreach (var f in di.EnumerateFiles())
                {
                    token.ThrowIfCancellationRequested();
                    if (SamePath(f.FullName, zipFull)) continue;   // сам архів у нього не кладемо
                    plan.Add(new PackItem(f.FullName, zipName + "\\" + f.Name, false, f.Length));
                }

                foreach (var d in di.EnumerateDirectories())
                    CollectDir(d.FullName, zipName + "\\" + d.Name, plan, zipFull);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Fail(dir, ex.Message); }
        }

        private OperationReport RunPack(IReadOnlyList<string> items, string zipPath)
        {
            string tmp = zipPath + ".~" + Guid.NewGuid().ToString("N").Substring(0, 8);
            bool moved = false;

            try
            {
                byBytes = true;
                fromDir = items.Count > 0 ? Path.GetDirectoryName(items[0].TrimEnd('\\', '/')) ?? "" : "";
                toDir = zipPath;

                var plan = new List<PackItem>();
                string zipFull = Path.GetFullPath(zipPath);

                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();

                    string clean = item.TrimEnd('\\', '/');
                    string name = Path.GetFileName(clean);

                    if (Directory.Exists(clean)) CollectDir(clean, name, plan, zipFull);
                    else if (File.Exists(clean))
                    {
                        if (!SamePath(clean, zipFull))
                            plan.Add(new PackItem(clean, name, false, SafeLength(clean)));
                    }
                    else Fail(item, "Не знайдено.");
                }

                total = plan.Where(x => !x.IsDir).Sum(x => x.Size);
                totalItems = plan.Count(x => !x.IsDir);
                PushProgress(true);

                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, false, Encoding.UTF8))
                {
                    foreach (var it in plan)
                    {
                        token.ThrowIfCancellationRequested();
                        gate.Wait(token);

                        try
                        {
                            if (it.IsDir)
                            {
                                zip.CreateEntry(it.Name.Replace('\\', '/').TrimEnd('/') + "/");
                                continue;
                            }

                            AddFileEntry(zip, it.Path, it.Name);
                            report.Ok++;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { Fail(it.Path, ex.Message); }
                        finally { if (!it.IsDir) doneItems++; }
                    }
                }

                File.Move(tmp, zipPath, true);   // готовий архів підміняє старий лише після успішного завершення
                moved = true;
            }
            catch (OperationCanceledException) { report.Cancelled = true; }
            catch (Exception ex) { Fail(zipPath, ex.Message); }
            finally
            {
                if (!moved)
                {
                    try { File.Delete(tmp); } catch { }
                }
            }

            PushProgress(true);
            return report;
        }

        private void AddFileEntry(ZipArchive zip, string path, string name)
        {
            current = Path.GetFileName(path);
            PushProgress(false);

            var fi = new FileInfo(path);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.SequentialScan);

            var entry = zip.CreateEntry(name.Replace('\\', '/'), CompressionLevel.Optimal);
            try { entry.LastWriteTime = new DateTimeOffset(fi.LastWriteTime); } catch { /* поза діапазоном 1980–2107 */ }

            using var output = entry.Open();
            var buffer = new byte[BufferSize];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                gate.Wait(token);

                output.Write(buffer, 0, read);
                Advance(read);
            }
        }
    }
}