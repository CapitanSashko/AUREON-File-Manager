using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace Explorer
{
    public class PanelState
    {
        public ListView ListView;
        public TextBox PathBox;
        public TextBox FilterBox;
        public Panel Host;
        public Stack<string> Back = new();
        public Stack<string> Forward = new();
        public string CurrentPath = "";
        public bool IsActive;

        // Вкладки
        public TabControl Tabs;
        public List<string> TabPaths = new();
        public int CurrentTabIndex = -1;

        // Вміст і сортування
        public List<FileEntry> Entries = new();
        public int SortColumn = 0;
        public bool SortAscending = true;
        public int DirCount;
        public int FileCount;

        // Групування по даті
        public bool GroupByDate = false;
        public HashSet<string> CollapsedGroups = new();

        // Асинхронне завантаження
        public CancellationTokenSource LoadCts;
        public int LoadVersion;     // номер останнього запиту: застарілі результати відкидаються
        public bool Loading;

        // Автооновлення
        internal FolderWatcher Watcher;
        public string WatchedPath = "";

        // Елементи оболонки (панель дисків, хлібні крихти поточної вкладки)
        internal DriveBar Drives;
        internal BreadcrumbBar Bar;

        public static Color MarkedColor => AppTheme.Current.Marked;
    }
}
