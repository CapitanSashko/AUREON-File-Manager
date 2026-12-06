using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Explorer
{
    // Стежить за однією папкою. Події пакуються в один сигнал Changed у UI-потоці
    // (не частіше ніж раз на interval), щоб масове копіювання не засипало оновленнями.
    internal sealed class FolderWatcher : IDisposable
    {
        private readonly SynchronizationContext sync;
        private readonly System.Windows.Forms.Timer timer;
        private readonly object gate = new();

        private FileSystemWatcher watcher;
        private int generation;
        private bool disposed;

        public event Action Changed;

        // Створювати слід у UI-потоці (запам'ятовується його SynchronizationContext)
        public FolderWatcher(int intervalMs = 700)
        {
            sync = SynchronizationContext.Current;
            timer = new System.Windows.Forms.Timer { Interval = intervalMs };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                if (!disposed) Changed?.Invoke();
            };
        }

        // Починає стежити за новою папкою (стару відпускає).
        // Створення watcher-а — у фоні: недоступна мережева папка не повинна вішати інтерфейс.
        public void Watch(string path)
        {
            int my;
            lock (gate)
            {
                StopLocked();
                my = ++generation;
            }

            if (disposed || string.IsNullOrEmpty(path)) return;

            Task.Run(() =>
            {
                FileSystemWatcher w = null;
                try
                {
                    w = new FileSystemWatcher(path)
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                                       NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.Attributes,
                        IncludeSubdirectories = false,
                        InternalBufferSize = 64 * 1024
                    };
                    w.Created += (s, e) => Kick();
                    w.Deleted += (s, e) => Kick();
                    w.Changed += (s, e) => Kick();
                    w.Renamed += (s, e) => Kick();
                    w.Error += (s, e) => Kick();   // переповнення буфера — просто оновимось

                    lock (gate)
                    {
                        if (disposed || my != generation) { w.Dispose(); return; }
                        watcher = w;
                        w.EnableRaisingEvents = true;
                    }
                }
                catch
                {
                    // немає доступу / шлях зник — просто не стежимо
                    try { w?.Dispose(); } catch { }
                }
            });
        }

        // Запланувати оновлення (можна викликати з будь-якого потоку)
        public void Kick()
        {
            if (disposed) return;

            void Start()
            {
                if (!disposed && !timer.Enabled) timer.Start();
            }

            if (sync != null) sync.Post(_ => Start(), null);
            else Start();
        }

        private void StopLocked()
        {
            if (watcher == null) return;
            try { watcher.EnableRaisingEvents = false; } catch { }
            try { watcher.Dispose(); } catch { }
            watcher = null;
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                generation++;
                StopLocked();
            }
            timer.Stop();
            timer.Dispose();
        }
    }
}