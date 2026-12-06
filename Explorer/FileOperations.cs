using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;

namespace Explorer
{
    public enum SyncKind { Copy, CreateDir, Delete }

    // Один крок синхронізації. Source/Target — звичайні шляхи або sftp://…;
    // для Delete шлях, що видаляється, лежить у Target
    public sealed record SyncStep(SyncKind Kind, string Source, string Target, long Size, DateTime Modified = default);
    public enum ConflictAction { Overwrite, Skip, KeepBoth, Cancel }

    public sealed class ConflictDecision
    {
        public ConflictAction Action { get; init; }
        public bool ApplyToAll { get; init; }
    }

    public sealed class ConflictInfo
    {
        public string SourcePath { get; init; } = "";
        public string TargetPath { get; init; } = "";
        public long SourceSize { get; init; }
        public long TargetSize { get; init; }
        public DateTime SourceModified { get; init; }
        public DateTime TargetModified { get; init; }
    }

    public sealed class OperationProgress
    {
        public long Done { get; init; }
        public long Total { get; init; }
        public int ItemsDone { get; init; }
        public int ItemsTotal { get; init; }
        public string Current { get; init; } = "";
        public string From { get; init; } = "";
        public string To { get; init; } = "";
        public bool ByBytes { get; init; }
    }

    public sealed class OperationReport
    {
        public int Ok { get; set; }
        public int Skipped { get; set; }
        public int Failed { get; set; }
        public bool Cancelled { get; set; }
        public List<string> Errors { get; } = new();
    }

    // Файлові операції. Один екземпляр = одна операція (не використовувати повторно).
    // Виконується у фоновому потоці; прогрес і конфлікти передаються через колбеки.
    public sealed partial class FileOperations
    {
        private const int BufferSize = 1024 * 1024;

        private readonly IProgress<OperationProgress> progress;
        private readonly CancellationToken token;
        private readonly Func<ConflictInfo, ConflictDecision> resolver;
        private readonly OperationReport report = new();
        private readonly Stopwatch throttle = Stopwatch.StartNew();
        private readonly ManualResetEventSlim gate = new(true);   // false = пауза

        private ConflictAction? stickyAction;   // рішення «для всіх»
        private long total, done;
        private int totalItems, doneItems;
        private bool byBytes;
        private string current = "", fromDir = "", toDir = "";

        // Якщо true — копіювання в ту саму папку створює копію «назва (2)» замість помилки
        public bool DuplicateOnSamePath { get; set; }
        // Повторний запуск: однакові файли (розмір і час) пропускаються без запитів
        public bool SkipIdentical { get; set; }

        public bool IsPaused => !gate.IsSet;
        public void Pause() => gate.Reset();
        public void Resume() => gate.Set();

        public FileOperations(IProgress<OperationProgress> progress, CancellationToken token,
                              Func<ConflictInfo, ConflictDecision> resolver)
        {
            this.progress = progress;
            this.token = token;
            this.resolver = resolver;
        }

        public static string FormatSize(long bytes)
        {
            string[] units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
            double v = bytes;
            int i = 0;
            while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
            return i == 0 ? $"{bytes} Б" : $"{v:0.##} {units[i]}";
        }

        #region Публічні операції

        public Task<OperationReport> CopyAsync(IReadOnlyList<string> items, string destDir)
            => Task.Run(() => RunTransfer(items, destDir, move: false));

        public Task<OperationReport> MoveAsync(IReadOnlyList<string> items, string destDir)
            => Task.Run(() => RunTransfer(items, destDir, move: true));

        public Task<OperationReport> DeleteAsync(IReadOnlyList<string> items, bool permanent)
            => Task.Run(() => RunDelete(items, permanent));

        #endregion

        #region Копіювання / переміщення

        private OperationReport RunTransfer(IReadOnlyList<string> items, string destDir, bool move)
        {
            try
            {
                fromDir = items.Count > 0 ? Path.GetDirectoryName(items[0].TrimEnd('\\', '/')) ?? "" : "";
                toDir = destDir;

                // Переміщення в межах одного тому — це швидке перейменування, рахуємо за елементами.
                bool fastMove = move && items.All(i => SameVolume(i, destDir));

                if (fastMove)
                {
                    byBytes = false;
                    total = items.Count;
                }
                else
                {
                    byBytes = true;
                    foreach (var i in items)
                    {
                        token.ThrowIfCancellationRequested();
                        Measure(i, out long size, out int files);
                        total += size;
                        totalItems += files;
                    }
                }
                PushProgress(true);

                foreach (var src in items)
                {
                    token.ThrowIfCancellationRequested();

                    string name = Path.GetFileName(src.TrimEnd('\\', '/'));
                    if (string.IsNullOrEmpty(name)) { Fail(src, "Некоректне ім'я."); continue; }

                    string target = Path.Combine(destDir, name);

                    // Копія в ту саму папку: даємо унікальне ім'я «назва (2)»
                    if (DuplicateOnSamePath && !move && SamePath(src, target))
                        target = UniquePath(target, Directory.Exists(src));

                    ProcessItem(src, target, move);

                    if (!byBytes) { done++; PushProgress(false); }
                }
            }
            catch (OperationCanceledException) { report.Cancelled = true; }

            PushProgress(true);
            return report;
        }

