using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Explorer
{
    internal sealed class BundleBookmark
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
    }

    // Підключення без секретів: паролі, passphrase та відбитки ключів не переносяться
    internal sealed class BundleConnection
    {
        public string Profile { get; set; } = "";
        public string Name { get; set; } = "";
        public string Host { get; set; } = "";
        public int Port { get; set; } = 22;
        public string User { get; set; } = "";
        public string Auth { get; set; } = "password";
        public string KeyPath { get; set; } = "";
        public string StartPath { get; set; } = "";
        public string Jump { get; set; } = "";
    }

    internal sealed class SettingsBundle
    {
        public string Format { get; set; } = "AureonFM-settings";
        public int Version { get; set; } = 1;
        public string Exported { get; set; } = "";
        public AppSettingsData Settings { get; set; } = new();
        public string Theme { get; set; } = "Aureon";
        public string Accent { get; set; } = "";
        public List<BundleBookmark> Bookmarks { get; set; } = new();
        public List<BundleConnection> Connections { get; set; } = new();
    }

    internal static class BundleIO
    {
        public const long MaxBytes = 2L * 1024 * 1024;
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

        private static string Trunc(string s, int max) =>
            string.IsNullOrEmpty(s) ? "" : (s.Length > max ? s.Substring(0, max) : s);

        public static void Write(string path, SettingsBundle bundle)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(bundle, Options));
            File.Move(tmp, path, true);
        }

        // Читає й перевіряє файл налаштувань: він може бути чужим або пошкодженим
        public static SettingsBundle Read(string path)
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) throw new FileNotFoundException("Файл не знайдено.", path);
            if (fi.Length > MaxBytes) throw new IOException("Файл завеликий для файлу налаштувань.");

            SettingsBundle b;
            try { b = JsonSerializer.Deserialize<SettingsBundle>(File.ReadAllText(path)); }
            catch (JsonException) { throw new IOException("Файл не є коректним JSON."); }

            if (b == null || b.Format != "AureonFM-settings")
                throw new IOException("Це не файл налаштувань AUREON FM.");
            if (b.Version > 1)
                throw new IOException("Файл створено новішою версією програми. Оновіть програму та спробуйте знову.");

            b.Settings ??= new AppSettingsData();
            b.Settings.Clamp();
            b.Theme = Trunc(b.Theme, 16);
            b.Accent = Trunc(b.Accent, 9);

            b.Bookmarks = (b.Bookmarks ?? new())
                .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Path) && x.Path.Length <= 520)
                .Select(x => new BundleBookmark { Name = Trunc(x.Name, 120), Path = x.Path })
                .Take(500).ToList();

            var forbidden = new[] { '/', '\\', '|', ':' };
            b.Connections = (b.Connections ?? new())
                .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Name) && !string.IsNullOrWhiteSpace(c.Host) &&
                            !string.IsNullOrWhiteSpace(c.User) && c.Name.IndexOfAny(forbidden) < 0)
                .Select(c => new BundleConnection
                {
                    Name = Trunc(c.Name.Trim(), 64),
                    Host = Trunc(c.Host.Trim(), 255),
                    Port = Math.Clamp(c.Port, 1, 65535),
                    User = Trunc(c.User.Trim(), 64),
                    Auth = c.Auth == "key" ? "key" : "password",
                    KeyPath = Trunc(c.KeyPath, 260),
                    StartPath = Trunc(c.StartPath, 260),
                    Jump = Trunc(c.Jump, 64),
                    Profile = Trunc(c.Profile, 32)
                })
                .Take(200).ToList();

            return b;
        }
    }
}