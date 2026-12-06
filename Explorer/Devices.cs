using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Renci.SshNet;

namespace Explorer
{
    // ---------- шляхи: dev://<пристрій>/<вузол>/<вузол> ----------
    internal static class DevicePath
    {
        public const string Prefix = "dev://";

        public static bool TryParse(string path, out string name, out string rest)
        {
            name = rest = "";
            if (path == null || !path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;

            string s = path.Substring(Prefix.Length).Replace('\\', '/');
            int i = s.IndexOf('/');
            name = i < 0 ? s : s.Substring(0, i);
            rest = i < 0 ? "" : s.Substring(i + 1).Trim('/');
            return name.Length > 0;
        }

        public static string Compose(string name, string rest) => Prefix + name + "/" + (rest ?? "").Trim('/');

        public static string Normalize(string path) =>
            TryParse(path, out var n, out var r) ? Compose(n, r) : path;

        public static string Join(string rest, string child) =>
            string.IsNullOrEmpty(rest) ? child : rest.TrimEnd('/') + "/" + child;

        // null — для кореня пристрою
        public static string Parent(string path)
        {
            if (!TryParse(path, out var n, out var r) || r.Length == 0) return null;

            int i = r.LastIndexOf('/');
            return Compose(n, i < 0 ? "" : r.Substring(0, i));
        }

        public static string LastName(string path)
        {
            if (!TryParse(path, out var n, out var r)) return path;
            return r.Length == 0 ? n : r.Substring(r.LastIndexOf('/') + 1);
        }
    }

    // ---------- профілі ----------
    internal sealed class ProfileNode
    {
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "file";     // dir | file | action | sftp
        public string Command { get; set; } = "";      // для file / action
        public string Path { get; set; } = "/";        // для sftp: корінь файлової системи
        public string Confirm { get; set; } = "";      // для action: текст підтвердження
        public List<ProfileNode> Nodes { get; set; } = new();
    }

    internal sealed class DeviceProfile
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Notes { get; set; } = "";
        public List<ProfileNode> Nodes { get; set; } = new();
    }

    internal static class DeviceProfiles
    {
        private static ProfileNode D(string name, params ProfileNode[] kids) =>
            new() { Name = name, Kind = "dir", Nodes = kids.ToList() };
        private static ProfileNode F(string name, string cmd) =>
            new() { Name = name, Kind = "file", Command = cmd };
        private static ProfileNode A(string name, string cmd, string confirm) =>
            new() { Name = name, Kind = "action", Command = cmd, Confirm = confirm };
        private static ProfileNode Sftp(string name, string path = "/") =>
            new() { Name = name, Kind = "sftp", Path = path };

