using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Renci.SshNet;
using Renci.SshNet.Common;
using Timer = System.Threading.Timer;
using Renci.SshNet.Sftp;

namespace Explorer
{
    // ---------- шляхи: sftp://<підключення>/<шлях на сервері> ----------
    internal static class SftpPath
    {
        public const string Prefix = "sftp://";



        public static bool TryParse(string path, out string name, out string remote)
        {
            name = remote = "";
            if (path == null || !path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;

            string rest = path.Substring(Prefix.Length).Replace('\\', '/');
            int i = rest.IndexOf('/');
            name = i < 0 ? rest : rest.Substring(0, i);
            remote = i < 0 ? "/" : NormalizeRemote(rest.Substring(i));
            return name.Length > 0;
        }

        public static string NormalizeRemote(string remote)
        {
            var stack = new List<string>();
            foreach (var p in (remote ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (p == ".") continue;
                if (p == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); continue; }
                stack.Add(p);
            }
            return "/" + string.Join("/", stack);
        }

        public static string Compose(string name, string remote)
        {
            remote = NormalizeRemote(remote);
            return Prefix + name + remote;
        }

        public static string Normalize(string path) =>
            TryParse(path, out var n, out var r) ? Compose(n, r) : path;

        public static string Join(string remoteDir, string child)
        {
            remoteDir = NormalizeRemote(remoteDir);
            return remoteDir == "/" ? "/" + child.Trim('/') : remoteDir + "/" + child.Trim('/');
        }

        // null — для кореня підключення
        public static string Parent(string path)
        {
            if (!TryParse(path, out var name, out var remote) || remote == "/") return null;

            int i = remote.LastIndexOf('/');
            return Compose(name, i <= 0 ? "/" : remote.Substring(0, i));
        }

        public static string LastName(string path)
        {
            if (!TryParse(path, out var name, out var remote)) return path;
            if (remote == "/") return name;
            return remote.Substring(remote.LastIndexOf('/') + 1);
        }
    }

    // ---------- збережені підключення ----------
    internal sealed class SftpConnection
    {
        public string Profile { get; set; } = "";             // профіль пристрою (mikrotik, linux…); порожньо — звичайний SFTP
        public string Jump { get; set; } = "";               // назва проміжного підключення (jump-host)
        public string Name { get; set; } = "";
        public string Host { get; set; } = "";
        public int Port { get; set; } = 22;
        public string User { get; set; } = "";
        public string Auth { get; set; } = "password";       // "password" | "key"
        public string PasswordEnc { get; set; } = "";         // зашифровано DPAPI
        public string KeyPath { get; set; } = "";
        public string PassphraseEnc { get; set; } = "";
        public string StartPath { get; set; } = "";           // порожньо — домашня папка
        public string HostKey { get; set; } = "";             // запам'ятований відбиток сервера

        public SftpConnection Clone() => (SftpConnection)MemberwiseClone();
    }

    internal static class Secrets
    {
        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(enc);
        }

        public static string Unprotect(string b64)
        {
            if (string.IsNullOrEmpty(b64)) return "";
            try
            {
                var raw = ProtectedData.Unprotect(Convert.FromBase64String(b64), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(raw);
            }
            catch { return ""; }
        }
    }

    internal static class SftpStore
    {
        private static readonly string LegacyFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TwopanePlus", "connections.json");
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AureonFM", "connections.json");
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
        private static readonly object gate = new();
        private static List<SftpConnection> list;

        public static event Action Changed;

        private static void EnsureLoaded()
        {
            if (list != null) return;
            try
            {
                string src = File.Exists(FilePath) ? FilePath : (File.Exists(LegacyFilePath) ? LegacyFilePath : null);
                list = src != null
                    ? JsonSerializer.Deserialize<List<SftpConnection>>(File.ReadAllText(src)) ?? new()
                    : new();
            }
            catch { list = new(); }
        }

        public static List<SftpConnection> All()
        {
            lock (gate) { EnsureLoaded(); return list.ToList(); }
        }

        public static SftpConnection Find(string name)
        {
            lock (gate)
            {
                EnsureLoaded();
                return list.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            }
        }

