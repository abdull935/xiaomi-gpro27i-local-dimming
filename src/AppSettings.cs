using System;
using System.IO;

namespace XiaomiDimming
{
    public enum ThemeMode
    {
        Dark,
        Light
    }

    public enum LeftClickAction
    {
        Toggle,
        Menu
    }

    public sealed class AppSettings
    {
        public const string DefaultHotkeyId = "CtrlAltF11";

        public string HotkeyId = DefaultHotkeyId;
        public DimmingState ToggleTarget = DimmingState.High;
        public ThemeMode Theme = ThemeMode.Dark;
        public bool ShowNotifications = false;       // Silent by default
        public bool AllowUnknownFirmware = false;    // Escape hatch: skips VCP fingerprint only
        public bool EnforceMode = false;             // Opt-in: re-apply desired mode once after wake/display change
        public DimmingState DesiredMode = DimmingState.Unknown;
        public LeftClickAction LeftClick = LeftClickAction.Toggle;

        public static string ConfigPath
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "XiaomiDimming");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "config.txt");
            }
        }

        public static AppSettings Load()
        {
            return LoadFrom(ConfigPath);
        }

        public static AppSettings LoadFrom(string path)
        {
            var s = new AppSettings();
            try
            {
                if (File.Exists(path))
                {
                    foreach (string rawLine in File.ReadAllLines(path))
                    {
                        string line = rawLine.Trim();
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                        string v = line.Substring(eq + 1).Trim();
                        string vl = v.ToLowerInvariant();

                        if (k == "hotkey") s.HotkeyId = v;
                        else if (k == "target")
                            s.ToggleTarget = (vl == "medium" || vl == "med") ? DimmingState.Medium : DimmingState.High;
                        else if (k == "theme")
                            s.Theme = (vl == "light") ? ThemeMode.Light : ThemeMode.Dark;
                        else if (k == "popups")
                            s.ShowNotifications = (vl == "true" || vl == "1");
                        else if (k == "allow_unknown_firmware")
                            s.AllowUnknownFirmware = (vl == "true" || vl == "1");
                        else if (k == "enforce")
                            s.EnforceMode = (vl == "true" || vl == "1");
                        else if (k == "desired_mode")
                            s.DesiredMode = ParseMode(vl);
                        else if (k == "left_click")
                            s.LeftClick = (vl == "menu") ? LeftClickAction.Menu : LeftClickAction.Toggle;
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            SaveTo(ConfigPath);
        }

        public void SaveTo(string path)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                File.WriteAllLines(path, new string[] {
                    "hotkey=" + HotkeyId,
                    "target=" + (ToggleTarget == DimmingState.Medium ? "medium" : "high"),
                    "theme=" + (Theme == ThemeMode.Light ? "light" : "dark"),
                    "popups=" + (ShowNotifications ? "true" : "false"),
                    "allow_unknown_firmware=" + (AllowUnknownFirmware ? "true" : "false"),
                    "enforce=" + (EnforceMode ? "true" : "false"),
                    "desired_mode=" + DesiredMode.ToString().ToLowerInvariant(),
                    "left_click=" + (LeftClick == LeftClickAction.Menu ? "menu" : "toggle")
                });
            }
            catch { }
        }

        private static DimmingState ParseMode(string vl)
        {
            if (vl == "high") return DimmingState.High;
            if (vl == "medium" || vl == "med") return DimmingState.Medium;
            if (vl == "low") return DimmingState.Low;
            if (vl == "off") return DimmingState.Off;
            return DimmingState.Unknown;
        }
    }
}
