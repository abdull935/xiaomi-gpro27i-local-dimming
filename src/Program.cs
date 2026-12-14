using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace XiaomiDimming
{
    internal sealed class HotkeyPreset
    {
        public readonly string Id;
        public readonly string Label;
        public readonly uint Modifiers;
        public readonly Keys Key;

        public HotkeyPreset(string id, string label, uint mods, Keys key)
        {
            Id = id;
            Label = label;
            Modifiers = mods;
            Key = key;
        }
    }

    internal sealed class AppSettings
    {
        public string HotkeyId = "CtrlAltL";
        public DimmingState ToggleTarget = DimmingState.High;
        public ThemeMode Theme = ThemeMode.Dark;
        public bool ShowNotifications = false; // Silent by default — never pops up unless explicitly enabled

        private static string ConfigPath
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
            var s = new AppSettings();
            try
            {
                string path = ConfigPath;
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
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                File.WriteAllLines(ConfigPath, new string[] {
                    "hotkey=" + HotkeyId,
                    "target=" + (ToggleTarget == DimmingState.Medium ? "medium" : "high"),
                    "theme=" + (Theme == ThemeMode.Light ? "light" : "dark"),
                    "popups=" + (ShowNotifications ? "true" : "false")
                });
            }
            catch { }
        }
    }

    internal sealed class MessageWindow : NativeWindow, IDisposable
    {
        public const int WM_HOTKEY = 0x0312;
        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_NOREPEAT = 0x4000;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        public static readonly uint WM_REFRESH_TRAY = RegisterWindowMessage("XiaomiGPro27i_RefreshTray_v3");

        public event Action HotkeyPressed;
        public event Action ExternalRefreshRequested;

        public MessageWindow()
        {
            var cp = new CreateParams();
            cp.Caption = "XiaomiGPro27iDimmingMsgWnd_v3";
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                var h = HotkeyPressed;
                if (h != null) h();
                return;
            }
            if ((uint)m.Msg == WM_REFRESH_TRAY)
            {
                var r = ExternalRefreshRequested;
                if (r != null) r();
                return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
                DestroyHandle();
        }
    }

    internal sealed class TrayApplicationContext : ApplicationContext
    {
        private const int HOTKEY_ID = 0x5844;
        private const string RUN_REG_PATH = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RUN_VALUE_NAME = "XiaomiGPro27iDimming";

        private static readonly HotkeyPreset[] Presets = new HotkeyPreset[]
        {
            new HotkeyPreset("CtrlAltL",   "Ctrl + Alt + L",   MessageWindow.MOD_CONTROL | MessageWindow.MOD_ALT,   Keys.L),
            new HotkeyPreset("CtrlShiftL", "Ctrl + Shift + L", MessageWindow.MOD_CONTROL | MessageWindow.MOD_SHIFT, Keys.L),
            new HotkeyPreset("CtrlAltD",   "Ctrl + Alt + D",   MessageWindow.MOD_CONTROL | MessageWindow.MOD_ALT,   Keys.D),
            new HotkeyPreset("AltF12",     "Alt + F12",        MessageWindow.MOD_ALT,                               Keys.F12),
            new HotkeyPreset("CtrlAltF9",  "Ctrl + Alt + F9",  MessageWindow.MOD_CONTROL | MessageWindow.MOD_ALT,   Keys.F9),
            new HotkeyPreset("F9",         "F9",               0,                                                   Keys.F9),
            new HotkeyPreset("None",       "Disabled",         0,                                                   Keys.None),
        };

        private readonly SynchronizationContext uiSync;
        private readonly MessageWindow msgWindow;
        private readonly NotifyIcon trayIcon;
        private readonly ContextMenuStrip menu;
        private readonly Font menuFont;
        private readonly Font boldFont;

        private readonly ToolStripMenuItem statusItem;
        private readonly ToolStripMenuItem toggleItem;
        private readonly ToolStripMenuItem highItem;
        private readonly ToolStripMenuItem medItem;
        private readonly ToolStripMenuItem lowItem;
        private readonly ToolStripMenuItem offItem;
        private readonly ToolStripMenuItem targetHighItem;
        private readonly ToolStripMenuItem targetMedItem;
        private readonly ToolStripMenuItem themeToggleItem;
        private readonly ToolStripMenuItem notifyItem;
        private readonly ToolStripMenuItem startupItem;
        private readonly Dictionary<string, ToolStripMenuItem> hotkeyMenuItems = new Dictionary<string, ToolStripMenuItem>();

        private readonly Icon iconHigh;
        private readonly Icon iconMed;
        private readonly Icon iconOff;
        private readonly Icon iconBusy;
        private readonly Icon iconUnknown;

        private readonly AppSettings settings;
        private DimmingState currentState = DimmingState.Unknown;
        private string currentVendor = "";
        private string currentConnector = "";
        private bool hotkeyConflict = false;
        private int busyFlag = 0;
        private volatile bool isDisposing = false;

        public TrayApplicationContext()
        {
            uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            settings = AppSettings.Load();

            menuFont = new Font("Segoe UI", 9.2f);
            boldFont = new Font("Segoe UI Semibold", 9.2f);

            iconHigh    = IconFactory.CreateStatusIcon(Color.FromArgb(255, 195, 40),  Color.FromArgb(255, 248, 220), true,  false);
            iconMed     = IconFactory.CreateStatusIcon(Color.FromArgb(235, 155, 45),  Color.FromArgb(255, 238, 200), true,  true);
            iconOff     = IconFactory.CreateStatusIcon(Color.FromArgb(148, 158, 174), Color.FromArgb(88, 96, 112),   false, false);
            iconBusy    = IconFactory.CreateStatusIcon(Color.FromArgb(75, 180, 255),  Color.FromArgb(225, 244, 255), true,  false);
            iconUnknown = IconFactory.CreateStatusIcon(Color.FromArgb(220, 95, 95),   Color.FromArgb(140, 60, 60),   false, false);

            menu = new ContextMenuStrip { Font = menuFont };

            statusItem = new ToolStripMenuItem("Xiaomi G Pro 27i: Checking...") { Enabled = false, Font = boldFont };
            toggleItem = new ToolStripMenuItem("Toggle (Off \u2194 High)", null, (s, e) => TriggerToggle()) { Font = boldFont };

            highItem = new ToolStripMenuItem("High",   null, (s, e) => TriggerSetMode(DimmingState.High));
            medItem  = new ToolStripMenuItem("Medium", null, (s, e) => TriggerSetMode(DimmingState.Medium));
            lowItem  = new ToolStripMenuItem("Low",    null, (s, e) => TriggerSetMode(DimmingState.Low));
            offItem  = new ToolStripMenuItem("Off",    null, (s, e) => TriggerSetMode(DimmingState.Off));

            var targetParent = new ToolStripMenuItem("Toggle Target");
            targetHighItem = new ToolStripMenuItem("High (Off \u2194 High)", null, (s, e) => SetToggleTarget(DimmingState.High));
            targetMedItem  = new ToolStripMenuItem("Medium (Off \u2194 Medium)", null, (s, e) => SetToggleTarget(DimmingState.Medium));
            targetParent.DropDownItems.AddRange(new ToolStripItem[] { targetHighItem, targetMedItem });

            var hotkeyParent = new ToolStripMenuItem("Global Hotkey");
            foreach (var p in Presets)
            {
                var preset = p;
                var mi = new ToolStripMenuItem(preset.Label, null, (s, e) => SelectHotkey(preset.Id));
                hotkeyMenuItems[preset.Id] = mi;
                hotkeyParent.DropDownItems.Add(mi);
            }

            themeToggleItem = new ToolStripMenuItem("Light Theme", null, (s, e) => ToggleTheme());

            notifyItem = new ToolStripMenuItem("Show Popups", null, (s, e) =>
            {
                settings.ShowNotifications = !settings.ShowNotifications;
                settings.Save();
                SyncUi();
            });

            startupItem = new ToolStripMenuItem("Start with Windows", null, (s, e) => ToggleStartup());
            var refreshItem = new ToolStripMenuItem("Refresh Status", null, (s, e) => TriggerRefresh());
            var exitItem = new ToolStripMenuItem("Exit", null, (s, e) => ExitThread());

            menu.Items.Add(statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(toggleItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(highItem);
            menu.Items.Add(medItem);
            menu.Items.Add(lowItem);
            menu.Items.Add(offItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(targetParent);
            menu.Items.Add(hotkeyParent);
            menu.Items.Add(themeToggleItem);
            menu.Items.Add(notifyItem);
            menu.Items.Add(startupItem);
            menu.Items.Add(refreshItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);

            trayIcon = new NotifyIcon
            {
                Icon = iconBusy,
                Text = "Xiaomi G Pro 27i — Checking...",
                ContextMenuStrip = menu,
                Visible = true
            };

            trayIcon.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left || e.Button == MouseButtons.Middle)
                    TriggerToggle();
            };

            msgWindow = new MessageWindow();
            msgWindow.HotkeyPressed += TriggerToggle;
            msgWindow.ExternalRefreshRequested += TriggerRefresh;

            ApplyMenuTheme();
            ApplyHotkey(settings.HotkeyId);
            SyncUi();

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

            TriggerRefresh();
        }

        private HotkeyPreset GetPreset(string id)
        {
            foreach (var p in Presets)
                if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
                    return p;
            return Presets[0];
        }

        private void ApplyMenuTheme()
        {
            var palette = ThemePalette.Resolve(settings.Theme);
            var renderer = new ThemedMenuRenderer(palette);
            ApplyRendererRecursive(menu, renderer, palette);
        }

        private static void ApplyRendererRecursive(ToolStrip strip, ThemedMenuRenderer renderer, ThemePalette palette)
        {
            strip.Renderer = renderer;
            strip.BackColor = palette.MenuBg;
            strip.ForeColor = palette.TextPrimary;
            foreach (ToolStripItem item in strip.Items)
            {
                var mi = item as ToolStripMenuItem;
                if (mi != null && mi.HasDropDownItems)
                    ApplyRendererRecursive(mi.DropDown, renderer, palette);
            }
        }

        private void ToggleTheme()
        {
            settings.Theme = (settings.Theme == ThemeMode.Dark) ? ThemeMode.Light : ThemeMode.Dark;
            settings.Save();
            ApplyMenuTheme();
            SyncUi();
        }

        private void SetToggleTarget(DimmingState target)
        {
            settings.ToggleTarget = (target == DimmingState.Medium) ? DimmingState.Medium : DimmingState.High;
            settings.Save();
            SyncUi();
        }

        private void SelectHotkey(string id)
        {
            settings.HotkeyId = id;
            settings.Save();
            ApplyHotkey(id);
            SyncUi();
        }

        private bool ApplyHotkey(string id)
        {
            MessageWindow.UnregisterHotKey(msgWindow.Handle, HOTKEY_ID);
            var preset = GetPreset(id);
            if (preset.Key == Keys.None)
            {
                hotkeyConflict = false;
                return true;
            }

            bool ok = MessageWindow.RegisterHotKey(
                msgWindow.Handle,
                HOTKEY_ID,
                preset.Modifiers | MessageWindow.MOD_NOREPEAT,
                (uint)preset.Key);
            hotkeyConflict = !ok;
            return ok;
        }

        private bool IsStartupEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RUN_REG_PATH, false))
                {
                    if (key == null) return false;
                    var val = key.GetValue(RUN_VALUE_NAME) as string;
                    return !string.IsNullOrEmpty(val);
                }
            }
            catch { return false; }
        }

        private void ToggleStartup()
        {
            try
            {
                bool enable = !IsStartupEnabled();
                using (var key = Registry.CurrentUser.OpenSubKey(RUN_REG_PATH, true))
                {
                    if (key == null) return;
                    if (enable)
                        key.SetValue(RUN_VALUE_NAME, "\"" + Application.ExecutablePath + "\"");
                    else
                        key.DeleteValue(RUN_VALUE_NAME, false);
                }
            }
            catch { }
            SyncUi();
        }

        private void TriggerRefresh() { RunWorkerAsync("status", DimmingState.Unknown); }
        private void TriggerToggle() { RunWorkerAsync("toggle", settings.ToggleTarget); }
        private void TriggerSetMode(DimmingState mode) { RunWorkerAsync("set", mode); }

        private void RunWorkerAsync(string action, DimmingState targetMode)
        {
            if (isDisposing) return;
            if (Interlocked.CompareExchange(ref busyFlag, 1, 0) != 0)
                return;

            SyncUi();

            Task.Run(() =>
            {
                try
                {
                    DimmingSnapshot snap;
                    if (action == "toggle") snap = XiaomiMonitorController.Toggle(targetMode);
                    else if (action == "set") snap = XiaomiMonitorController.SetMode(targetMode);
                    else snap = XiaomiMonitorController.GetStatus();

                    uiSync.Post(_ =>
                    {
                        if (isDisposing) return;
                        currentState = snap.State;
                        currentVendor = snap.GpuVendor;
                        currentConnector = snap.Connector;
                        Interlocked.Exchange(ref busyFlag, 0);
                        SyncUi();

                        if (action != "status" && settings.ShowNotifications)
                        {
                            string lbl = snap.State == DimmingState.Off ? "OFF"
                                       : (snap.State.ToString().ToUpperInvariant() + " (Mini LED ON)");
                            trayIcon.ShowBalloonTip(1400, "Xiaomi G Pro 27i", "Local Dimming: " + lbl, ToolTipIcon.Info);
                        }
                    }, null);
                }
                catch
                {
                    uiSync.Post(_ =>
                    {
                        if (isDisposing) return;
                        currentState = DimmingState.Unknown;
                        Interlocked.Exchange(ref busyFlag, 0);
                        SyncUi();
                    }, null);
                }
            });
        }

        private void SyncUi()
        {
            if (isDisposing) return;

            bool busy = (Interlocked.CompareExchange(ref busyFlag, 0, 0) != 0);
            var preset = GetPreset(settings.HotkeyId);

            if (busy)
                trayIcon.Icon = iconBusy;
            else if (currentState == DimmingState.High)
                trayIcon.Icon = iconHigh;
            else if (currentState == DimmingState.Medium || currentState == DimmingState.Low)
                trayIcon.Icon = iconMed;
            else if (currentState == DimmingState.Off)
                trayIcon.Icon = iconOff;
            else
                trayIcon.Icon = iconUnknown;

            string stateText = currentState == DimmingState.Unknown ? "UNKNOWN" : currentState.ToString().ToUpperInvariant();
            string connText = string.IsNullOrEmpty(currentVendor) ? "" : (" (" + currentConnector + " \u00B7 " + currentVendor + ")");
            string targetLabel = settings.ToggleTarget == DimmingState.Medium ? "Medium" : "High";

            statusItem.Text = "Local Dimming: " + stateText + connText;
            string hkSuffix = preset.Key == Keys.None ? ""
                            : (hotkeyConflict ? ("   [" + preset.Label + " in use]") : ("   " + preset.Label));
            toggleItem.Text = "Toggle (Off \u2194 " + targetLabel + ")" + hkSuffix;

            highItem.Checked = (currentState == DimmingState.High);
            medItem.Checked  = (currentState == DimmingState.Medium);
            lowItem.Checked  = (currentState == DimmingState.Low);
            offItem.Checked  = (currentState == DimmingState.Off);

            targetHighItem.Checked = (settings.ToggleTarget != DimmingState.Medium);
            targetMedItem.Checked  = (settings.ToggleTarget == DimmingState.Medium);

            foreach (var kv in hotkeyMenuItems)
                kv.Value.Checked = string.Equals(kv.Key, preset.Id, StringComparison.OrdinalIgnoreCase);

            themeToggleItem.Text = (settings.Theme == ThemeMode.Dark)
                ? "\u2600 Switch to Light Theme"
                : "\u263E Switch to Dark Theme";

            notifyItem.Checked = settings.ShowNotifications;
            startupItem.Checked = IsStartupEnabled();

            string hkTip = (preset.Key == Keys.None || hotkeyConflict) ? "" : (" [" + preset.Label + "]");
            string tip = "Xiaomi G Pro 27i: " + stateText + hkTip;
            if (tip.Length > 63) tip = tip.Substring(0, 63);
            trayIcon.Text = tip;
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume && !isDisposing)
            {
                Task.Run(() =>
                {
                    Thread.Sleep(2500);
                    if (!isDisposing) uiSync.Post(_ => TriggerRefresh(), null);
                });
            }
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (!isDisposing)
            {
                Task.Run(() =>
                {
                    Thread.Sleep(1500);
                    if (!isDisposing) uiSync.Post(_ => TriggerRefresh(), null);
                });
            }
        }

        protected override void ExitThreadCore()
        {
            isDisposing = true;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            MessageWindow.UnregisterHotKey(msgWindow.Handle, HOTKEY_ID);
            msgWindow.Dispose();
            trayIcon.Visible = false;
            trayIcon.Dispose();
            menu.Dispose();
            menuFont.Dispose();
            boldFont.Dispose();
            iconHigh.Dispose();
            iconMed.Dispose();
            iconOff.Dispose();
            iconBusy.Dispose();
            iconUnknown.Dispose();
            base.ExitThreadCore();
        }
    }

    internal static class Program
    {
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);
        private const int ATTACH_PARENT_PROCESS = -1;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);

        private static void EnableHighDpi()
        {
            try
            {
                if (!SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                    SetProcessDPIAware();
            }
            catch
            {
                try { SetProcessDPIAware(); } catch { }
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null && args.Length > 0)
            {
                string cmd = args[0].Trim().ToLowerInvariant();
                if (cmd != "--tray" && cmd != "-tray" && cmd != "/tray" && cmd != "--minimized")
                {
                    AttachConsole(ATTACH_PARENT_PROCESS);
                    try
                    {
                        var settings = AppSettings.Load();
                        DimmingSnapshot snap;
                        if (cmd == "toggle") snap = XiaomiMonitorController.Toggle(settings.ToggleTarget);
                        else if (cmd == "high" || cmd == "on") snap = XiaomiMonitorController.SetMode(DimmingState.High);
                        else if (cmd == "medium" || cmd == "med") snap = XiaomiMonitorController.SetMode(DimmingState.Medium);
                        else if (cmd == "low") snap = XiaomiMonitorController.SetMode(DimmingState.Low);
                        else if (cmd == "off") snap = XiaomiMonitorController.SetMode(DimmingState.Off);
                        else if (cmd == "status") snap = XiaomiMonitorController.GetStatus();
                        else
                        {
                            Console.WriteLine("Xiaomi G Pro 27i Local Dimming Tray Controller (AMD + NVIDIA)");
                            Console.WriteLine("Usage: XiaomiDimming.exe [toggle|high|medium|low|off|status]");
                            return 2;
                        }

                        Console.WriteLine(string.Format("Xiaomi G Pro 27i ({0} / {1}): Local Dimming = {2} [{3}]",
                            snap.Connector, snap.GpuVendor, snap.State.ToString().ToUpperInvariant(), snap.FormatRegisters()));

                        if (cmd != "status")
                            MessageWindow.PostMessage(HWND_BROADCAST, MessageWindow.WM_REFRESH_TRAY, IntPtr.Zero, IntPtr.Zero);

                        return 0;
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine("Error: " + ex.Message);
                        return 1;
                    }
                }
            }

            EnableHighDpi();

            bool createdNew;
            using (var singleInstance = new Mutex(true, @"Local\XiaomiGPro27iDimmingTrayApp_v3", out createdNew))
            {
                if (!createdNew)
                {
                    MessageWindow.PostMessage(HWND_BROADCAST, MessageWindow.WM_REFRESH_TRAY, IntPtr.Zero, IntPtr.Zero);
                    return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApplicationContext());
                return 0;
            }
        }
    }
}