        private void ProcessItem(string src, string target, bool move)
        {
            token.ThrowIfCancellationRequested();
            gate.Wait(token);   // пауза

            try
            {
                if (Directory.Exists(src)) ProcessDirectory(src, target, move);
                else if (File.Exists(src))
                {
                    try { ProcessFile(src, target, move); }
                    finally { doneItems++; }
                }
                else Fail(src, "Джерело не знайдено.");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Fail(src, ex.Message); }
        }

        private void ProcessDirectory(string src, string target, bool move)
        {
            var di = new DirectoryInfo(src);
            current = di.Name;

            if (File.Exists(target))
            {
                Fail(src, "У призначенні є файл з таким самим іменем.");
                return;
            }

            bool reparse = di.Attributes.HasFlag(FileAttributes.ReparsePoint);

            // Швидке переміщення цілої папки в межах тому
            if (move && !Directory.Exists(target) && SameVolume(src, target))
            {
                Directory.Move(src, target);
                if (byBytes)
                {
                    Measure(target, out long size, out int files);
                    Advance(size);
                    doneItems += files;
                }
                report.Ok++;
                return;
            }

            // Посилання (junction/symlink) не обходимо, щоб не зациклитись
            if (reparse) { report.Skipped++; return; }

            Directory.CreateDirectory(target);   // якщо папка вже є — зливаємо вміст
            int problemsBefore = report.Failed + report.Skipped;

            foreach (var f in di.EnumerateFiles())
                ProcessItem(f.FullName, Path.Combine(target, f.Name), move);

            foreach (var d in di.EnumerateDirectories())
                ProcessItem(d.FullName, Path.Combine(target, d.Name), move);

            try { Directory.SetLastWriteTime(target, di.LastWriteTime); } catch { }

            // Вихідну папку видаляємо лише якщо все перенесено без проблем
            if (move && report.Failed + report.Skipped == problemsBefore)
            {
                try { Directory.Delete(src, false); }
                catch (Exception ex) { Fail(src, "Не вдалося видалити вихідну папку: " + ex.Message); }
            }
        }

        private void ProcessFile(string src, string target, bool move)
        {
            var fi = new FileInfo(src);
            current = fi.Name;
            PushProgress(false);

            if (SamePath(src, target))
            {
                Fail(src, "Джерело і призначення збігаються.");
                return;
            }

            if (Directory.Exists(target))
            {
                Fail(src, "У призначенні є папка з таким самим іменем.");
                Advance(fi.Length);
                return;
            }

            bool overwrite = false;
            if (File.Exists(target))
            {
                switch (ResolveConflict(fi, new FileInfo(target)))
                {
                    case ConflictAction.Skip:
                        report.Skipped++;
                        Advance(fi.Length);
                        return;
                    case ConflictAction.KeepBoth:
                        target = UniquePath(target);
                        break;
                    case ConflictAction.Overwrite:
                        overwrite = true;
                        break;
                }
            }

            if (move && SameVolume(src, target))
            {
                if (overwrite) ClearReadOnly(target);
                File.Move(src, target, overwrite);
                Advance(fi.Length);
                report.Ok++;
                return;
            }

            CopyFileData(fi, target, overwrite);

            if (move)
            {
                // Між томами: джерело видаляємо лише після успішного копіювання
                ClearReadOnly(src);
                File.Delete(src);
            }
            report.Ok++;
        }

        private void CopyFileData(FileInfo fi, string target, bool overwrite)
        {
            bool targetExists = overwrite && File.Exists(target);
            if (targetExists) ClearReadOnly(target);

            // При заміні пишемо у тимчасовий файл, щоб не втратити оригінал у разі збою/скасування
            string writePath = targetExists
                ? target + ".~" + Guid.NewGuid().ToString("N").Substring(0, 8)
                : target;

            bool created = false, completed = false;
            try
            {
                {
                    using var input = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.SequentialScan);
                    using var output = new FileStream(writePath, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, BufferSize, FileOptions.SequentialScan);
                    created = true;

                    var buffer = new byte[BufferSize];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        gate.Wait(token);   // пауза між блоками

                        output.Write(buffer, 0, read);
                        Advance(read);
                    }
                }

                File.SetLastWriteTimeUtc(writePath, fi.LastWriteTimeUtc);
                try { File.SetCreationTimeUtc(writePath, fi.CreationTimeUtc); } catch { }

                if (writePath != target) File.Move(writePath, target, true);

                try
                {
                    File.SetAttributes(target, fi.Attributes &
                        (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive));
                }
                catch { }

