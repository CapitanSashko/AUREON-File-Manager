using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Explorer
{
    internal sealed class RemoteHit
    {
        public string Virtual = "";     // sftp://підключення/шлях
        public bool IsDir;
        public long Size;
        public DateTime Modified = DateTime.MinValue;
        public string Preview;
    }

    // Пошук на сервері: швидко — командами find/grep через SSH, інакше — обходом по SFTP
    internal static class RemoteSearch
    {
        private static readonly Dictionary<string, (bool Find, bool Grep)> caps = new(StringComparer.OrdinalIgnoreCase);

        // Екранування для оболонки: усе всередині одинарних лапок
        private static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";

        // Маски імені: без * і ? — «містить»
        public static List<string> NormalizeMasks(string input)
        {
            var list = new List<string>();
            foreach (var m in UiHelpers.ParseMasks(string.IsNullOrWhiteSpace(input) ? "*" : input))
            {
                if (m.Length == 0) continue;

                string mask = m == "*.*" ? "*" : m;
                if (mask.IndexOfAny(new[] { '*', '?' }) < 0) mask = "*" + mask + "*";
                list.Add(mask);
            }

            if (list.Count == 0) list.Add("*");
            return list;
        }

        // Повертає опис використаного способу
        public static string Run(string rootVirtual, IReadOnlyList<string> masks, Func<string, bool> nameMatch,
            string query, bool recurse, bool matchCase, long maxBytes,
            Action<RemoteHit> onHit, Action<string> onStatus, Action<long> onScanned, CancellationToken ct)
        {
            if (!SftpPath.TryParse(rootVirtual, out var conn, out var root))
                throw new ArgumentException("Некоректний шлях SFTP.");

            bool hasText = !string.IsNullOrEmpty(query);
            if (hasText && query.Contains('\n')) query = query.Substring(0, query.IndexOf('\n'));

            // 1) швидкий спосіб: команди на сервері
            SshClient ssh = null;
            bool useExec = false;

            try
            {
                onStatus("підключення до сервера…");
                ssh = SftpManager.CreateSshClient(conn);
                var (find, grep) = GetCaps(conn, ssh);
                useExec = find && (!hasText || grep);
            }
            catch (OperationCanceledException) { SftpManager.Close(ssh); throw; }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // команди недоступні (SFTP-only, обмежена оболонка) — запасний спосіб
                SftpManager.Close(ssh);
                ssh = null;
            }

            if (useExec)
            {
                try
                {
                    onStatus("виконується find на сервері…");
                    RunExec(ssh, conn, root, masks, query, recurse, matchCase, maxBytes, onHit, onScanned, ct);
                }
                finally { SftpManager.Close(ssh); }

                return "через find на сервері";
            }

            SftpManager.Close(ssh);

            // 2) запасний спосіб: обхід по SFTP
            onStatus("пошук через SFTP (повільніше)…");
            FallbackSftp(conn, root, nameMatch, query, recurse, matchCase, maxBytes, onHit, onStatus, onScanned, ct);
            return "через SFTP (команди на сервері недоступні)";
        }

        // ---------- швидкий спосіб ----------

        private static (bool Find, bool Grep) GetCaps(string conn, SshClient ssh)
        {
            lock (caps)
            {
                if (caps.TryGetValue(conn, out var cached)) return cached;
            }

            bool find = false, grep = false;
            try { find = ssh.RunCommand("find / -maxdepth 0 -printf 'ok' 2>/dev/null").Result.Contains("ok"); } catch { }
            try { grep = ssh.RunCommand("printf 'abc' | grep -HIZm1 -F -- b 2>/dev/null").Result.Contains("abc"); } catch { }

            lock (caps) caps[conn] = (find, grep);
            return (find, grep);
        }

        // Виконує команду й віддає вивід рядок за рядком (результати з'являються одразу)
        private static void StreamCommand(SshClient ssh, string command, Action<string> onLine, CancellationToken ct)
        {
            using var cmd = ssh.CreateCommand(command);
            cmd.CommandTimeout = TimeSpan.FromHours(2);
            using var reg = ct.Register(() => { try { cmd.CancelAsync(); } catch { } });

            var async = cmd.BeginExecute();
            using var reader = new StreamReader(cmd.OutputStream, Encoding.UTF8);

            string line;
            while ((line = reader.ReadLine()) != null)
            {
                ct.ThrowIfCancellationRequested();
                onLine(line);
            }

            ct.ThrowIfCancellationRequested();
            try { cmd.EndExecute(async); }
            catch (OperationCanceledException) { throw; }
            catch { /* код завершення find/grep не показник помилки: частина папок може бути недоступна */ }
        }

        private static void RunExec(SshClient ssh, string conn, string root, IReadOnlyList<string> masks,
            string query, bool recurse, bool matchCase, long maxBytes,
            Action<RemoteHit> onHit, Action<long> onScanned, CancellationToken ct)
        {
            bool hasText = !string.IsNullOrEmpty(query);
            bool allNames = masks.Count == 0 || masks.Any(m => m == "*");

            var sb = new StringBuilder("find ");
            sb.Append(Q(root)).Append(" -mindepth 1");
            if (!recurse) sb.Append(" -maxdepth 1");
            if (hasText)
            {
                long mb = Math.Max(1, maxBytes / (1024 * 1024));
                sb.Append(" -type f -size -").Append(mb + 1).Append('M');
            }

            if (!allNames)
            {
                sb.Append(" \\(");
                for (int i = 0; i < masks.Count; i++)
                {
                    if (i > 0) sb.Append(" -o");
                    sb.Append(" -iname ").Append(Q(masks[i]));
                }
                sb.Append(" \\)");
            }

            if (!hasText)
            {
                // тип, розмір, час зміни (епоха), шлях
                sb.Append(" -printf '%y\\t%s\\t%T@\\t%p\\n' 2>/dev/null");

                StreamCommand(ssh, sb.ToString(), line =>
                {
                    var p = line.Split('\t', 4);
                    if (p.Length < 4) return;

                    onScanned(1);

                    DateTime mod = DateTime.MinValue;
                    if (double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double epoch))
                        mod = DateTimeOffset.FromUnixTimeSeconds((long)epoch).LocalDateTime;

                    long.TryParse(p[1], out long size);
                    bool isDir = p[0] == "d";

                    onHit(new RemoteHit
                    {
                        Virtual = SftpPath.Compose(conn, p[3]),
                        IsDir = isDir,
                        Size = isDir ? 0 : size,
                        Modified = mod
                    });
                }, ct);

                return;
            }

            // пошук тексту: grep друкує «шлях\0рядок» для першого збігу в кожному файлі
            sb.Append(" -exec grep -HIZm1 ");
            if (!matchCase) sb.Append("-i ");
            sb.Append("-F -- ").Append(Q(query)).Append(" {} + 2>/dev/null");

            int fetched = 0;
            StreamCommand(ssh, sb.ToString(), line =>
            {
                int z = line.IndexOf('\0');
                if (z <= 0) return;

                string remote = line.Substring(0, z);
                string preview = line.Substring(z + 1).Trim('\r', '\t', ' ');
                if (preview.Length > 240) preview = preview.Substring(0, 240);

                onScanned(1);

                var hit = new RemoteHit { Virtual = SftpPath.Compose(conn, remote), Preview = preview };

                // розмір і дату беремо окремим запитом (для перших 500 знахідок)
                if (fetched++ < 500)
                {
                    try
                    {
                        var f = SftpManager.WithShared(conn, c => c.Get(remote));
                        hit.Size = f.Length;
                        hit.Modified = f.LastWriteTime;
                    }
                    catch { }
                }

                onHit(hit);
            }, ct);
        }

        // ---------- запасний спосіб: обхід по SFTP ----------

        private static void FallbackSftp(string conn, string root, Func<string, bool> match, string query,
            bool recurse, bool matchCase, long maxBytes,
            Action<RemoteHit> onHit, Action<string> onStatus, Action<long> onScanned, CancellationToken ct)
        {
            bool hasText = !string.IsNullOrEmpty(query);
            SftpClient client = null;

            try
            {
                client = SftpManager.CreateClient(conn);

                var stack = new Stack<string>();
                stack.Push(root);

                while (stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();

                    string dir = stack.Pop();
                    onStatus(SftpPath.Compose(conn, dir));

                    try
                    {
                        foreach (var f in client.ListDirectory(dir))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (f.Name == "." || f.Name == "..") continue;
                            if (f.IsSymbolicLink) continue;   // посилання не обходимо

                            string remote = SftpPath.Join(dir, f.Name);

                            if (f.IsDirectory)
                            {
                                if (recurse) stack.Push(remote);

                                if (!hasText && match(f.Name))
                                    onHit(new RemoteHit { Virtual = SftpPath.Compose(conn, remote), IsDir = true, Modified = f.LastWriteTime });
                                continue;
                            }

                            onScanned(1);
                            if (!match(f.Name)) continue;

                            string preview = null;
                            if (hasText)
                            {
                                if (f.Length == 0 || f.Length > maxBytes) continue;
                                if (!ContentMatch(client, remote, query, matchCase, ct, out preview)) continue;
                            }

                            onHit(new RemoteHit
                            {
                                Virtual = SftpPath.Compose(conn, remote),
                                Size = f.Length,
                                Modified = f.LastWriteTime,
                                Preview = preview
                            });
                        }
                    }
                    catch (SftpPermissionDeniedException) { }
                    catch (SftpPathNotFoundException) { }
                }
            }
            finally { SftpManager.Close(client); }
        }

        // Потокове читання файлу з сервера; двійкові файли пропускаються
        // Потокове читання файлу з сервера; двійкові файли пропускаються
        private static bool ContentMatch(SftpClient c, string remote, string q, bool matchCase,
            CancellationToken ct, out string preview)
        {
            preview = null;

            try
            {
                using var s = c.OpenRead(remote);

                var head = new byte[65536];
                int hn = s.Read(head, 0, head.Length);
                if (hn == 0) return false;

                int ei = ViewerEncodings.Detect(head, hn);
                bool utf16 = ei == 1 || ei == 2;
                if (!utf16 && Array.IndexOf(head, (byte)0, 0, hn) >= 0) return false;

                var enc = ViewerEncodings.All[ei].Create();
                var decoder = enc.GetDecoder();
                var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

                int skip = ViewerEncodings.BomLength(ei, head, hn);
                var buf = new byte[1 << 20];
                var chars = new char[enc.GetMaxCharCount(buf.Length)];
                string tail = "";
                string foundPreview = null; // <-- локальная переменная вместо прямого обращения к out

                bool Chunk(byte[] data, int offset, int count)
                {
                    int cc = decoder.GetChars(data, offset, count, chars, 0, false);
                    string text = tail + new string(chars, 0, cc);

                    int idx = text.IndexOf(q, cmp);
                    if (idx >= 0)
                    {
                        int ls = text.LastIndexOf('\n', idx);
                        ls = ls < 0 ? 0 : ls + 1;
                        int le = text.IndexOf('\n', idx);
                        if (le < 0) le = text.Length;
                        foundPreview = text.Substring(ls, Math.Min(le - ls, 240)).Trim('\r', '\t', ' ');
                        return true;
                    }

                    int keep = Math.Min(text.Length, Math.Max(0, q.Length - 1));
                    tail = text.Substring(text.Length - keep);
                    return false;
                }

                if (Chunk(head, skip, hn - skip))
                {
                    preview = foundPreview;
                    return true;
                }

                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Chunk(buf, 0, n))
                    {
                        preview = foundPreview;
                        return true;
                    }
                }
                return false;
            }
            catch (OperationCanceledException) { throw; }
            catch (SftpPermissionDeniedException) { return false; }
            catch (SftpPathNotFoundException) { return false; }
        }
    }
}