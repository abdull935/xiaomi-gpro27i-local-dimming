using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace XiaomiDimming
{
    internal enum WorkerAction
    {
        Status,
        Toggle,
        SetMode
    }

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

    internal sealed class MessageWindow : NativeWindow, IDisposable
    {
        public const int WM_HOTKEY = 0x0312;
        public const int WM_POWERBROADCAST = 0x0218;
        public const int PBT_POWERSETTINGCHANGE = 0x8013;
        public const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_NOREPEAT = 0x4000;

        // GUID_CONSOLE_DISPLAY_STATE: 0 = Off (standby), 1 = On, 2 = Dimmed
        private static readonly Guid GUID_CONSOLE_DISPLAY_STATE =
            new Guid(0x6fe69556, 0x704a, 0x47a0, 0x8f, 0x24, 0xc2, 0x8d, 0x93, 0x6f, 0xda, 0x47);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterPowerSettingNotification(IntPtr handle);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private const uint MSGFLT_ALLOW = 1u;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint msg, uint action, IntPtr changeInfo);

        public static readonly uint WM_REFRESH_TRAY = RegisterWindowMessage("XiaomiGPro27i_RefreshTray_v3");

        public event Action HotkeyPressed;
        public event Action ExternalRefreshRequested;
        public event Action DisplayPoweredOn;

        private IntPtr powerNotifyHandle = IntPtr.Zero;
        private int lastDisplayPowerState = -1;

        public MessageWindow()
        {
            var cp = new CreateParams();
            cp.Caption = "XiaomiGPro27iDimmingMsgWnd_v3";
            CreateHandle(cp);

            // Allow non-elevated CLI instances to notify an elevated (Intel) tray window across UIPI.
            try { ChangeWindowMessageFilterEx(Handle, WM_REFRESH_TRAY, MSGFLT_ALLOW, IntPtr.Zero); }
            catch { }

            try
            {
                Guid g = GUID_CONSOLE_DISPLAY_STATE;
                powerNotifyHandle = RegisterPowerSettingNotification(Handle, ref g, DEVICE_NOTIFY_WINDOW_HANDLE);
            }
            catch { }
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
            if (m.Msg == WM_POWERBROADCAST &&
                m.WParam.ToInt64() == PBT_POWERSETTINGCHANGE &&
                m.LParam != IntPtr.Zero)
            {
                try
                {
                    byte[] guidBytes = new byte[16];
                    Marshal.Copy(m.LParam, guidBytes, 0, 16);
                    if (new Guid(guidBytes) == GUID_CONSOLE_DISPLAY_STATE)
                    {
                        int dataLen = Marshal.ReadInt32(m.LParam, 16);
                        if (dataLen >= 4)
                        {
                            int state = Marshal.ReadInt32(m.LParam, 20);
                            int prev = lastDisplayPowerState;
                            lastDisplayPowerState = state;
                            if (prev == 0 && state == 1)
                            {
                                var d = DisplayPoweredOn;
                                if (d != null) d();
                            }
                        }
                    }
                }
                catch { }
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (powerNotifyHandle != IntPtr.Zero)
            {
                try { UnregisterPowerSettingNotification(powerNotifyHandle); } catch { }
                powerNotifyHandle = IntPtr.Zero;
            }
            if (Handle != IntPtr.Zero)
                DestroyHandle();
        }
    }

    internal sealed class TrayApplicationContext : ApplicationContext
    {
        private const int HOTKEY_ID = 0x5844;
        private const int SAFE_EXIT_WAIT_MS = 7000;
        private const int LEFT_CLICK_DEBOUNCE_MS = 400;
        private const double MENU_REFRESH_STALE_SEC = 5.0;
        private const string RUN_REG_PATH = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RUN_VALUE_NAME = "XiaomiGPro27iDimming";

        private static readonly HotkeyPreset[] Presets = new HotkeyPreset[]
        {
            new HotkeyPreset("CtrlAltF11", "Ctrl + Alt + F11",                            MessageWindow.MOD_CONTROL | MessageWindow.MOD_ALT,   Keys.F11),
            new HotkeyPreset("CtrlAltF9",  "Ctrl + Alt + F9",                             MessageWindow.MOD_CONTROL | MessageWindow.MOD_ALT,   Keys.F9),
            new HotkeyPreset("AltF12",     "Alt + F12",                                   MessageWindow.MOD_ALT,                               Keys.F12),
            new HotkeyPreset("CtrlShiftL", "Ctrl + Shift + L",                            MessageWindow.MOD_CONTROL | MessageWindow.MOD_SHIFT, Keys.L),
            new HotkeyPreset("CtrlAltL",   "Ctrl + Alt + L (may conflict with AltGr)",    MessageWindow.MOD_CONTROL | MessageWindow.MOD_ALT,   Keys.L),
            new HotkeyPreset("CtrlAltD",   "Ctrl + Alt + D (may conflict with AltGr)",    MessageWindow.MOD_CONTROL | MessageWindow.MOD_ALT,   Keys.D),
            new HotkeyPreset("None",       "Disabled",                                    0,                                                   Keys.None),
        };

        private readonly SynchronizationContext uiSync;
        private readonly MessageWindow msgWindow;
        private readonly NotifyIcon trayIcon;
        private readonly ContextMenuStrip menu;
        private Font menuFont;
        private float currentMenuFontPx = -1.0f;
        private float currentMenuUiScale = 1.0f;

        private readonly ToolStripMenuItem statusItem;
        private readonly ToolStripMenuItem toggleItem;
        private readonly ToolStripMenuItem highItem;
        private readonly ToolStripMenuItem medItem;
        private readonly ToolStripMenuItem lowItem;
        private readonly ToolStripMenuItem offItem;
        private readonly ToolStripMenuItem targetParent;
        private readonly ToolStripMenuItem hotkeyParent;
        private readonly ToolStripMenuItem leftClickParent;
        private readonly ToolStripMenuItem targetHighItem;
        private readonly ToolStripMenuItem targetMedItem;
        private readonly ToolStripMenuItem targetLowItem;
        private readonly ToolStripMenuItem leftClickToggleItem;
        private readonly ToolStripMenuItem leftClickMenuItem;
        private readonly ToolStripMenuItem enforceItem;
        private readonly ToolStripMenuItem themeToggleItem;
        private readonly ToolStripMenuItem notifyItem;
        private readonly ToolStripMenuItem startupItem;
        private readonly ToolStripMenuItem refreshItem;
        private readonly ToolStripMenuItem copyDiagItem;
        private readonly ToolStripMenuItem checkUpdatesItem;
        private readonly ToolStripMenuItem customHotkeyItem;
        private readonly ToolStripMenuItem restartAdminItem;
        private readonly ToolStripMenuItem exitItem;
        private readonly Dictionary<string, ToolStripMenuItem> hotkeyMenuItems = new Dictionary<string, ToolStripMenuItem>();

        private readonly Icon iconHigh;
        private readonly Icon iconMed;
        private readonly Icon iconOff;
        private readonly Icon iconBusy;
        private readonly Icon iconUnknown;

        private readonly AppSettings settings;
        private readonly object workerIdleLock = new object();
        private readonly ManualResetEventSlim workerIdleEvent = new ManualResetEventSlim(true);
        private bool workerIdleDisposed = false;
        private readonly Stopwatch leftClickDebounceSw = Stopwatch.StartNew();
        private long lastLeftClickMs = -10000;

        // Single-slot latest-wins pending queue when busy (fixes L2)
        private readonly object pendingLock = new object();
        private bool hasPending = false;
        private WorkerAction pendingAction = WorkerAction.Status;
        private DimmingState pendingTarget = DimmingState.Unknown;
        private bool pendingAllowEnforce = false;
        private bool pendingIsEnforceApply = false;
        private bool pendingStartedInHdr = false;
        private bool pendingIsUnknownWakeRetry = false;

        private DimmingState currentState = DimmingState.Unknown;
        private string currentVendor = "";
        private string currentConnector = "";
        private string lastErrorShort = "";
        private OperationResult lastResult = null;
        private DimmingSnapshot lastSnapshot = null;
        private FirmwareGateResult lastGate = null;
        private bool hasVerifiedGateThisSession = false;
        private DateTime lastRefreshUtc = DateTime.MinValue;
        private bool wasMonitorMissing = false;
        private bool startupRetryUsed = false;
        private bool safetyBalloonShownThisSession = false;
        private bool hotkeyConflict = false;
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr minSize, IntPtr maxSize);

        private static void TrimWorkingSet()
        {
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);
                SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
            }
            catch { }
        }

        private bool hasTrimmedAfterWarmup = false;
        private System.Threading.Timer idleTrimTimer;
        private System.Threading.Timer unknownWakeRetryTimer;
        private int unknownWakeRetryGen = 0;
        private int unknownWakeRetryScheduledGen = 0;

        private void ScheduleIdleTrim(int delayMs)
        {
            if (isDisposing) return;
            try
            {
                // Single reusable timer resets its due-time on rapid hotkeys without spawning sleeping threads (#20).
                if (idleTrimTimer == null)
                    idleTrimTimer = new System.Threading.Timer(OnIdleTrimTimerTick, null, delayMs, Timeout.Infinite);
                else
                    idleTrimTimer.Change(delayMs, Timeout.Infinite);
            }
            catch { }
        }

        private void OnIdleTrimTimerTick(object state)
        {
            if (!isDisposing && Interlocked.CompareExchange(ref busyFlag, 0, 0) == 0)
                TrimWorkingSet();
        }

        private void CancelUnknownWakeRetry()
        {
            Interlocked.Increment(ref unknownWakeRetryGen);
            if (unknownWakeRetryTimer != null)
            {
                try { unknownWakeRetryTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            }
        }

        private void ScheduleUnknownWakeRetry()
        {
            if (isDisposing) return;
            int gen = Interlocked.Increment(ref unknownWakeRetryGen);
            Interlocked.Exchange(ref unknownWakeRetryScheduledGen, gen);
            try
            {
                if (unknownWakeRetryTimer == null)
                    unknownWakeRetryTimer = new System.Threading.Timer(OnUnknownWakeRetryTimerTick, null, 2000, Timeout.Infinite);
                else
                    unknownWakeRetryTimer.Change(2000, Timeout.Infinite);
            }
            catch { }
        }

        private void OnUnknownWakeRetryTimerTick(object state)
        {
            int expected = Interlocked.CompareExchange(ref unknownWakeRetryScheduledGen, 0, 0);
            if (isDisposing || expected == 0 || Interlocked.CompareExchange(ref unknownWakeRetryGen, 0, 0) != expected)
                return;
            try
            {
                uiSync.Post(delegate(object _)
                {
                    if (isDisposing || Interlocked.CompareExchange(ref unknownWakeRetryGen, 0, 0) != expected)
                        return;
                    RunWorkerAsync(WorkerAction.Status, DimmingState.Unknown, true, false, false, lastKnownHdrState, true);
                }, null);
            }
            catch { }
        }
        private bool lastKnownHdrState = false;
        private bool pendingPwmRecoveryOnSdr = false;
        private bool pendingBrightnessResyncOnHdrChange = false;
        private bool intelNeedsAdmin = false;
        private bool cachedStartupEnabled = false;
        private bool allowMenuCloseOnClick = false;
        private int busyFlag = 0;
        private int updateCheckInFlight = 0;
        private volatile bool silentBusy = false;
        private int eventRefreshGen = 0;
        private volatile bool isDisposing = false;
        private bool exitRequested = false;

        public TrayApplicationContext()
        {
            uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            settings = AppSettings.Load();
            lastKnownHdrState = WindowsHdrDetector.IsHdrActiveOnSupportedMonitor();
            ValidateHotkeySetting();
            EnsureStartupPathUpToDate();

            XiaomiMonitorController.SetAllowUnknownFirmware(settings.AllowUnknownFirmware);
            XiaomiMonitorController.Log.Info(string.Format(
                "Tray app starting (hotkey={0}, enforce={1}, left_click={2}, allow_unknown_firmware={3}).",
                settings.HotkeyId, settings.EnforceMode, settings.LeftClick, settings.AllowUnknownFirmware));

            menuFont = CreatePreferredUiFont(12.0f, FontStyle.Regular);

            // Crisp 64x64 anti-aliased tray icons matching the Linux GUI icon language
            iconHigh    = IconFactory.CreateStatusIcon(Color.FromArgb(38, 30, 18), Color.FromArgb(245, 166, 35), Color.FromArgb(255, 196, 61), true,  false);
            iconMed     = IconFactory.CreateStatusIcon(Color.FromArgb(38, 30, 18), Color.FromArgb(235, 155, 45), Color.FromArgb(248, 178, 56), true,  true);
            iconOff     = IconFactory.CreateOffIcon();
            iconBusy    = IconFactory.CreateStatusIcon(Color.FromArgb(20, 34, 52), Color.FromArgb(56, 152, 255), Color.FromArgb(105, 188, 255), true, false);
            iconUnknown = IconFactory.CreateErrorIcon();

            menu = new ContextMenuStrip
            {
                Font = menuFont,
                ShowImageMargin = false,
                ShowCheckMargin = false,
                Padding = new Padding(4, 6, 4, 8)
            };
            menu.HandleCreated += delegate { NativeDwm.ApplyRoundedCorners(menu.Handle, ThemePalette.Resolve(settings.Theme).MenuBorder); };
            menu.Opening += OnMenuOpening;
            menu.Opened += delegate
            {
                var borderCol = ThemePalette.Resolve(settings.Theme).MenuBorder;
                NativeDwm.ApplyRoundedCorners(menu.Handle, borderCol);
                try { menu.BeginInvoke(new MethodInvoker(delegate { if (menu.IsHandleCreated) NativeDwm.ApplyRoundedCorners(menu.Handle, borderCol); })); }
                catch { }
            };
            menu.Closing += OnMenuClosing;
            menu.Closed += delegate { TrimWorkingSet(); };

            statusItem = MakeMenuItem("Checking...", menuFont, false, null);
            statusItem.Tag = "dot:busy";
            restartAdminItem = MakeMenuItem("Restart as Administrator", menuFont, true, (s, e) => RestartAsAdministrator());
            restartAdminItem.Tag = "shield";
            restartAdminItem.Visible = false;
            toggleItem = MakeMenuItem("Toggle (Off \u2194 High)", menuFont, true, (s, e) => TriggerToggle());
            toggleItem.Tag = "toggle";

            highItem = MakeRadioItem("High",   menuFont, (s, e) => TriggerSetMode(DimmingState.High));
            medItem  = MakeRadioItem("Medium", menuFont, (s, e) => TriggerSetMode(DimmingState.Medium));
            lowItem  = MakeRadioItem("Low",    menuFont, (s, e) => TriggerSetMode(DimmingState.Low));
            offItem  = MakeRadioItem("Off",    menuFont, (s, e) => TriggerSetMode(DimmingState.Off));

            targetParent   = MakeMenuItem("Toggle Target", menuFont, true, null);
            targetHighItem = MakeRadioItem("Toggle Target: High",   menuFont, (s, e) => SetToggleTarget(DimmingState.High));
            targetMedItem  = MakeRadioItem("Toggle Target: Medium", menuFont, (s, e) => SetToggleTarget(DimmingState.Medium));
            targetLowItem  = MakeRadioItem("Toggle Target: Low",    menuFont, (s, e) => SetToggleTarget(DimmingState.Low));
            targetParent.DropDownItems.AddRange(new ToolStripItem[] { targetHighItem, targetMedItem, targetLowItem });

            leftClickParent = MakeMenuItem("Left-Click Action", menuFont, true, null);
            leftClickToggleItem = MakeRadioItem("Toggle Local Dimming", menuFont, (s, e) => SetLeftClickAction(LeftClickAction.Toggle));
            leftClickMenuItem   = MakeRadioItem("Open Menu",            menuFont, (s, e) => SetLeftClickAction(LeftClickAction.Menu));
            leftClickParent.DropDownItems.AddRange(new ToolStripItem[] { leftClickToggleItem, leftClickMenuItem });

            hotkeyParent = MakeMenuItem("Global Hotkey", menuFont, true, null);
            foreach (var p in Presets)
            {
                var preset = p;
                var mi = MakeRadioItem(preset.Label, menuFont, (s, e) => SelectHotkey(preset.Id));
                hotkeyMenuItems[preset.Id] = mi;
                hotkeyParent.DropDownItems.Add(mi);
            }
            hotkeyParent.DropDownItems.Add(MakeMenuSeparator());
            customHotkeyItem = MakeRadioItem("Custom...", menuFont, (s, e) => OpenCustomHotkeyDialog());
            hotkeyParent.DropDownItems.Add(customHotkeyItem);

            enforceItem = MakeCheckItem("Enforce Chosen Mode", menuFont, (s, e) =>
            {
                settings.EnforceMode = !settings.EnforceMode;
                bool isHdr = WindowsHdrDetector.IsHdrActiveOnSupportedMonitor();
                if (settings.EnforceMode && currentState != DimmingState.Unknown)
                    settings.SetDesiredMode(isHdr, currentState);
                settings.Save();
                XiaomiMonitorController.Log.Info(string.Format(
                    "EnforceMode toggled to {0} (SDR={1}, HDR={2}, active={3}).",
                    settings.EnforceMode, settings.DesiredModeSdr, settings.DesiredModeHdr, isHdr ? "HDR" : "SDR"));
                SyncUi();
            });

            themeToggleItem = MakeMenuItem("Light Theme", menuFont, true, (s, e) => ToggleTheme());
            themeToggleItem.Tag = "theme-light";

            notifyItem = MakeCheckItem("Show Popups", menuFont, (s, e) =>
            {
                settings.ShowNotifications = !settings.ShowNotifications;
                settings.Save();
                SyncUi();
            });

            startupItem  = MakeCheckItem("Start with Windows", menuFont, (s, e) => ToggleStartup());
            refreshItem  = MakeMenuItem("Refresh Status",     menuFont, true, (s, e) => TriggerRefresh(false));
            refreshItem.Tag = "refresh";
            copyDiagItem = MakeMenuItem("Copy Diagnostics",   menuFont, true, (s, e) => CopyDiagnosticsToClipboard());
            copyDiagItem.Tag = "copy";
            checkUpdatesItem = MakeMenuItem("Check for Updates...", menuFont, true, (s, e) => TriggerCheckForUpdates());
            exitItem     = MakeMenuItem("Exit",               menuFont, true, (s, e) => RequestGracefulExit());
            exitItem.Tag = "exit";
            exitItem.Margin = new Padding(0, 0, 0, 1);

            var settingsParent = MakeMenuItem("Settings", menuFont, true, null);
            settingsParent.Tag = "settings";
            settingsParent.DropDownItems.Add(targetParent);
            settingsParent.DropDownItems.Add(hotkeyParent);
            settingsParent.DropDownItems.Add(leftClickParent);
            settingsParent.DropDownItems.Add(MakeMenuSeparator());
            settingsParent.DropDownItems.Add(enforceItem);
            settingsParent.DropDownItems.Add(themeToggleItem);
            settingsParent.DropDownItems.Add(notifyItem);
            settingsParent.DropDownItems.Add(startupItem);
            settingsParent.DropDownItems.Add(MakeMenuSeparator());
            settingsParent.DropDownItems.Add(refreshItem);
            settingsParent.DropDownItems.Add(copyDiagItem);
            settingsParent.DropDownItems.Add(checkUpdatesItem);

            menu.Items.Add(statusItem);
            menu.Items.Add(restartAdminItem);
            menu.Items.Add(MakeMenuSeparator());
            menu.Items.Add(toggleItem);
            menu.Items.Add(MakeMenuSeparator());
            menu.Items.Add(highItem);
            menu.Items.Add(medItem);
            menu.Items.Add(lowItem);
            menu.Items.Add(offItem);
            menu.Items.Add(MakeMenuSeparator());
            menu.Items.Add(settingsParent);
            menu.Items.Add(MakeMenuSeparator());
            menu.Items.Add(exitItem);

            AttachSubmenuHooks(menu);

            trayIcon = new NotifyIcon
            {
                Icon = iconBusy,
                Text = "Xiaomi G Pro 27i \u2014 Checking...",
                ContextMenuStrip = menu,
                Visible = true
            };

            trayIcon.MouseClick += OnTrayMouseClick;

            msgWindow = new MessageWindow();
            msgWindow.HotkeyPressed += TriggerToggle;
            msgWindow.ExternalRefreshRequested += OnExternalRefreshRequested;
            msgWindow.DisplayPoweredOn += OnDisplayPoweredOn;

            ApplyMenuTheme();
            ApplyHotkey(settings.HotkeyId);
            SyncUi();

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;

            // Pass allowEnforceOnMismatch=true so Enforce Mode also re-applies once on Windows boot/app start
            TriggerRefresh(true);
        }

        private static Font CreatePreferredUiFont(float sizePx, FontStyle style)
        {
            // Prefer Windows 11 optical-size "Segoe UI Variable Text" when installed; cleanly falls back to "Segoe UI" on Windows 10.
            // GraphicsUnit.Pixel makes the font 100% immune to WinForms' stale startup-DPI blowup when unplugging a 4K primary display.
            try
            {
                var f = new Font("Segoe UI Variable Text", sizePx, style, GraphicsUnit.Pixel);
                if (string.Equals(f.Name, "Segoe UI Variable Text", StringComparison.OrdinalIgnoreCase))
                    return f;
                f.Dispose();
            }
            catch { }
            return new Font("Segoe UI", sizePx, style, GraphicsUnit.Pixel);
        }

        private static ToolStripMenuItem MakeMenuItem(string text, Font font, bool enabled, EventHandler onClick)
        {
            var mi = new ToolStripMenuItem(text)
            {
                Font = font,
                Enabled = enabled,
                Padding = new Padding(2, 2, 10, 2),
                Margin = new Padding(0)
            };
            if (onClick != null) mi.Click += onClick;
            return mi;
        }

        private static ToolStripMenuItem MakeRadioItem(string text, Font font, EventHandler onClick)
        {
            var mi = MakeMenuItem(text, font, true, onClick);
            mi.Tag = "radio";
            return mi;
        }

        private static ToolStripMenuItem MakeCheckItem(string text, Font font, EventHandler onClick)
        {
            var mi = MakeMenuItem(text, font, true, onClick);
            mi.Tag = "check";
            return mi;
        }

        private static ToolStripSeparator MakeMenuSeparator()
        {
            return new ToolStripSeparator
            {
                AutoSize = false,
                Height = 5,
                Margin = new Padding(0, 1, 0, 1)
            };
        }

        private void OnMenuClosing(object sender, ToolStripDropDownClosingEventArgs e)
        {
            // Keep the menu open when clicking items inside (e.g., Dark/Light Theme, modes, checkboxes),
            // while still closing immediately when clicking anywhere outside, pressing Escape, or clicking Exit/Custom.
            if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked && !allowMenuCloseOnClick)
            {
                e.Cancel = true;
            }
        }

        private void CloseMenuExplicitly()
        {
            allowMenuCloseOnClick = true;
            try { menu.Close(ToolStripDropDownCloseReason.CloseCalled); }
            finally { allowMenuCloseOnClick = false; }
        }

        private void AttachSubmenuHooks(ToolStrip strip)
        {
            foreach (ToolStripItem item in strip.Items)
            {
                var mi = item as ToolStripMenuItem;
                if (mi != null && mi.HasDropDownItems)
                {
                    var parentItem = mi;
                    var dd = mi.DropDown;
                    parentItem.DropDownOpening += delegate
                    {
                        try
                        {
                            ToolStrip owner = parentItem.Owner;
                            if (owner != null && owner.IsHandleCreated)
                            {
                                Rectangle ownerRect = owner.Bounds;
                                Rectangle screenArea = Screen.FromRectangle(ownerRect).WorkingArea;
                                int subWidth = Math.Max(dd.Width, Math.Max(dd.MinimumSize.Width, dd.PreferredSize.Width));
                                // Keep nested submenus on the same monitor instead of spilling onto a display to the right
                                parentItem.DropDownDirection = (ownerRect.Right + subWidth > screenArea.Right)
                                    ? ToolStripDropDownDirection.Left
                                    : ToolStripDropDownDirection.Right;
                            }
                        }
                        catch { }
                    };
                    dd.HandleCreated += delegate { NativeDwm.ApplyRoundedCorners(dd.Handle, ThemePalette.Resolve(settings.Theme).MenuBorder); };
                    dd.Opened += delegate { NativeDwm.ApplyRoundedCorners(dd.Handle, ThemePalette.Resolve(settings.Theme).MenuBorder); };
                    dd.Closing += OnMenuClosing;
                    AttachSubmenuHooks(dd);
                }
            }
        }

        private static bool TryParseCustomHotkey(string id, out uint mods, out Keys key, out string label)
        {
            mods = 0;
            key = Keys.None;
            label = "";
            if (string.IsNullOrEmpty(id) || !id.StartsWith("Custom:", StringComparison.OrdinalIgnoreCase))
                return false;

            string[] parts = id.Split(':');
            if (parts.Length != 3) return false;

            uint parsedMods;
            int parsedVk;
            if (!uint.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out parsedMods))
                return false;
            if (!int.TryParse(parts[2], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out parsedVk))
                return false;

            Keys parsedKey = (Keys)parsedVk;
            if (!CustomHotkeyDialog.IsAllowedHotkey(parsedMods, parsedKey))
                return false;

            mods = parsedMods;
            key = parsedKey;
            label = CustomHotkeyDialog.FormatHotkeyCombo(mods, key);
            return true;
        }

        private static string FormatCustomHotkeyId(uint mods, Keys key)
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "Custom:{0:X}:{1:X}", mods, (int)key);
        }

        private void ValidateHotkeySetting()
        {
            foreach (var p in Presets)
            {
                if (string.Equals(p.Id, settings.HotkeyId, StringComparison.OrdinalIgnoreCase))
                {
                    settings.HotkeyId = p.Id;
                    return;
                }
            }

            uint cMods;
            Keys cKey;
            string cLabel;
            if (TryParseCustomHotkey(settings.HotkeyId, out cMods, out cKey, out cLabel))
            {
                settings.HotkeyId = FormatCustomHotkeyId(cMods, cKey);
                return;
            }

            XiaomiMonitorController.Log.Warn(string.Format(
                "Configured hotkey '{0}' was removed or is unsupported; falling back to '{1}'.",
                settings.HotkeyId, AppSettings.DefaultHotkeyId));
            settings.HotkeyId = AppSettings.DefaultHotkeyId;
            settings.Save();
        }

        private static bool IsProcessElevated()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    var principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        private void RestartAsAdministrator()
        {
            CloseMenuExplicitly();
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Application.ExecutablePath,
                    Arguments = "--restarted",
                    UseShellExecute = true,
                    Verb = "runas"
                };
                Process.Start(psi);
                RequestGracefulExit();
            }
            catch (Win32Exception)
            {
                // User cancelled UAC prompt — stay running quietly
            }
            catch (Exception ex)
            {
                XiaomiMonitorController.Log.Warn("Restart as Administrator failed: " + ex.Message);
            }
        }

        private void EnsureStartupPathUpToDate()
        {
            bool taskEnabled = false;
            try
            {
                string taskCmd;
                TaskQueryStatus taskStatus = StartupTaskHelper.QueryTaskStatus(out taskCmd);
                taskEnabled = (taskStatus == TaskQueryStatus.Exists || taskStatus == TaskQueryStatus.AccessDenied);
                // Never auto-rewrite an elevated scheduled task to a user-writable path on launch.
                // Only log if an elevated task exists; users update it explicitly via Start with Windows.
            }
            catch (Exception ex)
            {
                XiaomiMonitorController.Log.Warn("Could not query startup scheduled task status: " + ex.Message);
            }

            bool regEnabled = false;
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RUN_REG_PATH, true))
                {
                    if (key != null)
                    {
                        string existing = key.GetValue(RUN_VALUE_NAME) as string;
                        if (!string.IsNullOrEmpty(existing))
                        {
                            if (taskEnabled)
                            {
                                // Clean up duplicate HKCU Run entry so Windows does not launch two instances.
                                key.DeleteValue(RUN_VALUE_NAME, false);
                                XiaomiMonitorController.Log.Info("Removed duplicate HKCU Run startup entry (elevated scheduled task is active).");
                            }
                            else
                            {
                                regEnabled = true;
                                string expected = "\"" + Application.ExecutablePath + "\"";
                                if (!string.Equals(existing, expected, StringComparison.OrdinalIgnoreCase))
                                {
                                    key.SetValue(RUN_VALUE_NAME, expected);
                                    XiaomiMonitorController.Log.Info("Updated Start-with-Windows registry path after executable move.");
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                XiaomiMonitorController.Log.Warn("Could not verify startup registry path: " + ex.Message);
            }

            cachedStartupEnabled = regEnabled || taskEnabled;
        }

        private void OnTrayMouseClick(object sender, MouseEventArgs e)
        {
            if (isDisposing) return;
            if (e.Button == MouseButtons.Middle)
            {
                TriggerToggle();
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                long now = leftClickDebounceSw.ElapsedMilliseconds;
                if (now - lastLeftClickMs < LEFT_CLICK_DEBOUNCE_MS)
                    return;
                lastLeftClickMs = now;

                if (settings.LeftClick == LeftClickAction.Menu)
                {
                    ShowTrayContextMenu();
                }
                else
                {
                    TriggerToggle();
                }
            }
        }

        private void ShowTrayContextMenu()
        {
            try
            {
                MethodInfo mi = typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);
                if (mi != null)
                {
                    mi.Invoke(trayIcon, null);
                    return;
                }
            }
            catch { }
            menu.Show(Cursor.Position);
        }

        private void UpdateMenuScaleForCurrentScreen()
        {
            float targetFontPx, uiScale;
            IntPtr hwnd = menu.IsHandleCreated ? menu.Handle : IntPtr.Zero;
            DisplayDpiHelper.GetMenuMetricsForPoint(Cursor.Position, hwnd, out targetFontPx, out uiScale);
            if (Math.Abs(targetFontPx - currentMenuFontPx) < 0.15f && Math.Abs(uiScale - currentMenuUiScale) < 0.02f)
            {
                LayoutMenuRecursive(menu, menuFont, currentMenuUiScale);
                return;
            }

            currentMenuFontPx = targetFontPx;
            currentMenuUiScale = uiScale;

            var oldMenuFont = menuFont;
            menuFont = CreatePreferredUiFont(targetFontPx, FontStyle.Regular);

            int padL = (int)Math.Round(2.0f * uiScale);
            int padV = (int)Math.Round(2.0f * uiScale);
            int padR = (int)Math.Round(10.0f * uiScale);
            int sepH = (int)Math.Round(5.0f * uiScale);
            int sepM = Math.Max(1, (int)Math.Round(1.0f * uiScale));

            menu.SuspendLayout();
            try
            {
                ApplyFontRecursive(menu, menuFont, new Padding(padL, padV, padR, padV), sepH, sepM);
                exitItem.Margin = new Padding(0, 0, 0, sepM);
                ApplyMenuTheme();
            }
            finally
            {
                menu.ResumeLayout(true);
            }
            LayoutMenuRecursive(menu, menuFont, uiScale);

            if (oldMenuFont != null) oldMenuFont.Dispose();
        }

        private static void ApplyFontRecursive(ToolStrip strip, Font font, Padding itemPad, int sepHeight, int sepMargin)
        {
            strip.Font = font;
            foreach (ToolStripItem item in strip.Items)
            {
                var mi = item as ToolStripMenuItem;
                if (mi != null)
                {
                    mi.Font = font;
                    mi.Padding = itemPad;
                    if (mi.HasDropDownItems)
                        ApplyFontRecursive(mi.DropDown, font, itemPad, sepHeight, sepMargin);
                }
                else if (item is ToolStripSeparator)
                {
                    item.Height = sepHeight;
                    item.Margin = new Padding(0, sepMargin, 0, sepMargin);
                }
            }
        }

        private static void LayoutMenuRecursive(ToolStrip strip, Font font, float uiScale)
        {
            int leftGutter = (int)Math.Round(34.0f * uiScale);
            int rightMargin = (int)Math.Round(22.0f * uiScale);
            int shortcutGap = (int)Math.Round(22.0f * uiScale);
            int arrowSpace = (int)Math.Round(18.0f * uiScale);
            int maxW = (int)Math.Round(160.0f * uiScale);

            foreach (ToolStripItem item in strip.Items)
            {
                var mi = item as ToolStripMenuItem;
                if (mi == null || !mi.Available) continue;
                int w = leftGutter + TextRenderer.MeasureText(mi.Text ?? "", font).Width + rightMargin;
                if (!string.IsNullOrEmpty(mi.ShortcutKeyDisplayString))
                    w += shortcutGap + TextRenderer.MeasureText(mi.ShortcutKeyDisplayString, font).Width;
                else if (mi.HasDropDownItems)
                    w += arrowSpace;
                if (w > maxW) maxW = w;
            }

            int itemW = Math.Max(1, maxW - (int)Math.Round(8.0f * uiScale));
            int itemH = Math.Max(
                TextRenderer.MeasureText("Ag", font).Height + (int)Math.Round(8.0f * uiScale),
                (int)Math.Round(24.0f * uiScale));
            foreach (ToolStripItem item in strip.Items)
            {
                var mi = item as ToolStripMenuItem;
                if (mi != null)
                {
                    mi.AutoSize = false;
                    mi.Size = new Size(itemW, itemH);
                }
            }
            strip.MinimumSize = new Size(maxW, 0);
            strip.PerformLayout();
            Size pref = strip.GetPreferredSize(Size.Empty);
            strip.Size = new Size(Math.Max(pref.Width, maxW), pref.Height);
            strip.PerformLayout();
            foreach (ToolStripItem item in strip.Items)
            {
                var mi = item as ToolStripMenuItem;
                if (mi != null && mi.HasDropDownItems)
                    LayoutMenuRecursive(mi.DropDown, font, uiScale);
            }
        }

        private void OnMenuOpening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (isDisposing) return;
            UpdateMenuScaleForCurrentScreen();
            if (menu.IsHandleCreated)
                NativeDwm.ApplyRoundedCorners(menu.Handle, ThemePalette.Resolve(settings.Theme).MenuBorder);

            bool stale = (DateTime.UtcNow - lastRefreshUtc).TotalSeconds > MENU_REFRESH_STALE_SEC;
            bool busy = (Interlocked.CompareExchange(ref busyFlag, 0, 0) != 0) && !silentBusy;
            if (stale && !busy)
            {
                TriggerSilentRefresh();
            }
        }

        private HotkeyPreset ResolveActiveHotkey(string id, out bool isCustom)
        {
            isCustom = false;
            foreach (var p in Presets)
            {
                if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
                    return p;
            }

            uint cMods;
            Keys cKey;
            string cLabel;
            if (TryParseCustomHotkey(id, out cMods, out cKey, out cLabel))
            {
                isCustom = true;
                return new HotkeyPreset(FormatCustomHotkeyId(cMods, cKey), cLabel, cMods, cKey);
            }
            return Presets[0];
        }

        private void OpenCustomHotkeyDialog()
        {
            CloseMenuExplicitly();
            bool isCustom;
            var current = ResolveActiveHotkey(settings.HotkeyId, out isCustom);
            string curLabel = current.Id == "CtrlAltL" ? "Ctrl + Alt + L"
                            : (current.Id == "CtrlAltD" ? "Ctrl + Alt + D" : current.Label);

            // Unregister active hotkey temporarily so re-pressing it does not self-conflict
            MessageWindow.UnregisterHotKey(msgWindow.Handle, HOTKEY_ID);
            try
            {
                var palette = ThemePalette.Resolve(settings.Theme);
                using (var dlg = new CustomHotkeyDialog(palette, current.Modifiers, current.Key, curLabel))
                {
                    if (dlg.ShowDialog() == DialogResult.OK)
                    {
                        if (dlg.Cleared || dlg.SelectedKey == Keys.None)
                            settings.HotkeyId = "None";
                        else
                            settings.HotkeyId = FormatCustomHotkeyId(dlg.SelectedModifiers, dlg.SelectedKey);

                        settings.Save();
                        XiaomiMonitorController.Log.Info("Custom hotkey updated to: " + settings.HotkeyId + " (" + dlg.SelectedLabel + ").");
                    }
                }
            }
            finally
            {
                ApplyHotkey(settings.HotkeyId);
                SyncUi();
            }
        }

        private void ApplyMenuTheme()
        {
            var palette = ThemePalette.Resolve(settings.Theme);
            var renderer = new ThemedMenuRenderer(palette, currentMenuUiScale);
            ApplyRendererRecursive(menu, renderer, palette, currentMenuUiScale);
        }

        private static void ApplyRendererRecursive(ToolStrip strip, ThemedMenuRenderer renderer, ThemePalette palette, float uiScale)
        {
            strip.Renderer = renderer;
            strip.BackColor = palette.MenuBg;
            strip.ForeColor = palette.TextPrimary;
            var dd = strip as ToolStripDropDownMenu;
            if (dd != null)
            {
                dd.ShowImageMargin = false;
                dd.ShowCheckMargin = false;
                int pH = (int)Math.Round(4.0f * uiScale);
                int pTop = (int)Math.Round(6.0f * uiScale);
                int pBot = (int)Math.Round(8.0f * uiScale);
                dd.Padding = new Padding(pH, pTop, pH, pBot);
                if (dd.IsHandleCreated)
                    NativeDwm.ApplyRoundedCorners(dd.Handle, palette.MenuBorder);
            }
            foreach (ToolStripItem item in strip.Items)
            {
                var mi = item as ToolStripMenuItem;
                if (mi != null && mi.HasDropDownItems)
                    ApplyRendererRecursive(mi.DropDown, renderer, palette, uiScale);
            }
        }

        private void ToggleTheme()
        {
            settings.Theme = (settings.Theme == ThemeMode.Dark) ? ThemeMode.Light : ThemeMode.Dark;
            settings.Save();
            ApplyMenuTheme();
            SyncUi();
            InvalidateMenuRecursive(menu);
        }

        private static void InvalidateMenuRecursive(ToolStrip strip)
        {
            strip.Invalidate(true);
            strip.Update();
            foreach (ToolStripItem item in strip.Items)
            {
                var mi = item as ToolStripMenuItem;
                if (mi != null && mi.HasDropDownItems && mi.DropDown.Visible)
                    InvalidateMenuRecursive(mi.DropDown);
            }
        }

        private void SetToggleTarget(DimmingState target)
        {
            if (target == DimmingState.Medium) settings.ToggleTarget = DimmingState.Medium;
            else if (target == DimmingState.Low) settings.ToggleTarget = DimmingState.Low;
            else settings.ToggleTarget = DimmingState.High;
            settings.Save();
            SyncUi();
        }

        private void SetLeftClickAction(LeftClickAction action)
        {
            settings.LeftClick = action;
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
            bool isCustom;
            var preset = ResolveActiveHotkey(id, out isCustom);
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

        private static bool IsRegistryStartupEnabled()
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

        private static bool QueryStartupEnabled()
        {
            return IsRegistryStartupEnabled() || StartupTaskHelper.TaskExists();
        }

        private static void DeleteRegistryStartupValue()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RUN_REG_PATH, true))
                {
                    if (key != null) key.DeleteValue(RUN_VALUE_NAME, false);
                }
            }
            catch { }
        }

        private void ToggleStartup()
        {
            try
            {
                bool enable = !QueryStartupEnabled();
                if (enable)
                {
                    // Use the elevated scheduled task whenever running as Admin (avoids racing before
                    // Intel vendor detection completes), on Intel GPUs, or if a task already exists.
                    bool useScheduledTask =
                        IsProcessElevated() ||
                        intelNeedsAdmin ||
                        string.Equals(currentVendor, "Intel", StringComparison.OrdinalIgnoreCase) ||
                        StartupTaskHelper.TaskExists();

                    if (useScheduledTask)
                    {
                        if (!IsProcessElevated())
                        {
                            XiaomiMonitorController.Log.Warn("Could not create Start-with-Windows scheduled task (elevation required).");
                            trayIcon.ShowBalloonTip(
                                3500,
                                "Xiaomi G Pro 27i",
                                "Click 'Restart as Administrator' first to enable elevated Intel auto-start.",
                                ToolTipIcon.Warning);
                        }
                        else
                        {
                            string userName;
                            using (var id = WindowsIdentity.GetCurrent()) { userName = id.Name; }

                            string secureExePath;
                            if (StartupTaskHelper.TryInstallToSecureLocation(Application.ExecutablePath, out secureExePath) &&
                                StartupTaskHelper.CreateOrUpdateTask(userName, secureExePath))
                            {
                                DeleteRegistryStartupValue();
                                XiaomiMonitorController.Log.Info(
                                    "Registered elevated Start-with-Windows scheduled task (" + StartupTaskHelper.TaskName +
                                    ") pointing to locked Program Files path: " + secureExePath);
                            }
                            else
                            {
                                XiaomiMonitorController.Log.Warn("Could not install or register elevated Start-with-Windows scheduled task.");
                                trayIcon.ShowBalloonTip(
                                    3500,
                                    "Xiaomi G Pro 27i",
                                    "Could not register elevated auto-start in Program Files. Check diagnostics log.",
                                    ToolTipIcon.Warning);
                            }
                        }
                    }
                    else
                    {
                        using (var key = Registry.CurrentUser.OpenSubKey(RUN_REG_PATH, true))
                        {
                            if (key != null)
                                key.SetValue(RUN_VALUE_NAME, "\"" + Application.ExecutablePath + "\"");
                        }
                    }
                }
                else
                {
                    DeleteRegistryStartupValue();
                    if (StartupTaskHelper.TaskExists())
                    {
                        if (StartupTaskHelper.DeleteTask())
                        {
                            XiaomiMonitorController.Log.Info("Removed Start-with-Windows scheduled task (" + StartupTaskHelper.TaskName + ").");
                        }
                        else
                        {
                            XiaomiMonitorController.Log.Warn("Could not remove Start-with-Windows scheduled task (elevation required).");
                            trayIcon.ShowBalloonTip(
                                3500,
                                "Xiaomi G Pro 27i",
                                "Click 'Restart as Administrator' first to remove the elevated Intel auto-start task.",
                                ToolTipIcon.Warning);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                XiaomiMonitorController.Log.Warn("ToggleStartup failed: " + ex.Message);
            }
            cachedStartupEnabled = QueryStartupEnabled();
            SyncUi();
        }

        private void CopyDiagnosticsToClipboard()
        {
            try
            {
                var sb = new StringBuilder();
                Version ver = Assembly.GetExecutingAssembly().GetName().Version;
                sb.AppendLine("=== Xiaomi G Pro 27i Local Dimming Diagnostics ===");
                sb.AppendLine("App Version: " + (ver != null ? ver.ToString() : "unknown"));
                sb.AppendLine("OS: " + Environment.OSVersion + " (64-bit=" + Environment.Is64BitOperatingSystem + ")");
                sb.AppendLine("GPU / Connector: " + (string.IsNullOrEmpty(currentVendor) ? "unknown" : (currentVendor + " / " + currentConnector)));
                string colorLabel = WindowsHdrDetector.GetActiveColorModeLabel();
                sb.AppendLine(string.Format("Enforce Mode: {0} (SDR={1}, HDR={2}, Active={3})",
                    settings.EnforceMode, settings.DesiredModeSdr, settings.DesiredModeHdr, colorLabel));
                sb.AppendLine("Allow Unknown Firmware Override: " + settings.AllowUnknownFirmware);

                FirmwareGateResult g = lastGate ?? XiaomiMonitorController.LastGateResult;
                if (g != null)
                {
                    sb.AppendLine(string.Format("Firmware Gate: Passed={0} Override={1} Profile='{2}' Reason='{3}'",
                        g.Passed, g.UsedUnverifiedOverride, g.MatchedProfileName, g.Reason));
                    sb.AppendLine(string.Format("  Panel='{0}' C9=0x{1:X4} C8=0x{2:X4} C6=0x{3:X4} FD=0x{4:X4} SC2E_48=0x{5:X2} SC2E_B0=0x{6:X2} SC2E_79=0x{7:X2}",
                        g.PanelId, g.VcpC9, g.VcpC8, g.VcpC6, g.VcpFD, g.Sig48, g.SigB0, g.Reg79));
                }
                else
                {
                    sb.AppendLine("Firmware Gate: Not yet evaluated (read-only status only)");
                }

                if (lastSnapshot != null)
                {
                    sb.AppendLine(string.Format("Last Snapshot: {0} [{1}]", lastSnapshot.State, lastSnapshot.FormatRegisters()));
                }
                if (lastResult != null && !lastResult.Success)
                {
                    sb.AppendLine(string.Format("Last Error: [{0}] {1}", lastResult.ErrorKind, lastResult.Message));
                }

                sb.AppendLine();
                sb.AppendLine("--- Recent Log (last 50 lines) ---");
                string[] lines = XiaomiMonitorController.Log.GetLastLines(50);
                for (int i = 0; i < lines.Length; i++)
                    sb.AppendLine(lines[i]);

                Clipboard.SetText(sb.ToString());
                if (settings.ShowNotifications)
                    trayIcon.ShowBalloonTip(1400, "Xiaomi G Pro 27i", "Diagnostics copied to clipboard.", ToolTipIcon.Info);
            }
            catch (Exception ex)
            {
                XiaomiMonitorController.Log.Error("Failed to copy diagnostics: " + ex.Message);
            }
        }

        private void TriggerCheckForUpdates()
        {
            if (isDisposing) return;
            CloseMenuExplicitly();

            if (Interlocked.CompareExchange(ref updateCheckInFlight, 1, 0) != 0)
                return;

            Version currentVersion = UpdateChecker.GetCurrentAppVersion();
            ThreadPool.QueueUserWorkItem(delegate(object _)
            {
                UpdateCheckResult res = UpdateChecker.CheckLatestRelease(currentVersion);
                if (isDisposing)
                {
                    Interlocked.Exchange(ref updateCheckInFlight, 0);
                    return;
                }
                try
                {
                    uiSync.Post(delegate(object __)
                    {
                        try
                        {
                            if (!isDisposing)
                                ShowUpdateCheckResult(res);
                        }
                        finally
                        {
                            Interlocked.Exchange(ref updateCheckInFlight, 0);
                        }
                    }, null);
                }
                catch
                {
                    Interlocked.Exchange(ref updateCheckInFlight, 0);
                }
            });
        }

        private void ShowUpdateCheckResult(UpdateCheckResult res)
        {
            if (isDisposing || res == null) return;

            if (!res.Success)
            {
                DialogResult errChoice = MessageBox.Show(
                    "Could not check for updates right now. Open the GitHub releases page manually?",
                    "Xiaomi G Pro 27i \u2014 Update Check",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);
                if (errChoice == DialogResult.Yes)
                    UpdateChecker.OpenReleasePage(UpdateChecker.OfficialReleasesUrl);
                return;
            }

            if (res.UpdateAvailable)
            {
                DialogResult choice = MessageBox.Show(
                    string.Format(
                        "A new version (v{0}) is available (current: v{1}).\n\nOpen the GitHub release page to download it?",
                        res.LatestVersionText, res.CurrentVersionText),
                    "Xiaomi G Pro 27i \u2014 Update Available",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Information);
                if (choice == DialogResult.Yes)
                    UpdateChecker.OpenReleasePage(res.ReleaseUrl);
                return;
            }

            MessageBox.Show(
                string.Format("You are running the latest version (v{0}).", res.CurrentVersionText),
                "Xiaomi G Pro 27i \u2014 Up to Date",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }

        private void TriggerRefresh(bool allowEnforceOnMismatch)
        {
            CancelUnknownWakeRetry();
            RunWorkerAsync(WorkerAction.Status, DimmingState.Unknown, allowEnforceOnMismatch, false, false, lastKnownHdrState, false);
        }

        private void TriggerSilentRefresh()
        {
            RunWorkerAsync(WorkerAction.Status, DimmingState.Unknown, false, true, false, lastKnownHdrState, false);
        }

        private void TriggerToggle()
        {
            CancelUnknownWakeRetry();
            bool startedInHdr = WindowsHdrDetector.IsHdrActiveOnSupportedMonitor();
            lastKnownHdrState = startedInHdr;
            RunWorkerAsync(WorkerAction.Toggle, settings.ToggleTarget, false, false, false, startedInHdr, false);
        }

        private void OnExternalRefreshRequested()
        {
            CancelUnknownWakeRetry();
            // Reload SDR/HDR Enforce targets saved by CLI writes before refreshing UI (#33).
            try
            {
                var latest = AppSettings.Load();
                if (latest.DesiredModeSdr != DimmingState.Unknown)
                    settings.DesiredModeSdr = latest.DesiredModeSdr;
                if (latest.DesiredModeHdr != DimmingState.Unknown)
                    settings.DesiredModeHdr = latest.DesiredModeHdr;
            }
            catch { }
            TriggerRefresh(false);
        }

        private void TriggerSetMode(DimmingState mode)
        {
            CancelUnknownWakeRetry();
            bool startedInHdr = WindowsHdrDetector.IsHdrActiveOnSupportedMonitor();
            lastKnownHdrState = startedInHdr;
            RunWorkerAsync(WorkerAction.SetMode, mode, false, false, false, startedInHdr, false);
        }

        private void SignalWorkerIdleSafe()
        {
            lock (workerIdleLock)
            {
                if (!workerIdleDisposed)
                    workerIdleEvent.Set();
            }
        }

        private void ResetWorkerIdleSafe()
        {
            lock (workerIdleLock)
            {
                if (!workerIdleDisposed)
                    workerIdleEvent.Reset();
            }
        }

        private void RunWorkerAsync(
            WorkerAction action, DimmingState targetMode, bool allowEnforceOnMismatch,
            bool isSilent, bool isEnforceApply, bool startedInHdr, bool isUnknownWakeRetry)
        {
            if (isDisposing) return;

            if (Interlocked.CompareExchange(ref busyFlag, 1, 0) != 0)
            {
                // Queue one pending request (latest wins), while preventing background Status refreshes
                // from overwriting a user's queued Toggle/SetMode click or hotkey (#20).
                lock (pendingLock)
                {
                    bool existingIsUserWrite = hasPending &&
                        (pendingAction == WorkerAction.Toggle || pendingAction == WorkerAction.SetMode) &&
                        !pendingIsEnforceApply;
                    if (existingIsUserWrite && action == WorkerAction.Status)
                    {
                        pendingAllowEnforce = pendingAllowEnforce || allowEnforceOnMismatch;
                    }
                    else
                    {
                        hasPending = true;
                        pendingAction = action;
                        pendingTarget = targetMode;
                        pendingAllowEnforce = pendingAllowEnforce || allowEnforceOnMismatch;
                        pendingIsEnforceApply = isEnforceApply;
                        pendingStartedInHdr = startedInHdr;
                        pendingIsUnknownWakeRetry = isUnknownWakeRetry;
                    }
                }
                return;
            }

            silentBusy = isSilent;
            ResetWorkerIdleSafe();
            if (!isSilent) SyncUi();

            var t = new Thread(delegate()
            {
                OperationResult res = null;
                try
                {
                    if (action == WorkerAction.Toggle) res = XiaomiMonitorController.ToggleResult(targetMode);
                    else if (action == WorkerAction.SetMode) res = XiaomiMonitorController.SetModeResult(targetMode);
                    else if (allowEnforceOnMismatch) res = XiaomiMonitorController.WarmStatusResult();
                    else res = XiaomiMonitorController.GetStatusResult();
                }
                catch (Exception ex)
                {
                    res = OperationResult.FromException(ex, currentVendor, currentConnector, lastGate, new OpStats());
                }
                finally
                {
                    silentBusy = false;
                    SignalWorkerIdleSafe();

                    if (isDisposing)
                    {
                        Interlocked.Exchange(ref busyFlag, 0);
                    }
                    else
                    {
                        // Keep busyFlag == 1 until UI thread enters OnOperationCompleted to eliminate
                        // concurrent worker overlap before state update & pending-queue drain (#20).
                        try
                        {
                            uiSync.Post(_ => OnOperationCompleted(action, res, allowEnforceOnMismatch, isEnforceApply, startedInHdr, isUnknownWakeRetry), null);
                        }
                        catch
                        {
                            Interlocked.Exchange(ref busyFlag, 0);
                        }
                    }
                }
            });
            t.IsBackground = true; // Never keep process alive as a headless zombie after Exit (#19).
            t.Name = "XiaomiDdcWorker";
            t.Start();
        }

        private void OnOperationCompleted(
            WorkerAction action, OperationResult res, bool allowEnforceOnMismatch,
            bool isEnforceApply, bool startedInHdr, bool isUnknownWakeRetry)
        {
            // Release busyFlag on the UI thread before SyncUi() so the tray icon and status dot
            // immediately switch from blue ("busy") back to the actual monitor state.
            Interlocked.Exchange(ref busyFlag, 0);

            if (isDisposing || res == null)
                return;

            lastResult = res;
            if (res.GateResult != null)
            {
                lastGate = res.GateResult;
                if (res.GateResult.Passed && !res.GateResult.UsedUnverifiedOverride)
                    hasVerifiedGateThisSession = true;
            }
            if (!string.IsNullOrEmpty(res.GpuVendor)) currentVendor = res.GpuVendor;
            if (!string.IsNullOrEmpty(res.Connector)) currentConnector = res.Connector;

            bool triggerOneShotEnforce = false;
            bool scheduleUnknownWakeRetry = false;
            DimmingState enforceTargetMode = DimmingState.Unknown;

            if (res.Success)
            {
                bool monitorReappeared = wasMonitorMissing;
                wasMonitorMissing = false;
                startupRetryUsed = true;
                lastErrorShort = "";
                intelNeedsAdmin = false;
                lastSnapshot = res.Snapshot;
                currentState = res.State;
                lastRefreshUtc = DateTime.UtcNow;

                bool isHdr = WindowsHdrDetector.IsHdrActiveOnSupportedMonitor();
                lastKnownHdrState = isHdr;

                if ((action == WorkerAction.Toggle || action == WorkerAction.SetMode) && !isEnforceApply)
                {
                    if (res.State != DimmingState.Unknown)
                    {
                        // Save to the exact SDR/HDR range active when the user clicked/pressed the hotkey
                        settings.SetDesiredMode(startedInHdr, res.State);
                        settings.Save();
                    }
                }
                else if (action == WorkerAction.Status)
                {
                    bool hadPendingBrightnessResync = pendingBrightnessResyncOnHdrChange;
                    bool hadExitedHdrToSdr = pendingPwmRecoveryOnSdr;
                    bool hasPwmHandoff = XiaomiMonitorController.HasActivePwmHandoff();
                    DimmingState desiredForRange = settings.GetDesiredMode(isHdr);

                    bool deferringUnknownWake =
                        (allowEnforceOnMismatch || monitorReappeared) &&
                        res.State == DimmingState.Unknown &&
                        !isUnknownWakeRetry &&
                        ((settings.EnforceMode && desiredForRange != DimmingState.Unknown) ||
                         (hasPwmHandoff && (hadExitedHdrToSdr || hadPendingBrightnessResync)));

                    if (allowEnforceOnMismatch && !deferringUnknownWake)
                    {
                        if (!isHdr) pendingPwmRecoveryOnSdr = false;
                        pendingBrightnessResyncOnHdrChange = false;
                    }

                    // If the monitor returned from HDR -> SDR already in LD-On (High/Medium/Low),
                    // its OSD Local Dimming is natively ON (an OSD-Off monitor always resets to Off on HDR->SDR).
                    // Clear any stale pwm_handoff.flag immediately with 0 extra DDC reads so future Off calls
                    // never clear RIU 0x042C bit 2 on an OSD-On monitor.
                    if (allowEnforceOnMismatch &&
                        hadExitedHdrToSdr &&
                        !isHdr &&
                        res.State != DimmingState.Off &&
                        res.State != DimmingState.Unknown &&
                        hasPwmHandoff)
                    {
                        XiaomiMonitorController.ClearPwmHandoffIfNativeOsdOn();
                        XiaomiMonitorController.Log.Info(
                            "OSD-Off backlight handoff: cleared stale pwm_handoff.flag (monitor returned to SDR with native OSD LD On).");
                    }

                    if (deferringUnknownWake)
                    {
                        // Monitor scaler is still mid-wake / mid-input-switch (e.g. HDMI -> DP with transient SC2E_79=0x25).
                        // Do not write into a waking scaler; retry warm-status once after 2000ms.
                        scheduleUnknownWakeRetry = true;
                        XiaomiMonitorController.Log.Info(
                            "Post-event warm-status measured Unknown (monitor waking/switching input); scheduling single 2000ms retry.");
                    }
                    else if ((allowEnforceOnMismatch || monitorReappeared) &&
                             res.State == DimmingState.Unknown)
                    {
                        if (isUnknownWakeRetry)
                        {
                            XiaomiMonitorController.Log.Info(
                                "Wake retry still measured Unknown; skipping automated Enforce write.");
                        }
                    }
                    else if (settings.EnforceMode &&
                        (allowEnforceOnMismatch || monitorReappeared) &&
                        desiredForRange != DimmingState.Unknown &&
                        res.State != desiredForRange)
                    {
                        triggerOneShotEnforce = true;
                        enforceTargetMode = desiredForRange;
                        XiaomiMonitorController.Log.Info(string.Format(
                            "Enforce mode ({0}): measured {1} differs from desired {2} after event; re-applying once.",
                            isHdr ? "HDR" : "SDR", res.State, desiredForRange));
                    }
                    else if (allowEnforceOnMismatch &&
                             !isHdr &&
                             res.State == DimmingState.Off &&
                             res.Snapshot != null &&
                             res.Snapshot.HasBacklightInfo &&
                             (res.Snapshot.BlModeGpio & 0x04) != 0 &&
                             hasPwmHandoff)
                    {
                        // Monitor exited HDR -> SDR with OSD LD = Off: firmware reset SC2E to Off but left
                        // RIU 0x042C bit 2 stuck at 1 (LD-SPI @ 100% HDR brightness). Restore Global-PWM once.
                        triggerOneShotEnforce = true;
                        enforceTargetMode = DimmingState.Off;
                        XiaomiMonitorController.Log.Info(
                            "OSD-Off backlight handoff: RIU 0x042C bit 2 remained high after returning to SDR; restoring Global-PWM once.");
                    }
                    else if (allowEnforceOnMismatch &&
                             hadPendingBrightnessResync &&
                             res.State != DimmingState.Off &&
                             res.State != DimmingState.Unknown &&
                             hasPwmHandoff)
                    {
                        // Monitor stayed in LD-On across an HDR <-> SDR transition while in OSD-Off LD-SPI mode:
                        // re-sync SC2E_4B to the new SDR/HDR VCP 0x10 brightness (0 writes if already synced).
                        triggerOneShotEnforce = true;
                        enforceTargetMode = res.State;
                        XiaomiMonitorController.Log.Info(string.Format(
                            "OSD-Off backlight handoff: re-syncing SC2E_4B brightness for {0} after HDR/SDR change.",
                            res.State));
                    }
                }

                SyncUi();

                if (action == WorkerAction.Status && !hasTrimmedAfterWarmup)
                {
                    hasTrimmedAfterWarmup = true;
                    TrimWorkingSet();
                }

                if (action != WorkerAction.Status && settings.ShowNotifications)
                {
                    string lbl = res.State == DimmingState.Off ? "OFF"
                               : (res.State.ToString().ToUpperInvariant() + " (Mini LED ON)");
                    trayIcon.ShowBalloonTip(1400, "Xiaomi G Pro 27i", "Local Dimming: " + lbl, ToolTipIcon.Info);
                }
            }
            else
            {
                if (res.ErrorKind == OperationErrorKind.MonitorNotFound)
                    wasMonitorMissing = true;

                bool shouldStartupRetry =
                    action == WorkerAction.Status &&
                    allowEnforceOnMismatch &&
                    !startupRetryUsed &&
                    (res.ErrorKind == OperationErrorKind.MonitorNotFound || res.ErrorKind == OperationErrorKind.Timeout);

                if (shouldStartupRetry)
                {
                    startupRetryUsed = true;
                    XiaomiMonitorController.Log.Info("Initial boot status failed (" + res.ErrorKind + "); retrying once in 3000ms.");
                    Task.Run(() =>
                    {
                        XiaomiMonitorController.InvalidateSession("StartupRetry");
                        Thread.Sleep(3000);
                        if (!isDisposing) uiSync.Post(_ => TriggerRefresh(true), null);
                    });
                }

                lastErrorShort = string.IsNullOrEmpty(res.ShortReason) ? "Operation failed" : res.ShortReason;
                intelNeedsAdmin = string.Equals(res.ShortReason, "Run as Admin (Intel IGCL)", StringComparison.Ordinal);
                if (res.Snapshot != null) lastSnapshot = res.Snapshot;
                currentState = res.Snapshot != null ? res.Snapshot.State : DimmingState.Unknown;
                SyncUi();

                if (res.IsSafetyAbort && !safetyBalloonShownThisSession && !isEnforceApply && !hasVerifiedGateThisSession)
                {
                    safetyBalloonShownThisSession = true;
                    trayIcon.ShowBalloonTip(
                        4000,
                        "Xiaomi G Pro 27i \u2014 Safety Notice",
                        lastErrorShort + ". Right-click -> Copy Diagnostics for details.",
                        ToolTipIcon.Warning);
                }
            }

            // Drain any queued request (user input takes priority over one-shot enforce / wake retry)
            WorkerAction nextAction = WorkerAction.Status;
            DimmingState nextTarget = DimmingState.Unknown;
            bool nextEnforce = false;
            bool nextIsEnforceApply = false;
            bool nextStartedInHdr = false;
            bool nextIsUnknownWakeRetry = false;
            bool runNext = false;

            lock (pendingLock)
            {
                if (hasPending)
                {
                    hasPending = false;
                    nextAction = pendingAction;
                    nextTarget = pendingTarget;
                    nextEnforce = pendingAllowEnforce;
                    nextIsEnforceApply = pendingIsEnforceApply;
                    nextStartedInHdr = pendingStartedInHdr;
                    nextIsUnknownWakeRetry = pendingIsUnknownWakeRetry;
                    pendingAllowEnforce = false;
                    pendingIsEnforceApply = false;
                    pendingStartedInHdr = false;
                    pendingIsUnknownWakeRetry = false;
                    runNext = true;
                }
            }

            if (runNext)
            {
                RunWorkerAsync(nextAction, nextTarget, nextEnforce, false, nextIsEnforceApply, nextStartedInHdr, nextIsUnknownWakeRetry);
            }
            else if (scheduleUnknownWakeRetry)
            {
                ScheduleUnknownWakeRetry();
            }
            else if (triggerOneShotEnforce && enforceTargetMode != DimmingState.Unknown)
            {
                // allowEnforceOnMismatch = false prevents any possibility of a loop;
                // isEnforceApply = true ensures automated enforcement never overwrites user SDR/HDR preferences.
                RunWorkerAsync(WorkerAction.SetMode, enforceTargetMode, false, false, true, lastKnownHdrState, false);
            }
            else if (!menu.Visible)
            {
                // Debounced idle trim so spamming global hotkeys without opening the menu
                // still returns working set to ~1-2 MB once operations settle.
                ScheduleIdleTrim(2000);
            }
        }

        private void SyncUi()
        {
            if (isDisposing) return;

            bool busy = (Interlocked.CompareExchange(ref busyFlag, 0, 0) != 0) && !silentBusy;
            bool isCustomHotkey;
            var preset = ResolveActiveHotkey(settings.HotkeyId, out isCustomHotkey);

            if (busy)
                trayIcon.Icon = iconBusy;
            else if (!string.IsNullOrEmpty(lastErrorShort))
                trayIcon.Icon = iconUnknown;
            else if (currentState == DimmingState.High)
                trayIcon.Icon = iconHigh;
            else if (currentState == DimmingState.Medium || currentState == DimmingState.Low)
                trayIcon.Icon = iconMed;
            else if (currentState == DimmingState.Off)
                trayIcon.Icon = iconOff;
            else
                trayIcon.Icon = iconUnknown;

            string stateText = currentState == DimmingState.Unknown ? "UNKNOWN" : currentState.ToString().ToUpperInvariant();
            string connText = string.IsNullOrEmpty(currentConnector) ? "" : (" \u00B7 " + currentConnector);
            string vendorText = string.IsNullOrEmpty(currentVendor) ? "" : (" \u00B7 " + currentVendor);
            string targetLabel = settings.ToggleTarget == DimmingState.Medium ? "Medium"
                               : (settings.ToggleTarget == DimmingState.Low ? "Low" : "High");

            FirmwareGateResult g = lastGate ?? XiaomiMonitorController.LastGateResult;
            bool unverifiedOverride = (g != null && g.UsedUnverifiedOverride);

            if (!string.IsNullOrEmpty(lastErrorShort))
            {
                statusItem.Text = "Error: " + lastErrorShort;
                statusItem.Tag = "dot:error";
            }
            else if (busy)
            {
                statusItem.Text = stateText + connText + vendorText;
                statusItem.Tag = "dot:busy";
            }
            else if (unverifiedOverride)
            {
                statusItem.Text = "\u26A0 Unverified \u00B7 " + stateText;
                statusItem.Tag = currentState == DimmingState.Off ? "dot:off" : "dot:on";
            }
            else
            {
                statusItem.Text = stateText + connText + vendorText;
                statusItem.Tag = (currentState == DimmingState.High || currentState == DimmingState.Medium || currentState == DimmingState.Low)
                    ? "dot:on"
                    : (currentState == DimmingState.Off ? "dot:off" : "dot:error");
            }

            restartAdminItem.Visible = intelNeedsAdmin && !IsProcessElevated();

            string shortHk = preset.Id == "CtrlAltL" ? "Ctrl + Alt + L"
                           : (preset.Id == "CtrlAltD" ? "Ctrl + Alt + D" : preset.Label);
            toggleItem.Text = "Toggle (Off \u2194 " + targetLabel + ")";
            toggleItem.ShortcutKeyDisplayString = preset.Key == Keys.None ? ""
                : (hotkeyConflict ? ("[" + shortHk + " in use]") : shortHk);

            highItem.Checked = (currentState == DimmingState.High);
            medItem.Checked  = (currentState == DimmingState.Medium);
            lowItem.Checked  = (currentState == DimmingState.Low);
            offItem.Checked  = (currentState == DimmingState.Off);

            targetHighItem.Checked = (settings.ToggleTarget != DimmingState.Medium && settings.ToggleTarget != DimmingState.Low);
            targetMedItem.Checked  = (settings.ToggleTarget == DimmingState.Medium);
            targetLowItem.Checked  = (settings.ToggleTarget == DimmingState.Low);

            leftClickToggleItem.Checked = (settings.LeftClick != LeftClickAction.Menu);
            leftClickMenuItem.Checked   = (settings.LeftClick == LeftClickAction.Menu);

            foreach (var kv in hotkeyMenuItems)
                kv.Value.Checked = !isCustomHotkey && string.Equals(kv.Key, preset.Id, StringComparison.OrdinalIgnoreCase);

            customHotkeyItem.Checked = isCustomHotkey;
            customHotkeyItem.Text = isCustomHotkey ? ("Custom (" + shortHk + ")...") : "Custom...";

            enforceItem.Checked = settings.EnforceMode;

            themeToggleItem.Text = (settings.Theme == ThemeMode.Dark)
                ? "Light Theme"
                : "Dark Theme";
            themeToggleItem.Tag = (settings.Theme == ThemeMode.Dark)
                ? "theme-light"
                : "theme-dark";

            notifyItem.Checked = settings.ShowNotifications;
            startupItem.Checked = cachedStartupEnabled;

            string tip;
            if (!string.IsNullOrEmpty(lastErrorShort))
            {
                tip = "Xiaomi G Pro 27i: " + lastErrorShort;
            }
            else
            {
                string hkTip = (preset.Key == Keys.None || hotkeyConflict) ? "" : (" [" + shortHk + "]");
                tip = "Xiaomi G Pro 27i: " + stateText + (unverifiedOverride ? " (!)" : "") + hkTip;
            }
            if (tip.Length > 63) tip = tip.Substring(0, 63);
            trayIcon.Text = tip;
            if (menu.Visible)
            {
                LayoutMenuRecursive(menu, menuFont, currentMenuUiScale);
                InvalidateMenuRecursive(menu);
            }
        }

        private void RequestGracefulExit()
        {
            CloseMenuExplicitly();
            if (exitRequested) return;
            exitRequested = true;
            isDisposing = true;
            CancelUnknownWakeRetry();

            lock (pendingLock) { hasPending = false; }

            toggleItem.Enabled = false;
            highItem.Enabled = false;
            medItem.Enabled = false;
            lowItem.Enabled = false;
            offItem.Enabled = false;
            refreshItem.Enabled = false;
            exitItem.Enabled = false;

            if (!workerIdleEvent.IsSet)
            {
                statusItem.Text = "Finishing current operation...";
                trayIcon.Text = "Xiaomi G Pro 27i: Finishing...";
                XiaomiMonitorController.Log.Info("Exit requested while operation in flight; waiting up to " + SAFE_EXIT_WAIT_MS + "ms.");

                // Wait directly without Application.DoEvents() to prevent re-entrant UI callbacks during teardown (#19).
                if (!workerIdleEvent.Wait(SAFE_EXIT_WAIT_MS))
                    XiaomiMonitorController.Log.Warn("Timed out waiting for in-flight operation during exit.");
            }

            ExitThread();
        }

        private void ScheduleEnforceRefresh(string reason, int delayMs)
        {
            if (isDisposing) return;
            CancelUnknownWakeRetry();
            int gen = Interlocked.Increment(ref eventRefreshGen);
            Task.Run(() =>
            {
                XiaomiMonitorController.InvalidateSession(reason);
                Thread.Sleep(delayMs);
                if (!isDisposing && Interlocked.CompareExchange(ref eventRefreshGen, 0, 0) == gen)
                    uiSync.Post(_ => TriggerRefresh(true), null);
            });
        }

        private void OnDisplayPoweredOn()
        {
            ScheduleEnforceRefresh("DisplayPoweredOn", 2000);
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock && !isDisposing)
                ScheduleEnforceRefresh("SessionUnlock", 1500);
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume && !isDisposing)
                ScheduleEnforceRefresh("PowerModes.Resume", 2500);
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (isDisposing) return;
            // Marshal all state reads/writes strictly onto the UI thread to avoid data races (#20).
            try { uiSync.Post(_ => HandleDisplaySettingsChangedOnUi(), null); }
            catch { }
        }

        private void HandleDisplaySettingsChangedOnUi()
        {
            if (isDisposing) return;
            CancelUnknownWakeRetry();
            currentMenuFontPx = -1.0f;
            bool nowHdr = WindowsHdrDetector.IsHdrActiveOnSupportedMonitor();
            bool hdrChanged = (lastKnownHdrState != nowHdr);
            bool exitedHdrToSdr = lastKnownHdrState && !nowHdr;
            lastKnownHdrState = nowHdr;

            bool hasPwmHandoff = XiaomiMonitorController.HasActivePwmHandoff();
            if (hdrChanged && hasPwmHandoff)
                pendingBrightnessResyncOnHdrChange = true;
            if (exitedHdrToSdr && hasPwmHandoff)
                pendingPwmRecoveryOnSdr = true;

            if (!settings.EnforceMode)
            {
                // Coalesce multi-burst DisplaySettingsChanged events on BOTH HDR -> SDR (Global-PWM recovery)
                // and SDR -> HDR (SC2E_4B = 0xFF brightness resync, #21) while OSD-Off handoff is active.
                // Normal SDR game launches send 0 ms I2C traffic.
                if (hasPwmHandoff &&
                    ((pendingPwmRecoveryOnSdr && !nowHdr) || (pendingBrightnessResyncOnHdrChange && nowHdr)))
                {
                    ScheduleEnforceRefresh("DisplaySettingsChanged", 1500);
                    return;
                }
                lastRefreshUtc = DateTime.MinValue;
                Task.Run(() => XiaomiMonitorController.InvalidateSession("DisplaySettingsChanged"));
                return;
            }
            ScheduleEnforceRefresh("DisplaySettingsChanged", 1500);
        }

        protected override void ExitThreadCore()
        {
            isDisposing = true;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            if (idleTrimTimer != null)
            {
                try { idleTrimTimer.Dispose(); } catch { }
                idleTrimTimer = null;
            }
            CancelUnknownWakeRetry();
            if (unknownWakeRetryTimer != null)
            {
                try { unknownWakeRetryTimer.Dispose(); } catch { }
                unknownWakeRetryTimer = null;
            }
            MessageWindow.UnregisterHotKey(msgWindow.Handle, HOTKEY_ID);
            msgWindow.Dispose();
            trayIcon.Visible = false;
            trayIcon.Dispose();
            menu.Dispose();
            menuFont.Dispose();
            iconHigh.Dispose();
            iconMed.Dispose();
            iconOff.Dispose();
            iconBusy.Dispose();
            iconUnknown.Dispose();
            lock (workerIdleLock)
            {
                workerIdleDisposed = true;
                workerIdleEvent.Dispose();
            }
            // Non-blocking shutdown prevents UI deadlock if a hung DDC worker still holds SessionManager.sync (#19).
            XiaomiMonitorController.ShutdownNonBlocking(1000);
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

        private static void EnableHighDpiFallback()
        {
            // Embedded app.manifest sets PerMonitorV2; this serves only as a defensive fallback.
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
            bool isRestarted = false;
            if (args != null && args.Length > 0)
            {
                string cmd = args[0].Trim().ToLowerInvariant();
                if (cmd == "--restarted")
                {
                    isRestarted = true;
                }
                else if (cmd != "--tray" && cmd != "-tray" && cmd != "/tray" && cmd != "--minimized")
                {
                    AttachConsole(ATTACH_PARENT_PROCESS);
                    try
                    {
                        var settings = AppSettings.Load();
                        return CliRunner.Run(
                            args,
                            settings,
                            null,
                            Console.Out,
                            Console.Error,
                            delegate()
                            {
                                MessageWindow.PostMessage(HWND_BROADCAST, MessageWindow.WM_REFRESH_TRAY, IntPtr.Zero, IntPtr.Zero);
                            });
                    }
                    finally
                    {
                        XiaomiMonitorController.Shutdown();
                    }
                }
            }

            EnableHighDpiFallback();

            bool createdNew;
            using (var singleInstance = DdcMutexFactory.OpenOrCreateCurrentUserMutex(
                @"Local\XiaomiGPro27iDimmingTrayApp_v3", true, out createdNew))
            {
                bool ownsMutex = createdNew;
                if (!createdNew)
                {
                    bool acquiredAfterRestart = false;
                    if (isRestarted)
                    {
                        try { acquiredAfterRestart = singleInstance.WaitOne(5000); }
                        catch (AbandonedMutexException) { acquiredAfterRestart = true; }
                    }
                    if (!acquiredAfterRestart)
                    {
                        MessageWindow.PostMessage(HWND_BROADCAST, MessageWindow.WM_REFRESH_TRAY, IntPtr.Zero, IntPtr.Zero);
                        return 0;
                    }
                    ownsMutex = true;
                }

                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new TrayApplicationContext());
                    return 0;
                }
                finally
                {
                    if (ownsMutex)
                    {
                        try { singleInstance.ReleaseMutex(); } catch { }
                    }
                }
            }
        }
    }
}
