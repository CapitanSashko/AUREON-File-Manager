using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;
using Renci.SshNet;

namespace Explorer
{
    // Виконання кроків синхронізації для будь-яких сторін: диск і/або сервер SFTP
    public sealed partial class FileOperations
    {
        private string syncTemp;

        public Task<OperationReport> RunStepsAsync(IReadOnlyList<SyncStep> steps, bool recycleDeletes)
            => Task.Run(() => RunSteps(steps, recycleDeletes));

        private OperationReport RunSteps(IReadOnlyList<SyncStep> steps, bool recycle)
        {
            var clients = new Dictionary<string, SftpClient>(StringComparer.OrdinalIgnoreCase);

            // одне з'єднання на підключення на всю операцію
            SftpClient ClientFor(string virtualPath)
            {
                SftpPath.TryParse(virtualPath, out var name, out _);
                if (!clients.TryGetValue(name, out var c))
                {
                    current = $"Підключення до «{name}»…";
                    PushProgress(true);
                    clients[name] = c = SftpManager.CreateClient(name);
                }
                return c;
            }

            try
            {
                byBytes = true;
                totalItems = steps.Count;
                total = steps.Where(s => s.Kind == SyncKind.Copy).Sum(s => s.Size);
                PushProgress(true);

                foreach (var st in steps)
                {
                    token.ThrowIfCancellationRequested();
                    gate.Wait(token);

                    try
                    {
                        ExecuteStep(st, recycle, ClientFor);
                        report.Ok++;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Fail(st.Kind == SyncKind.Copy ? st.Source : st.Target, ex.Message); }
                    finally { doneItems++; }

                    PushProgress(false);
                }
            }
            catch (OperationCanceledException) { report.Cancelled = true; }
            catch (Exception ex) { Fail(steps.Count > 0 ? steps[0].Target : "", ex.Message); }
            finally
            {
                suppressAdvance = false;
                foreach (var c in clients.Values) SftpManager.Close(c);

                if (syncTemp != null)
                {
                    try { Directory.Delete(syncTemp, true); } catch { }
                }
            }

            PushProgress(true);
            return report;
        }

        private void ExecuteStep(SyncStep st, bool recycle, Func<string, SftpClient> clientFor)
        {
            bool srcRemote = Vfs.IsSftp(st.Source);
            bool dstRemote = Vfs.IsSftp(st.Target);

            switch (st.Kind)
            {
                case SyncKind.CreateDir:
                    current = Vfs.LastName(st.Target.TrimEnd('\\', '/'));
                    if (dstRemote)
                    {
                        SftpPath.TryParse(st.Target, out _, out var rd);
                        EnsureRemoteDir(clientFor(st.Target), rd);
                    }
                    else Directory.CreateDirectory(st.Target);
                    break;

                case SyncKind.Delete:
                    current = Vfs.LastName(st.Target.TrimEnd('\\', '/'));
                    PushProgress(true);

                    if (dstRemote)
                    {
                        SftpPath.TryParse(st.Target, out _, out var rr);
                        DeleteRemoteTree(clientFor(st.Target), rr);
                    }
                    else DeletePath(st.Target, recycle);
                    break;

                case SyncKind.Copy:
                    current = Vfs.LastName(st.Source);
                    fromDir = Vfs.Parent(st.Source) ?? Path.GetDirectoryName(st.Source) ?? "";
                    toDir = Vfs.Parent(st.Target) ?? Path.GetDirectoryName(st.Target) ?? "";
                    PushProgress(true);

                    if (!srcRemote && !dstRemote)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(st.Target));
                        CopyFileData(new FileInfo(st.Source), st.Target, File.Exists(st.Target));
                    }
                    else if (!srcRemote && dstRemote)
                    {
                        UploadStep(clientFor(st.Target), st.Source, st.Target, st.Size);
                    }
                    else if (srcRemote && !dstRemote)
                    {
                        DownloadStep(clientFor(st.Source), st, st.Target);
                    }
                    else
                    {
                        // сервер → сервер: через тимчасовий файл (прогрес рахуємо один раз — при вивантаженні)
                        syncTemp ??= Path.Combine(Path.GetTempPath(), "AureonFM", "sync", Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(syncTemp);
                        string tmp = Path.Combine(syncTemp, Guid.NewGuid().ToString("N"));

                        try
                        {
                            suppressAdvance = true;
                            try { DownloadStep(clientFor(st.Source), st, tmp); }
                            finally { suppressAdvance = false; }

                            UploadStep(clientFor(st.Target), tmp, st.Target, st.Size);
                        }
                        finally
                        {
                            try { File.Delete(tmp); } catch { }
                        }
                    }
                    break;
            }
        }

        private void DownloadStep(SftpClient client, SyncStep st, string localTarget)
        {
            if (!SftpPath.TryParse(st.Source, out _, out var remote))
                throw new IOException("Некоректний шлях SFTP.");

            Directory.CreateDirectory(Path.GetDirectoryName(localTarget));

            var job = new DownJob(remote, "", false, st.Size, st.Modified, st.Source);
            DownloadToLocal(client, job, localTarget, File.Exists(localTarget));
        }

        private void UploadStep(SftpClient client, string localPath, string targetVirtual, long size)
        {
            if (!SftpPath.TryParse(targetVirtual, out _, out var remote))
                throw new IOException("Некоректний шлях SFTP.");

            int i = remote.LastIndexOf('/');
            EnsureRemoteDir(client, i <= 0 ? "/" : remote.Substring(0, i));

            bool exists = client.Exists(remote);
            if (exists)
            {
                var ex = client.Get(remote);
                if (ex.IsDirectory && !ex.IsSymbolicLink)
                    throw new IOException("На сервері є папка з таким самим іменем.");
            }

            UploadOne(client, new PackItem(localPath, Path.GetFileName(localPath), false, size), remote, exists);
        }

        private void DeletePath(string path, bool recycle)
        {
            if (Directory.Exists(path))
            {
                if (recycle) FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                else DeleteTree(path);
            }
            else if (File.Exists(path))
            {
                if (recycle) FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                else { ClearReadOnly(path); File.Delete(path); }
            }
        }
    }
}