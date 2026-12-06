using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Explorer
{
    internal sealed class SyslogMessage
    {
        public DateTime Received;
        public string Source = "";      // IP відправника (за ним зберігаються файли)
        public string Host = "";        // ім'я хоста з повідомлення (можна підробити)
        public int Facility;
        public int Severity;
        public string Tag = "";
        public string Text = "";
        public string Raw = "";
    }

    // Приймач syslog: UDP та TCP, розбір RFC 3164 / 5424 та формату MikroTik, запис у щоденні файли
    internal static class SyslogServer
    {
        public static readonly string[] SeverityNames = { "EMERG", "ALERT", "CRIT", "ERR", "WARN", "NOTICE", "INFO", "DEBUG" };

        public static readonly string[] FacilityNames =
        {
            "kern", "user", "mail", "daemon", "auth", "syslog", "lpr", "news", "uucp", "cron", "authpriv", "ftp",
            "ntp", "security", "console", "cron2", "local0", "local1", "local2", "local3", "local4", "local5", "local6", "local7"
        };

        private const int MaxMessage = 8000;
        private const int MaxSources = 500;
        private const int MaxRing = 50000;
        private const int MaxTcpClients = 64;

        private static readonly object gate = new();
        private static readonly List<SyslogMessage> ring = new();
        private static readonly HashSet<string> sources = new(StringComparer.OrdinalIgnoreCase);

        private static Socket udp;
        private static TcpListener tcp;
        private static Thread udpThread, tcpThread, writerThread;
        private static CancellationTokenSource cts;
        private static BlockingCollection<SyslogMessage> writeQueue;
        private static int tcpClients;
        private static long total;

        public static bool Running { get; private set; }
        public static string Endpoint { get; private set; } = "";
        public static long TotalReceived => Interlocked.Read(ref total);

        // Викликаються з фонових потоків
        public static event Action<SyslogMessage> MessageReceived;
        public static event Action StateChanged;

        public static string LogDir
        {
            get
            {
                string d = AppSettings.Current.SyslogDir;
                if (!string.IsNullOrWhiteSpace(d)) return d;
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string primary = Path.Combine(appData, "AureonFM", "syslog");
                string legacy = Path.Combine(appData, "TwopanePlus", "syslog");
                return !Directory.Exists(primary) && Directory.Exists(legacy) ? legacy : primary;
            }
        }

        public static List<SyslogMessage> Snapshot()
        {
            lock (gate) return ring.ToList();
        }

        public static void ClearBuffer()
        {
            lock (gate) ring.Clear();
        }

        // ---------- запуск / зупинка ----------

        private static Socket CreateUdp(int port, bool localOnly)
        {
            try
            {
                var s = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
                s.Bind(new IPEndPoint(localOnly ? IPAddress.IPv6Loopback : IPAddress.IPv6Any, port));
                return s;
            }
            catch (SocketException) when (port > 0)
            {
                // IPv6 вимкнено на машині — працюємо по IPv4
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                s.Bind(new IPEndPoint(localOnly ? IPAddress.Loopback : IPAddress.Any, port));
                return s;
            }
        }

        private static TcpListener CreateTcp(int port, bool localOnly)
        {
            try
            {
                var l = new TcpListener(localOnly ? IPAddress.IPv6Loopback : IPAddress.IPv6Any, port);
                l.Server.DualMode = true;
                l.Start(32);
                return l;
            }
            catch (SocketException)
            {
                var l = new TcpListener(localOnly ? IPAddress.Loopback : IPAddress.Any, port);
                l.Start(32);
                return l;
            }
        }

        // Кидає виняток, якщо порт зайнятий або немає прав
        public static void Start()
        {
            if (Running) return;

            var s = AppSettings.Current;
            int port = s.SyslogPort;

            Socket u = null;
            TcpListener t = null;
            try
            {
                u = CreateUdp(port, s.SyslogLocalOnly);
                try { t = CreateTcp(port, s.SyslogLocalOnly); }
                catch (SocketException) { t = null; }     // TCP зайнятий — лишаємо лише UDP

                Directory.CreateDirectory(LogDir);
            }
            catch
            {
                try { u?.Dispose(); } catch { }
                try { t?.Stop(); } catch { }
                throw;
            }

            udp = u;
            tcp = t;
            cts = new CancellationTokenSource();
            writeQueue = new BlockingCollection<SyslogMessage>(20000);

            Running = true;
            Endpoint = $"{(s.SyslogLocalOnly ? "127.0.0.1" : "усі інтерфейси")}:{port} ({(t != null ? "UDP + TCP" : "лише UDP")})";

            var token = cts.Token;
            writerThread = new Thread(() => WriterLoop(token)) { IsBackground = true, Name = "syslog-writer" };
            writerThread.Start();

            udpThread = new Thread(() => UdpLoop(u, token)) { IsBackground = true, Name = "syslog-udp" };
            udpThread.Start();

            if (t != null)
            {
                tcpThread = new Thread(() => TcpAcceptLoop(t, token)) { IsBackground = true, Name = "syslog-tcp" };
                tcpThread.Start();
            }

            StateChanged?.Invoke();
        }

        public static void Stop()
        {
            if (!Running) return;

            Running = false;
            try { cts?.Cancel(); } catch { }
            try { udp?.Dispose(); } catch { }
            try { tcp?.Stop(); } catch { }
            try { writeQueue?.CompleteAdding(); } catch { }

            try { writerThread?.Join(3000); } catch { }

            udp = null;
            tcp = null;
            Endpoint = "";
            StateChanged?.Invoke();
        }

        // ---------- приймання ----------

        private static void UdpLoop(Socket s, CancellationToken ct)
        {
            var buf = new byte[65536];

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    EndPoint ep = s.AddressFamily == AddressFamily.InterNetworkV6
                        ? new IPEndPoint(IPAddress.IPv6Any, 0)
                        : new IPEndPoint(IPAddress.Any, 0);

                    int n = s.ReceiveFrom(buf, ref ep);
                    Handle(Encoding.UTF8.GetString(buf, 0, Math.Min(n, MaxMessage)), ((IPEndPoint)ep).Address);
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException)
                {
                    if (ct.IsCancellationRequested) break;
                    Thread.Sleep(50);   // одиничні збої (наприклад, ICMP) не зупиняють приймач
                }
                catch (Exception) { if (ct.IsCancellationRequested) break; }
            }
        }

        private static void TcpAcceptLoop(TcpListener l, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = l.AcceptTcpClient();

                    if (Interlocked.Increment(ref tcpClients) > MaxTcpClients)
                    {
                        Interlocked.Decrement(ref tcpClients);
                        client.Close();
                        continue;
                    }

                    var th = new Thread(() => TcpClient(client, ct)) { IsBackground = true, Name = "syslog-tcp-client" };
                    th.Start();
                }
                catch (SocketException) { if (ct.IsCancellationRequested) break; }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; }
            }
        }

        private static void TcpClient(TcpClient client, CancellationToken ct)
        {
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = 120000;
                    var ip = ((IPEndPoint)client.Client.RemoteEndPoint).Address;
                    using var stream = client.GetStream();

                    var buf = new byte[8192];
                    var line = new MemoryStream();

                    while (!ct.IsCancellationRequested)
                    {
                        int n = stream.Read(buf, 0, buf.Length);
                        if (n <= 0) break;

                        for (int i = 0; i < n; i++)
                        {
                            if (buf[i] == '\n')
                            {
                                if (line.Length > 0) Handle(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length), ip);
                                line.SetLength(0);
                            }
                            else if (line.Length < MaxMessage) line.WriteByte(buf[i]);
                        }
                    }
                }
            }
            catch { /* клієнт відключився */ }
            finally { Interlocked.Decrement(ref tcpClients); }
        }

        // ---------- розбір ----------

        private static readonly Regex PriRx = new(@"^<(\d{1,3})>", RegexOptions.Compiled);

        private static readonly Regex BsdRx = new(
            @"^(?<ts>[A-Z][a-z]{2}\s{1,2}\d{1,2}\s\d{2}:\d{2}:\d{2})\s(?<host>\S+)\s(?<rest>.*)$",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex Rfc5424Rx = new(
            @"^1\s(?<ts>\S+)\s(?<host>\S+)\s(?<app>\S+)\s(?<pid>\S+)\s(?<mid>\S+)\s(?:-|\[.*?\])\s?(?<msg>.*)$",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex TagRx = new(
            @"^(?<tag>[^\s:\[]{1,48})(?:\[\d+\])?:\s?(?<msg>.*)$", RegexOptions.Compiled | RegexOptions.Singleline);

        private static string Trunc(string s, int max) => s.Length > max ? s.Substring(0, max) : s;

        private static string SourceKey(IPAddress ip)
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return ip.ToString();
        }

        private static void SplitTag(string rest, SyslogMessage m)
        {
            var t = TagRx.Match(rest);
            if (t.Success) { m.Tag = t.Groups["tag"].Value; m.Text = t.Groups["msg"].Value; return; }

            // MikroTik: «firewall,info forward: …» — теми через кому, потім текст
            int sp = rest.IndexOf(' ');
            if (sp > 0 && sp <= 64 && rest.Substring(0, sp).Contains(','))
            {
                m.Tag = rest.Substring(0, sp);
                m.Text = rest.Substring(sp + 1);
                return;
            }

            m.Text = rest;
        }

        internal static SyslogMessage Parse(string raw, IPAddress src)
        {
            raw = raw.Trim('\0', '\r', '\n');

            var m = new SyslogMessage { Received = DateTime.Now, Source = SourceKey(src), Raw = Trunc(raw, MaxMessage) };
            m.Host = m.Source;

            string s = raw;
            int pri = 13;   // user.notice, якщо PRI немає
            var pm = PriRx.Match(s);
            if (pm.Success && int.TryParse(pm.Groups[1].Value, out int p) && p < 192)
            {
                pri = p;
                s = s.Substring(pm.Length);
            }

            m.Facility = Math.Clamp(pri / 8, 0, 23);
            m.Severity = pri % 8;

            var m5 = Rfc5424Rx.Match(s);
            if (m5.Success)
            {
                if (m5.Groups["host"].Value != "-") m.Host = m5.Groups["host"].Value;
                if (m5.Groups["app"].Value != "-") m.Tag = m5.Groups["app"].Value;
                m.Text = m5.Groups["msg"].Value;
            }
            else
            {
                var m3 = BsdRx.Match(s);
                if (m3.Success)
                {
                    m.Host = m3.Groups["host"].Value;
                    SplitTag(m3.Groups["rest"].Value, m);
                }
                else SplitTag(s, m);
            }

            m.Host = Trunc(m.Host, 64);
            m.Tag = Trunc(m.Tag, 64);
            m.Text = Trunc(m.Text.Replace("\r", " ").Replace("\n", " ").Trim(), MaxMessage);
            return m;
        }

        private static void Handle(string raw, IPAddress src)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;

            var m = Parse(raw, src);

            // обмежуємо кількість різних джерел: захист від засмічення диска підробленими адресами
            lock (gate)
            {
                if (!sources.Contains(m.Source))
                {
                    if (sources.Count >= MaxSources) m.Source = "_other";
                    else sources.Add(m.Source);
                }

                ring.Add(m);
                if (ring.Count > MaxRing + 5000) ring.RemoveRange(0, 5000);
            }

            Interlocked.Increment(ref total);

            try { writeQueue?.TryAdd(m); } catch { }
            MessageReceived?.Invoke(m);
        }

        // ---------- запис на диск ----------

        public static string FormatLine(SyslogMessage m) =>
            $"{m.Received:yyyy-MM-dd HH:mm:ss} [{SeverityNames[Math.Clamp(m.Severity, 0, 7)]}] {m.Host} " +
            (m.Tag.Length > 0 ? m.Tag + ": " : "") + m.Text;

        private static string SafeDir(string source)
        {
            var bad = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(source.Length);
            foreach (char c in source) sb.Append(Array.IndexOf(bad, c) >= 0 || c == ':' ? '_' : c);
            string r = sb.ToString().Trim('.', ' ');
            return r.Length == 0 ? "_" : r;
        }

        private static void WriterLoop(CancellationToken ct)
        {
            var writers = new Dictionary<string, StreamWriter>();
            var lastPurge = DateTime.MinValue;

            void Append(SyslogMessage m)
            {
                try
                {
                    string dir = Path.Combine(LogDir, SafeDir(m.Source));
                    string file = Path.Combine(dir, m.Received.ToString("yyyy-MM-dd") + ".log");

                    if (!writers.TryGetValue(file, out var w))
                    {
                        if (writers.Count >= 64)
                        {
                            foreach (var x in writers.Values) { try { x.Dispose(); } catch { } }
                            writers.Clear();
                        }

                        Directory.CreateDirectory(dir);
                        var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                        writers[file] = w = new StreamWriter(fs, new UTF8Encoding(false));
                    }

                    w.WriteLine(FormatLine(m));
                }
                catch { /* диск недоступний — повідомлення лишається в пам'яті для перегляду */ }
            }

            void FlushAll()
            {
                foreach (var w in writers.Values) { try { w.Flush(); } catch { } }
            }

            try
            {
                while (!writeQueue.IsCompleted)
                {
                    if (!writeQueue.TryTake(out var m, 1000))
                    {
                        FlushAll();
                        continue;
                    }

                    Append(m);
                    while (writeQueue.TryTake(out m)) Append(m);
                    FlushAll();

                    if ((DateTime.Now - lastPurge).TotalHours >= 6)
                    {
                        lastPurge = DateTime.Now;
                        foreach (var w in writers.Values) { try { w.Dispose(); } catch { } }
                        writers.Clear();
                        PurgeOld();
                    }
                }
            }
            catch (InvalidOperationException) { }
            finally
            {
                foreach (var w in writers.Values) { try { w.Dispose(); } catch { } }
            }
        }

        // Видаляє файли «ГГГГ-ММ-ДД.log» старші за термін зберігання (інші файли не чіпає)
        public static void PurgeOld()
        {
            int days = AppSettings.Current.SyslogRetentionDays;
            if (days <= 0) return;

            try
            {
                string root = LogDir;
                if (!Directory.Exists(root)) return;

                var limit = DateTime.Now.Date.AddDays(-days);
                foreach (var dir in Directory.GetDirectories(root))
                {
                    foreach (var f in Directory.GetFiles(dir, "????-??-??.log"))
                    {
                        string n = Path.GetFileNameWithoutExtension(f);
                        if (DateTime.TryParseExact(n, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d) && d < limit)
                        {
                            try { File.Delete(f); } catch { }
                        }
                    }

                    try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch { }
                }
            }
            catch { }
        }
    }
}