using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Renci.SshNet;

namespace Explorer
{
    // Зміна прав доступу та власника на сервері SFTP
    public sealed partial class FileOperations
    {
        // scope для вкладених елементів при recursive: 0 — усі, 1 — лише папки, 2 — лише файли
        public Task<OperationReport> ChangeAttrsAsync(IReadOnlyList<string> remoteItems, short? mode,
            int? uid, int? gid, bool recursive, int scope)
            => Task.Run(() => RunChangeAttrs(remoteItems, mode, uid, gid, recursive, scope));

        private void CollectAttrTargets(SftpClient c, string remote, bool top, bool recursive,
            List<(string Path, bool IsDir)> list)
        {
            var f = c.Get(remote);
            bool isDir = f.IsDirectory && !f.IsSymbolicLink;
            list.Add((remote, isDir));

            if (!isDir || !recursive) return;

            foreach (var ch in c.ListDirectory(remote))
            {
                token.ThrowIfCancellationRequested();
                if (ch.Name == "." || ch.Name == "..") continue;
                if (ch.IsSymbolicLink) continue;   // посилання не обходимо

                CollectAttrTargets(c, SftpPath.Join(remote, ch.Name), false, true, list);
            }
        }

        private static void ApplyAttrs(SftpClient c, string remote, short? mode, int? uid, int? gid)
        {
            if (mode.HasValue) c.ChangePermissions(remote, mode.Value);

            if (uid.HasValue || gid.HasValue)
            {
                var f = c.Get(remote);
                if (uid.HasValue) f.UserId = uid.Value;
                if (gid.HasValue) f.GroupId = gid.Value;
                f.UpdateStatus();
            }
        }

        private OperationReport RunChangeAttrs(IReadOnlyList<string> items, short? mode, int? uid, int? gid,
            bool recursive, int scope)
        {
            SftpClient client = null;

            try
            {
                byBytes = false;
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

                // 1) збираємо всі цілі (перед будь-якими змінами)
                var targets = new List<(string Path, bool IsDir)>();
                foreach (var vp in items)
                {
                    token.ThrowIfCancellationRequested();

                    if (!SftpPath.TryParse(vp, out _, out var remote) || remote == "/")
                    {
                        Fail(vp, "Корінь підключення змінювати не можна.");
                        continue;
                    }

                    int startIndex = targets.Count;
                    try { CollectAttrTargets(client, remote, true, recursive, targets); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Fail(vp, ex.Message); continue; }

                    // фільтр за типом — лише для вкладених (перший запис — сам вибраний елемент)
                    if (scope != 0 && targets.Count > startIndex + 1)
                    {
                        var nested = targets.Skip(startIndex + 1).Where(t => scope == 1 ? t.IsDir : !t.IsDir).ToList();
                        targets.RemoveRange(startIndex + 1, targets.Count - startIndex - 1);
                        targets.AddRange(nested);
                    }
                }

                total = targets.Count;
                PushProgress(true);

                // 2) застосовуємо «знизу вгору»: вкладені раніше за батьківські, щоб зняття x з папки не заважало
                for (int i = targets.Count - 1; i >= 0; i--)
                {
                    token.ThrowIfCancellationRequested();
                    gate.Wait(token);

                    var t = targets[i];
                    current = SftpPath.LastName(SftpPath.Compose(connName, t.Path));

                    try
                    {
                        ApplyAttrs(client, t.Path, mode, uid, gid);
                        report.Ok++;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Fail(t.Path, ex.Message); }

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