        public static bool IsStored(SftpConnection c)
        {
            lock (gate) { EnsureLoaded(); return list.Contains(c); }
        }

        private static void SaveLocked()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, Options));
            File.Move(tmp, FilePath, true);
        }

        // Зберігає зміну в уже збереженому підключенні (наприклад, відбиток ключа)
        public static void SaveIfStored(SftpConnection c)
        {
            lock (gate)
            {
                EnsureLoaded();
                if (list.Contains(c)) SaveLocked();
            }
        }

        public static void AddOrUpdate(string oldName, SftpConnection c)
        {
            lock (gate)
            {
                EnsureLoaded();
                int i = list.FindIndex(x => string.Equals(x.Name, oldName ?? c.Name, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) list[i] = c; else list.Add(c);
                SaveLocked();
            }
            SftpManager.Disconnect(oldName ?? c.Name);   // нові параметри — нове з'єднання
            Changed?.Invoke();
        }

        public static void Remove(string name)
        {
            lock (gate)
            {
                EnsureLoaded();
                list.RemoveAll(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                SaveLocked();
            }
            SftpManager.Disconnect(name);
            Changed?.Invoke();
        }
    }

    // ---------- з'єднання ----------
    internal static class SftpManager
    {
        // Реалізуються у формі (запити користувачу виконуються в UI-потоці)
        public static Func<string, bool> AskHostKey;
        public static Func<string, string, string> AskSecret;   // (повідомлення, заголовок) → текст або null

        private sealed class Shared
        {
            public SftpClient Client;
            public readonly object Gate = new();
        }

        private static readonly Dictionary<string, Shared> shared = new(StringComparer.OrdinalIgnoreCase);

        // Ресурси тунелів jump-host, прив'язані до клієнта (звільняються разом із ним)
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SftpClient, List<IDisposable>> holds = new();

        private static string FingerprintOf(HostKeyEventArgs e) =>
            "SHA256:" + Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=');

        private static bool VerifyHostKey(SftpConnection c, HostKeyEventArgs e)
        {
            string fp = FingerprintOf(e);
            if (!string.IsNullOrEmpty(c.HostKey) && string.Equals(c.HostKey, fp, StringComparison.Ordinal))
                return true;

            string msg = string.IsNullOrEmpty(c.HostKey)
                ? $"Перше підключення до «{c.Name}» ({c.Host}:{c.Port}).\n\nТип ключа: {e.HostKeyName}\nВідбиток:\n{fp}\n\nДовіряти цьому серверу й запам'ятати ключ?"
                : $"УВАГА! Ключ сервера «{c.Name}» ЗМІНИВСЯ.\n\nБуло:\n{c.HostKey}\n\nСтало:\n{fp}\n\nЦе може означати перехоплення з'єднання. Продовжити й запам'ятати новий ключ?";

            if (!(AskHostKey?.Invoke(msg) ?? false)) return false;

            c.HostKey = fp;
            SftpStore.SaveIfStored(c);
            return true;
        }

        private static string Describe(Exception ex, SftpConnection c) => ex switch
        {
            SshAuthenticationException => "Сервер відхилив автентифікацію (перевірте користувача, пароль або ключ).",
            SshConnectionException => "З'єднання перервано: " + ex.Message,
            System.Net.Sockets.SocketException => $"Не вдалося підключитися до {c.Host}:{c.Port} — {ex.Message}",
            SshOperationTimeoutException => $"Час очікування відповіді від {c.Host}:{c.Port} вичерпано.",
            _ => ex.Message
        };

        // Параметри автентифікації (секрети — з параметрів, зі сховища або запитом)
        private static ConnectionInfo BuildInfo(SftpConnection c, string host, int port, string password, string passphrase)
        {
            var methods = new List<AuthenticationMethod>();

            if (c.Auth == "key")
            {
                string pass = passphrase ?? Secrets.Unprotect(c.PassphraseEnc);
                PrivateKeyFile pk;
                try
                {
                    pk = pass.Length > 0 ? new PrivateKeyFile(c.KeyPath, pass) : new PrivateKeyFile(c.KeyPath);
                }
                catch (SshPassPhraseNullOrEmptyException)
                {
                    pass = AskSecret?.Invoke($"Passphrase для ключа {Path.GetFileName(c.KeyPath)}", c.Name);
                    if (pass == null) throw new OperationCanceledException();
                    pk = new PrivateKeyFile(c.KeyPath, pass);
                }
                methods.Add(new PrivateKeyAuthenticationMethod(c.User, pk));
            }
            else
            {
                string pwd = password ?? Secrets.Unprotect(c.PasswordEnc);
                if (string.IsNullOrEmpty(pwd))
                {
                    pwd = AskSecret?.Invoke($"Пароль для {c.User}@{c.Host}", c.Name);
                    if (pwd == null) throw new OperationCanceledException();
                }

                methods.Add(new PasswordAuthenticationMethod(c.User, pwd));

                // багато серверів вимагають keyboard-interactive замість звичайного пароля
                var kb = new KeyboardInteractiveAuthenticationMethod(c.User);
                kb.AuthenticationPrompt += (s, e) => { foreach (var pr in e.Prompts) pr.Response = pwd; };
                methods.Add(kb);
            }

            return new ConnectionInfo(host, port, c.User, methods.ToArray())
            {
                Timeout = TimeSpan.FromSeconds(15),
                Encoding = Encoding.UTF8
            };
        }

        // Ланцюжок jump-host: повертає адресу, до якої треба підключатися, та ресурси тунелів
        private static (string Host, int Port, List<IDisposable> Hold) Tunnel(SftpConnection c, int depth)
        {
            var hold = new List<IDisposable>();
            if (string.IsNullOrEmpty(c.Jump)) return (c.Host, c.Port, hold);

            if (depth >= 3) throw new IOException("Занадто довгий ланцюжок jump-host (максимум 3).");

            var j = SftpStore.Find(c.Jump) ?? throw new IOException($"Jump-host «{c.Jump}» не знайдено.");
            var (jh, jp, jhold) = Tunnel(j, depth + 1);
            hold.AddRange(jhold);

            try
            {
                var ssh = new SshClient(BuildInfo(j, jh, jp, null, null));
                ssh.HostKeyReceived += (s, e) => e.CanTrust = VerifyHostKey(j, e);
                hold.Add(ssh);
                ssh.Connect();

                var fp = new ForwardedPortLocal("127.0.0.1", c.Host, (uint)c.Port);
                ssh.AddForwardedPort(fp);
                hold.Add(fp);
                fp.Start();

                return ("127.0.0.1", (int)fp.BoundPort, hold);
            }
            catch
            {
                for (int i = hold.Count - 1; i >= 0; i--) { try { hold[i].Dispose(); } catch { } }
                throw;
            }
        }

        private static void ReleaseHold(List<IDisposable> hold)
        {
            for (int i = hold.Count - 1; i >= 0; i--)
            {
                try { hold[i].Dispose(); } catch { }
            }
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SshClient, List<IDisposable>> sshHolds = new();

        // SSH-з'єднання для виконання команд (швидкий пошук на сервері); закривати через Close(SshClient)
        public static SshClient CreateSshClient(string connectionName)
        {
            var c = SftpStore.Find(connectionName)
                    ?? throw new IOException($"Підключення «{connectionName}» не знайдено.");

            var hold = new List<IDisposable>();
            SshClient client = null;

            try
            {
                var (host, port, tunnelHold) = Tunnel(c, 0);
                hold.AddRange(tunnelHold);

                client = new SshClient(BuildInfo(c, host, port, null, null))
                {
                    KeepAliveInterval = TimeSpan.FromSeconds(30)
                };
                client.HostKeyReceived += (s, e) => e.CanTrust = VerifyHostKey(c, e);
                client.Connect();

                if (hold.Count > 0) sshHolds.Add(client, hold);
                return client;
            }
            catch (OperationCanceledException)
            {
                try { client?.Dispose(); } catch { }
                ReleaseHold(hold);
                throw;
            }
            catch (Exception ex)
            {
                try { client?.Dispose(); } catch { }
                ReleaseHold(hold);
                throw new IOException(Describe(ex, c), ex);
            }
        }

        public static void Close(SshClient client)
        {
            if (client == null) return;

            try { client.Dispose(); } catch { }

            if (sshHolds.TryGetValue(client, out var hold))
            {
                sshHolds.Remove(client);
                ReleaseHold(hold);
            }
        }


        // Нове підключене з'єднання. Закривати через SftpManager.Close (разом із тунелями)
        public static SftpClient CreateClient(SftpConnection c, string password = null, string passphrase = null)
        {
            var hold = new List<IDisposable>();
            SftpClient client = null;

            try
            {
                var (host, port, tunnelHold) = Tunnel(c, 0);
                hold.AddRange(tunnelHold);

                client = new SftpClient(BuildInfo(c, host, port, password, passphrase))
                {
                    KeepAliveInterval = TimeSpan.FromSeconds(30),
                    OperationTimeout = TimeSpan.FromSeconds(120)
                };
                client.HostKeyReceived += (s, e) => e.CanTrust = VerifyHostKey(c, e);
                client.Connect();

                if (hold.Count > 0) holds.Add(client, hold);
                return client;
            }
            catch (OperationCanceledException)
            {
                try { client?.Dispose(); } catch { }
                ReleaseHold(hold);
                throw;
            }
            catch (Exception ex)
            {
                try { client?.Dispose(); } catch { }
                ReleaseHold(hold);
                throw new IOException(Describe(ex, c), ex);
            }
        }

        public static SftpClient CreateClient(string connectionName)
        {
            var c = SftpStore.Find(connectionName)
                    ?? throw new IOException($"Підключення «{connectionName}» не знайдено.");
            return CreateClient(c);
        }

        // Закриває з'єднання та всі тунелі jump-host
        public static void Close(SftpClient client)
        {
            if (client == null) return;

            try { client.Dispose(); } catch { }

            if (holds.TryGetValue(client, out var hold))
            {
                holds.Remove(client);
                ReleaseHold(hold);
            }
        }

        private static bool ConnectionLost(Exception ex) =>
            ex is SshConnectionException || ex is System.Net.Sockets.SocketException ||
            ex is ObjectDisposedException || ex is SshOperationTimeoutException;

        // Спільне з'єднання для швидких операцій (перегляд, метадані); послідовний доступ
        public static T WithShared<T>(string name, Func<SftpClient, T> action)
        {
            var conn = SftpStore.Find(name) ?? throw new IOException($"Підключення «{name}» не знайдено.");

            Shared s;
            lock (shared)
            {
                if (!shared.TryGetValue(name, out s)) shared[name] = s = new Shared();
            }

            lock (s.Gate)
            {
                for (int attempt = 0; ; attempt++)
                {
                    if (s.Client == null || !s.Client.IsConnected)
                    {
                        Close(s.Client);
                        s.Client = CreateClient(conn);
                    }

                    try { return action(s.Client); }
                    catch (Exception ex) when (attempt == 0 && ConnectionLost(ex))
                    {
                        Close(s.Client);
                        s.Client = null;   // одна спроба перепідключення
                    }
                }
            }
        }

        private sealed class SharedSsh
        {
            public SshClient Client;
            public readonly object Gate = new();
        }

        private static readonly Dictionary<string, SharedSsh> sharedSsh = new(StringComparer.OrdinalIgnoreCase);

        // Спільне SSH-з'єднання для команд пристрою (послідовний доступ, одне перепідключення при обриві)
        public static T WithSharedSsh<T>(string name, Func<SshClient, T> action)
        {
            if (SftpStore.Find(name) == null) throw new IOException($"Підключення «{name}» не знайдено.");

            SharedSsh s;
            lock (sharedSsh)
            {
                if (!sharedSsh.TryGetValue(name, out s)) sharedSsh[name] = s = new SharedSsh();
            }

            lock (s.Gate)
            {
                for (int attempt = 0; ; attempt++)
                {
                    if (s.Client == null || !s.Client.IsConnected)
                    {
                        Close(s.Client);
                        s.Client = CreateSshClient(name);
                    }

                    try { return action(s.Client); }
                    catch (Exception ex) when (attempt == 0 && ConnectionLost(ex))
                    {
                        Close(s.Client);
                        s.Client = null;
                    }
                }
            }
        }

        public static void Disconnect(string name)
        {
            if (string.IsNullOrEmpty(name)) return;

            Shared s;
            lock (shared) { shared.TryGetValue(name, out s); shared.Remove(name); }
            if (s != null)
            {
                lock (s.Gate) { Close(s.Client); s.Client = null; }
            }

            SharedSsh ss;
            lock (sharedSsh) { sharedSsh.TryGetValue(name, out ss); sharedSsh.Remove(name); }
            if (ss != null)
            {
                lock (ss.Gate) { Close(ss.Client); ss.Client = null; }
            }
        }

        public static void DisconnectAll()
        {
            string[] names;
            lock (shared) names = shared.Keys.ToArray();
            lock (sharedSsh) names = names.Concat(sharedSsh.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var n in names) Disconnect(n);
        }
    }

    // ---------- операції над файлами сервера ----------
    internal static class SftpProvider
    {
        private static string TempRoot => Path.Combine(Path.GetTempPath(), "AureonFM", "sftp");

        public static bool IsRemoteDir(SftpClient c, string remote)
        {
            try
            {
                var f = c.Get(remote);
                if (f.IsDirectory && !f.IsSymbolicLink) return true;
                if (!f.IsSymbolicLink) return false;

                // посилання: каталог, якщо його можна прочитати
                using var e = c.ListDirectory(remote).GetEnumerator();
                e.MoveNext();
                return true;
            }
            catch { return false; }
        }

        public static List<FileEntry> List(string path, bool includeHidden, CancellationToken ct)
        {
            if (!SftpPath.TryParse(path, out var name, out var remote))
                throw new ArgumentException("Некоректний шлях SFTP.");

            return SftpManager.WithShared(name, c =>
            {
                LoadIdMaps(name, c);

                var list = new List<FileEntry>();
                try
                {
                    foreach (var f in c.ListDirectory(remote))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (f.Name == "." || f.Name == "..") continue;
                        if (!includeHidden && f.Name.StartsWith('.')) continue;

                        bool dir = f.IsDirectory && !f.IsSymbolicLink;
                        int mode = ModeBits(f.Attributes);

                        list.Add(new FileEntry
                        {
                            Name = f.Name,
                            FullPath = SftpPath.Compose(name, SftpPath.Join(remote, f.Name)),
                            IsDirectory = dir,
                            IsLink = f.IsSymbolicLink,
                            Size = f.IsDirectory ? 0 : f.Length,
                            Modified = f.LastWriteTime,
                            Mode = mode,
                            Perms = PermString(mode, f.IsDirectory, f.IsSymbolicLink),
                            Owner = OwnerText(name, f.Attributes.UserId, f.Attributes.GroupId)
                        });
                    }
                }
                catch (SftpPathNotFoundException) { throw new DirectoryNotFoundException(path); }

                return list;
            });
        }

        public static FileEntry Stat(string path)
        {
            if (!SftpPath.TryParse(path, out var name, out var remote)) return null;

            try
            {
                return SftpManager.WithShared(name, c =>
                {
                    if (remote == "/")
                        return new FileEntry { Name = name, FullPath = path, IsDirectory = true };

                    LoadIdMaps(name, c);

                    var f = c.Get(remote);
                    int mode = ModeBits(f.Attributes);

                    return new FileEntry
                    {
                        Name = f.Name,
                        FullPath = SftpPath.Compose(name, remote),
                        IsDirectory = f.IsDirectory && !f.IsSymbolicLink,
                        IsLink = f.IsSymbolicLink,
                        Size = f.IsDirectory ? 0 : f.Length,
                        Modified = f.LastWriteTime,
                        Mode = mode,
                        Perms = PermString(mode, f.IsDirectory, f.IsSymbolicLink),
                        Owner = OwnerText(name, f.Attributes.UserId, f.Attributes.GroupId)
                    };
                });
            }
            catch { return null; }
        }

        public static bool DirectoryExists(string path)
        {
            if (!SftpPath.TryParse(path, out var name, out var remote)) return false;

            try { return SftpManager.WithShared(name, c => remote == "/" || IsRemoteDir(c, remote)); }
            catch { return false; }
        }

        private static string Sanitize(string part)
        {
            var bad = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(part.Length);
            foreach (char ch in part) sb.Append(Array.IndexOf(bad, ch) >= 0 ? '_' : ch);
            string s = sb.ToString().TrimEnd(' ', '.');
            return s.Length == 0 ? "_" : s;
        }

        private static string TempFor(string name, string remote)
        {
            string p = Path.Combine(TempRoot, Sanitize(name));
            foreach (var seg in remote.Split('/', StringSplitOptions.RemoveEmptyEntries))
                p = Path.Combine(p, Sanitize(seg));
            return p;
        }

        // Скачує файл у тимчасову папку (повторно використовує, якщо не змінився); null — не вдалося або завеликий
        public static string DownloadToTemp(string path, long maxBytes)
        {
            if (!SftpPath.TryParse(path, out var name, out var remote)) return null;

            try
            {
                return SftpManager.WithShared(name, c =>
                {
                    var f = c.Get(remote);
                    if (f.IsDirectory || f.Length > maxBytes) return null;

                    string local = TempFor(name, remote);
                    if (File.Exists(local) && new FileInfo(local).Length == f.Length &&
                        Math.Abs((File.GetLastWriteTime(local) - f.LastWriteTime).TotalSeconds) < 2)
                        return local;

                    Directory.CreateDirectory(Path.GetDirectoryName(local));
                    using (var fs = new FileStream(local, FileMode.Create, FileAccess.Write, FileShare.Read))
                        c.DownloadFile(remote, fs);

                    try { File.SetLastWriteTime(local, f.LastWriteTime); } catch { }
                    return local;
                });
            }
            catch { return null; }
        }

        public static void UploadFile(string local, string remoteVirtual)
        {
            if (!SftpPath.TryParse(remoteVirtual, out var name, out var remote))
                throw new ArgumentException("Некоректний шлях SFTP.");

            SftpManager.WithShared(name, c =>
            {
                using var fs = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                c.UploadFile(fs, remote, true);
                return 0;
            });
        }

        public static void Create(string virtualPath, bool folder)
        {
            if (!SftpPath.TryParse(virtualPath, out var name, out var remote))
                throw new ArgumentException("Некоректний шлях SFTP.");

            SftpManager.WithShared(name, c =>
            {
                if (c.Exists(remote)) throw new IOException("На сервері вже є елемент з таким іменем.");

                if (folder) c.CreateDirectory(remote);
                else using (c.Create(remote)) { }
                return 0;
            });
        }

        public static void Rename(string virtualPath, string newName)
        {
            if (!SftpPath.TryParse(virtualPath, out var name, out var remote) || remote == "/")
                throw new InvalidOperationException("Корінь підключення перейменувати не можна.");

            int i = remote.LastIndexOf('/');
            string parent = i <= 0 ? "/" : remote.Substring(0, i);
            string target = SftpPath.Join(parent, newName);

            SftpManager.WithShared(name, c =>
            {
                bool caseOnly = string.Equals(remote, target, StringComparison.OrdinalIgnoreCase);
                if (!caseOnly && c.Exists(target)) throw new IOException($"«{newName}» уже існує в цій папці.");

                c.RenameFile(remote, target);
                return 0;
            });
        }

        // ---------- права та власники ----------

        private static readonly Dictionary<string, (Dictionary<int, string> Users, Dictionary<int, string> Groups)> idMaps =
            new(StringComparer.OrdinalIgnoreCase);

        public static (Dictionary<int, string> Users, Dictionary<int, string> Groups) GetIdMaps(string conn)
        {
            lock (idMaps)
            {
                if (idMaps.TryGetValue(conn, out var m)) return m;
            }
            return (new Dictionary<int, string>(), new Dictionary<int, string>());
        }

        // Імена користувачів і груп (UID/GID → ім'я) з /etc/passwd та /etc/group сервера
        private static void LoadIdMaps(string conn, SftpClient c)
        {
            lock (idMaps) { if (idMaps.ContainsKey(conn)) return; }

            var users = new Dictionary<int, string>();
            var groups = new Dictionary<int, string>();

            void Parse(string path, Dictionary<int, string> map)
            {
                try
                {
                    foreach (var line in c.ReadAllLines(path))
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        var f = line.Split(':');
                        if (f.Length > 2 && int.TryParse(f[2], out int id) && !map.ContainsKey(id)) map[id] = f[0];
                    }
                }
                catch { /* файл недоступний — лишаємо числа */ }
            }

            Parse("/etc/passwd", users);
            Parse("/etc/group", groups);

            lock (idMaps) idMaps[conn] = (users, groups);
        }

        public static int ModeBits(SftpFileAttributes a) =>
            (a.OwnerCanRead ? 256 : 0) | (a.OwnerCanWrite ? 128 : 0) | (a.OwnerCanExecute ? 64 : 0) |
            (a.GroupCanRead ? 32 : 0) | (a.GroupCanWrite ? 16 : 0) | (a.GroupCanExecute ? 8 : 0) |
            (a.OthersCanRead ? 4 : 0) | (a.OthersCanWrite ? 2 : 0) | (a.OthersCanExecute ? 1 : 0);

        public static string PermString(int mode, bool dir, bool link)
        {
            const string rwx = "rwxrwxrwx";
            var sb = new StringBuilder(10);
            sb.Append(link ? 'l' : dir ? 'd' : '-');
            for (int i = 0; i < 9; i++)
                sb.Append((mode & (1 << (8 - i))) != 0 ? rwx[i] : '-');
            return sb.ToString();
        }

        public static string OwnerText(string conn, int uid, int gid)
        {
            var (users, groups) = GetIdMaps(conn);
            string u = users.TryGetValue(uid, out var un) ? un : uid.ToString();
            string g = groups.TryGetValue(gid, out var gn) ? gn : gid.ToString();
            return u + ":" + g;
        }
    }

    // Редагування файлу з сервера: зміни автоматично повертаються на сервер після кожного збереження
    internal sealed class RemoteEditSession : IDisposable
    {
        private static readonly List<RemoteEditSession> sessions = new();

        private readonly FileSystemWatcher watcher;
        private readonly string local, remoteVirtual;
        private readonly Action<string> notify;
        private Timer timer;

        public static void Start(string localPath, string remoteVirtualPath, Action<string> notify)
        {
            lock (sessions)
            {
                if (sessions.Any(s => string.Equals(s.local, localPath, StringComparison.OrdinalIgnoreCase))) return;
                sessions.Add(new RemoteEditSession(localPath, remoteVirtualPath, notify));
            }
        }

        public static void DisposeAll()
        {
            lock (sessions)
            {
                foreach (var s in sessions) s.Dispose();
                sessions.Clear();
            }
        }

        private RemoteEditSession(string localPath, string remote, Action<string> notify)
        {
            local = localPath;
            remoteVirtual = remote;
            this.notify = notify;

            watcher = new FileSystemWatcher(Path.GetDirectoryName(localPath), Path.GetFileName(localPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Changed += (s, e) => Kick();
            watcher.EnableRaisingEvents = true;
        }

        private void Kick()
        {
            timer?.Dispose();
            timer = new Timer(_ => Upload(), null, 900, Timeout.Infinite);   // редактори пишуть файл кількома подіями
        }

        private void Upload()
        {
            try
            {
                SftpProvider.UploadFile(local, remoteVirtual);
                notify?.Invoke($"Збережено на сервері: {SftpPath.LastName(remoteVirtual)}");
            }
            catch (Exception ex)
            {
                notify?.Invoke($"Не вдалося зберегти на сервері: {ex.Message}");
            }
        }

        public void Dispose()
        {
            timer?.Dispose();
            watcher.Dispose();
        }
    }
}