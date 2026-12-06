using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;
using Renci.SshNet;
using System.Security.Cryptography;
using System.Text;

namespace Explorer
{
    // Передача файлів між диском і сервером SFTP (прогрес, пауза, скасування, конфлікти)
    public sealed partial class FileOperations
    {
        private sealed record DownJob(string Remote, string Rel, bool IsDir, long Size, DateTime Modified, string Virtual);

        public Task<OperationReport> DownloadAsync(IReadOnlyList<string> remoteItems, string destDir)
            => Task.Run(() => RunDownload(remoteItems, destDir));

        public Task<OperationReport> UploadAsync(IReadOnlyList<string> localItems, string remoteDirVirtual, bool move)
            => Task.Run(() => RunUpload(localItems, remoteDirVirtual, move));

        public Task<OperationReport> DeleteRemoteAsync(IReadOnlyList<string> remoteItems)
            => Task.Run(() => RunDeleteRemote(remoteItems));


        private static long ResumeMinBytes => AppSettings.Current.ResumeThresholdMB * 1024L * 1024;  // від цього розміру недописане зберігається для докачки

        private static string ShortHash(string s) =>
            Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s))).Substring(0, 10);

        // Читання з потоку й запис у інший з прогресом, паузою та скасуванням
        private void CopyToOutput(Stream input, Stream output)
        {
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

        // ---------- завантаження з сервера ----------

        private void WalkRemote(SftpClient client, string dir, string rel, List<DownJob> jobs)
        {
            foreach (var f in client.ListDirectory(dir))
            {
                token.ThrowIfCancellationRequested();
                if (f.Name == "." || f.Name == "..") continue;

                string childRel = rel + "\\" + f.Name;
                string childRemote = SftpPath.Join(dir, f.Name);

                if (f.IsSymbolicLink)
                {
                    // посилання на папки не обходимо (можливі цикли), на файли — завантажуємо вміст
                    if (SftpProvider.IsRemoteDir(client, childRemote)) { report.Skipped++; continue; }
                    jobs.Add(new DownJob(childRemote, childRel, false, f.Length, f.LastWriteTime, ""));
                }
                else if (f.IsDirectory)
                {
                    jobs.Add(new DownJob(childRemote, childRel, true, 0, f.LastWriteTime, ""));
                    WalkRemote(client, childRemote, childRel, jobs);
                }
                else jobs.Add(new DownJob(childRemote, childRel, false, f.Length, f.LastWriteTime, ""));
            }
        }

        private OperationReport RunDownload(IReadOnlyList<string> items, string destDir)
        {
            SftpClient client = null;

            try
            {
                byBytes = true;
                toDir = destDir;

                if (items.Count == 0 || !SftpPath.TryParse(items[0], out var connName, out _))
                {
                    Fail(items.Count > 0 ? items[0] : "", "Некоректний шлях SFTP.");
                    return report;
                }

                fromDir = Vfs.Parent(items[0]) ?? items[0];
                current = "Підключення…";
                PushProgress(true);

                client = SftpManager.CreateClient(connName);

                var jobs = new List<DownJob>();
                foreach (var vp in items)
                {
                    token.ThrowIfCancellationRequested();

                    if (!SftpPath.TryParse(vp, out var n, out var remote) ||
                        !string.Equals(n, connName, StringComparison.OrdinalIgnoreCase) || remote == "/")
                    {
                        Fail(vp, "Елемент недоступний для завантаження.");
                        continue;
                    }

                    var f = client.Get(remote);
                    if (f.IsDirectory && !f.IsSymbolicLink)
                    {
                        jobs.Add(new DownJob(remote, f.Name, true, 0, f.LastWriteTime, vp));
                        WalkRemote(client, remote, f.Name, jobs);
                    }
                    else jobs.Add(new DownJob(remote, f.Name, false, f.Length, f.LastWriteTime, vp));
                }

                total = jobs.Where(j => !j.IsDir).Sum(j => j.Size);
                totalItems = jobs.Count(j => !j.IsDir);
                PushProgress(true);

                string destFull = Path.GetFullPath(destDir).TrimEnd('\\') + "\\";

                foreach (var job in jobs)
                {
                    token.ThrowIfCancellationRequested();
                    gate.Wait(token);

                    try { DownloadOne(client, job, destDir, destFull); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Fail(job.Rel, ex.Message); }
                    finally { if (!job.IsDir) doneItems++; }

                    PushProgress(false);
                }
            }
            catch (OperationCanceledException) { report.Cancelled = true; }
            catch (Exception ex) { Fail(items.Count > 0 ? items[0] : "", ex.Message); }
            finally { SftpManager.Close(client); }

            PushProgress(true);
            return report;
        }

        private void DownloadOne(SftpClient client, DownJob job, string destDir, string destFull)
        {
            string target = Path.GetFullPath(Path.Combine(destDir, job.Rel));
            if (!target.StartsWith(destFull, StringComparison.OrdinalIgnoreCase))
            {
                Fail(job.Rel, "Небезпечний шлях.");
                return;
            }

            if (job.IsDir)
            {
                Directory.CreateDirectory(target);
                return;
            }

            current = Path.GetFileName(target);
            PushProgress(false);
            Directory.CreateDirectory(Path.GetDirectoryName(target));

            if (Directory.Exists(target))
            {
                Fail(job.Rel, "У призначенні є папка з таким самим іменем.");
                Advance(job.Size);
                return;
            }

            bool overwrite = false;
            if (File.Exists(target))
            {
                var act = ResolveConflictInfo(new ConflictInfo
                {
                    SourcePath = SftpPath.Normalize(job.Virtual.Length > 0 ? job.Virtual : job.Remote),
                    TargetPath = target,
                    SourceSize = job.Size,
                    TargetSize = new FileInfo(target).Length,
                    SourceModified = job.Modified,
                    TargetModified = File.GetLastWriteTime(target)
                });

                switch (act)
                {
                    case ConflictAction.Skip:
                        report.Skipped++;
                        Advance(job.Size);
                        return;
                    case ConflictAction.KeepBoth:
                        target = UniquePath(target);
                        break;
                    case ConflictAction.Overwrite:
                        overwrite = true;
                        break;
                }
            }

            DownloadToLocal(client, job, target, overwrite);
            report.Ok++;
        }

        private void DownloadToLocal(SftpClient client, DownJob job, string target, bool overwrite)
        {
            bool targetExists = overwrite && File.Exists(target);
            if (targetExists) ClearReadOnly(target);

            // Ім'я частини залежить від стану віддаленого файлу: якщо файл змінився, стара частина не використовується
            string writePath = target + ".~" + ShortHash($"{job.Remote}|{job.Size}|{job.Modified.Ticks}");
            bool resumable = job.Size >= ResumeMinBytes;

            long offset = 0;
            if (resumable && File.Exists(writePath))
            {
                long len = new FileInfo(writePath).Length;
                if (len > 0 && len <= job.Size) offset = len;
                else { try { File.Delete(writePath); } catch { } }
            }

            bool completed = false, userCancelled = false;
            try
            {
                if (offset > 0 && offset >= job.Size)
                {
                    Advance(offset);   // усе вже завантажено під час попередньої спроби
                }
                else if (offset > 0)
                {
                    Advance(offset);

                    using var output = new FileStream(writePath, FileMode.Append, FileAccess.Write, FileShare.None, BufferSize);
                    using var input = client.OpenRead(job.Remote);
                    input.Seek(offset, SeekOrigin.Begin);
                    CopyToOutput(input, output);
                }
                else
                {
                    using var output = new FileStream(writePath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize);

                    ulong last = 0;
                    client.DownloadFile(job.Remote, output, sofar =>
                    {
                        token.ThrowIfCancellationRequested();
                        gate.Wait(token);

                        long delta = (long)(sofar - last);
                        last = sofar;
                        Advance(delta);
                    });
                }

                if (job.Modified != DateTime.MinValue)
                    try { File.SetLastWriteTime(writePath, job.Modified); } catch { }

                File.Move(writePath, target, true);
                completed = true;
            }
            catch (OperationCanceledException) { userCancelled = true; throw; }
            finally
            {
                // скасування або малий файл — недописане видаляємо; при обриві зв'язку великий файл лишається для докачки
                if (!completed && (userCancelled || !resumable))
                {
                    try { File.Delete(writePath); } catch { }
                }
            }
        }

        // ---------- вивантаження на сервер ----------

        private static void EnsureRemoteDir(SftpClient client, string remoteDir)
        {
            remoteDir = SftpPath.NormalizeRemote(remoteDir);
            if (remoteDir == "/" || client.Exists(remoteDir)) return;

            string cur = "";
            foreach (var seg in remoteDir.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                cur += "/" + seg;
                if (!client.Exists(cur)) client.CreateDirectory(cur);
            }
        }

        private static string UniqueRemote(SftpClient client, string remote)
        {
            int i = remote.LastIndexOf('/');
            string dir = i < 0 ? "" : remote.Substring(0, i + 1);
            string file = i < 0 ? remote : remote.Substring(i + 1);
            string name = Path.GetFileNameWithoutExtension(file);
            string ext = Path.GetExtension(file);

            for (int n = 2; ; n++)
            {
                string cand = dir + $"{name} ({n}){ext}";
                if (!client.Exists(cand)) return cand;
            }
        }

        private OperationReport RunUpload(IReadOnlyList<string> items, string destVirtual, bool move)
        {
            SftpClient client = null;
            var problemRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                byBytes = true;

                if (!SftpPath.TryParse(destVirtual, out var connName, out var remoteDir))
                {
                    Fail(destVirtual, "Некоректний шлях SFTP.");
                    return report;
                }

                fromDir = items.Count > 0 ? Path.GetDirectoryName(items[0].TrimEnd('\\', '/')) ?? "" : "";
                toDir = destVirtual;

                var plan = new List<PackItem>();
                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();

                    string clean = item.TrimEnd('\\', '/');
                    string name = Path.GetFileName(clean);

                    if (Directory.Exists(clean)) CollectDir(clean, name, plan, "");
                    else if (File.Exists(clean)) plan.Add(new PackItem(clean, name, false, SafeLength(clean)));
                    else Fail(item, "Не знайдено.");
                }

                total = plan.Where(x => !x.IsDir).Sum(x => x.Size);
                totalItems = plan.Count(x => !x.IsDir);

                current = "Підключення…";
                PushProgress(true);

                client = SftpManager.CreateClient(connName);
                EnsureRemoteDir(client, remoteDir);

                foreach (var it in plan)
                {
                    token.ThrowIfCancellationRequested();
                    gate.Wait(token);

                    string root = it.Name.Split('\\')[0];
                    string remote = SftpPath.Join(remoteDir, it.Name.Replace('\\', '/'));

                    try
                    {
                        if (it.IsDir)
                        {
                            EnsureRemoteDir(client, remote);
                            continue;
                        }

                        current = Path.GetFileName(it.Path);
                        PushProgress(false);

                        bool exists = client.Exists(remote);
                        if (exists)
                        {
                            var ex = client.Get(remote);
                            if (ex.IsDirectory && !ex.IsSymbolicLink)
                            {
                                Fail(it.Path, "На сервері є папка з таким самим іменем.");
                                problemRoots.Add(root);
                                Advance(it.Size);
                                continue;
                            }

                            var act = ResolveConflictInfo(new ConflictInfo
                            {
                                SourcePath = it.Path,
                                TargetPath = SftpPath.Compose(connName, remote),
                                SourceSize = it.Size,
                                TargetSize = ex.Length,
                                SourceModified = SafeWriteTime(it.Path),
                                TargetModified = ex.LastWriteTime
                            });

                            switch (act)
                            {
                                case ConflictAction.Skip:
                                    report.Skipped++;
                                    problemRoots.Add(root);
                                    Advance(it.Size);
                                    continue;
                                case ConflictAction.KeepBoth:
                                    remote = UniqueRemote(client, remote);
                                    exists = false;
                                    break;
                            }
                        }

                        UploadOne(client, it, remote, exists);
                        report.Ok++;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        Fail(it.Path, ex.Message);
                        problemRoots.Add(root);
                    }
                    finally { if (!it.IsDir) doneItems++; }

                    PushProgress(false);
                }

                // «Перемістити»: джерела видаляємо (у кошик) лише для повністю завантажених елементів
                if (move)
                {
                    foreach (var item in items)
                    {
                        string clean = item.TrimEnd('\\', '/');
                        if (problemRoots.Contains(Path.GetFileName(clean))) continue;

                        try
                        {
                            if (Directory.Exists(clean))
                                FileSystem.DeleteDirectory(clean, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                            else if (File.Exists(clean))
                                FileSystem.DeleteFile(clean, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                        }
                        catch (Exception ex) { Fail(clean, "Вивантажено, але не видалено локально: " + ex.Message); }
                    }
                }
            }
            catch (OperationCanceledException) { report.Cancelled = true; }
            catch (Exception ex) { Fail(destVirtual, ex.Message); }
            finally { SftpManager.Close(client); }

            PushProgress(true);
            return report;
        }

        // Завантаження у тимчасове ім'я, потім підміна: обрив не залишає на сервері половини файлу
        // Завантаження у тимчасове ім'я з відбитком стану локального файлу, потім підміна.
        // Обрив не залишає на сервері половини файлу під справжнім іменем, а великий файл можна докачати.
        private void UploadOne(SftpClient client, PackItem it, string remote, bool replaceExisting)
        {
            var fi = new FileInfo(it.Path);
            string tmp = remote + ".~" + ShortHash($"{it.Path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{remote}");
            bool resumable = fi.Length >= ResumeMinBytes;

            long offset = 0;
            if (resumable && client.Exists(tmp))
            {
                long rlen = client.Get(tmp).Length;
                if (rlen > 0 && rlen <= fi.Length) offset = rlen;
                else client.DeleteFile(tmp);
            }

            bool done = false, userCancelled = false;
            try
            {
                using (var input = new FileStream(it.Path, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.SequentialScan))
                {
                    if (offset > 0 && offset >= fi.Length)
                    {
                        Advance(offset);   // усе вже на сервері з попередньої спроби
                    }
                    else if (offset > 0)
                    {
                        Advance(offset);
                        input.Seek(offset, SeekOrigin.Begin);

                        using var output = client.OpenWrite(tmp);
                        output.Seek(offset, SeekOrigin.Begin);
                        CopyToOutput(input, output);
                    }
                    else
                    {
                        ulong last = 0;
                        client.UploadFile(input, tmp, true, sofar =>
                        {
                            token.ThrowIfCancellationRequested();
                            gate.Wait(token);

                            long delta = (long)(sofar - last);
                            last = sofar;
                            Advance(delta);
                        });
                    }
                }

                if (replaceExisting && client.Exists(remote)) client.DeleteFile(remote);
                client.RenameFile(tmp, remote);
                done = true;

                try { client.SetLastWriteTime(remote, SafeWriteTime(it.Path)); } catch { }
            }
            catch (OperationCanceledException) { userCancelled = true; throw; }
            finally
            {
                if (!done && (userCancelled || !resumable))
                {
                    try { if (client.Exists(tmp)) client.DeleteFile(tmp); } catch { }
                }
            }
        }

        // ---------- видалення на сервері ----------

        private void DeleteRemoteTree(SftpClient client, string remote)
        {
            var f = client.Get(remote);
            current = f.Name;
            PushProgress(false);

            if (f.IsDirectory && !f.IsSymbolicLink)
            {
                foreach (var c in client.ListDirectory(remote))
                {
                    token.ThrowIfCancellationRequested();
                    gate.Wait(token);

                    if (c.Name == "." || c.Name == "..") continue;
                    DeleteRemoteTree(client, SftpPath.Join(remote, c.Name));
                }
                client.DeleteDirectory(remote);
            }
            else client.DeleteFile(remote);   // посилання видаляється саме, без заходу всередину
        }

        private OperationReport RunDeleteRemote(IReadOnlyList<string> items)
        {
            SftpClient client = null;

            try
            {
                byBytes = false;
                total = items.Count;
                toDir = "";

                if (items.Count == 0 || !SftpPath.TryParse(items[0], out var connName, out _))
                {
                    Fail(items.Count > 0 ? items[0] : "", "Некоректний шлях SFTP.");
                    return report;
                }

                fromDir = Vfs.Parent(items[0]) ?? items[0];
                current = "Підключення…";
                PushProgress(true);

                client = SftpManager.CreateClient(connName);

                foreach (var vp in items)
                {
                    token.ThrowIfCancellationRequested();
                    gate.Wait(token);

                    try
                    {
                        if (!SftpPath.TryParse(vp, out _, out var remote) || remote == "/")
                            throw new IOException("Корінь підключення видалити не можна.");

                        DeleteRemoteTree(client, remote);
                        report.Ok++;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Fail(vp, ex.Message); }

                    done++;
                    PushProgress(false);
                }
            }
            catch (OperationCanceledException) { report.Cancelled = true; }
            catch (Exception ex) { Fail(items.Count > 0 ? items[0] : "", ex.Message); }
            finally { SftpManager.Close(client); }

            PushProgress(true);
            return report;
        }
    }
}