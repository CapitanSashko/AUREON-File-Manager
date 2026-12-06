using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Explorer
{
    public sealed class FileEntry
    {
        public string Name { get; init; } = "";
        public string FullPath { get; init; } = "";
        public bool IsDirectory { get; init; }
        public bool IsParent { get; init; }      // рядок ".."
        public bool IsLink { get; init; }
        public long Size { get; init; }
        public DateTime Modified { get; init; }

        // Віртуальні заголовки груп по даті
        public bool IsGroupHeader { get; init; }
        public string GroupKey { get; init; } = "";
        public int GroupCount { get; init; }
        public bool IsCollapsed { get; init; }

        public string Perms { get; init; } = "";    // «drwxr-xr-x» (для SFTP)
        public string Owner { get; init; } = "";    // «користувач:група» (для SFTP)
        public int Mode { get; init; } = -1;        // числові права (0..511), -1 — невідомо

        public string Extension =>
            IsDirectory ? "" : Path.GetExtension(Name).TrimStart('.').ToLowerInvariant();
    }

    internal static class DateGrouping
    {
        public static (string Key, string Title, int Order) GetBucket(DateTime dt)
        {
            if (dt == DateTime.MinValue)
                return ("unknown", "Невідома дата", 99);

            var now = DateTime.Now;
            var today = now.Date;
            var d = dt.Date;

            if (d >= today)
                return ("today", "Сьогодні", 0);
            if (d == today.AddDays(-1))
                return ("yesterday", "Вчора", 1);

            int diffToMon = ((int)today.DayOfWeek + 6) % 7;
            var startOfWeek = today.AddDays(-diffToMon);
            if (d >= startOfWeek)
                return ("this_week", "Раніше цього тижня", 2);

            if (d >= startOfWeek.AddDays(-7))
                return ("last_week", "Минулого тижня", 3);

            var startOfMonth = new DateTime(today.Year, today.Month, 1);
            if (d >= startOfMonth)
                return ("this_month", "Раніше цього місяця", 4);

            var startOfYear = new DateTime(today.Year, 1, 1);
            if (d >= startOfYear)
                return ("this_year", "Раніше цього року", 5);

            return ("older", "Давно", 6);
        }

        public static (string Text, double Freshness) FormatRelative(DateTime dt)
        {
            if (dt == DateTime.MinValue) return ("", 0);

            var now = DateTime.Now;
            var span = now - dt;

            if (span.TotalMinutes < 1 && span.TotalSeconds >= -60)
                return ("Щойно", 1.0);
            if (span.TotalHours < 1 && span.TotalMinutes >= 1)
                return ($"{(int)span.TotalMinutes} хв тому", 0.95);
            if (dt.Date == now.Date)
                return ($"{(int)span.TotalHours} год тому ({dt:HH:mm})", 0.80);
            if (dt.Date == now.Date.AddDays(-1))
                return ($"Вчора, {dt:HH:mm}", 0.50);
            if (span.TotalDays < 7 && span.TotalDays > 0)
                return ($"{(int)span.TotalDays} дн. тому", 0.30);

            return (dt.ToString("dd.MM.yyyy HH:mm"), 0.0);
        }
    }

    // Системні значки (кеш в ImageList; для .exe/.ico/.lnk читаємо реальний значок із файлу)
    internal static class FileIcons
    {
        private const uint SHGFI_ICON = 0x100;
        private const uint SHGFI_SMALLICON = 0x1;
        private const uint SHGFI_USEFILEATTRIBUTES = 0x10;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;

        private const uint SHGFI_LARGEICON = 0x0;
        private const uint SHGFI_TYPENAME = 0x400;
        private static readonly Dictionary<string, Bitmap> largeCache = new();

        private static readonly HashSet<string> PerFileIconExts = new(StringComparer.OrdinalIgnoreCase)
        {
            "exe", "ico", "lnk", "scr", "cur", "msc"
        };

        public static bool HasPerFileIcon(FileEntry e)
        {
            if (e == null || e.IsDirectory || e.IsParent || e.IsGroupHeader) return false;
            return HasPerFileIcon(e.FullPath, e.Extension);
        }

        public static bool HasPerFileIcon(string fullPath, string ext = null)
        {
            if (string.IsNullOrEmpty(fullPath) || Vfs.IsVirtual(fullPath)) return false;

            ext ??= Path.GetExtension(fullPath).TrimStart('.');
            if (ext.Length == 0 || !PerFileIconExts.Contains(ext)) return false;

            return IsFastLocalPath(fullPath);
        }

        // Не читаємо значки всередині .exe по мережі, щоб не гальмувати відкриття мережевих папок
        private static bool IsFastLocalPath(string path)
        {
            if (path.StartsWith(@"\", StringComparison.Ordinal)) return false;
            try
            {
                string root = Path.GetPathRoot(path);
                if (string.IsNullOrEmpty(root)) return false;
                return new DriveInfo(root).DriveType != DriveType.Network;
            }
            catch
            {
                return false;
            }
        }

        // Великий значок (≈32 px) за розширенням або реальним шляхом файлу
        public static Bitmap GetLarge(string keyOrPath, bool dir)
        {
            bool isRealPath = !dir && !keyOrPath.StartsWith('.') && keyOrPath != "<dir>" && keyOrPath != "<file>";
            string cacheKey = isRealPath ? "path:" + keyOrPath.ToLowerInvariant() : keyOrPath;

            if (largeCache.TryGetValue(cacheKey, out var cached)) return cached;

            var info = new SHFILEINFO();
            if (isRealPath)
            {
                SHGetFileInfo(keyOrPath, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
                    SHGFI_ICON | SHGFI_LARGEICON);
            }
            else
            {
                string name = dir ? "folder" : keyOrPath.StartsWith('.') ? "file" + keyOrPath : "file";
                uint attr = dir ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;

                SHGetFileInfo(name, attr, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
                    SHGFI_ICON | SHGFI_LARGEICON | SHGFI_USEFILEATTRIBUTES);
            }

            Bitmap bmp = null;
            if (info.hIcon != IntPtr.Zero)
            {
                try
                {
                    using var icon = Icon.FromHandle(info.hIcon);
                    bmp = icon.ToBitmap();
                }
                finally { DestroyIcon(info.hIcon); }
            }

            largeCache[cacheKey] = bmp;
            return bmp;
        }

        // Локалізована назва типу: «Текстовий документ», «Папка з файлами»…
        public static string GetTypeName(string key, bool dir)
        {
            var info = new SHFILEINFO();
            string name = dir ? "folder" : key.StartsWith('.') ? "file" + key : "file";
            uint attr = dir ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;

            SHGetFileInfo(name, attr, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
                SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES);

            return info.szTypeName ?? "";
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes,
            ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public static ImageList Images { get; } = new ImageList
        {
            ColorDepth = ColorDepth.Depth32Bit,
            ImageSize = SystemInformation.SmallIconSize
        };

        public static string GetKey(FileEntry e)
        {
            if (e == null || e.IsGroupHeader) return "";
            if (HasPerFileIcon(e))
                return GetPathKey(e.FullPath);

            string key = e.IsDirectory ? "<dir>" : (e.Extension.Length > 0 ? "." + e.Extension : "<file>");
            if (!Images.Images.ContainsKey(key))
                Load(key, e.IsDirectory);
            return key;
        }

        private static void Load(string key, bool dir)
        {
            var info = new SHFILEINFO();
            string name = dir ? "folder" : key.StartsWith('.') ? "file" + key : "file";
            uint attr = dir ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;

            SHGetFileInfo(name, attr, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
                SHGFI_ICON | SHGFI_SMALLICON | SHGFI_USEFILEATTRIBUTES);

            if (info.hIcon == IntPtr.Zero)
            {
                Images.Images.Add(key, new Bitmap(Images.ImageSize.Width, Images.ImageSize.Height));
                return;
            }

            try
            {
                using var icon = Icon.FromHandle(info.hIcon);
                Images.Images.Add(key, icon);
            }
            finally { DestroyIcon(info.hIcon); }
        }

        // Значок реального елемента файлової системи (спеціальна папка, диск, .exe, .ico, .lnk)
        public static string GetPathKey(string path)
        {
            string key = "path:" + path.ToLowerInvariant();
            if (Images.Images.ContainsKey(key)) return key;

            var info = new SHFILEINFO();
            SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_SMALLICON);

            if (info.hIcon == IntPtr.Zero)
            {
                Images.Images.Add(key, new Bitmap(Images.ImageSize.Width, Images.ImageSize.Height));
                return key;
            }

            try
            {
                using var icon = Icon.FromHandle(info.hIcon);
                Images.Images.Add(key, icon);
            }
            finally { DestroyIcon(info.hIcon); }

            return key;
        }
    }
}