                completed = true;
            }
            finally
            {
                // Прибираємо недописаний файл (тільки якщо ми його самі створили)
                if (created && !completed)
                {
                    try { File.Delete(writePath); } catch { }
                }
            }
        }

        private ConflictAction ResolveConflict(FileInfo src, FileInfo dst)
        {
            if (SkipIdentical && src.Length == dst.Length &&
                Math.Abs((src.LastWriteTime - dst.LastWriteTime).TotalSeconds) <= 2)
                return ConflictAction.Skip;

            if (stickyAction.HasValue) return stickyAction.Value;
            if (resolver == null) return ConflictAction.Skip;

            var decision = resolver(new ConflictInfo
            {
                SourcePath = src.FullName,
                TargetPath = dst.FullName,
                SourceSize = src.Length,
                TargetSize = dst.Length,
                SourceModified = src.LastWriteTime,
                TargetModified = dst.LastWriteTime
            });

            if (decision.Action == ConflictAction.Cancel)
                throw new OperationCanceledException();

            if (decision.ApplyToAll) stickyAction = decision.Action;
            return decision.Action;
        }

        private static string UniquePath(string target, bool isDirectory = false)
        {
            string dir = Path.GetDirectoryName(target) ?? "";
            string name = isDirectory ? Path.GetFileName(target) : Path.GetFileNameWithoutExtension(target);
            string ext = isDirectory ? "" : Path.GetExtension(target);

            for (int i = 2; ; i++)
            {
                string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                    return candidate;
            }
        }

        #endregion

        #region Видалення

        private OperationReport RunDelete(IReadOnlyList<string> items, bool permanent)
        {
            byBytes = false;
            total = items.Count;
            fromDir = items.Count > 0 ? Path.GetDirectoryName(items[0].TrimEnd('\\', '/')) ?? "" : "";
            toDir = "";

            try
            {
                foreach (var p in items)
                {
                    token.ThrowIfCancellationRequested();
                    gate.Wait(token);

                    current = Path.GetFileName(p);
                    PushProgress(true);

                    try
                    {
                        if (Directory.Exists(p))
                        {
                            if (permanent) DeleteTree(p);
                            else FileSystem.DeleteDirectory(p, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                            report.Ok++;
                        }
                        else if (File.Exists(p))
                        {
                            if (permanent) { ClearReadOnly(p); File.Delete(p); }
                            else FileSystem.DeleteFile(p, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                            report.Ok++;
                        }
                        else Fail(p, "Не знайдено.");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Fail(p, ex.Message); }

                    done++;
                    PushProgress(false);
                }
            }
            catch (OperationCanceledException) { report.Cancelled = true; }

            PushProgress(true);
            return report;
        }

        // Безповоротне видалення дерева: знімає ReadOnly, посилання видаляє, не заходячи всередину
        private void DeleteTree(string path)
        {
            var di = new DirectoryInfo(path);

            if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                di.Delete();
                return;
            }

            foreach (var f in di.EnumerateFiles())
            {
                token.ThrowIfCancellationRequested();
                gate.Wait(token);

                current = f.Name;
                PushProgress(false);
                ClearReadOnly(f.FullName);
                f.Delete();
            }

            foreach (var d in di.EnumerateDirectories())
                DeleteTree(d.FullName);

            try { di.Attributes = FileAttributes.Normal; } catch { }
            di.Delete(false);
        }

        #endregion

        #region Допоміжне

        private void Fail(string path, string message)
        {
            report.Failed++;
            report.Errors.Add($"{Path.GetFileName(path.TrimEnd('\\', '/'))}: {message}");
        }

        private bool suppressAdvance;   // true — прогресс не двигаем (первая половина передачи «сервер → сервер»)

        private void Advance(long bytes)
        {
            if (byBytes && !suppressAdvance) done += bytes;
            PushProgress(false);
        }

        private void PushProgress(bool force)
        {
            if (progress == null) return;
            if (!force && throttle.ElapsedMilliseconds < 60) return;
            throttle.Restart();

            progress.Report(new OperationProgress
            {
                Done = done,
                Total = total,
                ItemsDone = byBytes ? doneItems : (int)Math.Min(done, int.MaxValue),
                ItemsTotal = byBytes ? totalItems : (int)Math.Min(total, int.MaxValue),
                Current = current,
                From = fromDir,
                To = toDir,
                ByBytes = byBytes
            });
        }

        // Розмір і кількість файлів у елементі (посилання не обходимо)
        private static void Measure(string path, out long size, out int files)
        {
            size = 0;
            files = 0;

            try
            {
                if (File.Exists(path))
                {
                    size = new FileInfo(path).Length;
                    files = 1;
                    return;
                }

                if (!Directory.Exists(path)) return;

                var di = new DirectoryInfo(path);
                if (di.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;

                var opts = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };

                foreach (var f in di.EnumerateFiles("*", opts))
                {
                    size += f.Length;
                    files++;
                }
            }
            catch { }
        }

        private static bool SameVolume(string a, string b)
        {
            try
            {
                return string.Equals(
                    Path.GetPathRoot(Path.GetFullPath(a)),
                    Path.GetPathRoot(Path.GetFullPath(b)),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static bool SamePath(string a, string b)
        {
            try
            {
                return string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static void ClearReadOnly(string path)
        {
            try
            {
                var attr = File.GetAttributes(path);
                if ((attr & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attr & ~FileAttributes.ReadOnly);
            }
            catch { }
        }

        #endregion
    }
}