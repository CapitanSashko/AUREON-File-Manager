using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Explorer
{
    internal sealed class PanelSession
    {
        public List<string> Tabs { get; set; } = new();
        public int SelectedTab { get; set; }
        public int SortColumn { get; set; }
        public bool SortAscending { get; set; } = true;
    }

    internal sealed class SessionData
    {
        public int Version { get; set; } = 1;

        // Вікно
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool Maximized { get; set; }

        // Розкладка
        public double SplitRatio { get; set; } = 0.5;
        public int PreviewWidth { get; set; } = 340;
        public int TreeWidth { get; set; } = 260;
        public bool PreviewVisible { get; set; } = true;
        public bool TreeVisible { get; set; }

        // Налаштування
        public bool ShowHidden { get; set; }
        public string ActivePanel { get; set; } = "left";

        public PanelSession Left { get; set; } = new();
        public PanelSession Right { get; set; } = new();
        public List<string> Recent { get; set; } = new();

        public string Theme { get; set; } = "Aureon Manager";
        public string Accent { get; set; } = "";   // "#RRGGBB" або порожньо — акцент самої теми
    }

    internal static class SessionStore
    {
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TwopanePlus", "session.json");

        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

        public static SessionData Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                return JsonSerializer.Deserialize<SessionData>(File.ReadAllText(FilePath));
            }
            catch { return null; }   // пошкоджений файл — стартуємо «з нуля»
        }

        public static void Save(SessionData data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));

            // Пишемо через тимчасовий файл, щоб збій не залишив половину JSON
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data, Options));
            File.Move(tmp, FilePath, true);
        }
    }
}