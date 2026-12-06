using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;

namespace Explorer
{
    // Додавання у ZIP та видалення з ZIP (з прогресом, паузою і скасуванням)
    public sealed partial class FileOperations
    {
        public Task<OperationReport> AddToArchiveAsync(IReadOnlyList<string> localItems, string archive,
                                                       string innerDir, bool move)
            => Task.Run(() => RunAddToArchive(localItems, archive, innerDir, move));

        public Task<OperationReport> DeleteFromArchiveAsync(IReadOnlyList<string> virtualItems)
            => Task.Run(() => RunDeleteFromArchive(virtualItems));

        private static DateTime SafeWriteTime(string path)
        {
            try { return File.GetLastWriteTime(path); } catch { return DateTime.MinValue; }
        }

        private static string UniqueInner(ZipIndex idx, string inner, HashSet<string> used)
        {
            int i = inner.LastIndexOf('\\');
            string dir = i < 0 ? "" : inner.Substring(0, i + 1);
            string file = i < 0 ? inner : inner.Substring(i + 1);
            string name = Path.GetFileNameWithoutExtension(file);
            string ext = Path.GetExtension(file);

            for (int n = 2; ; n++)
            {
                string cand = dir + $"{name} ({n}){ext}";
                if (idx.Find(cand) == null && !used.Contains(cand)) return cand;
            }
        }

        // ---------- додавання ----------

        private OperationReport RunAddToArchive(IReadOnlyList<string> items, string archive, string innerDir, bool move)
        {
            ArchiveEditor ed = null;
            var problemRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                byBytes = true;
                fromDir = items.Count > 0 ? Path.GetDirectoryName(items[0].TrimEnd('\\', '/')) ?? "" : "";
                toDir = Vfs.Compose(archive, innerDir);

                var plan = new List<PackItem>();
                string archiveFull = Path.GetFullPath(archive);

                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();

                    string clean = item.TrimEnd('\\', '/');
                    string name = Path.GetFileName(clean);

                    if (Directory.Exists(clean)) CollectDir(clean, name, plan, archiveFull);
                    else if (File.Exists(clean))
                    {
                        if (!SamePath(clean, archiveFull))
                            plan.Add(new PackItem(clean, name, false, SafeLength(clean)));
                    }
                    else Fail(item, "Не знайдено.");
                }

                total = plan.Where(x => !x.IsDir).Sum(x => x.Size);
                totalItems = plan.Count(x => !x.IsDir);

                if (total > ArchiveEditor.MaxEditBytes)
                {
                    Fail(archive, "Занадто великий обсяг для додавання в наявний архів (ліміт 512 МБ за один раз). " +
                                  "Додавайте частинами або створіть новий архів (Alt+F5).");
                    return report;
                }

                current = "Підготовка архіву…";
                PushProgress(true);

                var idx = ZipProvider.GetIndex(archive);
                ed = new ArchiveEditor(archive);
                var snap = ed.Snapshot();
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var it in plan)
                {
                    token.ThrowIfCancellationRequested();
                    gate.Wait(token);

                    string root = it.Name.Split('\\')[0];
                    string target = innerDir.Length == 0 ? it.Name : innerDir + "\\" + it.Name;

                    try
                    {
                        if (it.IsDir)
                        {
                            // порожню папку створюємо записом, якщо її ще немає
                            if (idx.Find(target) == null && used.Add(target + "/"))
                                ed.Zip.CreateEntry(target.Replace('\\', '/') + "/");
                            continue;
                        }

                        var existing = idx.Find(target);
                        if (existing != null || used.Contains(target))
                        {
                            if (existing != null && existing.IsDir)
                            {
                                Fail(it.Path, "В архіві є папка з таким самим іменем.");
                                problemRoots.Add(root);
                                Advance(it.Size);
                                continue;
                            }

                            var act = ResolveConflictInfo(new ConflictInfo
                            {
                                SourcePath = it.Path,
                                TargetPath = Vfs.Compose(archive, target),
                                SourceSize = it.Size,
                                TargetSize = existing?.Size ?? 0,
                                SourceModified = SafeWriteTime(it.Path),
                                TargetModified = existing?.Modified ?? DateTime.MinValue
                            });

                            switch (act)
                            {
                                case ConflictAction.Skip:
                                    report.Skipped++;
                                    problemRoots.Add(root);
                                    Advance(it.Size);
                                    continue;

                                case ConflictAction.KeepBoth:
                                    target = UniqueInner(idx, target, used);
                                    break;

                                case ConflictAction.Overwrite:
                                    if (existing != null && existing.Ordinal >= 0)
                                        snap[existing.Ordinal].Delete();
                                    break;
                            }
                        }

                        used.Add(target);
                        AddFileEntry(ed.Zip, it.Path, target);
                        report.Ok++;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        Fail(it.Path, ex.Message);
                        problemRoots.Add(root);
                    }
                    finally { if (!it.IsDir) doneItems++; }
                }

                current = "Збереження архіву…";
                PushProgress(true);
                ed.Commit();   // до цього оригінал не змінювався

                // «Перемістити»: джерела видаляємо (у кошик) лише для повністю доданих елементів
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
                        catch (Exception ex) { Fail(clean, "Додано в архів, але не видалено: " + ex.Message); }
                    }
                }
            }
            catch (OperationCanceledException) { report.Cancelled = true; }
            catch (Exception ex) { Fail(archive, ex.Message); }
            finally { ed?.Dispose(); }

            PushProgress(true);
            return report;
        }

        // ---------- видалення ----------

        private OperationReport RunDeleteFromArchive(IReadOnlyList<string> items)
        {
            try
            {
                byBytes = false;
                toDir = "";

                // які записи видалити (для папки — усі вкладені), по архівах
                var perArchive = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

                foreach (var vp in items)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Vfs.TrySplit(vp, out var archive, out var inner) || inner.Length == 0) continue;

                    var idx = ZipProvider.GetIndex(archive);
                    var info = idx.Find(inner);
                    if (info == null) { Fail(vp, "Елемент не знайдено в архіві."); continue; }

                    if (!perArchive.TryGetValue(archive, out var ords))
                        perArchive[archive] = ords = new List<int>();

                    if (info.Ordinal >= 0) ords.Add(info.Ordinal);
                    if (info.IsDir)
                        foreach (var (_, child) in ZipProvider.Descendants(idx, inner))
                            if (child.Ordinal >= 0) ords.Add(child.Ordinal);
                }

                total = perArchive.Values.Sum(o => o.Distinct().Count());
                totalItems = (int)total;
                PushProgress(true);

                foreach (var kv in perArchive)
                {
                    var ords = kv.Value.Distinct().ToList();
                    if (ords.Count == 0) continue;

                    fromDir = kv.Key;
                    current = "Підготовка архіву…";
                    PushProgress(true);

                    using var ed = new ArchiveEditor(kv.Key);
                    var snap = ed.Snapshot();

                    foreach (int o in ords)
                    {
                        token.ThrowIfCancellationRequested();
                        gate.Wait(token);

                        try
                        {
                            var e = snap[o];
                            current = e.Name.Length > 0 ? e.Name : e.FullName;
                            e.Delete();
                            report.Ok++;
                        }
                        catch (Exception ex) { Fail(kv.Key, ex.Message); }

                        done++;
                        PushProgress(false);
                    }

                    current = "Збереження архіву…";
                    PushProgress(true);
                    ed.Commit();
                }
            }
            catch (OperationCanceledException) { report.Cancelled = true; }
            catch (Exception ex) { Fail(items.Count > 0 ? items[0] : "", ex.Message); }

            PushProgress(true);
            return report;
        }
    }
}