        private static readonly List<DeviceProfile> builtin = new()
        {
            new DeviceProfile
            {
                Id = "mikrotik",
                Title = "MikroTik RouterOS",
                Notes = "SSH (команди) і SFTP (файли). На роутері має бути ввімкнений сервіс SSH (/ip service).",
                Nodes =
                {
                    Sftp("Файли (SFTP)"),
                    D("Конфігурація",
                        F("export.rsc", "/export compact"),
                        F("export-verbose.rsc", "/export verbose")),
                    D("Система",
                        F("resource.txt", "/system resource print"),
                        F("identity.txt", "/system identity print"),
                        F("routerboard.txt", "/system routerboard print"),
                        F("health.txt", "/system health print"),
                        F("clock.txt", "/system clock print"),
                        F("packages.txt", "/system package print"),
                        F("license.txt", "/system license print"),
                        F("scheduler.txt", "/system scheduler print"),
                        F("scripts.txt", "/system script print"),
                        F("users.txt", "/user print"),
                        F("services.txt", "/ip service print")),
                    D("Інтерфейси",
                        F("interfaces.txt", "/interface print"),
                        F("ethernet.txt", "/interface ethernet print"),
                        F("bridge.txt", "/interface bridge print"),
                        F("bridge-ports.txt", "/interface bridge port print"),
                        F("vlan.txt", "/interface vlan print"),
                        F("wireless-clients.txt", "/interface wireless registration-table print"),
                        F("ppp-active.txt", "/ppp active print")),
                    D("IP",
                        F("addresses.txt", "/ip address print"),
                        F("routes.txt", "/ip route print"),
                        F("arp.txt", "/ip arp print"),
                        F("neighbors.txt", "/ip neighbor print"),
                        F("dns.txt", "/ip dns print"),
                        F("dns-cache.txt", "/ip dns cache print"),
                        F("dhcp-servers.txt", "/ip dhcp-server print"),
                        F("dhcp-leases.txt", "/ip dhcp-server lease print"),
                        F("pools.txt", "/ip pool print")),
                    D("Фаєрвол",
                        F("filter.txt", "/ip firewall filter print"),
                        F("nat.txt", "/ip firewall nat print"),
                        F("mangle.txt", "/ip firewall mangle print"),
                        F("raw.txt", "/ip firewall raw print"),
                        F("address-lists.txt", "/ip firewall address-list print")),
                    D("Журнал",
                        F("log.txt", "/log print"),
                        F("log-errors.txt", "/log print where topics~\"error\" or topics~\"critical\""),
                        F("log-firewall.txt", "/log print where topics~\"firewall\""),
                        F("log-system.txt", "/log print where topics~\"system\"")),
                    D("Дії",
                        A("Створити резервну копію (.backup)",
                            "/system backup save name=aureon-backup dont-encrypt=yes",
                            "Створити на роутері файл aureon-backup.backup (без шифрування)?\nПотім його можна скопіювати з розділу «Файли (SFTP)»."),
                        A("Зберегти конфігурацію у файл (.rsc)",
                            "/export compact file=aureon-export",
                            "Створити на роутері файл aureon-export.rsc?\nПотім його можна скопіювати з розділу «Файли (SFTP)»."))
                }
            },

            new DeviceProfile
            {
                Id = "linux",
                Title = "Linux-сервер",
                Notes = "Звіти на основі стандартних команд. Деякі потребують прав root.",
                Nodes =
                {
                    Sftp("Файли (SFTP)"),
                    D("Система",
                        F("system.txt", "uname -a; echo; cat /etc/os-release; echo; uptime"),
                        F("memory.txt", "free -h"),
                        F("cpu.txt", "lscpu"),
                        F("top.txt", "top -bn1 | head -n 40"),
                        F("processes.txt", "ps aux --sort=-%mem | head -n 40"),
                        F("sessions.txt", "w; echo; last -n 30")),
                    D("Диски",
                        F("df.txt", "df -hT"),
                        F("lsblk.txt", "lsblk -f"),
                        F("mounts.txt", "findmnt")),
                    D("Мережа",
                        F("addresses.txt", "ip -br address"),
                        F("routes.txt", "ip route"),
                        F("listening.txt", "ss -tulpn"),
                        F("summary.txt", "ss -s"),
                        F("nftables.txt", "nft list ruleset 2>&1 | head -n 300"),
                        F("iptables.txt", "iptables -S 2>&1")),
                    D("Служби",
                        F("failed.txt", "systemctl --failed --no-pager"),
                        F("services.txt", "systemctl list-units --type=service --no-pager"),
                        F("timers.txt", "systemctl list-timers --no-pager")),
                    D("Журнали",
                        F("journal-500.log", "journalctl -n 500 --no-pager"),
                        F("journal-errors.log", "journalctl -p err -n 300 --no-pager"),
                        F("kernel.log", "dmesg 2>&1 | tail -n 300"),
                        F("ssh.log", "journalctl -u ssh -u sshd -n 300 --no-pager"),
                        F("syslog-tail.log", "tail -n 500 /var/log/syslog 2>&1")),
                    D("Docker",
                        F("containers.txt", "docker ps -a 2>&1"),
                        F("images.txt", "docker images 2>&1"),
                        F("stats.txt", "docker stats --no-stream 2>&1")),
                    D("Планувальник", F("crontab.txt", "crontab -l 2>&1"))
                }
            },

            new DeviceProfile
            {
                Id = "cisco",
                Title = "Cisco IOS",
                Notes = "Потрібен користувач з рівнем привілеїв 15 (інакше show running-config недоступний).",
                Nodes =
                {
                    D("Конфігурація",
                        F("running-config.txt", "show running-config"),
                        F("startup-config.txt", "show startup-config")),
                    D("Система",
                        F("version.txt", "show version"),
                        F("inventory.txt", "show inventory"),
                        F("cpu.txt", "show processes cpu sorted"),
                        F("memory.txt", "show memory statistics"),
                        F("environment.txt", "show environment all")),
                    D("Інтерфейси",
                        F("ip-brief.txt", "show ip interface brief"),
                        F("status.txt", "show interfaces status"),
                        F("interfaces.txt", "show interfaces"),
                        F("errors.txt", "show interfaces counters errors"),
                        F("vlan.txt", "show vlan brief"),
                        F("trunks.txt", "show interfaces trunk"),
                        F("etherchannel.txt", "show etherchannel summary")),
                    D("Маршрутизація",
                        F("ip-route.txt", "show ip route"),
                        F("ospf-neighbors.txt", "show ip ospf neighbor"),
                        F("bgp-summary.txt", "show ip bgp summary"),
                        F("arp.txt", "show ip arp")),
                    D("L2",
                        F("mac-table.txt", "show mac address-table"),
                        F("cdp-neighbors.txt", "show cdp neighbors detail"),
                        F("lldp-neighbors.txt", "show lldp neighbors detail"),
                        F("spanning-tree.txt", "show spanning-tree")),
                    D("Журнал", F("logging.txt", "show logging"))
                }
            },

            new DeviceProfile
            {
                Id = "proxmox",
                Title = "Proxmox VE",
                Notes = "Користувач root або з відповідними правами на вузлі кластера.",
                Nodes =
                {
                    Sftp("Файли (SFTP)"),
                    D("Кластер",
                        F("version.txt", "pveversion -v"),
                        F("cluster.txt", "pvecm status 2>&1"),
                        F("nodes.txt", "pvesh get /nodes --output-format text 2>&1"),
                        F("resources.txt", "pvesh get /cluster/resources --output-format text 2>&1")),
                    D("Віртуалізація",
                        F("vms.txt", "qm list"),
                        F("containers.txt", "pct list"),
                        F("tasks.txt", "pvesh get /cluster/tasks --output-format text 2>&1 | head -n 80")),
                    D("Сховище",
                        F("storage.txt", "pvesm status"),
                        F("zpool.txt", "zpool status 2>&1"),
                        F("zfs.txt", "zfs list 2>&1"),
                        F("df.txt", "df -hT")),
                    D("Система",
                        F("uptime.txt", "uptime; echo; free -h"),
                        F("services.txt", "systemctl list-units 'pve*' --no-pager"),
                        F("journal.log", "journalctl -n 400 --no-pager")),
                    D("Резервні копії", F("jobs.txt", "cat /etc/pve/jobs.cfg 2>&1; cat /etc/pve/vzdump.cron 2>&1"))
                }
            }
        };

