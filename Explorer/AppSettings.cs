﻿using System;
using System.IO;
using System.Text.Json;

namespace Explorer
{
    // Налаштування програми (зберігаються в settings.json)
    internal sealed class AppSettingsData
    {
        // Syslog
        public bool SyslogAutoStart { get; set; }
        public int SyslogPort { get; set; } = 514;
        public bool SyslogLocalOnly { get; set; }
        public string SyslogDir { get; set; } = "";
        public int SyslogRetentionDays { get; set; } = 30;
        public int Version { get; set; } = 1;

        // Загальні
        public string EditorKind { get; set; } = "internal";      // internal | notepad | custom
        public string CustomEditor { get; set; } = "";
        public string CustomEditorArgs { get; set; } = "\"{file}\"";
        public bool RestoreSession { get; set; } = true;
        public bool ConfirmRecycleDelete { get; set; } = true;
        public int RecentCount { get; set; } = 30;
        public bool CleanTempOnExit { get; set; } = true;
        public bool EditorHighlight { get; set; } = true;          // підсвічування синтаксису та дужок

        // Вигляд
        public double ListFontSize { get; set; } = 9.5;
        public bool ShowToolbar { get; set; } = true;
        public bool ShowFunctionBar { get; set; } = true;

        // Редактор
        public string EditorFont { get; set; } = "Consolas";
        public double EditorFontSize { get; set; } = 10.5;
        public bool EditorWordWrap { get; set; }
        public bool EditorShowWhitespace { get; set; }             // показувати пробіли й табуляції
        public bool EditorAutoClose { get; set; } = true;          // автозакриття дужок і лапок
        public bool EditorBackupRemote { get; set; } = true;

        // Термінал
        public double TerminalFontSize { get; set; } = 11;
        public int TerminalScrollback { get; set; } = 5000;
        public bool TerminalConfirmMultiPaste { get; set; } = true;

        // Передачі та сервери
        public int ParallelTransfers { get; set; } = 1;
        public int AutoRemoveSeconds { get; set; } = 6;           // 0 — не прибирати
        public int ResumeThresholdMB { get; set; } = 8;
        public int RemoteOpenLimitMB { get; set; } = 50;

        // Зміни гарячих клавіш: id команди → «Ctrl+K;F5» (порожній рядок — клавіш немає)
        public Dictionary<string, string> HotkeyOverrides { get; set; } = new();

        public AppSettingsData Clone()
        {
            var c = (AppSettingsData)MemberwiseClone();
            c.HotkeyOverrides = new Dictionary<string, string>(HotkeyOverrides ?? new());
            return c;
        }

        private static string Trunc(string s, int max) =>
            string.IsNullOrEmpty(s) ? "" : (s.Length > max ? s.Substring(0, max) : s);

        private static double D(double v, double min, double max, double def) =>
            double.IsNaN(v) || double.IsInfinity(v) ? def : Math.Clamp(v, min, max);

        // Приводить значення до допустимих меж (файл налаштувань може бути відредагований вручну)
        public void Clamp()
        {

            EditorKind = EditorKind is "internal" or "notepad" or "custom" ? EditorKind : "internal";
            CustomEditor = Trunc(CustomEditor, 260);
            CustomEditorArgs = string.IsNullOrWhiteSpace(CustomEditorArgs) ? "\"{file}\"" : Trunc(CustomEditorArgs, 260);
            RecentCount = Math.Clamp(RecentCount, 5, 200);

            ListFontSize = D(ListFontSize, 8, 16, 9.5);
            EditorFont = string.IsNullOrWhiteSpace(EditorFont) ? "Consolas" : Trunc(EditorFont, 64);
            EditorFontSize = D(EditorFontSize, 8, 28, 10.5);
            TerminalFontSize = D(TerminalFontSize, 7, 28, 11);
            TerminalScrollback = Math.Clamp(TerminalScrollback, 500, 50000);

            ParallelTransfers = Math.Clamp(ParallelTransfers, 1, 3);
            AutoRemoveSeconds = Math.Clamp(AutoRemoveSeconds, 0, 3600);
            ResumeThresholdMB = Math.Clamp(ResumeThresholdMB, 1, 4096);
            RemoteOpenLimitMB = Math.Clamp(RemoteOpenLimitMB, 1, 500);
            SyslogPort = Math.Clamp(SyslogPort, 1, 65535);
            SyslogRetentionDays = Math.Clamp(SyslogRetentionDays, 0, 3650);
            SyslogDir = Trunc(SyslogDir, 260);
            HotkeyOverrides = Hotkeys.Sanitize(HotkeyOverrides);
        }
    }

    internal static class AppSettings
    {
        private static readonly string LegacyFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TwopanePlus", "settings.json");
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AureonFM", "settings.json");

        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

        public static AppSettingsData Current { get; private set; }

        // Налаштування змінились (застосовуються до відкритих вікон)
        public static event Action Changed;

        static AppSettings() => Current = Read();

        private static AppSettingsData Read()
        {
            try
            {
                string src = File.Exists(FilePath) ? FilePath : (File.Exists(LegacyFilePath) ? LegacyFilePath : null);
                if (src != null)
                {
                    var d = JsonSerializer.Deserialize<AppSettingsData>(File.ReadAllText(src));
                    if (d != null)
                    {
                        d.Clamp();
                        return d;
                    }
                }
            }
            catch { /* пошкоджений файл — стартуємо зі стандартними */ }

            return new AppSettingsData();
        }

        public static void Replace(AppSettingsData data, bool save = true)
        {
            data.Clamp();
            Current = data;
            if (save) Save();
            Changed?.Invoke();
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Current, Options));
                File.Move(tmp, FilePath, true);
            }
            catch { }
        }
    }
}