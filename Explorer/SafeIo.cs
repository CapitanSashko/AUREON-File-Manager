using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Explorer
{
    internal sealed record DriveSnapshot(string Name, string Label, DriveType Type, long Total, long Free);

    // Операції з диском, які можуть надовго блокуватися (мережеві шляхи, відключені диски)
    internal static class SafeIo
    {
        public static bool IsNetwork(string path) => path != null && path.StartsWith(@"\\");

        // Для швидких перевірок у UI: мережеві шляхи вважаємо існуючими (справжня перевірка — при переході)
        public static bool QuickExists(string path) => IsNetwork(path) || Directory.Exists(path);

        public static async Task<bool> DirectoryExistsAsync(string path, int timeoutMs = 3000)
        {
            var t = Task.Run(() => Directory.Exists(path));
            var done = await Task.WhenAny(t, Task.Delay(timeoutMs));
            return done == t && t.Result;
        }

        // Знімок дисків у фоні; недоступні (відключені мережеві, порожні пристрої) пропускаються
        public static async Task<List<DriveSnapshot>> GetDrivesAsync(int timeoutMs = 4000)
        {
            var t = Task.Run(() =>
            {
                var list = new List<DriveSnapshot>();
                foreach (var d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!d.IsReady) { list.Add(new DriveSnapshot(d.Name, "", d.DriveType, 0, 0)); continue; }
                        list.Add(new DriveSnapshot(d.Name, d.VolumeLabel, d.DriveType, d.TotalSize, d.AvailableFreeSpace));
                    }
                    catch { list.Add(new DriveSnapshot(d.Name, "", d.DriveType, 0, 0)); }
                }
                return list;
            });

            var done = await Task.WhenAny(t, Task.Delay(timeoutMs));
            return done == t ? t.Result : new List<DriveSnapshot>();
        }
    }
}