        // ---------- власні профілі (JSON) ----------

        public static string CustomDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TwopanePlus", "profiles");

        private static readonly JsonSerializerOptions Json = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static List<DeviceProfile> custom = new();
        private static string customStamp = "";

        private static bool Sanitize(List<ProfileNode> nodes, int depth, ref int count)
        {
            if (depth > 8) return false;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in nodes)
            {
                if (n == null || ++count > 2000) return false;

                n.Name = (n.Name ?? "").Trim();
                if (n.Name.Length == 0 || n.Name.Length > 80 || n.Name.IndexOfAny(new[] { '/', '\\', '|' }) >= 0 || !seen.Add(n.Name))
                    return false;

                n.Kind = (n.Kind ?? "file").ToLowerInvariant();
                if (n.Kind is not ("dir" or "file" or "action" or "sftp")) return false;

                n.Command = n.Command ?? "";
                if (n.Command.Length > 2000) return false;
                if (n.Kind is "file" or "action" && n.Command.Trim().Length == 0) return false;

                n.Path = string.IsNullOrWhiteSpace(n.Path) ? "/" : SftpPath.NormalizeRemote(n.Path);
                n.Confirm = (n.Confirm ?? "").Length > 500 ? n.Confirm.Substring(0, 500) : n.Confirm ?? "";

                n.Nodes ??= new List<ProfileNode>();
                if (n.Kind == "dir")
                {
                    if (!Sanitize(n.Nodes, depth + 1, ref count)) return false;
                }
                else n.Nodes = new List<ProfileNode>();
            }
            return true;
        }

