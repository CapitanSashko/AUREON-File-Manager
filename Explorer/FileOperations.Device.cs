using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Explorer
{
    // Експорт звітів пристрою (виводів команд) у папку
    public sealed partial class FileOperations
    {
        public Task<OperationReport> ExportDeviceAsync(IReadOnlyList<string> items, string destDir)
            => Task.Run(() => RunExportDevice(items, destDir));

        private OperationReport RunExportDevice(IReadOnlyList<string> items, string destDir)
        {
            try
            {
                byBytes = false;
                toDir = destDir;
                fromDir = items.Count > 0 ? (Vfs.Parent(items[0]) ?? items[0]) : "";

                var jobs = new List<(string Conn, string Rel, string Command)>();
                foreach (var vp in items)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var (files, skipped) = DeviceProvider.CollectFiles(vp);
                        jobs.AddRange(files);
                        report.Skipped += skipped;
                    }
                    catch (Exception ex) { Fail(vp, ex.Message); }
                }

                total = jobs.Count;
                PushProgress(true);

                string destFull = Path.GetFullPath(destDir).TrimEnd('\\') + "\\";

                foreach (var job in jobs)
                {
                    token.ThrowIfCancellationRequested();
                    gate.Wait(token);

                    string rel = string.Join("\\", job.Rel.Split('\\').Select(DeviceProvider.SafeName));
                    string target = Path.GetFullPath(Path.Combine(destDir, rel));
                    current = Path.GetFileName(target);
                    PushProgress(true);

                    try
                    {
                        if (!target.StartsWith(destFull, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("Небезпечний шлях.");

                        Directory.CreateDirectory(Path.GetDirectoryName(target));

                        bool skip = false;
                        if (File.Exists(target))
                        {
                            var act = ResolveConflictInfo(new ConflictInfo
                            {
                                SourcePath = DevicePath.Prefix + job.Conn + "/" + job.Rel.Replace('\\', '/'),
                                TargetPath = target,
                                SourceSize = 0,
                                TargetSize = new FileInfo(target).Length,
                                SourceModified = DateTime.Now,
                                TargetModified = File.GetLastWriteTime(target)
                            });

                            if (act == ConflictAction.Skip) { report.Skipped++; skip = true; }
                            else if (act == ConflictAction.KeepBoth) target = UniquePath(target);
                        }

                        if (!skip)
                        {
                            string text = DeviceProvider.GetOutput(job.Conn, job.Command, true);
                            File.WriteAllText(target, text, new UTF8Encoding(true));
                            report.Ok++;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Fail(job.Rel, ex.Message); }

                    done++;
                    PushProgress(false);
                }
            }
            catch (OperationCanceledException) { report.Cancelled = true; }
            catch (Exception ex) { Fail(items.Count > 0 ? items[0] : "", ex.Message); }

            PushProgress(true);
            return report;
        }
    }
}