        private static List<DeviceProfile> LoadCustom()
        {
            try
            {
                string dir = CustomDirectory;
                if (!Directory.Exists(dir)) { custom = new(); customStamp = ""; return custom; }

                var files = new DirectoryInfo(dir).GetFiles("*.json");
                string stamp = string.Join("|", files.Select(f => f.Name + f.LastWriteTimeUtc.Ticks));
                if (stamp == customStamp) return custom;

                var list = new List<DeviceProfile>();
                var ids = new HashSet<string>(builtin.Select(b => b.Id), StringComparer.OrdinalIgnoreCase);

                foreach (var f in files.Where(f => f.Length <= 512 * 1024).Take(50))
                {
                    try
                    {
                        var p = JsonSerializer.Deserialize<DeviceProfile>(File.ReadAllText(f.FullName), Json);
                        if (p == null) continue;

                        p.Id = (p.Id ?? "").Trim().ToLowerInvariant();
                        if (p.Id.Length == 0 || p.Id.Length > 32 || !p.Id.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_') || !ids.Add(p.Id))
                            continue;

                        p.Title = string.IsNullOrWhiteSpace(p.Title) ? p.Id : p.Title.Trim();
                        if (p.Title.Length > 64) p.Title = p.Title.Substring(0, 64);
                        p.Notes = p.Notes ?? "";
                        p.Nodes ??= new List<ProfileNode>();

                        int count = 0;
                        if (!Sanitize(p.Nodes, 0, ref count)) continue;

                        list.Add(p);
                    }
                    catch { /* некоректний файл профілю пропускаємо */ }
                }

                custom = list;
                customStamp = stamp;
                return custom;
            }
            catch { return custom; }
        }

        public static IReadOnlyList<DeviceProfile> All()
        {
            var list = new List<DeviceProfile>(builtin);
            list.AddRange(LoadCustom());
            return list;
        }

        public static DeviceProfile Find(string id) =>
            string.IsNullOrEmpty(id) ? null : All().FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    // ---------- вміст пристрою ----------
    internal static class DeviceProvider
    {
        private static string lastError;
        private static readonly Dictionary<string, (DateTime At, string Text)> cache = new();

        public static string TakeError()
        {
            var e = lastError;
            lastError = null;
            return e;
        }

        public static string SafeName(string s)
        {
            var bad = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder((s ?? "").Length);
            foreach (char c in s ?? "") sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);
            string r = sb.ToString().Trim().TrimEnd('.');
            return r.Length == 0 ? "_" : r;
        }

        // node == null — корінь профілю
        private static (SftpConnection Conn, ProfileNode Node, List<ProfileNode> Kids) Resolve(string path)
        {
            if (!DevicePath.TryParse(path, out var name, out var rest))
                throw new ArgumentException("Некоректний шлях пристрою.");

            var conn = SftpStore.Find(name) ?? throw new IOException($"Пристрій «{name}» не знайдено.");
            var profile = DeviceProfiles.Find(conn.Profile)
                          ?? throw new IOException($"Профіль «{conn.Profile}» не знайдено (папка профілів: {DeviceProfiles.CustomDirectory}).");

            ProfileNode node = null;
            var kids = profile.Nodes;

            foreach (var seg in rest.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                node = kids.FirstOrDefault(n => string.Equals(n.Name, seg, StringComparison.OrdinalIgnoreCase))
                       ?? throw new DirectoryNotFoundException(path);
                kids = node.Kind == "dir" ? node.Nodes : new List<ProfileNode>();
            }

            return (conn, node, kids);
        }

        public static bool DirectoryExists(string path)
        {
            try
            {
                var (_, node, _) = Resolve(path);
                return node == null || node.Kind == "dir";
            }
            catch { return false; }
        }

        // "dir" | "file" | "action" | "sftp" або null
        public static string NodeKind(string path)
        {
            try
            {
                var (_, node, _) = Resolve(path);
                return node == null ? "dir" : node.Kind;
            }
            catch { return null; }
        }

        public static string ConfirmText(string path)
        {
            try { return Resolve(path).Node?.Confirm; }
            catch { return null; }
        }

        public static List<FileEntry> List(string path, bool includeHidden, CancellationToken ct)
        {
            var (conn, node, kids) = Resolve(path);
            if (node != null && node.Kind != "dir") throw new DirectoryNotFoundException(path);

            DevicePath.TryParse(path, out var name, out var rest);
            var list = new List<FileEntry>();

            foreach (var n in kids)
            {
                ct.ThrowIfCancellationRequested();
                string full = DevicePath.Compose(name, DevicePath.Join(rest, n.Name));

                switch (n.Kind)
                {
                    case "dir":
                        list.Add(new FileEntry { Name = n.Name, FullPath = full, IsDirectory = true });
                        break;
                    case "sftp":
                        // вхід у справжню файлову систему пристрою
                        list.Add(new FileEntry
                        {
                            Name = n.Name,
                            FullPath = SftpPath.Compose(conn.Name, n.Path),
                            IsDirectory = true,
                            IsLink = true
                        });
                        break;
                    case "action":
                        list.Add(new FileEntry { Name = "▶ " + n.Name, FullPath = full });
                        break;
                    default:
                        list.Add(new FileEntry { Name = n.Name, FullPath = full });
                        break;
                }
            }
            return list;
        }

        public static FileEntry Stat(string path)
        {
            try
            {
                var (conn, node, _) = Resolve(path);
                if (node == null) return new FileEntry { Name = conn.Name, FullPath = path, IsDirectory = true };

                return new FileEntry
                {
                    Name = node.Name,
                    FullPath = path,
                    IsDirectory = node.Kind == "dir" || node.Kind == "sftp"
                };
            }
            catch { return null; }
        }

        // ---------- виконання команд ----------

        public static string GetOutput(string conn, string command, bool fresh)
        {
            string key = conn + "\n" + command;

            if (!fresh)
            {
                lock (cache)
                {
                    if (cache.TryGetValue(key, out var c) && (DateTime.UtcNow - c.At).TotalSeconds < 20)
                        return c.Text;
                }
            }

            string text = SftpManager.WithSharedSsh(conn, ssh =>
            {
                using var cmd = ssh.CreateCommand(command);
                cmd.CommandTimeout = TimeSpan.FromSeconds(60);

                string output = cmd.Execute() ?? "";
                string err = cmd.Error ?? "";
                if (!string.IsNullOrWhiteSpace(err))
                    output += (output.Length > 0 && !output.EndsWith('\n') ? "\n" : "") + "[stderr]\n" + err;
                return output;
            });

            if (text.Length > 5_000_000) text = text.Substring(0, 5_000_000) + "\n[… вивід обрізано]";

            lock (cache)
            {
                if (cache.Count > 64) cache.Clear();
                cache[key] = (DateTime.UtcNow, text);
            }
            return text;
        }

        private static string TempDir(string conn) =>
            Path.Combine(Path.GetTempPath(), "AureonFM", "dev", SafeName(conn));

        // Звіт-файл → тимчасовий файл із виводом команди (null — не вдалося, причину дає TakeError)
        public static string ExportToTemp(string path)
        {
            try
            {
                var (conn, node, _) = Resolve(path);
                if (node == null || node.Kind != "file")
                {
                    lastError = "Цей елемент не є звітом: його можна лише відкрити (Enter) або виконати.";
                    return null;
                }

                DevicePath.TryParse(path, out _, out var rest);
                string rel = string.Join("\\", rest.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(SafeName));

                string text = GetOutput(conn.Name, node.Command, false);
                string file = Path.Combine(TempDir(conn.Name), rel);
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(file, text, new UTF8Encoding(true));
                return file;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                return null;
            }
        }

        // Довільна команда → тимчасовий файл із результатом
        public static string RunToTemp(string conn, string command)
        {
            string text = GetOutput(conn, command, true);

            string dir = TempDir(conn);
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"command-{DateTime.Now:HHmmss}.txt");
            File.WriteAllText(file, $"$ {command}\r\n\r\n{text}", new UTF8Encoding(true));
            return file;
        }

        // Виконує вузол-дію
        public static string RunAction(string path)
        {
            var (conn, node, _) = Resolve(path);
            if (node == null || node.Kind != "action") throw new IOException("Це не дія.");
            return GetOutput(conn.Name, node.Command, true);
        }

        // Усі звіти під елементом (для експорту F5): (підключення, шлях відносно, команда) та кількість пропущених
        public static (List<(string Conn, string Rel, string Command)> Files, int Skipped) CollectFiles(string path)
        {
            var (conn, node, kids) = Resolve(path);
            var files = new List<(string, string, string)>();
            int skipped = 0;

            void Walk(ProfileNode n, string rel)
            {
                switch (n.Kind)
                {
                    case "file": files.Add((conn.Name, rel, n.Command)); break;
                    case "dir": foreach (var c in n.Nodes) Walk(c, rel + "\\" + c.Name); break;
                    default: skipped++; break;     // дії та вхід у SFTP не експортуються
                }
            }

            if (node == null) foreach (var c in kids) Walk(c, c.Name);
            else Walk(node, node.Name);

            return (files, skipped);
        }
    }
}